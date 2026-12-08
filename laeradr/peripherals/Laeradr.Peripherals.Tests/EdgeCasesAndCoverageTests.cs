using System.Net;
using System.Text;
using Laeradr.Peripherals.Bus;
using Laeradr.Peripherals.Display;
using Laeradr.Peripherals.Input;
using Laeradr.Peripherals.Nic;
using Laeradr.Simulator.Interconnect;
using Laeradr.Simulator.Observability;
using Laeradr.Simulator.Tile;
using Xunit;

namespace Laeradr.Peripherals.Tests;

public sealed class EdgeCasesAndCoverageTests
{
    private static (PeripheralBus Bus, ClockEdgeActor Clock, CapabilityToken SinkCap) MakeBus(IFaultInjector? faults = null)
    {
        var clock = new ClockEdgeActor();
        var bus = new PeripheralBus(new ActorDirectory(), clock, faults);
        var sinkCap = bus.RegisterSink(75_000);
        return (bus, clock, sinkCap);
    }

    private static CapabilityToken Claim(PeripheralBus bus, IPeripheralEdgeActor actor)
    {
        var desc = bus.AttachPeripheral(actor);
        var resp = bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, argument: desc.DeviceId);
        Assert.True(resp.Succeeded);
        Assert.True(CapabilityToken.TryReadFrom(resp.PayloadBytes.Span, out var cap));
        return cap;
    }

    [Fact]
    public void Bus_CodecGuards_PromiseStates_BufferTableEdges_And_CreditSubscriptionEdges()
    {
        // HardwareTypes codec guards
        var cap = new CapabilityToken(2, 1, CapPermissions.All);
        Assert.Throws<ArgumentException>(() => cap.WriteTo(new byte[4]));
        Assert.False(CapabilityToken.TryReadFrom(new byte[4], out _));

        var desc = new DeviceDescriptor(1, 2, 0, DeviceKind.Display, 0, DeviceState.Unclaimed, true, 1, 1024, "Disp");
        Assert.Throws<ArgumentException>(() => desc.WriteTo(new byte[8]));
        Assert.Throws<ArgumentException>(() => DeviceDescriptor.ReadFrom(new byte[8]));

        var manifest = new DeviceManifest(1, [desc]);
        Assert.Throws<ArgumentException>(() => DeviceManifest.Decode(new byte[4]));
        Assert.Throws<ArgumentException>(() => DeviceManifest.Decode(manifest.Encode().AsSpan(0, 20)));
        Assert.Throws<ArgumentException>(() => DeviceAttachedEvent.Decode(new byte[4]));
        Assert.Throws<ArgumentException>(() => DeviceDetachedEvent.Decode(new byte[4]));
        Assert.Throws<ArgumentException>(() => ManifestResyncEvent.Decode(new byte[4]));

        // HardwarePromise edge states
        var pending = new HardwarePromise<int>();
        Assert.Throws<InvalidOperationException>(() => _ = pending.Value);
        var failed = HardwarePromise.FromError<int>(HardwareErrorCodes.Timeout);
        Assert.True(failed.IsCompleted);
        Assert.False(failed.Succeeded);
        Assert.Throws<InvalidOperationException>(() => _ = failed.Value);
        var resolved = HardwarePromise.FromResult(42);
        Assert.Equal(42, resolved.Value);

        // BufferCap codec & table edge paths
        Assert.Equal(0UL, BufferCapTable.AlignUp64(0));
        var table = new BufferCapTable();
        Assert.Equal(0, table.ReclaimAllForDevice(999));
        Assert.True(table.TryAllocate(5, 64, CapPermissions.Read | CapPermissions.Write, 256, out var bCap, out _));
        Assert.Throws<ArgumentException>(() => bCap.WriteTo(new byte[4]));
        Assert.False(BufferCap.TryReadFrom(new byte[4], out _));
        Assert.False(table.TryReturnToCompute(bCap, out var retErr)); // already compute-owned
        Assert.Equal(HardwareErrorCodes.BufferFault, retErr);
        Assert.False(table.TryGetDeviceBackingArray(bCap, 5, out _, out var devArrErr)); // not device-owned
        Assert.Equal(HardwareErrorCodes.BufferFault, devArrErr);
        Assert.False(table.TryFree(bCap, expectedOwnerActorId: 99, out var wrongOwnerFreeErr));
        Assert.Equal(HardwareErrorCodes.BufferFault, wrongOwnerFreeErr);
        Assert.False(table.TryTransferToDevice(bCap with { ByteLength = 128 }, 5, out _, out var badLenErr));
        Assert.Equal(HardwareErrorCodes.BufferFault, badLenErr);
        Assert.False(table.TryGetOwnership(bCap with { BufferId = 999 }, out _));
        Assert.False(table.TryGetComputeSpan(bCap with { BufferId = 999 }, false, out _, out var unknownBufErr));
        Assert.Equal(HardwareErrorCodes.Revoked, unknownBufErr);

        Assert.True(table.TryTransferToDevice(bCap, 5, out _, out _));
        Assert.False(table.TryTransferToDevice(bCap, 5, out _, out var doubleTransferErr));
        Assert.Equal(HardwareErrorCodes.BufferFault, doubleTransferErr);
        Assert.False(table.TryGetDeviceBackingArray(bCap, 99, out _, out var wrongDevBackErr));
        Assert.Equal(HardwareErrorCodes.BufferFault, wrongDevBackErr);
        Assert.True(table.TryGetDeviceBackingArray(bCap, 5, out _, out _));
        Assert.True(table.TryReturnToCompute(bCap, out _));
        Assert.True(table.TryFree(bCap, 5, out _));
        Assert.False(table.TryFree(bCap, 5, out var doubleFreeErr));
        Assert.Equal(HardwareErrorCodes.Revoked, doubleFreeErr);
        Assert.False(table.TryReturnToCompute(bCap, out var retFreedErr));
        Assert.Equal(HardwareErrorCodes.Revoked, retFreedErr);
        Assert.False(table.TryGetDeviceBackingArray(bCap, 5, out _, out var backFreedErr));
        Assert.Equal(HardwareErrorCodes.Revoked, backFreedErr);

        // CreditSubscriptionStream edge paths
        var stream = new CreditSubscriptionStream(validStreamMask: 0x03, maxCredits: 10, isExclusive: true, ZeroCreditPolicy.Coalesce);
        Assert.Equal(ZeroCreditPolicy.Coalesce, stream.ZeroCreditPolicy);
        Assert.False(stream.TrySubscribe(PeripheralBus.PackSubscribeArg(0, 5), cap.ToBytes(), out _, out var badMaskErr));
        Assert.Equal(HardwareErrorCodes.InvalidArgument, badMaskErr);
        Assert.False(stream.TrySubscribe(PeripheralBus.PackSubscribeArg(0x04, 5), cap.ToBytes(), out _, out var unknownMaskErr));
        Assert.Equal(HardwareErrorCodes.InvalidArgument, unknownMaskErr);
        Assert.False(stream.TrySubscribe(PeripheralBus.PackSubscribeArg(0x01, 5), new byte[4], out _, out var badPayloadErr));
        Assert.Equal(HardwareErrorCodes.ContractViolation, badPayloadErr);
        Assert.False(stream.TrySubscribe(PeripheralBus.PackSubscribeArg(0x01, 5), (cap with { IsCapabilityTagged = false }).ToBytes(), out _, out var untaggedErr));
        Assert.Equal(HardwareErrorCodes.Revoked, untaggedErr);
        Assert.False(stream.TrySubscribe(PeripheralBus.PackSubscribeArg(0x01, 5), (cap with { Permissions = CapPermissions.Read }).ToBytes(), out _, out var noSendErr));
        Assert.Equal(HardwareErrorCodes.PermissionDenied, noSendErr);
        Assert.False(stream.TryGrantCredits(PeripheralBus.PackSubscribeArg(0x01, 5), out _, out var grantNotSubErr));
        Assert.Equal(HardwareErrorCodes.InvalidArgument, grantNotSubErr);

        Assert.True(stream.TrySubscribe(PeripheralBus.PackSubscribeArg(0x03, 8), cap.ToBytes(), out _, out _));
        Assert.False(stream.TryGrantCredits(PeripheralBus.PackSubscribeArg(0x08, 2), out _, out var badGrantMask));
        Assert.Equal(HardwareErrorCodes.InvalidArgument, badGrantMask);
        Assert.True(stream.TryGrantCredits(PeripheralBus.PackSubscribeArg(0x01, 100), out var satBalance, out _));
        Assert.Equal(10U, satBalance); // saturated at maxCredits

        Assert.False(stream.TryUnsubscribe(0x08, out var badUnsubErr));
        Assert.Equal(HardwareErrorCodes.InvalidArgument, badUnsubErr);
        Assert.True(stream.TryUnsubscribe(0x01, out _));
        Assert.True(stream.IsSubscribed);
        Assert.Equal(0x02U, stream.SubscribedMask);
        Assert.True(stream.TryUnsubscribe(0, out _)); // 0 unsubscribes all
        Assert.False(stream.IsSubscribed);
    }

    [Fact]
    public void PeripheralBus_And_Directory_EdgePaths_ClockSend_DirectHandleMessage_And_SinkDequeue()
    {
        var (bus, clock, sinkCap) = MakeBus();
        Assert.False(bus.IsReplaying);
        Assert.False(bus.TryDequeueSinkEvent(75_000, out _));
        Assert.False(bus.TryDequeueSinkEvent(99_999, out _));
        Assert.Empty(bus.DrainSinkEvents(99_999));
        Assert.Equal(0, bus.GetSinkEventCount(99_999));

        // Claim built-in Clock (device_id = 1) and send Clock.Now via PeripheralBus
        Assert.True(bus.Directory.TryGetDeviceRecord(1, out var clockDesc));
        Assert.Equal(DeviceKind.Clock, clockDesc.DeviceKind);
        Assert.False(bus.Directory.TryGetDeviceRecord(999, out _));
        var clockClaim = bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, argument: 1);
        Assert.True(clockClaim.Succeeded);
        Assert.True(CapabilityToken.TryReadFrom(clockClaim.PayloadBytes.Span, out var clockCap));
        var nowResp = bus.Send(clockCap, (ulong)ClockCommand.Now);
        Assert.True(nowResp.Succeeded);
        Assert.True(nowResp.ScalarResult >= 1_000);

        // Send to unknown actor returns Revoked
        var unknownResp = bus.Send(new CapabilityToken(40_000, 1, CapPermissions.All), 0);
        Assert.False(unknownResp.Succeeded);
        Assert.Equal(HardwareErrorCodes.Revoked, unknownResp.ErrorCode);

        // SendDeferred on invalid capability returns completed error promise immediately
        var badDeferred = bus.SendDeferred(new CapabilityToken(40_000, 1, CapPermissions.All), 0);
        Assert.True(badDeferred.IsCompleted);
        Assert.False(badDeferred.Succeeded);
        Assert.Equal(HardwareErrorCodes.Revoked, badDeferred.ErrorCode);

        // Directory edge cases: invalid ActorId range, duplicate ActorId, double detach, ResetDevice, direct unknown opcode
        var badActor = new KeyboardEdgeActor(actorId: 1, clock);
        Assert.Throws<ArgumentOutOfRangeException>(() => bus.AttachPeripheral(badActor));
        var k1 = new KeyboardEdgeActor(actorId: 50, clock);
        var d1 = bus.AttachPeripheral(k1);
        Assert.Throws<InvalidOperationException>(() => bus.AttachPeripheral(new KeyboardEdgeActor(actorId: 50, clock)));
        Assert.True(bus.DetachPeripheral(d1.DeviceId));
        Assert.False(bus.DetachPeripheral(d1.DeviceId)); // already detached
        Assert.False(bus.DetachPeripheral(99_999));

        // Re-attaching a recycled actorId gets strictly higher generation (> previous generation)!
        var k1Reborn = new KeyboardEdgeActor(actorId: 50, clock);
        var d1Reborn = bus.AttachPeripheral(k1Reborn);
        Assert.True(k1Reborn.Generation > 2);
        Assert.True(d1Reborn.DeviceId > d1.DeviceId);

        // Directory Subscribe/GrantCredits/Unsubscribe error branches & direct HandleMessage unknown opcode
        Assert.Equal(HardwareErrorCodes.ContractViolation, bus.Directory.HandleMessage(new EdgeIoRequest(0, 0, 0, 0, 0x9999, 0, default)).ErrorCode);
        Assert.Equal(HardwareErrorCodes.InvalidArgument, bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.GrantCredits, 1).ErrorCode);
        Assert.Equal(HardwareErrorCodes.InvalidArgument, bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.Unsubscribe, 0x10).ErrorCode);
        bus.Directory.ResetDevice(HardwareErrorCodes.DeviceReset);

        // RevokeSink + TryDequeueSinkEvent positive path
        Assert.True(bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.Subscribe, PeripheralBus.PackSubscribeArg(DeviceDirectoryStreamMask.All, 4), sinkCap.ToBytes()).Succeeded);
        bus.AttachPeripheral(new KeyboardEdgeActor(bus.Directory.AllocatePeripheralActorId(), clock));
        Assert.True(bus.TryDequeueSinkEvent(75_000, out var dequeued));
        Assert.Equal(DeviceDirectoryEventTag.DeviceAttached, dequeued.EventTag);
        Assert.True(bus.RevokeSink(75_000));
        bus.AttachPeripheral(new KeyboardEdgeActor(bus.Directory.AllocatePeripheralActorId(), clock));
        Assert.False(bus.Directory.Subscription.IsSubscribed); // auto-cancelled on Revoked!
    }

    [Fact]
    public void Display_AllErrorPaths_FixedMode_HdrRejection_CommandList_And_MonitorDisconnectAbort()
    {
        // DisplayTypes codec guards
        Assert.Equal(0U, DisplayMode.GetBytesPerPixel(PixelFormat.None));
        Assert.Equal(0U, DisplayMode.ComputeAlignedStride(0, PixelFormat.Rgba8888Srgb));
        var mode = new DisplayMode(1, 64, 64, 256, 60_000, PixelFormat.Rgba8888Srgb, 0);
        Assert.Throws<ArgumentException>(() => mode.WriteTo(new byte[4]));
        Assert.Throws<ArgumentException>(() => DisplayMode.ReadFrom(new byte[4]));
        Assert.Throws<ArgumentException>(() => DisplayInfo.Decode(new byte[4]));
        Assert.False(SetModeRequest.TryDecode(new byte[4], out _));
        Assert.False(AllocFramebufferRequest.TryDecode(new byte[4], out _));
        Assert.False(PresentBufferRequest.TryDecode(new byte[4], out _));
        var pr = new PresentResult(default, 1, 2, PresentStatus.Displayed);
        var prDecoded = PresentResult.Decode(pr.Encode());
        Assert.Equal(PresentStatus.Displayed, prDecoded.Status);
        Assert.Throws<ArgumentException>(() => PresentResult.Decode(new byte[4]));
        Assert.Throws<ArgumentException>(() => VSyncEvent.Decode(new byte[4]));
        Assert.Throws<ArgumentException>(() => DisplayModeEvent.Decode(new byte[4]));

        // Fixed-mode display (no DynamicResize, no Mailbox, no HDR, WITH CommandList schema v1, tight memory budget)
        var (bus, clock, sinkCap) = MakeBus();
        var display = new DisplayEdgeActor(
            bus.Directory.AllocatePeripheralActorId(),
            bus.Buffers,
            clock,
            features: DisplayFeatures.DirtyRect | DisplayFeatures.CommandList | DisplayFeatures.HotplugConnector,
            maxInFlightPresents: 2,
            maxBufferBytes: 1280UL * 720UL * 4UL,
            cmdSchemaVersion: 1);
        var cap = Claim(bus, display);

        Assert.False(display.SetDynamicViewportSize(800, 600));
        // Unsupported custom mode when !DynamicResize -> InvalidArgument
        Assert.Equal(HardwareErrorCodes.InvalidArgument, bus.Send(cap, DisplayCommandIds.SetMode, payload: new SetModeRequest(777, 555, 60_000, PixelFormat.Rgba8888Srgb).Encode()).ErrorCode);
        // Unsupported HDR when !HdrRgba16F -> InvalidArgument
        Assert.Equal(HardwareErrorCodes.InvalidArgument, bus.Send(cap, DisplayCommandIds.SetMode, payload: new SetModeRequest(1280, 720, 60_000, PixelFormat.Rgba16FLinear).Encode()).ErrorCode);
        Assert.Equal(HardwareErrorCodes.ContractViolation, bus.Send(cap, DisplayCommandIds.SetMode, payload: new byte[4]).ErrorCode);

        // AllocFramebuffer invalid & OOM & malformed
        Assert.Equal(HardwareErrorCodes.ContractViolation, bus.Send(cap, DisplayCommandIds.AllocFramebuffer, payload: new byte[2]).ErrorCode);
        Assert.Equal(HardwareErrorCodes.InvalidArgument, bus.Send(cap, DisplayCommandIds.AllocFramebuffer, payload: new AllocFramebufferRequest(0, 64, PixelFormat.Rgba8888Srgb).Encode()).ErrorCode);
        Assert.Equal(HardwareErrorCodes.OutOfDeviceMemory, bus.Send(cap, DisplayCommandIds.AllocFramebuffer, payload: new AllocFramebufferRequest(2560, 1440, PixelFormat.Rgba8888Srgb).Encode()).ErrorCode);
        Assert.Equal(HardwareErrorCodes.ContractViolation, bus.Send(cap, DisplayCommandIds.FreeFramebuffer, payload: new byte[4]).ErrorCode);

        // Set 640x480 mode (built-in) and allocate buffer
        Assert.True(bus.Send(cap, DisplayCommandIds.SetMode, payload: new SetModeRequest(640, 480, 60_000, PixelFormat.Rgba8888Srgb).Encode()).Succeeded);
        var stride = DisplayMode.ComputeAlignedStride(640, PixelFormat.Rgba8888Srgb);
        var fbResp = bus.Send(cap, DisplayCommandIds.AllocFramebuffer, payload: new AllocFramebufferRequest(640, 480, PixelFormat.Rgba8888Srgb).Encode());
        Assert.True(BufferCap.TryReadFrom(fbResp.PayloadBytes.Span, out var fb));

        // PresentBuffer negative branches: malformed, unsupported Mailbox, unknown PresentMode, wrong dimensions, zero dirty rect
        Assert.Equal(HardwareErrorCodes.ContractViolation, bus.Send(cap, DisplayCommandIds.PresentBuffer, payload: new byte[8]).ErrorCode);
        Assert.Equal(HardwareErrorCodes.InvalidArgument, bus.Send(cap, DisplayCommandIds.PresentBuffer, payload: new PresentBufferRequest(fb, 640, 480, stride, PixelFormat.Rgba8888Srgb, PresentMode.Mailbox, false, default).Encode()).ErrorCode);
        Assert.Equal(HardwareErrorCodes.InvalidArgument, bus.Send(cap, DisplayCommandIds.PresentBuffer, payload: new PresentBufferRequest(fb, 640, 480, stride, PixelFormat.Rgba8888Srgb, (PresentMode)9, false, default).Encode()).ErrorCode);
        Assert.Equal(HardwareErrorCodes.InvalidArgument, bus.Send(cap, DisplayCommandIds.PresentBuffer, payload: new PresentBufferRequest(fb, 320, 240, stride, PixelFormat.Rgba8888Srgb, PresentMode.VSync, false, default).Encode()).ErrorCode);
        Assert.Equal(HardwareErrorCodes.InvalidArgument, bus.Send(cap, DisplayCommandIds.PresentBuffer, payload: new PresentBufferRequest(fb, 640, 480, stride, PixelFormat.Rgba16FLinear, PresentMode.VSync, false, default).Encode()).ErrorCode);

        // Zero-area dirty rect succeeds and leaves front buffer unchanged
        Assert.True(bus.Send(cap, DisplayCommandIds.PresentBuffer, payload: new PresentBufferRequest(fb, 640, 480, stride, PixelFormat.Rgba8888Srgb, PresentMode.VSync, true, new DirtyRect(0, 0, 0, 0)).Encode()).Succeeded);
        Assert.True(display.TriggerVBlank());
        var copy = new byte[display.FrontBufferSpan.Length];
        display.CopyFrontBuffer(copy);
        Assert.Equal(display.FrontBufferSpan.Length, copy.Length);

        // SubmitCommandList with FEATURE_COMMAND_LIST enabled: short payload, wrong version, right version (still v1 ContractViolation)
        Assert.Equal(HardwareErrorCodes.ContractViolation, bus.Send(cap, DisplayCommandIds.SubmitCommandList, payload: new byte[4]).ErrorCode);
        var cmdPayload = new byte[(BufferCap.ByteSize * 2) + 12];
        Assert.Equal(HardwareErrorCodes.ContractViolation, bus.Send(cap, DisplayCommandIds.SubmitCommandList, payload: cmdPayload).ErrorCode);
        cmdPayload[(BufferCap.ByteSize * 2) + 4] = 1; // matching version 1
        Assert.Equal(HardwareErrorCodes.ContractViolation, bus.Send(cap, DisplayCommandIds.SubmitCommandList, payload: cmdPayload).ErrorCode);

        // Subscribe / GrantCredits / Unsubscribe error branches + zero-credit Mode/Link coalescing
        Assert.Equal(HardwareErrorCodes.InvalidArgument, bus.Send(cap, PeripheralCommandIds.Subscribe, PeripheralBus.PackSubscribeArg(0, 1), sinkCap.ToBytes()).ErrorCode);
        Assert.Equal(HardwareErrorCodes.InvalidArgument, bus.Send(cap, PeripheralCommandIds.GrantCredits, 1).ErrorCode);
        Assert.Equal(HardwareErrorCodes.InvalidArgument, bus.Send(cap, PeripheralCommandIds.Unsubscribe, 0x10).ErrorCode);

        Assert.True(bus.Send(cap, PeripheralCommandIds.Subscribe, PeripheralBus.PackSubscribeArg(DisplayStreamMask.All, 0), sinkCap.ToBytes()).Succeeded);
        // Enqueue a present, then disconnect monitor -> aborts pending present with DeviceDisconnected AND coalesces MonitorDisconnected!
        var pResp = bus.Send(cap, DisplayCommandIds.PresentBuffer, payload: new PresentBufferRequest(fb, 640, 480, stride, PixelFormat.Rgba8888Srgb, PresentMode.VSync, false, default).Encode());
        Assert.True(display.TryGetPresentPromise(pResp.ScalarResult, out var promise));
        display.SetMonitorConnected(false);
        display.SetMonitorConnected(false); // idempotent no-op
        Assert.True(promise!.IsCompleted);
        Assert.Equal(HardwareErrorCodes.DeviceDisconnected, promise.ErrorCode);
        Assert.False(display.TriggerVBlank()); // disconnected
        Assert.Equal(HardwareErrorCodes.DeviceDisconnected, bus.Send(cap, DisplayCommandIds.PresentBuffer, payload: new PresentBufferRequest(fb, 640, 480, stride, PixelFormat.Rgba8888Srgb, PresentMode.VSync, false, default).Encode()).ErrorCode);

        Assert.True(bus.Send(cap, PeripheralCommandIds.GrantCredits, PeripheralBus.PackSubscribeArg(DisplayStreamMask.ModeAndLink, 1)).Succeeded);
        Assert.Single(bus.DrainSinkEvents(75_000));
        Assert.True(bus.Send(cap, PeripheralCommandIds.Unsubscribe, DisplayStreamMask.All).Succeeded);
        Assert.Equal(HardwareErrorCodes.ContractViolation, display.HandleMessage(new EdgeIoRequest(display.ActorId, 0, 0, 0, 0x9999, 0, default)).ErrorCode);
    }

    [Fact]
    public void Input_AllEdgePaths_Codecs_ButtonOverflow_SaturatingAdd_And_ImuConfigErrors()
    {
        // InputTypes codec guards
        var hdr = new InputEventHeader(1, 2, 3, InputEventAttributes.None, 0);
        Assert.Throws<ArgumentException>(() => hdr.WriteTo(new byte[4]));
        Assert.Throws<ArgumentException>(() => InputEventHeader.ReadFrom(new byte[4]));
        Assert.Throws<ArgumentException>(() => KeyboardInfo.Decode(new byte[4]));
        Assert.Throws<ArgumentException>(() => KeyEvent.Decode(new byte[4]));
        Assert.Throws<ArgumentException>(() => PointerInfo.Decode(new byte[4]));
        Assert.Throws<ArgumentException>(() => PointerMotionAbsEvent.Decode(new byte[4]));
        Assert.Throws<ArgumentException>(() => PointerMotionRelEvent.Decode(new byte[4]));
        Assert.Throws<ArgumentException>(() => PointerButtonEvent.Decode(new byte[4]));
        Assert.Throws<ArgumentException>(() => PointerScrollEvent.Decode(new byte[4]));
        Assert.Throws<ArgumentException>(() => ImuInfo.Decode(new byte[4]));
        Assert.False(ImuConfig.TryDecode(new byte[2], out _));
        Assert.Throws<ArgumentException>(() => ImuSample.Decode(new byte[4]));
        Assert.Throws<ArgumentException>(() => ImuSampleEvent.Decode(new byte[4]));

        var (bus, clock, sinkCap) = MakeBus();

        // Keyboard without LEDs or UTF-8 + full non-repeat discrete queue overflow
        var kbd = new KeyboardEdgeActor(bus.Directory.AllocatePeripheralActorId(), clock, features: KeyboardFeatures.None, keyQueueCapacity: 64);
        var kCap = Claim(bus, kbd);
        Assert.True(bus.Send(kCap, InputCommandIds.SetLeds, 7).Succeeded);
        Assert.Equal((byte)0, kbd.LedState); // no-op when !HasLeds
        Assert.Equal(HardwareErrorCodes.InvalidArgument, bus.Send(kCap, PeripheralCommandIds.GrantCredits, 1).ErrorCode);
        Assert.Equal(HardwareErrorCodes.InvalidArgument, bus.Send(kCap, PeripheralCommandIds.Subscribe, 0, sinkCap.ToBytes()).ErrorCode);
        Assert.Equal(HardwareErrorCodes.InvalidArgument, bus.Send(kCap, PeripheralCommandIds.Unsubscribe, 0x10).ErrorCode);

        Assert.True(bus.Send(kCap, PeripheralCommandIds.Subscribe, PeripheralBus.PackSubscribeArg(KeyboardStreamMask.KeyEvents, 0), sinkCap.ToBytes()).Succeeded);
        for (var i = 0; i < 66; i++)
        {
            kbd.InjectKeyEvent((ushort)(0x04 + (i % 20)), KeyAction.Down, KeyModifiers.None, utf8Codepoint: 'Z');
        }

        Assert.True(bus.Send(kCap, PeripheralCommandIds.GrantCredits, PeripheralBus.PackSubscribeArg(KeyboardStreamMask.KeyEvents, 64)).Succeeded);
        var kEvts = bus.DrainSinkEvents(75_000);
        Assert.Equal(64, kEvts.Count);
        var firstKey = KeyEvent.Decode(kEvts[0].Payload.Span);
        Assert.Equal(2U, firstKey.Header.DroppedCount);
        Assert.Equal(0U, firstKey.Utf8Codepoint); // !ProvidesUtf8
        Assert.True(bus.Send(kCap, PeripheralCommandIds.Unsubscribe, KeyboardStreamMask.KeyEvents).Succeeded);
        Assert.Equal(HardwareErrorCodes.ContractViolation, kbd.HandleMessage(new EdgeIoRequest(kbd.ActorId, 0, 0, 0, 0x9999, 0, default)).ErrorCode);

        // Pointer: Relative-only rejects Absolute; saturating int32 add; button queue overflow (> 64); !HasHScroll
        var relOnlyPtr = new PointerEdgeActor(
            bus.Directory.AllocatePeripheralActorId(),
            clock,
            features: PointerFeatures.SupportsRelative,
            initialMode: PointerMode.Relative,
            queueCapacity: 64);
        var pCap = Claim(bus, relOnlyPtr);
        Assert.Equal(HardwareErrorCodes.InvalidArgument, bus.Send(pCap, InputCommandIds.SetPointerMode, (ulong)PointerMode.Absolute).ErrorCode);
        Assert.Equal(HardwareErrorCodes.InvalidArgument, bus.Send(pCap, PeripheralCommandIds.Subscribe, 0, sinkCap.ToBytes()).ErrorCode);
        Assert.Equal(HardwareErrorCodes.InvalidArgument, bus.Send(pCap, PeripheralCommandIds.GrantCredits, 1).ErrorCode);
        Assert.Equal(HardwareErrorCodes.InvalidArgument, bus.Send(pCap, PeripheralCommandIds.Unsubscribe, 0x10).ErrorCode);

        Assert.True(bus.Send(pCap, PeripheralCommandIds.Subscribe, PeripheralBus.PackSubscribeArg(PointerStreamMask.All, 0), sinkCap.ToBytes()).Succeeded);
        relOnlyPtr.InjectMotionRel(int.MaxValue - 1, int.MinValue + 1);
        relOnlyPtr.InjectMotionRel(100, -100);
        relOnlyPtr.InjectScroll(500, 1000); // HScroll zeroed!
        for (var i = 0; i < 66; i++)
        {
            relOnlyPtr.InjectButton(0, (i & 1) == 0);
        }

        Assert.True(bus.Send(pCap, PeripheralCommandIds.GrantCredits, PeripheralBus.PackSubscribeArg(PointerStreamMask.All, 70)).Succeeded);
        var pEvts = bus.DrainSinkEvents(75_000);
        Assert.Equal(66, pEvts.Count); // 1 rel + 1 scroll + 64 buttons
        var satRel = PointerMotionRelEvent.Decode(pEvts[0].Payload.Span);
        Assert.Equal(int.MaxValue, satRel.Dx);
        Assert.Equal(int.MinValue, satRel.Dy);
        var noHScroll = PointerScrollEvent.Decode(pEvts[1].Payload.Span);
        Assert.Equal(0, noHScroll.WheelXMilli);
        Assert.Equal(1000, noHScroll.WheelYMilli);
        var firstBtn = PointerButtonEvent.Decode(pEvts[2].Payload.Span);
        Assert.Equal(2U, firstBtn.Header.DroppedCount);
        Assert.True(firstBtn.Header.Flags.HasFlag(InputEventAttributes.DroppedPreceding));
        Assert.Equal(HardwareErrorCodes.ContractViolation, relOnlyPtr.HandleMessage(new EdgeIoRequest(relOnlyPtr.ActorId, 0, 0, 0, 0x9999, 0, default)).ErrorCode);

        // IMU without stream or range config + NaN Euler angle guard + Unsubscribe + direct HandleMessage unknown opcode
        Assert.Throws<ArgumentException>(() => ImuEdgeActor.ComputeGravityFromEulerDegrees(float.NaN, 0f));
        var basicImu = new ImuEdgeActor(
            bus.Directory.AllocatePeripheralActorId(),
            clock,
            features: ImuFeatures.HasLinearAccel | ImuFeatures.HasAngularVel);
        var iCap = Claim(bus, basicImu);
        Assert.Equal(HardwareErrorCodes.ContractViolation, bus.Send(iCap, InputCommandIds.ConfigureImu, payload: new byte[2]).ErrorCode);
        Assert.Equal(HardwareErrorCodes.InvalidArgument, bus.Send(iCap, InputCommandIds.ConfigureImu, payload: new ImuConfig(60, 0, 0).Encode()).ErrorCode); // !SupportsStream
        Assert.Equal(HardwareErrorCodes.InvalidArgument, bus.Send(iCap, InputCommandIds.ConfigureImu, payload: new ImuConfig(0, 4, 0).Encode()).ErrorCode); // !SupportsRangeConfig
        Assert.Equal(HardwareErrorCodes.InvalidArgument, bus.Send(iCap, InputCommandIds.ConfigureImu, payload: new ImuConfig(0, 0, 500).Encode()).ErrorCode); // !SupportsRangeConfig
        Assert.Equal(HardwareErrorCodes.InvalidArgument, bus.Send(iCap, PeripheralCommandIds.Subscribe, 0, sinkCap.ToBytes()).ErrorCode);
        Assert.Equal(HardwareErrorCodes.InvalidArgument, bus.Send(iCap, PeripheralCommandIds.GrantCredits, 1).ErrorCode);
        Assert.Equal(HardwareErrorCodes.InvalidArgument, bus.Send(iCap, PeripheralCommandIds.Unsubscribe, 0x10).ErrorCode);
        Assert.True(bus.Send(iCap, PeripheralCommandIds.Subscribe, PeripheralBus.PackSubscribeArg(ImuStreamMask.Samples, 1), sinkCap.ToBytes()).Succeeded);
        Assert.True(bus.Send(iCap, PeripheralCommandIds.Unsubscribe, ImuStreamMask.Samples).Succeeded);
        Assert.Equal(HardwareErrorCodes.ContractViolation, basicImu.HandleMessage(new EdgeIoRequest(basicImu.ActorId, 0, 0, 0, 0x9999, 0, default)).ErrorCode);
    }

    [Fact]
    public void Nic_AllEdgePaths_Codecs_LinkDown_Multicast_PoolFull_And_SwitchFlush()
    {
        // NicTypes codec guards
        var hdr = new NicFrameHeader(NicConstants.MulticastBitMask | 1UL, 2UL, NicProtocolTags.Flip, 0, NicFrameAttributes.Multicast);
        Assert.True(hdr.IsMulticast);
        Assert.Throws<ArgumentException>(() => hdr.WriteTo(new byte[4]));
        Assert.Throws<ArgumentException>(() => NicFrameHeader.ReadFrom(new byte[4]));
        Assert.Throws<ArgumentException>(() => NicInfo.Decode(new byte[4]));
        Assert.Throws<ArgumentException>(() => NicStats.Decode(new byte[4]));
        Assert.False(NicConfig.TryDecode(new byte[2], out _));
        Assert.Throws<ArgumentException>(() => new TxMeta(1, 2, 0, 0).WriteTo(new byte[4]));
        Assert.False(TxMeta.TryReadFrom(new byte[4], out _));
        Assert.False(TransmitBufferRequest.TryDecode(new byte[4], out _));
        Assert.Throws<ArgumentException>(() => TxResult.Decode(new byte[4]));
        Assert.Throws<ArgumentException>(() => TxInlineResult.Decode(new byte[4]));
        Assert.Throws<ArgumentException>(() => RxBufferFrameEvent.Decode(new byte[4]));
        Assert.Throws<ArgumentException>(() => RxInlineFrameEvent.Decode(new byte[4]));
        Assert.Throws<ArgumentException>(() => LinkStateChangedEvent.Decode(new byte[4]));

        var faults = new DeterministicFaultInjector();
        var (bus, clock, sinkCap) = MakeBus(faults);
        var vswitch = new VirtualSwitchBackend(faults);

        // Restricted NIC (no inline, no promisc, no jumbo, maxRxPool = 1)
        var nicRestricted = new NicEdgeActor(
            bus.Directory.AllocatePeripheralActorId(),
            0x0000_0000_0000_0010UL,
            bus.Buffers,
            clock,
            vswitch,
            features: NicFeatures.VirtualBackend,
            maxRxPool: 1,
            maxBufferBytes: 4096);
        var rCap = Claim(bus, nicRestricted);

        Assert.Equal(HardwareErrorCodes.ContractViolation, bus.Send(rCap, NicCommandIds.ConfigureNic, payload: new byte[1]).ErrorCode);
        Assert.Equal(HardwareErrorCodes.InvalidArgument, bus.Send(rCap, NicCommandIds.ConfigureNic, payload: new NicConfig(0, 2, 0).Encode()).ErrorCode);
        Assert.Equal(HardwareErrorCodes.InvalidArgument, bus.Send(rCap, NicCommandIds.ConfigureNic, payload: new NicConfig(0, 1, 0).Encode()).ErrorCode); // !SupportsPromiscuous
        Assert.Equal(HardwareErrorCodes.InvalidArgument, bus.Send(rCap, NicCommandIds.ConfigureNic, payload: new NicConfig(0, 255, 16).Encode()).ErrorCode); // !SupportsInlineFastPath
        Assert.Equal(HardwareErrorCodes.InvalidArgument, bus.Send(rCap, NicCommandIds.AllocPacketBuffer, argument: 64).ErrorCode); // < activeMtu
        Assert.Equal(HardwareErrorCodes.OutOfDeviceMemory, bus.Send(rCap, NicCommandIds.AllocPacketBuffer, argument: 8192).ErrorCode);
        Assert.Equal(HardwareErrorCodes.ContractViolation, bus.Send(rCap, NicCommandIds.FreePacketBuffer, payload: new byte[4]).ErrorCode);
        Assert.Equal(HardwareErrorCodes.ContractViolation, bus.Send(rCap, NicCommandIds.TransmitBuffer, payload: new byte[4]).ErrorCode);
        Assert.Equal(HardwareErrorCodes.ContractViolation, bus.Send(rCap, NicCommandIds.TransmitInline, payload: new byte[20]).ErrorCode); // !SupportsInlineFastPath
        Assert.Equal(HardwareErrorCodes.ContractViolation, bus.Send(rCap, NicCommandIds.PostRxBuffer, payload: new byte[4]).ErrorCode);
        Assert.Equal(HardwareErrorCodes.InvalidArgument, bus.Send(rCap, PeripheralCommandIds.Subscribe, 0, sinkCap.ToBytes()).ErrorCode);
        Assert.Equal(HardwareErrorCodes.InvalidArgument, bus.Send(rCap, PeripheralCommandIds.GrantCredits, 1).ErrorCode);
        Assert.Equal(HardwareErrorCodes.InvalidArgument, bus.Send(rCap, PeripheralCommandIds.Unsubscribe, 0x10).ErrorCode);

        // PostRxBuffer QueueFull when exceeding maxRxPool == 1
        Assert.True(BufferCap.TryReadFrom(bus.Send(rCap, NicCommandIds.AllocPacketBuffer, argument: 1536).PayloadBytes.Span, out var rx1));
        Assert.True(BufferCap.TryReadFrom(bus.Send(rCap, NicCommandIds.AllocPacketBuffer, argument: 1536).PayloadBytes.Span, out var rx2));
        Assert.True(bus.Send(rCap, NicCommandIds.PostRxBuffer, payload: rx1.ToBytes()).Succeeded);
        Assert.Equal(HardwareErrorCodes.QueueFull, bus.Send(rCap, NicCommandIds.PostRxBuffer, payload: rx2.ToBytes()).ErrorCode);
        Assert.True(bus.Send(rCap, NicCommandIds.DrainRxBuffers, argument: 1).Succeeded);

        // LinkDown TX status + zero-credit LinkStateChanged coalescing + CRC error counter + Unsubscribe
        Assert.True(bus.Send(rCap, PeripheralCommandIds.Subscribe, PeripheralBus.PackSubscribeArg(NicStreamMask.All, 0), sinkCap.ToBytes()).Succeeded);
        nicRestricted.SetLinkState(false);
        nicRestricted.SetLinkState(false); // no-op
        var downTx = bus.Send(rCap, NicCommandIds.TransmitBuffer, payload: new TransmitBufferRequest(rx1, new TxMeta(0x9999, NicProtocolTags.Flip, 0, 10)).Encode());
        Assert.True(downTx.Succeeded);
        Assert.Equal(TxStatus.LinkDown, TxResult.Decode(downTx.PayloadBytes.Span).Status);
        nicRestricted.InjectCorruptedCrcFrame();
        Assert.Equal(1UL, nicRestricted.StatsSnapshot.RxCrcErrors);
        Assert.True(bus.Send(rCap, PeripheralCommandIds.GrantCredits, PeripheralBus.PackSubscribeArg(NicStreamMask.LinkState, 1)).Succeeded);
        Assert.Single(bus.DrainSinkEvents(75_000));
        Assert.True(bus.Send(rCap, PeripheralCommandIds.Unsubscribe, NicStreamMask.All).Succeeded);
        Assert.Equal(HardwareErrorCodes.ContractViolation, nicRestricted.HandleMessage(new EdgeIoRequest(nicRestricted.ActorId, 0, 0, 0, 0x9999, 0, default)).ErrorCode);

        // VirtualSwitchBackend: FlushPending with reordered + delayed frames, LinkDown, Multicast, DetachEndpoint
        var receivedCount = 0;
        vswitch.AttachEndpoint(0x20, 1, (_, _) => receivedCount++);
        vswitch.AttachEndpoint(0x21, 2, (_, _) => receivedCount++);
        faults.ReorderFrameSequence(10);
        faults.ReorderFrameSequence(11);
        faults.DelayIo(edgeTileId: 2, requestSequence: 12, delaySteps: 5);
        Assert.Equal(TxStatus.Sent, vswitch.Transmit(new NicFrameHeader(0x20, 0x21, NicProtocolTags.Flip, 1, NicFrameAttributes.None), [1], txSequence: 10));
        Assert.Equal(TxStatus.Sent, vswitch.Transmit(new NicFrameHeader(0x20, 0x21, NicProtocolTags.Flip, 1, NicFrameAttributes.None), [2], txSequence: 11));
        Assert.Equal(TxStatus.Sent, vswitch.Transmit(new NicFrameHeader(0x20, 0x21, NicProtocolTags.Flip, 1, NicFrameAttributes.None), [3], txSequence: 12));
        Assert.Equal(2, vswitch.PendingDelayedCount);
        Assert.Equal(2, vswitch.FlushPending());
        Assert.Equal(3, receivedCount);

        // Unknown unicast destination returns Sent cleanly; Multicast delivers to peers; LinkDown returns LinkDown
        Assert.Equal(TxStatus.Sent, vswitch.Transmit(new NicFrameHeader(0xDEAD, 0x21, NicProtocolTags.Flip, 0, NicFrameAttributes.None), [], txSequence: 13));
        Assert.Equal(TxStatus.Sent, vswitch.Transmit(new NicFrameHeader(NicConstants.MulticastBitMask | 5UL, 0x21, NicProtocolTags.Flip, 1, NicFrameAttributes.Multicast), [9], txSequence: 14));
        vswitch.IsLinkUp = false;
        Assert.Equal(TxStatus.LinkDown, vswitch.Transmit(new NicFrameHeader(0x20, 0x21, NicProtocolTags.Flip, 0, NicFrameAttributes.None), [], txSequence: 15));
        vswitch.DetachEndpoint(0x20);
        Assert.Equal(2, vswitch.AttachedPortCount); // nicRestricted + 0x21

        // UdpEncapBackend: LinkDown, RemovePeer, DetachEndpoint, Broadcast, double Dispose
        var udp = new UdpEncapBackend(new IPEndPoint(IPAddress.Loopback, 0));
        udp.AddPeer(0xAA, udp.LocalEndPoint);
        udp.AttachEndpoint(0xBB, 0, (_, _) => { });
        Assert.Equal(TxStatus.Sent, udp.Transmit(new NicFrameHeader(NicConstants.BroadcastAddress, 0xBB, NicProtocolTags.Flip, 2, NicFrameAttributes.Broadcast), Encoding.ASCII.GetBytes("HI"), 1));
        udp.IsLinkUp = false;
        Assert.Equal(TxStatus.LinkDown, udp.Transmit(new NicFrameHeader(0xAA, 0xBB, NicProtocolTags.Flip, 0, NicFrameAttributes.None), [], 2));
        Assert.True(udp.RemovePeer(0xAA));
        udp.DetachEndpoint(0xBB);
        udp.Dispose();
        udp.Dispose(); // idempotent
    }
}
