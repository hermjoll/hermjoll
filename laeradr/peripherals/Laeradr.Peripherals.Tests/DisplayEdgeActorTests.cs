using System.Buffers.Binary;
using Laeradr.Peripherals.Bus;
using Laeradr.Peripherals.Display;
using Laeradr.Simulator.Interconnect;
using Laeradr.Simulator.Observability;
using Laeradr.Simulator.Tile;
using Xunit;

namespace Laeradr.Peripherals.Tests;

public sealed class DisplayEdgeActorTests
{
    private static (PeripheralBus Bus, DisplayEdgeActor Display, CapabilityToken Cap, CapabilityToken SinkCap) SetupDisplay(
        DisplayFeatures features = DisplayFeatures.DirtyRect
            | DisplayFeatures.Mailbox
            | DisplayFeatures.DynamicResize
            | DisplayFeatures.HotplugConnector,
        ushort maxInFlight = 2,
        ulong maxBufferBytes = DisplayEdgeActor.DefaultMaxBufferBytes)
    {
        var clock = new ClockEdgeActor();
        var bus = new PeripheralBus(new ActorDirectory(), clock);
        var display = new DisplayEdgeActor(
            bus.Directory.AllocatePeripheralActorId(),
            bus.Buffers,
            clock,
            features: features,
            maxInFlightPresents: maxInFlight,
            maxBufferBytes: maxBufferBytes);
        var desc = bus.AttachPeripheral(display);
        var claim = bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, argument: desc.DeviceId);
        Assert.True(CapabilityToken.TryReadFrom(claim.PayloadBytes.Span, out var cap));
        var sinkCap = bus.RegisterSink(71_000);
        return (bus, display, cap, sinkCap);
    }

    [Fact]
    public void GetDisplayInfo_ListModes_And_SetMode_Work_And_EnforceAdmin()
    {
        var (bus, display, cap, _) = SetupDisplay(
            DisplayFeatures.DirtyRect | DisplayFeatures.Mailbox | DisplayFeatures.HdrRgba16F | DisplayFeatures.DynamicResize);

        var infoResp = bus.Send(cap, DisplayCommandIds.GetDisplayInfo);
        Assert.True(infoResp.Succeeded);
        var info = DisplayInfo.Decode(infoResp.PayloadBytes.Span);
        Assert.Equal(1280U, info.ActiveMode.Width);
        Assert.Equal(720U, info.ActiveMode.Height);
        Assert.Equal(60_000U, info.ActiveMode.RefreshMhz);
        Assert.Equal(PixelFormat.Rgba8888Srgb, info.ActiveMode.PixelFormat);
        Assert.Equal(0U, info.ActiveMode.StrideBytes % 64);
        Assert.True(info.Connected);

        var modesResp = bus.Send(cap, DisplayCommandIds.ListModes);
        Assert.True(modesResp.Succeeded);
        var modeCount = BinaryPrimitives.ReadUInt32LittleEndian(modesResp.PayloadBytes.Span[0..4]);
        Assert.True(modeCount >= 6); // 4 sRGB + 2 HDR modes

        // Write-only (non-Admin) CAP MUST fail SetMode with PermissionDenied
        var writeOnly = cap.Attenuate(CapPermissions.Send | CapPermissions.Write | CapPermissions.Read);
        var denied = bus.Send(
            writeOnly,
            DisplayCommandIds.SetMode,
            payload: new SetModeRequest(640, 480, 60_000, PixelFormat.Rgba8888Srgb).Encode());
        Assert.False(denied.Succeeded);
        Assert.Equal(HardwareErrorCodes.PermissionDenied, denied.ErrorCode);

        // SetMode to RGBA16F HDR succeeds when HdrRgba16F enabled
        var hdrResp = bus.Send(
            cap,
            DisplayCommandIds.SetMode,
            payload: new SetModeRequest(640, 480, 60_000, PixelFormat.Rgba16FLinear).Encode());
        Assert.True(hdrResp.Succeeded);
        var hdrMode = DisplayMode.ReadFrom(hdrResp.PayloadBytes.Span);
        Assert.Equal(PixelFormat.Rgba16FLinear, hdrMode.PixelFormat);
        Assert.Equal(640U * 8U, hdrMode.StrideBytes);
        Assert.Equal(hdrMode, display.ActiveMode);

        // Invalid dimensions fail with InvalidArgument
        var invalidResp = bus.Send(
            cap,
            DisplayCommandIds.SetMode,
            payload: new SetModeRequest(0, 480, 60_000, PixelFormat.Rgba8888Srgb).Encode());
        Assert.False(invalidResp.Succeeded);
        Assert.Equal(HardwareErrorCodes.InvalidArgument, invalidResp.ErrorCode);
    }

    [Fact]
    public void PresentBuffer_VSync_DirtyRect_PreservesOutsidePixels_And_MatchesSha256()
    {
        var (bus, display, cap, _) = SetupDisplay();
        Assert.True(bus.Send(cap, DisplayCommandIds.SetMode, payload: new SetModeRequest(64, 64, 60_000, PixelFormat.Rgba8888Srgb).Encode()).Succeeded);

        var alloc1 = bus.Send(cap, DisplayCommandIds.AllocFramebuffer, payload: new AllocFramebufferRequest(64, 64, PixelFormat.Rgba8888Srgb).Encode());
        var alloc2 = bus.Send(cap, DisplayCommandIds.AllocFramebuffer, payload: new AllocFramebufferRequest(64, 64, PixelFormat.Rgba8888Srgb).Encode());
        Assert.True(BufferCap.TryReadFrom(alloc1.PayloadBytes.Span, out var fb1));
        Assert.True(BufferCap.TryReadFrom(alloc2.PayloadBytes.Span, out var fb2));
        var stride = DisplayMode.ComputeAlignedStride(64, PixelFormat.Rgba8888Srgb);

        // Fill fb1 with solid 0x11 and present full frame
        Assert.True(bus.Buffers.TryGetComputeSpan(fb1, requireWrite: true, out var s1, out _));
        s1.Fill(0x11);
        DisplayFrameEventArgs? notified = null;
        display.FramePresented += (_, args) => notified = args;

        var pres1 = bus.Send(
            cap,
            DisplayCommandIds.PresentBuffer,
            payload: new PresentBufferRequest(fb1, 64, 64, stride, PixelFormat.Rgba8888Srgb, PresentMode.VSync, false, default).Encode());
        Assert.True(pres1.Succeeded);

        // While pending scanout, compute tile cannot access fb1!
        Assert.False(bus.Buffers.TryGetComputeSpan(fb1, requireWrite: true, out _, out var ownedErr));
        Assert.Equal(HardwareErrorCodes.BufferFault, ownedErr);

        Assert.True(display.TriggerVBlank());
        Assert.NotNull(notified);
        Assert.Equal(1UL, notified!.FrameSeq);
        Assert.True(display.TryGetPresentPromise(pres1.ScalarResult, out var _) == false); // cleaned up after resolve
        Assert.True(bus.Buffers.TryGetComputeSpan(fb1, requireWrite: true, out _, out _));

        var hashFull = display.ComputeFrontBufferSha256();

        // Fill fb2 with 0xEE, present ONLY dirty_rect (8, 8, 16, 16)
        Assert.True(bus.Buffers.TryGetComputeSpan(fb2, requireWrite: true, out var s2, out _));
        s2.Fill(0xEE);
        var dirty = new DirtyRect(8, 8, 16, 16);
        var pres2 = bus.Send(
            cap,
            DisplayCommandIds.PresentBuffer,
            payload: new PresentBufferRequest(fb2, 64, 64, stride, PixelFormat.Rgba8888Srgb, PresentMode.VSync, true, dirty).Encode());
        Assert.True(pres2.Succeeded);
        Assert.True(display.TriggerVBlank());

        var front = display.FrontBufferSpan;
        // Outside dirty rect remains 0x11
        Assert.Equal((byte)0x11, front[0]);
        // Inside dirty rect (8, 8) is 0xEE
        Assert.Equal((byte)0xEE, front[(8 * (int)stride) + (8 * 4)]);
        Assert.NotEqual(hashFull, display.ComputeFrontBufferSha256());

        // Free framebuffers cleanly
        Assert.True(bus.Send(cap, DisplayCommandIds.FreeFramebuffer, payload: fb1.ToBytes()).Succeeded);
        Assert.True(bus.Send(cap, DisplayCommandIds.FreeFramebuffer, payload: fb2.ToBytes()).Succeeded);
        Assert.Equal(0, bus.Buffers.LiveBufferCount);
    }

    [Fact]
    public void PresentBuffer_Mailbox_SupersedesOlderPendingFrameImmediately()
    {
        var (bus, display, cap, _) = SetupDisplay();
        bus.Send(cap, DisplayCommandIds.SetMode, payload: new SetModeRequest(64, 64, 60_000, PixelFormat.Rgba8888Srgb).Encode());
        var stride = DisplayMode.ComputeAlignedStride(64, PixelFormat.Rgba8888Srgb);

        Assert.True(BufferCap.TryReadFrom(bus.Send(cap, DisplayCommandIds.AllocFramebuffer, payload: new AllocFramebufferRequest(64, 64, PixelFormat.Rgba8888Srgb).Encode()).PayloadBytes.Span, out var fb1));
        Assert.True(BufferCap.TryReadFrom(bus.Send(cap, DisplayCommandIds.AllocFramebuffer, payload: new AllocFramebufferRequest(64, 64, PixelFormat.Rgba8888Srgb).Encode()).PayloadBytes.Span, out var fb2));

        Assert.True(bus.Buffers.TryGetComputeSpan(fb1, true, out var s1, out _));
        s1.Fill(0x22);
        Assert.True(bus.Buffers.TryGetComputeSpan(fb2, true, out var s2, out _));
        s2.Fill(0x77);

        var p1 = bus.Send(cap, DisplayCommandIds.PresentBuffer, payload: new PresentBufferRequest(fb1, 64, 64, stride, PixelFormat.Rgba8888Srgb, PresentMode.Mailbox, false, default).Encode());
        Assert.True(display.TryGetPresentPromise(p1.ScalarResult, out var promise1));
        Assert.False(promise1!.IsCompleted);

        // Second Mailbox present immediately supersedes fb1 and returns it to ComputeOwned!
        var p2 = bus.Send(cap, DisplayCommandIds.PresentBuffer, payload: new PresentBufferRequest(fb2, 64, 64, stride, PixelFormat.Rgba8888Srgb, PresentMode.Mailbox, false, default).Encode());
        Assert.True(display.TryGetPresentPromise(p2.ScalarResult, out var promise2));
        Assert.True(promise1.IsCompleted);
        Assert.True(promise1.Succeeded);
        Assert.Equal(PresentStatus.Superseded, promise1.Value.Status);
        Assert.True(bus.Buffers.TryGetComputeSpan(fb1, true, out _, out _));

        // Next VBlank displays fb2 (0x77), never fb1 (0x22)
        Assert.True(display.TriggerVBlank());
        Assert.True(promise2!.IsCompleted);
        Assert.Equal(PresentStatus.Displayed, promise2.Value.Status);
        Assert.Equal((byte)0x77, display.FrontBufferSpan[0]);
    }

    [Fact]
    public void NegativeControls_BufferFault_InvalidDirtyRect_QueueFull_ContractViolation_And_VSyncCoalescing()
    {
        var (bus, display, cap, sinkCap) = SetupDisplay(maxInFlight: 2);
        bus.Send(cap, DisplayCommandIds.SetMode, payload: new SetModeRequest(64, 64, 60_000, PixelFormat.Rgba8888Srgb).Encode());
        var stride = DisplayMode.ComputeAlignedStride(64, PixelFormat.Rgba8888Srgb);

        Assert.True(BufferCap.TryReadFrom(bus.Send(cap, DisplayCommandIds.AllocFramebuffer, payload: new AllocFramebufferRequest(64, 64, PixelFormat.Rgba8888Srgb).Encode()).PayloadBytes.Span, out var fb1));
        Assert.True(BufferCap.TryReadFrom(bus.Send(cap, DisplayCommandIds.AllocFramebuffer, payload: new AllocFramebufferRequest(64, 64, PixelFormat.Rgba8888Srgb).Encode()).PayloadBytes.Span, out var fb2));
        Assert.True(BufferCap.TryReadFrom(bus.Send(cap, DisplayCommandIds.AllocFramebuffer, payload: new AllocFramebufferRequest(64, 64, PixelFormat.Rgba8888Srgb).Encode()).PayloadBytes.Span, out var fb3));

        // 1. Non-64-byte stride -> BufferFault
        var badStride = bus.Send(cap, DisplayCommandIds.PresentBuffer, payload: new PresentBufferRequest(fb1, 64, 64, stride - 4, PixelFormat.Rgba8888Srgb, PresentMode.VSync, false, default).Encode());
        Assert.False(badStride.Succeeded);
        Assert.Equal(HardwareErrorCodes.BufferFault, badStride.ErrorCode);

        // 2. Under-sized BufferCap -> BufferFault
        var smallBuf = fb1 with { ByteLength = 64 };
        var tooSmall = bus.Send(cap, DisplayCommandIds.PresentBuffer, payload: new PresentBufferRequest(smallBuf, 64, 64, stride, PixelFormat.Rgba8888Srgb, PresentMode.VSync, false, default).Encode());
        Assert.False(tooSmall.Succeeded);
        Assert.Equal(HardwareErrorCodes.BufferFault, tooSmall.ErrorCode);

        // 3. Out-of-bounds dirty_rect -> InvalidArgument
        var badDirty = bus.Send(cap, DisplayCommandIds.PresentBuffer, payload: new PresentBufferRequest(fb1, 64, 64, stride, PixelFormat.Rgba8888Srgb, PresentMode.VSync, true, new DirtyRect(48, 0, 32, 16)).Encode());
        Assert.False(badDirty.Succeeded);
        Assert.Equal(HardwareErrorCodes.InvalidArgument, badDirty.ErrorCode);

        // 4. SubmitCommandList without FEATURE_COMMAND_LIST -> ContractViolation
        var cmdResp = bus.Send(cap, DisplayCommandIds.SubmitCommandList, payload: new byte[(BufferCap.ByteSize * 2) + 12]);
        Assert.False(cmdResp.Succeeded);
        Assert.Equal(HardwareErrorCodes.ContractViolation, cmdResp.ErrorCode);

        // 5. VSync FIFO QueueFull when exceeding maxInFlight == 2
        Assert.True(bus.Send(cap, DisplayCommandIds.PresentBuffer, payload: new PresentBufferRequest(fb1, 64, 64, stride, PixelFormat.Rgba8888Srgb, PresentMode.VSync, false, default).Encode()).Succeeded);
        Assert.True(bus.Send(cap, DisplayCommandIds.PresentBuffer, payload: new PresentBufferRequest(fb2, 64, 64, stride, PixelFormat.Rgba8888Srgb, PresentMode.VSync, false, default).Encode()).Succeeded);
        var fullResp = bus.Send(cap, DisplayCommandIds.PresentBuffer, payload: new PresentBufferRequest(fb3, 64, 64, stride, PixelFormat.Rgba8888Srgb, PresentMode.VSync, false, default).Encode());
        Assert.False(fullResp.Succeeded);
        Assert.Equal(HardwareErrorCodes.QueueFull, fullResp.ErrorCode);

        // Drain the 2 queued presents
        display.TriggerVBlank();
        display.TriggerVBlank();

        // 6. Spec negative control: 5 VBlanks with 0 credits -> 0 messages, then GrantCredits(1) -> 1 VSync with coalesced_vblanks == 4!
        Assert.True(bus.Send(cap, PeripheralCommandIds.Subscribe, PeripheralBus.PackSubscribeArg(DisplayStreamMask.All, 0), sinkCap.ToBytes()).Succeeded);
        for (var i = 0; i < 5; i++)
        {
            display.TriggerVBlank();
        }

        Assert.Equal(0, bus.GetSinkEventCount(71_000));
        Assert.True(bus.Send(cap, PeripheralCommandIds.GrantCredits, PeripheralBus.PackSubscribeArg(DisplayStreamMask.VSync, 1)).Succeeded);
        var events = bus.DrainSinkEvents(71_000);
        Assert.Single(events);
        Assert.Equal(DisplayEventTag.VSync, events[0].EventTag);
        var vsync = VSyncEvent.Decode(events[0].Payload.Span);
        Assert.Equal(4U, vsync.CoalescedVBlanks);

        // 7. Dynamic resize emits ModeChanged; MonitorDisconnected aborts pending presents cleanly
        Assert.True(bus.Send(cap, PeripheralCommandIds.GrantCredits, PeripheralBus.PackSubscribeArg(DisplayStreamMask.ModeAndLink, 4)).Succeeded);
        Assert.True(display.SetDynamicViewportSize(320, 240, dpiScaleMilli: 1500));
        var modeEvents = bus.DrainSinkEvents(71_000);
        Assert.Single(modeEvents);
        Assert.Equal(DisplayEventTag.ModeChanged, modeEvents[0].EventTag);
        var modeEvt = DisplayModeEvent.Decode(modeEvents[0].Payload.Span);
        Assert.Equal(320U, modeEvt.Mode.Width);
        Assert.Equal(1500U, modeEvt.DpiScaleMilli);

        display.SetMonitorConnected(false);
        var discEvents = bus.DrainSinkEvents(71_000);
        Assert.Single(discEvents);
        Assert.Equal(DisplayEventTag.MonitorDisconnected, discEvents[0].EventTag);

        display.SetMonitorConnected(true);
        var connEvents = bus.DrainSinkEvents(71_000);
        Assert.Single(connEvents);
        Assert.Equal(DisplayEventTag.MonitorConnected, connEvents[0].EventTag);
    }
}
