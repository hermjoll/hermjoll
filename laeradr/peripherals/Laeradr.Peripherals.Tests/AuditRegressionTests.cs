using System.Buffers.Binary;
using System.Net;
using System.Text;
using Laeradr.Peripherals.Bus;
using Laeradr.Peripherals.Display;
using Laeradr.Peripherals.Input;
using Laeradr.Peripherals.Nic;
using Laeradr.Simulator.Interconnect;
using Laeradr.Simulator.Observability;
using Laeradr.Simulator.Tile;
using Laeradr.Workbench;
using Xunit;

namespace Laeradr.Peripherals.Tests;

/// <summary>
/// Dedicated regression tests covering every single finding from the independent V-model audit of R3-03.
/// </summary>
public sealed class AuditRegressionTests
{
    private static CapabilityToken Claim(PeripheralBus bus, IPeripheralEdgeActor actor)
    {
        var desc = bus.AttachPeripheral(actor);
        var resp = bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, argument: desc.DeviceId);
        Assert.True(resp.Succeeded);
        Assert.True(CapabilityToken.TryReadFrom(resp.PayloadBytes.Span, out var cap));
        return cap;
    }

    [Fact]
    public void Defect01_CreditSubscriptionStream_ReentrantUnsubscribeOrPush_NeverUnderflowsOrBypassesCreditBound()
    {
        var sinkCap = new CapabilityToken(9001, 1, CapPermissions.Send);
        var stream = new CreditSubscriptionStream(validStreamMask: 0x01, maxCredits: 10, isExclusive: false, ZeroCreditPolicy.Coalesce);

        // Case A: callback unsubscribes while Credits == 1 -> MUST NOT underflow to uint.MaxValue!
        Assert.True(stream.TrySubscribe(PeripheralBus.PackSubscribeArg(0x01, 1), sinkCap.ToBytes(), out _, out _));
        var delivered = stream.TryPush(
            0x01,
            0x0001,
            new byte[] { 1 },
            sourceActorId: 2,
            edgeTileId: 0,
            (_, _) =>
            {
                stream.TryUnsubscribe(0x01, out _);
                return 0;
            },
            out var revoked);
        Assert.True(delivered);
        Assert.False(revoked);
        Assert.False(stream.IsSubscribed);
        Assert.Equal(0U, stream.Credits);

        // Case B: callback attempts reentrant nested push when initial credits == 1 -> nested push MUST be blocked!
        Assert.True(stream.TrySubscribe(PeripheralBus.PackSubscribeArg(0x01, 1), sinkCap.ToBytes(), out _, out _));
        var nestedPushed = false;
        var pushCount = 0;
        stream.TryPush(
            0x01,
            0x0001,
            new byte[] { 1 },
            sourceActorId: 2,
            edgeTileId: 0,
            (_, _) =>
            {
                pushCount++;
                nestedPushed = stream.TryPush(0x01, 0x0001, new byte[] { 2 }, 2, 0, (_, _) => { pushCount++; return 0; }, out _);
                return 0;
            },
            out _);
        Assert.False(nestedPushed);
        Assert.Equal(1, pushCount);
        Assert.Equal(0U, stream.Credits);

        // Case C: non-revoked failure refunds credit cleanly only when same subscription is active
        Assert.True(stream.TryGrantCredits(PeripheralBus.PackSubscribeArg(0x01, 1), out _, out _));
        var failedNonRevoked = stream.TryPush(0x01, 0x0001, new byte[] { 3 }, 2, 0, (_, _) => HardwareErrorCodes.QueueFull, out var wasRevoked);
        Assert.False(failedNonRevoked);
        Assert.False(wasRevoked);
        Assert.Equal(1U, stream.Credits);
    }

    [Fact]
    public void Defect02_DeviceManifestDecode_RejectsSigned32BitCountOverflow()
    {
        // count = 0x0400_0000 -> (int)count * 64 == 0 in unchecked 32-bit math, previously bypassing length check!
        var crafted = new byte[DeviceManifest.HeaderByteSize];
        BinaryPrimitives.WriteUInt64LittleEndian(crafted.AsSpan(0, 8), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(crafted.AsSpan(8, 4), 0x0400_0000U);
        Assert.Throws<ArgumentException>(() => DeviceManifest.Decode(crafted));

        // count > int.MaxValue also throws ArgumentException cleanly
        BinaryPrimitives.WriteUInt32LittleEndian(crafted.AsSpan(8, 4), 0x8000_0001U);
        Assert.Throws<ArgumentException>(() => DeviceManifest.Decode(crafted));
    }

    [Fact]
    public void Defect03_PeripheralBus_DelayedCommands_ExecuteFifo_And_AbortOnHotUnplugAndPowerOff()
    {
        var faults = new DeterministicFaultInjector();
        var clock = new ClockEdgeActor();
        var bus = new PeripheralBus(new ActorDirectory(), clock, faults);
        var kbd = new KeyboardEdgeActor(bus.Directory.AllocatePeripheralActorId(), clock, edgeTileId: 1);
        var kCap = Claim(bus, kbd);

        // Queue two delayed SetLeds commands with the same delay (1 step): LED=1 then LED=4.
        // FIFO execution MUST leave final LedState == 4 (LIFO would have overwritten 4 with 1!).
        faults.DelayIo(edgeTileId: 1, requestSequence: 0, delaySteps: 1);
        var p1 = bus.SendDeferred(kCap, InputCommandIds.SetLeds, argument: 1);
        faults.DelayIo(edgeTileId: 1, requestSequence: 0, delaySteps: 1);
        var p2 = bus.SendDeferred(kCap, InputCommandIds.SetLeds, argument: 4);
        Assert.Equal(2, bus.PendingDelayedCommandCount);

        Assert.Equal(2, bus.AdvanceDelayedCommands());
        Assert.True(p1.IsCompleted && p1.Succeeded);
        Assert.True(p2.IsCompleted && p2.Succeeded);
        Assert.Equal((byte)4, kbd.LedState);

        // Delayed command targeting a hot-unplugged device MUST abort immediately with DeviceDisconnected!
        faults.DelayIo(edgeTileId: 1, requestSequence: 2, delaySteps: 5);
        var pUnplug = bus.SendDeferred(kCap, InputCommandIds.GetKeyboardInfo);
        Assert.False(pUnplug.IsCompleted);
        Assert.True(bus.DetachPeripheral(kbd.DeviceId));
        Assert.True(pUnplug.IsCompleted);
        Assert.False(pUnplug.Succeeded);
        Assert.Equal(HardwareErrorCodes.DeviceDisconnected, pUnplug.ErrorCode);
        Assert.Equal(0, bus.PendingDelayedCommandCount);

        // Also verify CheckTilePowerFaults aborts delayed commands immediately!
        var kbd2 = new KeyboardEdgeActor(bus.Directory.AllocatePeripheralActorId(), clock, edgeTileId: 2);
        var kCap2 = Claim(bus, kbd2);
        faults.DelayIo(edgeTileId: 2, requestSequence: 0, delaySteps: 5);
        var pPower = bus.SendDeferred(kCap2, InputCommandIds.GetKeyboardInfo);
        faults.PowerOffTileAtStep(tileId: 2, globalStep: 10);
        Assert.Equal(1, bus.CheckTilePowerFaults(globalStep: 10));
        Assert.True(pPower.IsCompleted);
        Assert.False(pPower.Succeeded);
        Assert.Equal(HardwareErrorCodes.DeviceDisconnected, pPower.ErrorCode);
    }

    [Fact]
    public void Defect04_DrainRxBuffersLargeCount_And_Directory64BitDeviceIdNoSilentTruncation()
    {
        var clock = new ClockEdgeActor();
        var bus = new PeripheralBus(new ActorDirectory(), clock);
        var vswitch = new VirtualSwitchBackend();
        var nic = new NicEdgeActor(bus.Directory.AllocatePeripheralActorId(), 0x1001UL, bus.Buffers, clock, vswitch);
        var nicCap = Claim(bus, nic);

        // ClaimDevice / ReclaimAndReset with upper 32 bits set MUST NOT truncate to valid device_id!
        var bogusId = (1UL << 32) | nic.DeviceId;
        Assert.Equal(HardwareErrorCodes.InvalidDevice, bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, argument: bogusId).ErrorCode);
        Assert.Equal(HardwareErrorCodes.InvalidDevice, bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ReclaimAndReset, argument: bogusId).ErrorCode);

        // DrainRxBuffers with maxCount = 0x8000_0000 or ulong.MaxValue MUST NOT overflow signed int or fail!
        Assert.True(BufferCap.TryReadFrom(bus.Send(nicCap, NicCommandIds.AllocPacketBuffer, argument: 1536).PayloadBytes.Span, out var rx1));
        Assert.True(BufferCap.TryReadFrom(bus.Send(nicCap, NicCommandIds.AllocPacketBuffer, argument: 1536).PayloadBytes.Span, out var rx2));
        Assert.True(bus.Send(nicCap, NicCommandIds.PostRxBuffer, payload: rx1.ToBytes()).Succeeded);
        Assert.True(bus.Send(nicCap, NicCommandIds.PostRxBuffer, payload: rx2.ToBytes()).Succeeded);

        var drainResp = bus.Send(nicCap, NicCommandIds.DrainRxBuffers, argument: 0x8000_0000UL);
        Assert.True(drainResp.Succeeded);
        Assert.Equal(2UL, drainResp.ScalarResult);
        Assert.Equal(0, nic.RxPoolDepth);
    }

    [Fact]
    public void Defect05_DisplayStrideAndAllocOverflow_FailsClosedWithoutTruncationOrException()
    {
        // Stride overflow: width = 0x4000_0000 * 4 bytes = 0x1_0000_0000 > uint.MaxValue!
        Assert.False(DisplayMode.TryComputeAlignedStride(0x4000_0000U, PixelFormat.Rgba8888Srgb, out _));
        Assert.Equal(0U, DisplayMode.ComputeAlignedStride(0x4000_0000U, PixelFormat.Rgba8888Srgb));

        var clock = new ClockEdgeActor();
        var bus = new PeripheralBus(new ActorDirectory(), clock);
        var display = new DisplayEdgeActor(bus.Directory.AllocatePeripheralActorId(), bus.Buffers, clock);
        var cap = Claim(bus, display);

        // Huge width/height in AllocFramebuffer MUST fail with InvalidArgument or OutOfDeviceMemory, never allocate tiny wrapped buffer!
        var hugeStrideAlloc = bus.Send(cap, DisplayCommandIds.AllocFramebuffer, payload: new AllocFramebufferRequest(0x4000_0000U, 1, PixelFormat.Rgba8888Srgb).Encode());
        Assert.False(hugeStrideAlloc.Succeeded);
        Assert.Equal(HardwareErrorCodes.InvalidArgument, hugeStrideAlloc.ErrorCode);

        var hugeProductAlloc = bus.Send(cap, DisplayCommandIds.AllocFramebuffer, payload: new AllocFramebufferRequest(65536, 65536, PixelFormat.Rgba8888Srgb).Encode());
        Assert.False(hugeProductAlloc.Succeeded);
        Assert.Equal(HardwareErrorCodes.OutOfDeviceMemory, hugeProductAlloc.ErrorCode);

        // Huge dynamic viewport size returns false cleanly without overflow!
        Assert.False(display.SetDynamicViewportSize(0x4000_0000U, 2));
        Assert.False(display.SetDynamicViewportSize(8192, 8192));
    }

    [Fact]
    public void Defect06_ModeOrViewportResize_WithQueuedPresents_SupersedesAndReturnsBuffersWithoutCrash()
    {
        var clock = new ClockEdgeActor();
        var bus = new PeripheralBus(new ActorDirectory(), clock);
        var display = new DisplayEdgeActor(bus.Directory.AllocatePeripheralActorId(), bus.Buffers, clock);
        var cap = Claim(bus, display);

        Assert.True(bus.Send(cap, DisplayCommandIds.SetMode, payload: new SetModeRequest(640, 480, 60_000, PixelFormat.Rgba8888Srgb).Encode()).Succeeded);
        var stride = DisplayMode.ComputeAlignedStride(640, PixelFormat.Rgba8888Srgb);
        Assert.True(BufferCap.TryReadFrom(bus.Send(cap, DisplayCommandIds.AllocFramebuffer, payload: new AllocFramebufferRequest(640, 480, PixelFormat.Rgba8888Srgb).Encode()).PayloadBytes.Span, out var fb1));
        Assert.True(BufferCap.TryReadFrom(bus.Send(cap, DisplayCommandIds.AllocFramebuffer, payload: new AllocFramebufferRequest(640, 480, PixelFormat.Rgba8888Srgb).Encode()).PayloadBytes.Span, out var fb2));

        // Enqueue 1 VSync and 1 Mailbox present, then shrink mode to 64x64 via SetMode!
        var p1 = bus.Send(cap, DisplayCommandIds.PresentBuffer, payload: new PresentBufferRequest(fb1, 640, 480, stride, PixelFormat.Rgba8888Srgb, PresentMode.VSync, false, default).Encode());
        var p2 = bus.Send(cap, DisplayCommandIds.PresentBuffer, payload: new PresentBufferRequest(fb2, 640, 480, stride, PixelFormat.Rgba8888Srgb, PresentMode.Mailbox, false, default).Encode());
        Assert.True(display.TryGetPresentPromise(p1.ScalarResult, out var prom1));
        Assert.True(display.TryGetPresentPromise(p2.ScalarResult, out var prom2));

        Assert.True(bus.Send(cap, DisplayCommandIds.SetMode, payload: new SetModeRequest(64, 64, 60_000, PixelFormat.Rgba8888Srgb).Encode()).Succeeded);
        Assert.True(prom1!.IsCompleted && prom1.Succeeded && prom1.Value.Status == PresentStatus.Superseded);
        Assert.True(prom2!.IsCompleted && prom2.Succeeded && prom2.Value.Status == PresentStatus.Superseded);
        Assert.True(bus.Buffers.TryGetComputeSpan(fb1, true, out _, out _));
        Assert.True(bus.Buffers.TryGetComputeSpan(fb2, true, out _, out _));
        Assert.False(display.TriggerVBlank()); // no crash!

        // Now test SetDynamicViewportSize with a queued present!
        var stride64 = DisplayMode.ComputeAlignedStride(64, PixelFormat.Rgba8888Srgb);
        Assert.True(BufferCap.TryReadFrom(bus.Send(cap, DisplayCommandIds.AllocFramebuffer, payload: new AllocFramebufferRequest(64, 64, PixelFormat.Rgba8888Srgb).Encode()).PayloadBytes.Span, out var fbSmall));
        var p3 = bus.Send(cap, DisplayCommandIds.PresentBuffer, payload: new PresentBufferRequest(fbSmall, 64, 64, stride64, PixelFormat.Rgba8888Srgb, PresentMode.VSync, false, default).Encode());
        Assert.True(display.TryGetPresentPromise(p3.ScalarResult, out var prom3));

        Assert.True(display.SetDynamicViewportSize(32, 32));
        Assert.True(prom3!.IsCompleted && prom3.Succeeded && prom3.Value.Status == PresentStatus.Superseded);
        Assert.True(bus.Buffers.TryGetComputeSpan(fbSmall, true, out _, out _));
        Assert.False(display.TriggerVBlank());
    }

    [Fact]
    public void Defect07_FramebufferBlitter_ValidatesAllBoundsBeforeUnmanagedCopy()
    {
        // Valid dirty rect
        Assert.True(FramebufferBlitter.TryComputeBlitRegion(64, 64, 256, 256, 64 * 256, 64 * 256, true, new DirtyRect(8, 10, 16, 20), out var r1));
        Assert.Equal(new FramebufferBlitRegion(10, 30, 32, 64), r1);

        // Out-of-bounds or overflowing dirty rect safely falls back to full validated frame!
        Assert.True(FramebufferBlitter.TryComputeBlitRegion(64, 64, 256, 256, 64 * 256, 64 * 256, true, new DirtyRect(60, 0, 16, 16), out var r2));
        Assert.Equal(new FramebufferBlitRegion(0, 64, 0, 256), r2);
        Assert.True(FramebufferBlitter.TryComputeBlitRegion(64, 64, 256, 256, 64 * 256, 64 * 256, true, new DirtyRect(uint.MaxValue, 0, 10, 10), out var r3));
        Assert.Equal(new FramebufferBlitRegion(0, 64, 0, 256), r3);

        // Undersized source, undersized dest, or too-small stride rejected cleanly!
        Assert.False(FramebufferBlitter.TryComputeBlitRegion(64, 64, 256, 256, 100, 64 * 256, false, default, out _));
        Assert.False(FramebufferBlitter.TryComputeBlitRegion(64, 64, 256, 256, 64 * 256, 100, false, default, out _));
        Assert.False(FramebufferBlitter.TryComputeBlitRegion(64, 64, 128, 256, 64 * 256, 64 * 256, false, default, out _));
        Assert.False(FramebufferBlitter.TryComputeBlitRegion(0, 64, 256, 256, 64 * 256, 64 * 256, false, default, out _));
    }

    [Fact]
    public void Defect08_PartialUnsubscribe_PurgesStaleItems_And_NeverDeadlocksPointerOrLeaksKeyboardQueue()
    {
        var clock = new ClockEdgeActor();
        var bus = new PeripheralBus(new ActorDirectory(), clock);
        var sinkCap = bus.RegisterSink(76_000);
        var ptr = new PointerEdgeActor(bus.Directory.AllocatePeripheralActorId(), clock);
        var pCap = Claim(bus, ptr);

        // Subscribe to Motion + Buttons with 0 credits; enqueue Motion then Button
        Assert.True(bus.Send(pCap, PeripheralCommandIds.Subscribe, PeripheralBus.PackSubscribeArg(PointerStreamMask.Motion | PointerStreamMask.Buttons, 0), sinkCap.ToBytes()).Succeeded);
        ptr.InjectMotionRel(5, 5);
        ptr.InjectButton(0, isDown: true);
        Assert.Equal(2, ptr.PendingEventCount);

        // Partial Unsubscribe of Motion MUST purge queued Motion so Button is NOT head-of-line deadlocked!
        Assert.True(bus.Send(pCap, PeripheralCommandIds.Unsubscribe, PointerStreamMask.Motion).Succeeded);
        Assert.Equal(1, ptr.PendingEventCount);

        Assert.True(bus.Send(pCap, PeripheralCommandIds.GrantCredits, PeripheralBus.PackSubscribeArg(PointerStreamMask.Buttons, 4)).Succeeded);
        var ptrEvents = bus.DrainSinkEvents(76_000);
        Assert.Single(ptrEvents);
        Assert.Equal(InputEventKinds.PointerButton, ptrEvents[0].EventTag);

        // Keyboard Unsubscribe clears stale queued keys so re-subscribing starts clean!
        var kbd = new KeyboardEdgeActor(bus.Directory.AllocatePeripheralActorId(), clock);
        var kCap = Claim(bus, kbd);
        Assert.True(bus.Send(kCap, PeripheralCommandIds.Subscribe, PeripheralBus.PackSubscribeArg(KeyboardStreamMask.KeyEvents, 0), sinkCap.ToBytes()).Succeeded);
        kbd.InjectKeyEvent(0x04, KeyAction.Down);
        Assert.Equal(1, kbd.PendingKeyCount);
        Assert.True(bus.Send(kCap, PeripheralCommandIds.Unsubscribe, KeyboardStreamMask.KeyEvents).Succeeded);
        Assert.Equal(0, kbd.PendingKeyCount);
    }

    [Fact]
    public void Defect09_Nic_AllocOverflow_SmallMaxMtuInit_And_MtuIncreaseWithUndersizedRxPoolRejected()
    {
        var clock = new ClockEdgeActor();
        var bus = new PeripheralBus(new ActorDirectory(), clock);
        var vswitch = new VirtualSwitchBackend();

        // maxMtu < DefaultMtu (512 < 1500): _activeMtu MUST clamp to 512 (never > MaxMtu)!
        var smallNic = new NicEdgeActor(bus.Directory.AllocatePeripheralActorId(), 0x2001UL, bus.Buffers, clock, vswitch, maxMtu: 512);
        Assert.Equal((ushort)512, smallNic.ActiveMtu);
        Assert.Equal((ushort)512, smallNic.MaxMtu);

        var nic = new NicEdgeActor(bus.Directory.AllocatePeripheralActorId(), 0x2002UL, bus.Buffers, clock, vswitch);
        var nCap = Claim(bus, nic);

        // AllocPacketBuffer with ulong.MaxValue MUST fail cleanly with InvalidArgument (never OverflowException)!
        var ovfAlloc = bus.Send(nCap, NicCommandIds.AllocPacketBuffer, argument: ulong.MaxValue);
        Assert.False(ovfAlloc.Succeeded);
        Assert.Equal(HardwareErrorCodes.InvalidArgument, ovfAlloc.ErrorCode);

        // Post a 1536-byte RX buffer (valid for MTU 1500), then try increasing MTU to 4096 -> MUST fail with BufferFault until drained!
        Assert.True(BufferCap.TryReadFrom(bus.Send(nCap, NicCommandIds.AllocPacketBuffer, argument: 1536).PayloadBytes.Span, out var rx1536));
        Assert.True(bus.Send(nCap, NicCommandIds.PostRxBuffer, payload: rx1536.ToBytes()).Succeeded);

        var mtuUpErr = bus.Send(nCap, NicCommandIds.ConfigureNic, payload: new NicConfig(4096, NicConfig.KeepPromiscuous, 0).Encode());
        Assert.False(mtuUpErr.Succeeded);
        Assert.Equal(HardwareErrorCodes.BufferFault, mtuUpErr.ErrorCode);

        // After draining undersized RX buffer, MTU increase to 4096 succeeds!
        Assert.True(bus.Send(nCap, NicCommandIds.DrainRxBuffers, argument: 0).Succeeded);
        Assert.True(bus.Send(nCap, NicCommandIds.ConfigureNic, payload: new NicConfig(4096, NicConfig.KeepPromiscuous, 0).Encode()).Succeeded);
        Assert.Equal((ushort)4096, nic.ActiveMtu);
    }

    [Fact]
    public async Task Defect10_UdpEncapConcurrentTxRxAndDisposal_And_WorkbenchUiDispatcherMarshaling()
    {
        // A. Concurrent multi-frame UDP loopback TX/RX with simultaneous bus operations + concurrent disposal!
        using var udpA = new UdpEncapBackend(new IPEndPoint(IPAddress.Loopback, 0));
        using var udpB = new UdpEncapBackend(new IPEndPoint(IPAddress.Loopback, 0));
        const ulong addrA = 0x0000_0000_00AA_0001UL;
        const ulong addrB = 0x0000_0000_00BB_0002UL;
        udpA.AddPeer(addrB, udpB.LocalEndPoint);
        udpB.AddPeer(addrA, udpA.LocalEndPoint);

        var clock = new ClockEdgeActor();
        var bus = new PeripheralBus(new ActorDirectory(), clock);
        var nicA = new NicEdgeActor(bus.Directory.AllocatePeripheralActorId(), addrA, bus.Buffers, clock, udpA, edgeTileId: 0);
        var nicB = new NicEdgeActor(bus.Directory.AllocatePeripheralActorId(), addrB, bus.Buffers, clock, udpB, edgeTileId: 1);
        var capA = Claim(bus, nicA);
        var capB = Claim(bus, nicB);

        const int frameCount = 24;
        var received = 0;
        using var allReceived = new ManualResetEventSlim(false);
        var sinkB = bus.RegisterSink(76_050, onEvent: evt =>
        {
            if (evt.EventTag == NicEventTag.RxBufferFrame)
            {
                var rx = RxBufferFrameEvent.Decode(evt.Payload.Span);
                // Re-post RX buffer right from the background UDP receive thread!
                bus.Send(capB, NicCommandIds.PostRxBuffer, payload: rx.Buffer.ToBytes());
                if (Interlocked.Increment(ref received) >= frameCount)
                {
                    allReceived.Set();
                }
            }
        });

        Assert.True(bus.Send(capB, PeripheralCommandIds.Subscribe, PeripheralBus.PackSubscribeArg(NicStreamMask.RxFrames, 64), sinkB.ToBytes()).Succeeded);
        for (var i = 0; i < 8; i++)
        {
            Assert.True(BufferCap.TryReadFrom(bus.Send(capB, NicCommandIds.AllocPacketBuffer, argument: 1536).PayloadBytes.Span, out var r));
            Assert.True(bus.Send(capB, NicCommandIds.PostRxBuffer, payload: r.ToBytes()).Succeeded);
        }

        Assert.True(BufferCap.TryReadFrom(bus.Send(capA, NicCommandIds.AllocPacketBuffer, argument: 1536).PayloadBytes.Span, out var txBuf));
        var payload = Encoding.UTF8.GetBytes("CONCURRENT-UDP-STRESS");
        Assert.True(bus.Buffers.TryWriteComputeBytes(txBuf, 0, payload, out _));

        for (var i = 0; i < frameCount; i++)
        {
            var resp = bus.Send(
                capA,
                NicCommandIds.TransmitBuffer,
                payload: new TransmitBufferRequest(txBuf, new TxMeta(addrB, NicProtocolTags.Flip, 0, (ushort)payload.Length)).Encode());
            Assert.True(resp.Succeeded);
        }

        Assert.True(await Task.Run(() => allReceived.Wait(TimeSpan.FromSeconds(5))));
        Assert.Equal(frameCount, received);

        // Disposing udpA before Transmit returns TxStatus.LinkDown cleanly instead of throwing ObjectDisposedException!
        udpA.Dispose();
        var afterDispose = udpA.Transmit(new NicFrameHeader(addrB, addrA, NicProtocolTags.Flip, 0, NicFrameAttributes.None), [], 999);
        Assert.Equal(TxStatus.LinkDown, afterDispose);

        // B. WorkbenchViewModel marshals sink updates through the injected UI dispatcher!
        var dispatchedCount = 0;
        using var vm = new WorkbenchViewModel(action =>
        {
            Interlocked.Increment(ref dispatchedCount);
            action();
        });
        vm.OnKeyEvent(0x04, KeyAction.Down);
        Assert.True(Volatile.Read(ref dispatchedCount) >= 1);
    }

    private sealed class ReentrantResetBackend : INicLinkBackend
    {
        private Action? _onTransmit;

        public bool IsLinkUp => true;

        public uint LinkSpeedMbps => 1_000;

        public int TransmittedCount { get; private set; }

        public void SetOnTransmit(Action? callback) => _onTransmit = callback;

        public void AttachEndpoint(ulong hwAddr, ushort edgeTileId, Action<NicFrameHeader, ReadOnlyMemory<byte>> onReceiveFrame)
        {
        }

        public void DetachEndpoint(ulong hwAddr)
        {
        }

        public TxStatus Transmit(NicFrameHeader header, ReadOnlySpan<byte> payload, ulong txSequence)
        {
            TransmittedCount++;
            var cb = _onTransmit;
            _onTransmit = null;
            cb?.Invoke();
            return TxStatus.Sent;
        }
    }

    [Fact]
    public async Task Pass2_Defect01_DeviceDirectory_ConcurrentHotPlugClaimAndSinkDispatch_IsThreadSafeAndDeadlockFree()
    {
        var clock = new ClockEdgeActor();
        var bus = new PeripheralBus(new ActorDirectory(), clock);
        var manifestReads = 0;
        var dirSink = bus.RegisterSink(77_000, onEvent: _ =>
        {
            // Reentrant ListDevices from a topology event callback MUST NOT deadlock!
            var resp = bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ListDevices);
            if (resp.Succeeded)
            {
                Interlocked.Increment(ref manifestReads);
            }
        });

        Assert.True(bus.Send(
            bus.RootDirectoryCap,
            PeripheralCommandIds.Subscribe,
            PeripheralBus.PackSubscribeArg(DeviceDirectoryStreamMask.All, 256),
            dirSink.ToBytes()).Succeeded);

        var hotPlugTask = Task.Run(() =>
        {
            for (var i = 0; i < 40; i++)
            {
                var kbd = new KeyboardEdgeActor(bus.Directory.AllocatePeripheralActorId(), clock, name: $"ConcKbd{i}");
                var desc = bus.AttachPeripheral(kbd);
                var claim = bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, argument: desc.DeviceId);
                Assert.True(claim.Succeeded);
                Assert.True(bus.DetachPeripheral(desc.DeviceId));
            }
        });

        var sinkTask = Task.Run(() =>
        {
            for (uint s = 0; s < 40; s++)
            {
                var sid = 78_000U + s;
                bus.RegisterSink(sid);
                _ = bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ListDevices);
                bus.RevokeSink(sid);
                bus.DrainSinkEvents(77_000);
            }
        });

        await Task.WhenAll(hotPlugTask, sinkTask);
        Assert.True(Volatile.Read(ref manifestReads) > 0);
        Assert.True(bus.Directory.ManifestEpoch > 80);
    }

    [Fact]
    public void Pass2_Defect02_Nic_MidTxReclaimAndReset_DoesNotUnderflowTxInFlight_And_SubsequentTxSucceeds()
    {
        var clock = new ClockEdgeActor();
        var bus = new PeripheralBus(new ActorDirectory(), clock);
        var backend = new ReentrantResetBackend();
        var nic = new NicEdgeActor(bus.Directory.AllocatePeripheralActorId(), 0x3001UL, bus.Buffers, clock, backend);
        var oldCap = Claim(bus, nic);

        Assert.True(BufferCap.TryReadFrom(bus.Send(oldCap, NicCommandIds.AllocPacketBuffer, argument: 1536).PayloadBytes.Span, out var oldBuf));
        Assert.True(bus.Buffers.TryWriteComputeBytes(oldBuf, 0, Encoding.UTF8.GetBytes("MID-TX-RESET"), out _));

        CapabilityToken freshCap = default;
        backend.SetOnTransmit(() =>
        {
            // Trigger ReclaimAndReset mid-TransmitBuffer while _txInFlight == 1!
            var resetResp = bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ReclaimAndReset, argument: nic.DeviceId);
            Assert.True(resetResp.Succeeded);
            Assert.True(CapabilityToken.TryReadFrom(resetResp.PayloadBytes.Span, out freshCap));
        });

        var firstTx = bus.Send(
            oldCap,
            NicCommandIds.TransmitBuffer,
            payload: new TransmitBufferRequest(oldBuf, new TxMeta(0x3002UL, NicProtocolTags.Flip, 0, 12)).Encode());
        Assert.True(firstTx.Succeeded);

        // _txInFlight MUST be 0 (never underflowed to ushort.MaxValue = 65535!).
        Assert.Equal((ushort)0, nic.TxInFlight);

        // Subsequent TransmitBuffer and TransmitInline under freshCap MUST succeed cleanly!
        Assert.True(BufferCap.TryReadFrom(bus.Send(freshCap, NicCommandIds.AllocPacketBuffer, argument: 1536).PayloadBytes.Span, out var newBuf));
        Assert.True(bus.Buffers.TryWriteComputeBytes(newBuf, 0, Encoding.UTF8.GetBytes("POST-RESET-OK"), out _));
        var secondTx = bus.Send(
            freshCap,
            NicCommandIds.TransmitBuffer,
            payload: new TransmitBufferRequest(newBuf, new TxMeta(0x3002UL, NicProtocolTags.Flip, 0, 13)).Encode());
        Assert.True(secondTx.Succeeded);
        Assert.Equal((ushort)0, nic.TxInFlight);

        var inlinePayload = new byte[TxMeta.ByteSize + 4];
        new TxMeta(0x3002UL, NicProtocolTags.Flip, 0, 4).WriteTo(inlinePayload);
        Encoding.ASCII.GetBytes("PING").CopyTo(inlinePayload.AsSpan(TxMeta.ByteSize));
        var inlineTx = bus.Send(freshCap, NicCommandIds.TransmitInline, payload: inlinePayload);
        Assert.True(inlineTx.Succeeded);
        Assert.Equal((ushort)0, nic.TxInFlight);
        Assert.Equal(3, backend.TransmittedCount);

        // Verify PostRxBuffer MTU check under lock rejects undersized buffers cleanly after MTU increase.
        Assert.True(bus.Send(freshCap, NicCommandIds.ConfigureNic, payload: new NicConfig(4096, NicConfig.KeepPromiscuous, 0).Encode()).Succeeded);
        var undersizedPost = bus.Send(freshCap, NicCommandIds.PostRxBuffer, payload: newBuf.ToBytes());
        Assert.False(undersizedPost.Succeeded);
        Assert.Equal(HardwareErrorCodes.BufferFault, undersizedPost.ErrorCode);
    }
}
