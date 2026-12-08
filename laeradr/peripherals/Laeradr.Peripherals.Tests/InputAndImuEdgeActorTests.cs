using Laeradr.Peripherals.Bus;
using Laeradr.Peripherals.Input;
using Laeradr.Simulator.Interconnect;
using Laeradr.Simulator.Observability;
using Xunit;

namespace Laeradr.Peripherals.Tests;

public sealed class InputAndImuEdgeActorTests
{
    private static (PeripheralBus Bus, ClockEdgeActor Clock, CapabilityToken SinkCap) MakeBus()
    {
        var clock = new ClockEdgeActor();
        var bus = new PeripheralBus(new ActorDirectory(), clock);
        var sinkCap = bus.RegisterSink(72_000);
        return (bus, clock, sinkCap);
    }

    private static CapabilityToken AttachAndClaim(PeripheralBus bus, IPeripheralEdgeActor actor)
    {
        var desc = bus.AttachPeripheral(actor);
        var claim = bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, argument: desc.DeviceId);
        Assert.True(claim.Succeeded);
        Assert.True(CapabilityToken.TryReadFrom(claim.PayloadBytes.Span, out var cap));
        return cap;
    }

    [Fact]
    public void Keyboard_Info_Leds_NonCoalescedQueue_RepeatDropFirst_And_FocusLossRelease()
    {
        var (bus, clock, sinkCap) = MakeBus();
        var kbd = new KeyboardEdgeActor(bus.Directory.AllocatePeripheralActorId(), clock, keyQueueCapacity: 64);
        var cap = AttachAndClaim(bus, kbd);

        var infoResp = bus.Send(cap, InputCommandIds.GetKeyboardInfo);
        Assert.True(infoResp.Succeeded);
        var info = KeyboardInfo.Decode(infoResp.PayloadBytes.Span);
        Assert.Equal((ushort)64, info.KeyQueueCapacity);

        Assert.True(bus.Send(cap, InputCommandIds.SetLeds, argument: 0x03).Succeeded);
        Assert.Equal((byte)0x03, kbd.LedState);

        // Subscribe with 0 credits and inject 64 events (including Repeat events) + 2 more discrete Down/Up events!
        Assert.True(bus.Send(cap, PeripheralCommandIds.Subscribe, PeripheralBus.PackSubscribeArg(KeyboardStreamMask.KeyEvents, 0), sinkCap.ToBytes()).Succeeded);
        kbd.InjectKeyEvent(0x04, KeyAction.Down, KeyModifiers.LShift, utf8Codepoint: 'A');
        for (var i = 0; i < 63; i++)
        {
            kbd.InjectKeyEvent(0x04, KeyAction.Repeat, KeyModifiers.LShift, utf8Codepoint: 'A');
        }

        // Queue is full (64); injecting a new Repeat drops the Repeat, while injecting a discrete Up evicts a Repeat!
        kbd.InjectKeyEvent(0x04, KeyAction.Repeat, KeyModifiers.LShift, utf8Codepoint: 'A');
        kbd.InjectKeyEvent(0x04, KeyAction.Up, KeyModifiers.None, utf8Codepoint: 'A'); // Up must zero utf8Codepoint!

        Assert.Equal(0, bus.GetSinkEventCount(72_000));
        Assert.True(bus.Send(cap, PeripheralCommandIds.GrantCredits, PeripheralBus.PackSubscribeArg(KeyboardStreamMask.KeyEvents, 64)).Succeeded);

        var events = bus.DrainSinkEvents(72_000);
        Assert.Equal(64, events.Count);

        var first = KeyEvent.Decode(events[0].Payload.Span);
        Assert.Equal(1UL, first.Header.EventSeq);
        Assert.True(first.Header.Flags.HasFlag(InputEventAttributes.DroppedPreceding));
        Assert.Equal(2U, first.Header.DroppedCount);
        Assert.Equal((uint)'A', first.Utf8Codepoint);

        var last = KeyEvent.Decode(events[^1].Payload.Span);
        Assert.Equal(64UL, last.Header.EventSeq);
        Assert.Equal(KeyAction.Up, last.Action);
        Assert.Equal(0U, last.Utf8Codepoint);

        // Focus loss synthetically releases all currently pressed keys and pauses forwarding!
        Assert.True(bus.Send(cap, PeripheralCommandIds.GrantCredits, PeripheralBus.PackSubscribeArg(KeyboardStreamMask.KeyEvents, 16)).Succeeded);
        kbd.InjectKeyEvent(0x05, KeyAction.Down);
        kbd.InjectKeyEvent(0x06, KeyAction.Down);
        _ = bus.DrainSinkEvents(72_000);

        Assert.Equal(2, kbd.OnHostFocusLost());
        kbd.InjectKeyEvent(0x07, KeyAction.Down); // ignored while focus lost!
        var released = bus.DrainSinkEvents(72_000);
        Assert.Equal(2, released.Count);
        Assert.Equal((ushort)0x05, KeyEvent.Decode(released[0].Payload.Span).HidUsage);
        Assert.Equal(KeyAction.Up, KeyEvent.Decode(released[0].Payload.Span).Action);
        Assert.Equal((ushort)0x06, KeyEvent.Decode(released[1].Payload.Span).HidUsage);
        Assert.Equal(KeyAction.Up, KeyEvent.Decode(released[1].Payload.Span).Action);

        kbd.OnHostFocusGained();
        kbd.InjectKeyEvent(0x07, KeyAction.Down);
        Assert.Single(bus.DrainSinkEvents(72_000));
    }

    [Fact]
    public void Pointer_Modes_Coalescing20Motions_OrderingBarrier_Scroll_And_AbsoluteOnlyNegativeControl()
    {
        var (bus, clock, sinkCap) = MakeBus();
        var ptr = new PointerEdgeActor(bus.Directory.AllocatePeripheralActorId(), clock);
        var cap = AttachAndClaim(bus, ptr);

        var info = PointerInfo.Decode(bus.Send(cap, InputCommandIds.GetPointerInfo).PayloadBytes.Span);
        Assert.Equal(PointerMode.Absolute, info.ActiveMode);
        Assert.Equal(65535U, info.AbsMaxX);

        Assert.True(bus.Send(cap, InputCommandIds.SetPointerMode, argument: (ulong)PointerMode.Relative).Succeeded);
        Assert.Equal(PointerMode.Relative, ptr.ActiveMode);
        Assert.Equal(HardwareErrorCodes.InvalidArgument, bus.Send(cap, InputCommandIds.SetPointerMode, argument: 99).ErrorCode);

        // Negative control: Absolute-only pointer rejects Relative mode with InvalidArgument
        var absOnlyPtr = new PointerEdgeActor(
            bus.Directory.AllocatePeripheralActorId(),
            clock,
            features: PointerFeatures.SupportsAbsolute);
        var absCap = AttachAndClaim(bus, absOnlyPtr);
        var relErr = bus.Send(absCap, InputCommandIds.SetPointerMode, argument: (ulong)PointerMode.Relative);
        Assert.False(relErr.Succeeded);
        Assert.Equal(HardwareErrorCodes.InvalidArgument, relErr.ErrorCode);

        // Spec negative control: 20 relative mouse motions with credits == 0 followed by GrantCredits(1)
        // MUST deliver exactly 1 coalesced PointerMotionRel with exact summed (dx, dy) and coalesced_count == 19 + COALESCED flag!
        Assert.True(bus.Send(cap, PeripheralCommandIds.Subscribe, PeripheralBus.PackSubscribeArg(PointerStreamMask.All, 0), sinkCap.ToBytes()).Succeeded);
        for (var i = 1; i <= 20; i++)
        {
            ptr.InjectMotionRel(i, -2);
        }

        Assert.Equal(0, bus.GetSinkEventCount(72_000));
        Assert.True(bus.Send(cap, PeripheralCommandIds.GrantCredits, PeripheralBus.PackSubscribeArg(PointerStreamMask.All, 1)).Succeeded);
        var motionEvents = bus.DrainSinkEvents(72_000);
        Assert.Single(motionEvents);
        var rel = PointerMotionRelEvent.Decode(motionEvents[0].Payload.Span);
        Assert.Equal(210, rel.Dx); // sum 1..20
        Assert.Equal(-40, rel.Dy);
        Assert.Equal(19U, rel.CoalescedCount);
        Assert.True(rel.Header.Flags.HasFlag(InputEventAttributes.Coalesced));

        // Motion-before-button ordering barrier under zero credits:
        // MotionRel(5, 3) -> Button(0, Down) -> MotionRel(10, 2) -> Scroll(1000, -1000) -> Scroll(500, -500)
        ptr.InjectMotionRel(5, 3);
        ptr.InjectButton(0, isDown: true);
        ptr.InjectMotionRel(10, 2);
        ptr.InjectScroll(1000, -1000);
        ptr.InjectScroll(500, -500);

        Assert.True(bus.Send(cap, PeripheralCommandIds.GrantCredits, PeripheralBus.PackSubscribeArg(PointerStreamMask.All, 10)).Succeeded);
        var ordered = bus.DrainSinkEvents(72_000);
        Assert.Equal(4, ordered.Count);
        Assert.Equal(InputEventKinds.PointerMotionRel, ordered[0].EventTag);
        Assert.Equal(5, PointerMotionRelEvent.Decode(ordered[0].Payload.Span).Dx);
        Assert.Equal(InputEventKinds.PointerButton, ordered[1].EventTag);
        Assert.True(PointerButtonEvent.Decode(ordered[1].Payload.Span).IsDown);
        Assert.Equal(InputEventKinds.PointerMotionRel, ordered[2].EventTag);
        Assert.Equal(10, PointerMotionRelEvent.Decode(ordered[2].Payload.Span).Dx);
        Assert.Equal(InputEventKinds.PointerScroll, ordered[3].EventTag);
        var scroll = PointerScrollEvent.Decode(ordered[3].Payload.Span);
        Assert.Equal(1500, scroll.WheelXMilli);
        Assert.Equal(-1500, scroll.WheelYMilli);
        Assert.Equal(1U, scroll.CoalescedCount);

        // Absolute motion coalescing + focus-loss button release
        Assert.True(bus.Send(cap, PeripheralCommandIds.Unsubscribe, PointerStreamMask.All).Succeeded);
        Assert.True(bus.Send(cap, PeripheralCommandIds.Subscribe, PeripheralBus.PackSubscribeArg(PointerStreamMask.All, 0), sinkCap.ToBytes()).Succeeded);
        ptr.InjectMotionAbs(100, 200);
        ptr.InjectMotionAbs(300, 400);
        Assert.Equal(1, ptr.OnHostFocusLost()); // releases held button 0!
        Assert.True(bus.Send(cap, PeripheralCommandIds.GrantCredits, PeripheralBus.PackSubscribeArg(PointerStreamMask.All, 4)).Succeeded);
        var absAndBtn = bus.DrainSinkEvents(72_000);
        Assert.Equal(2, absAndBtn.Count);
        var absEvt = PointerMotionAbsEvent.Decode(absAndBtn[0].Payload.Span);
        Assert.Equal(300U, absEvt.X);
        Assert.Equal(400U, absEvt.Y);
        Assert.Equal(1U, absEvt.CoalescedCount);
        Assert.False(PointerButtonEvent.Decode(absAndBtn[1].Payload.Span).IsDown);
    }

    [Fact]
    public void Imu6Axis_Configure_SampleNow_Coalesce_NaNReject_3AxisSubsets_And_HotUnplug()
    {
        var (bus, clock, sinkCap) = MakeBus();
        var imu = new ImuEdgeActor(bus.Directory.AllocatePeripheralActorId(), clock, maxRateHz: 1000);
        var cap = AttachAndClaim(bus, imu);

        var info = ImuInfo.Decode(bus.Send(cap, InputCommandIds.GetImuInfo).PayloadBytes.Span);
        Assert.Equal((ushort)0, info.CurrentRateHz);
        Assert.Equal((ushort)1000, info.MaxRateHz);
        Assert.Equal((ushort)8, info.AccelRangeG);
        Assert.Equal((ushort)1000, info.GyroRangeDps);

        // Finite-value guard rejects NaN and Infinity!
        Assert.Throws<ArgumentException>(() => imu.SetSensorState(float.NaN, 0, 9.8f, 0, 0, 0));
        Assert.Throws<ArgumentException>(() => imu.SetSensorState(0, 0, 9.8f, 0, float.PositiveInfinity, 0));

        // Rate == 0 emits zero unsolicited events even when subscribed with credits
        Assert.True(bus.Send(cap, PeripheralCommandIds.Subscribe, PeripheralBus.PackSubscribeArg(ImuStreamMask.Samples, 4), sinkCap.ToBytes()).Succeeded);
        Assert.False(imu.TickSample());
        Assert.Equal(0, bus.GetSinkEventCount(72_000));

        // SampleNow works even when rate == 0
        imu.SetSensorState(0f, 0f, ImuEdgeActor.StandardGravityMps2, 0.5f, -0.25f, 1.0f);
        var nowResp = bus.Send(cap, InputCommandIds.SampleNow);
        Assert.True(nowResp.Succeeded);
        var nowSample = ImuSample.Decode(nowResp.PayloadBytes.Span);
        Assert.Equal(ImuEdgeActor.StandardGravityMps2, nowSample.Az);
        Assert.Equal(0.5f, nowSample.Gx);
        Assert.Equal(ImuValidAxesMask.LinearAccel | ImuValidAxesMask.AngularVel, nowSample.ValidAxesMask);

        // Negative controls for ConfigureImu
        Assert.Equal(HardwareErrorCodes.InvalidArgument, bus.Send(cap, InputCommandIds.ConfigureImu, payload: new ImuConfig(1001, 0, 0).Encode()).ErrorCode);
        Assert.Equal(HardwareErrorCodes.InvalidArgument, bus.Send(cap, InputCommandIds.ConfigureImu, payload: new ImuConfig(60, 12, 0).Encode()).ErrorCode);
        Assert.Equal(HardwareErrorCodes.InvalidArgument, bus.Send(cap, InputCommandIds.ConfigureImu, payload: new ImuConfig(60, 0, 750).Encode()).ErrorCode);

        // Valid ConfigureImu -> 200 Hz, ±16g, ±2000 dps
        var cfgResp = bus.Send(cap, InputCommandIds.ConfigureImu, payload: new ImuConfig(200, 16, 2000).Encode());
        Assert.True(cfgResp.Succeeded);
        Assert.True(ImuConfig.TryDecode(cfgResp.PayloadBytes.Span, out var confirmed));
        Assert.Equal((ushort)200, confirmed.SampleRateHz);
        Assert.Equal((ushort)16, confirmed.AccelRangeG);
        Assert.Equal((ushort)2000, confirmed.GyroRangeDps);

        // Drain 4 credits, then tick 5 samples with 0 credits -> coalesce-to-latest!
        for (var i = 0; i < 4; i++)
        {
            Assert.True(imu.TickSample());
        }

        Assert.Equal(4, bus.DrainSinkEvents(72_000).Count);
        Assert.Equal(0U, imu.Subscription.Credits);

        for (var i = 1; i <= 5; i++)
        {
            clock.Advance(5);
            imu.SetSensorState(i, 0f, ImuEdgeActor.StandardGravityMps2, 0f, 0f, i * 0.1f);
            Assert.False(imu.TickSample());
        }

        Assert.Equal(0, bus.GetSinkEventCount(72_000));
        Assert.True(bus.Send(cap, PeripheralCommandIds.GrantCredits, PeripheralBus.PackSubscribeArg(ImuStreamMask.Samples, 1)).Succeeded);
        var coalesced = bus.DrainSinkEvents(72_000);
        Assert.Single(coalesced);
        var latest = ImuSampleEvent.Decode(coalesced[0].Payload.Span);
        Assert.Equal(5f, latest.Ax);
        Assert.Equal(0.5f, latest.Gz, precision: 4);
        Assert.Equal(4U, latest.CoalescedSamples);
        Assert.True(latest.Header.Flags.HasFlag(InputEventAttributes.Coalesced));

        // 3-axis subset zeroing: Accel-only and Gyro-only
        var accelOnly = new ImuEdgeActor(bus.Directory.AllocatePeripheralActorId(), clock, features: ImuFeatures.HasLinearAccel);
        accelOnly.SetSensorState(1f, 2f, 3f, 4f, 5f, 6f);
        var aSample = accelOnly.CaptureCurrentSample();
        Assert.Equal(ImuValidAxesMask.LinearAccel, aSample.ValidAxesMask);
        Assert.Equal(1f, aSample.Ax);
        Assert.Equal(0f, aSample.Gx);
        Assert.Equal(0f, aSample.Gy);
        Assert.Equal(0f, aSample.Gz);

        var gyroOnly = new ImuEdgeActor(bus.Directory.AllocatePeripheralActorId(), clock, features: ImuFeatures.HasAngularVel);
        gyroOnly.SetSensorState(1f, 2f, 3f, 4f, 5f, 6f);
        var gSample = gyroOnly.CaptureCurrentSample();
        Assert.Equal(ImuValidAxesMask.AngularVel, gSample.ValidAxesMask);
        Assert.Equal(0f, gSample.Ax);
        Assert.Equal(0f, gSample.Ay);
        Assert.Equal(0f, gSample.Az);
        Assert.Equal(4f, gSample.Gx);

        // Hot-unplugging IMU while subscribed bumps generation, cancels subscription, and pushes DeviceDetached
        var dirSink = bus.RegisterSink(72_099);
        Assert.True(bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.Subscribe, PeripheralBus.PackSubscribeArg(DeviceDirectoryStreamMask.All, 4), dirSink.ToBytes()).Succeeded);
        var prevGen = imu.Generation;
        Assert.True(bus.DetachPeripheral(imu.DeviceId));
        Assert.Equal(prevGen + 1, imu.Generation);
        Assert.False(imu.Subscription.IsSubscribed);
        var dirEvents = bus.DrainSinkEvents(72_099);
        Assert.Single(dirEvents);
        Assert.Equal(DeviceDirectoryEventTag.DeviceDetached, dirEvents[0].EventTag);
    }
}
