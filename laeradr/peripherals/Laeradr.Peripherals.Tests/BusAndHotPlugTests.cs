using System.Collections.Immutable;
using Laeradr.Isa.Codec;
using Laeradr.Isa.Model;
using Laeradr.Peripherals.Bus;
using Laeradr.Peripherals.Display;
using Laeradr.Peripherals.Input;
using Laeradr.Simulator;
using Laeradr.Simulator.Observability;
using Laeradr.Simulator.Tile;
using Xunit;

namespace Laeradr.Peripherals.Tests;

public sealed class BusAndHotPlugTests
{
    private static LaeradrContainer MakeTrivialContainer()
    {
        var tpl = new NetTemplate(
            "main",
            ContentHash.Zero,
            RootPortCount: 1,
            SeamMetadata.Default,
            [NodeDescriptor.ImmI32(42)],
            [new Wire(PortRef.Node(0, PortSlot.Principal), PortRef.Root(0))],
            []);
        var hashed = tpl with { ContentHash = LbcCodec.ComputeTemplateHash(tpl) };
        return new LaeradrContainer(LbcFormat.CurrentVersion, 0, [], [hashed], [], EntryTemplateIndex: 0);
    }

    private static ChipSimulator MakeSim(int meshWidth = 1, int meshHeight = 1, IFaultInjector? faults = null) =>
        new(
            MakeTrivialContainer(),
            new SimulatorConfig(
                MeshWidth: meshWidth,
                MeshHeight: meshHeight,
                SlotsPerTile: 1024,
                ActiveQueueCapacity: 256,
                ValidateContainer: true,
                EnableSpilling: false,
                FaultInjector: faults));

    [Fact]
    public void DeviceDirectory_ListDevices_ClaimDevice_SingleClaim_And_AlreadyClaimed()
    {
        var sim = MakeSim();
        var bus = new PeripheralBus(sim);
        var kbd = new KeyboardEdgeActor(bus.Directory.AllocatePeripheralActorId(), bus.Clock);
        var attached = bus.AttachPeripheral(kbd);

        // ListDevices includes built-in Clock + attached Keyboard
        var listResp = bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ListDevices);
        Assert.True(listResp.Succeeded);
        var manifest = DeviceManifest.Decode(listResp.PayloadBytes.Span);
        Assert.Equal(2, manifest.Devices.Count);
        Assert.Equal(DeviceKind.Clock, manifest.Devices[0].DeviceKind);
        Assert.Equal(1U, manifest.Devices[0].ActorId);
        Assert.Equal(DeviceKind.InputAndSensors, manifest.Devices[1].DeviceKind);
        Assert.Equal(DeviceState.Unclaimed, manifest.Devices[1].State);
        Assert.Equal(attached.DeviceId, manifest.Devices[1].DeviceId);

        // First claim succeeds
        var claim1 = bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, argument: attached.DeviceId);
        Assert.True(claim1.Succeeded);
        Assert.True(CapabilityToken.TryReadFrom(claim1.PayloadBytes.Span, out var kbdCap));
        Assert.Equal(kbd.ActorId, kbdCap.TargetActorId);
        Assert.Equal(1U, kbdCap.Generation);
        Assert.Equal(CapPermissions.All, kbdCap.Permissions);

        // Second claim without ReclaimAndReset MUST fail with AlreadyClaimed
        var claim2 = bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, argument: attached.DeviceId);
        Assert.False(claim2.Succeeded);
        Assert.Equal(HardwareErrorCodes.AlreadyClaimed, claim2.ErrorCode);

        // Unknown device_id fails with InvalidDevice
        var badClaim = bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, argument: 9999);
        Assert.False(badClaim.Succeeded);
        Assert.Equal(HardwareErrorCodes.InvalidDevice, badClaim.ErrorCode);
    }

    [Fact]
    public void ReclaimAndReset_BumpsGeneration_RevokesStaleCaps_And_ReturnsFreshAdminCap()
    {
        var sim = MakeSim();
        var bus = new PeripheralBus(sim);
        var disp = new DisplayEdgeActor(bus.Directory.AllocatePeripheralActorId(), bus.Buffers, bus.Clock);
        var desc = bus.AttachPeripheral(disp);

        var claim = bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, argument: desc.DeviceId);
        Assert.True(CapabilityToken.TryReadFrom(claim.PayloadBytes.Span, out var oldCap));

        // Allocate a framebuffer under oldCap
        var allocResp = bus.Send(
            oldCap,
            DisplayCommandIds.AllocFramebuffer,
            payload: new AllocFramebufferRequest(1280, 720, PixelFormat.Rgba8888Srgb).Encode());
        Assert.True(allocResp.Succeeded);
        Assert.True(BufferCap.TryReadFrom(allocResp.PayloadBytes.Span, out var oldBuf));
        Assert.Equal(1, bus.Buffers.LiveBufferCount);

        // ReclaimAndReset bumps generation, reclaims buffers, cancels subscriptions
        var resetResp = bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ReclaimAndReset, argument: desc.DeviceId);
        Assert.True(resetResp.Succeeded);
        Assert.True(CapabilityToken.TryReadFrom(resetResp.PayloadBytes.Span, out var freshCap));
        Assert.Equal(oldCap.Generation + 1, freshCap.Generation);
        Assert.Equal(0, bus.Buffers.LiveBufferCount);

        // Stale CAP fails with Revoked
        var staleCall = bus.Send(oldCap, DisplayCommandIds.GetDisplayInfo);
        Assert.False(staleCall.Succeeded);
        Assert.Equal(HardwareErrorCodes.Revoked, staleCall.ErrorCode);

        // Stale BufferCap fails with Revoked
        Assert.False(bus.Buffers.TryGetComputeSpan(oldBuf, requireWrite: false, out _, out var bufErr));
        Assert.Equal(HardwareErrorCodes.Revoked, bufErr);

        // Fresh CAP succeeds
        var freshCall = bus.Send(freshCap, DisplayCommandIds.GetDisplayInfo);
        Assert.True(freshCall.Succeeded);

        // ReclaimAndReset on unknown fails with InvalidDevice
        var unknownReset = bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ReclaimAndReset, argument: 7777);
        Assert.False(unknownReset.Succeeded);
        Assert.Equal(HardwareErrorCodes.InvalidDevice, unknownReset.ErrorCode);
    }

    [Fact]
    public void CapabilityAttenuation_IsMonotonic_And_EnforcesPermissionDenied()
    {
        var sim = MakeSim();
        var bus = new PeripheralBus(sim);
        var disp = new DisplayEdgeActor(bus.Directory.AllocatePeripheralActorId(), bus.Buffers, bus.Clock);
        var desc = bus.AttachPeripheral(disp);

        var claim = bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, argument: desc.DeviceId);
        Assert.True(CapabilityToken.TryReadFrom(claim.PayloadBytes.Span, out var fullCap));

        // Attenuate to Read-only (dropping Write, Admin, Attenuate)
        var readOnlyCap = fullCap.Attenuate(CapPermissions.Send | CapPermissions.Read);
        Assert.True(readOnlyCap.HasPermissions(CapPermissions.Send | CapPermissions.Read));
        Assert.False(readOnlyCap.HasPermissions(CapPermissions.Write));
        Assert.False(readOnlyCap.HasPermissions(CapPermissions.Admin));

        // Cannot re-attenuate without Attenuate bit
        Assert.False(readOnlyCap.TryAttenuate(CapPermissions.All, out _));
        Assert.Throws<InvalidOperationException>(() => readOnlyCap.Attenuate(CapPermissions.All));

        // Read succeeds
        Assert.True(bus.Send(readOnlyCap, DisplayCommandIds.GetDisplayInfo).Succeeded);

        // Write and Admin fail with PermissionDenied
        var writeResp = bus.Send(
            readOnlyCap,
            DisplayCommandIds.AllocFramebuffer,
            payload: new AllocFramebufferRequest(64, 64, PixelFormat.Rgba8888Srgb).Encode());
        Assert.False(writeResp.Succeeded);
        Assert.Equal(HardwareErrorCodes.PermissionDenied, writeResp.ErrorCode);

        var adminResp = bus.Send(
            readOnlyCap,
            DisplayCommandIds.SetMode,
            payload: new SetModeRequest(640, 480, 60_000, PixelFormat.Rgba8888Srgb).Encode());
        Assert.False(adminResp.Succeeded);
        Assert.Equal(HardwareErrorCodes.PermissionDenied, adminResp.ErrorCode);

        // Untagged (forged) capability fails with Revoked
        var forged = fullCap with { IsCapabilityTagged = false };
        var forgedResp = bus.Send(forged, DisplayCommandIds.GetDisplayInfo);
        Assert.False(forgedResp.Succeeded);
        Assert.Equal(HardwareErrorCodes.Revoked, forgedResp.ErrorCode);

        // Missing Send permission fails with PermissionDenied
        var noSend = fullCap.Attenuate(CapPermissions.Read);
        var noSendResp = bus.Send(noSend, DisplayCommandIds.GetDisplayInfo);
        Assert.False(noSendResp.Succeeded);
        Assert.Equal(HardwareErrorCodes.PermissionDenied, noSendResp.ErrorCode);

        // Unknown opcode fails with ContractViolation
        var unknownOp = bus.Send(fullCap, 0xFFFF);
        Assert.False(unknownOp.Succeeded);
        Assert.Equal(HardwareErrorCodes.ContractViolation, unknownOp.ErrorCode);

        // Reserved bits in raw capability payload fail closed
        var badBytes = fullCap.ToBytes();
        badBytes[9] = 0xFF;
        Assert.False(CapabilityToken.TryReadFrom(badBytes, out _));
    }

    [Fact]
    public void HotPlug_And_HotUnplug_FailClosed_MonotonicIds_And_ManifestResyncRequired()
    {
        var sim = MakeSim();
        var bus = new PeripheralBus(sim);
        var sinkCap = bus.RegisterSink(70_001);

        // Race-free boot: subscribe with 2 credits first, then ListDevices
        var subResp = bus.Send(
            bus.RootDirectoryCap,
            PeripheralCommandIds.Subscribe,
            PeripheralBus.PackSubscribeArg(DeviceDirectoryStreamMask.All, credits: 2),
            sinkCap.ToBytes());
        Assert.True(subResp.Succeeded);

        // Exclusive subscription on DeviceDirectory rejects second subscriber
        var dupSub = bus.Send(
            bus.RootDirectoryCap,
            PeripheralCommandIds.Subscribe,
            PeripheralBus.PackSubscribeArg(DeviceDirectoryStreamMask.All, credits: 2),
            sinkCap.ToBytes());
        Assert.False(dupSub.Succeeded);
        Assert.Equal(HardwareErrorCodes.AlreadySubscribed, dupSub.ErrorCode);

        var d1 = new DisplayEdgeActor(bus.Directory.AllocatePeripheralActorId(), bus.Buffers, bus.Clock, name: "HotDisplay1");
        var desc1 = bus.AttachPeripheral(d1);
        Assert.Equal(2U, desc1.DeviceId); // 1 is Clock

        // Claim d1, allocate buffer, enqueue a VSync present (now in-flight!)
        var claim1 = bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, argument: desc1.DeviceId);
        Assert.True(CapabilityToken.TryReadFrom(claim1.PayloadBytes.Span, out var d1Cap));
        var fbResp = bus.Send(
            d1Cap,
            DisplayCommandIds.AllocFramebuffer,
            payload: new AllocFramebufferRequest(1280, 720, PixelFormat.Rgba8888Srgb).Encode());
        Assert.True(BufferCap.TryReadFrom(fbResp.PayloadBytes.Span, out var fbCap));

        var presResp = bus.Send(
            d1Cap,
            DisplayCommandIds.PresentBuffer,
            payload: new PresentBufferRequest(
                fbCap,
                1280,
                720,
                DisplayMode.ComputeAlignedStride(1280, PixelFormat.Rgba8888Srgb),
                PixelFormat.Rgba8888Srgb,
                PresentMode.VSync,
                HasDirtyRect: false,
                default).Encode());
        Assert.True(presResp.Succeeded);
        Assert.True(d1.TryGetPresentPromise(presResp.ScalarResult, out var presentPromise));
        Assert.False(presentPromise!.IsCompleted);

        // Hot-unplug d1 while present is in-flight!
        Assert.True(bus.DetachPeripheral(desc1.DeviceId, reason: 42));
        Assert.True(presentPromise.IsCompleted);
        Assert.False(presentPromise.Succeeded);
        Assert.Equal(HardwareErrorCodes.DeviceDisconnected, presentPromise.ErrorCode);
        Assert.Equal(0, bus.Buffers.LiveBufferCount);

        // Subsequent SEND or ClaimDevice or ReclaimAndReset on detached device fails with DeviceDisconnected
        Assert.Equal(HardwareErrorCodes.DeviceDisconnected, bus.Send(d1Cap, DisplayCommandIds.GetDisplayInfo).ErrorCode);
        Assert.Equal(HardwareErrorCodes.DeviceDisconnected, bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, argument: desc1.DeviceId).ErrorCode);
        Assert.Equal(HardwareErrorCodes.DeviceDisconnected, bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ReclaimAndReset, argument: desc1.DeviceId).ErrorCode);

        // Two events pushed so far (DeviceAttached + DeviceDetached), credits now == 0!
        var firstTwo = bus.DrainSinkEvents(70_001);
        Assert.Equal(2, firstTwo.Count);
        Assert.Equal(DeviceDirectoryEventTag.DeviceAttached, firstTwo[0].EventTag);
        var attachedEvt = DeviceAttachedEvent.Decode(firstTwo[0].Payload.Span);
        Assert.Equal(desc1.DeviceId, attachedEvt.Descriptor.DeviceId);

        Assert.Equal(DeviceDirectoryEventTag.DeviceDetached, firstTwo[1].EventTag);
        var detachedEvt = DeviceDetachedEvent.Decode(firstTwo[1].Payload.Span);
        Assert.Equal(desc1.DeviceId, detachedEvt.DeviceId);
        Assert.Equal(42, detachedEvt.Reason);
        Assert.Equal(0U, bus.Directory.Subscription.Credits);

        // Now perform 3 topology changes while credits == 0 -> must push 0 messages!
        var k1 = new KeyboardEdgeActor(bus.Directory.AllocatePeripheralActorId(), bus.Clock, name: "HotKbd1");
        var k2 = new KeyboardEdgeActor(bus.Directory.AllocatePeripheralActorId(), bus.Clock, name: "HotKbd2");
        var k1Desc = bus.AttachPeripheral(k1);
        var k2Desc = bus.AttachPeripheral(k2);
        bus.DetachPeripheral(k1Desc.DeviceId);

        // Monotonic non-reused device_ids!
        Assert.True(k1Desc.DeviceId > desc1.DeviceId);
        Assert.True(k2Desc.DeviceId > k1Desc.DeviceId);
        Assert.Equal(0, bus.GetSinkEventCount(70_001));

        // Grant 1 credit -> MUST deliver single ManifestResyncRequired(latest_manifest_epoch, coalesced == 3)!
        var grantResp = bus.Send(
            bus.RootDirectoryCap,
            PeripheralCommandIds.GrantCredits,
            PeripheralBus.PackSubscribeArg(DeviceDirectoryStreamMask.All, 1));
        Assert.True(grantResp.Succeeded);

        var resyncEvents = bus.DrainSinkEvents(70_001);
        Assert.Single(resyncEvents);
        Assert.Equal(DeviceDirectoryEventTag.ManifestResyncRequired, resyncEvents[0].EventTag);
        var resync = ManifestResyncEvent.Decode(resyncEvents[0].Payload.Span);
        Assert.Equal(bus.Directory.ManifestEpoch, resync.LatestManifestEpoch);
        Assert.Equal(3U, resync.CoalescedEvents);

        // Unsubscribe cleanly
        Assert.True(bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.Unsubscribe, DeviceDirectoryStreamMask.All).Succeeded);
        Assert.False(bus.Directory.Subscription.IsSubscribed);
    }

    [Fact]
    public void BufferCapTable_Enforces64ByteAlignment_ExclusiveOwnership_Budget_And_Revocation()
    {
        var table = new BufferCapTable();

        // Out of budget fails with OutOfDeviceMemory
        Assert.False(table.TryAllocate(2, 4096, CapPermissions.Read | CapPermissions.Write, maxDeviceBytes: 1024, out _, out var oomErr));
        Assert.Equal(HardwareErrorCodes.OutOfDeviceMemory, oomErr);

        // Zero-byte allocation fails with InvalidArgument
        Assert.False(table.TryAllocate(2, 0, CapPermissions.Read | CapPermissions.Write, maxDeviceBytes: 4096, out _, out var zeroErr));
        Assert.Equal(HardwareErrorCodes.InvalidArgument, zeroErr);

        // 100 bytes rounds up to 128 bytes (64-byte aligned)
        Assert.True(table.TryAllocate(2, 100, CapPermissions.Read | CapPermissions.Write, maxDeviceBytes: 4096, out var cap, out _));
        Assert.Equal(128UL, cap.ByteLength);
        Assert.Equal(64U, cap.Alignment);
        Assert.Equal(128UL, table.GetDeviceAllocatedBytes(2));

        // Compute read/write bounds checks
        Assert.True(table.TryWriteComputeBytes(cap, 0, [1, 2, 3, 4], out _));
        Span<byte> readBack = stackalloc byte[4];
        Assert.True(table.TryReadComputeBytes(cap, 0, readBack, out _));
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, readBack.ToArray());

        // Out-of-bounds read/write fails with BufferFault
        Assert.False(table.TryWriteComputeBytes(cap, 126, [1, 2, 3, 4], out var oobWriteErr));
        Assert.Equal(HardwareErrorCodes.BufferFault, oobWriteErr);
        Assert.False(table.TryReadComputeBytes(cap, 126, readBack, out var oobReadErr));
        Assert.Equal(HardwareErrorCodes.BufferFault, oobReadErr);

        // Read-only attenuated handle cannot write
        var readOnlyBuf = cap with { Permissions = CapPermissions.Read };
        Assert.False(table.TryWriteComputeBytes(readOnlyBuf, 0, [9], out var permErr));
        Assert.Equal(HardwareErrorCodes.PermissionDenied, permErr);

        // Unaligned alignment header fails with BufferFault
        var badAlign = cap with { Alignment = 32 };
        Assert.False(table.TryGetComputeSpan(badAlign, requireWrite: false, out _, out var alignErr));
        Assert.Equal(HardwareErrorCodes.BufferFault, alignErr);

        // Wrong device transfer fails with BufferFault
        Assert.False(table.TryTransferToDevice(cap, deviceActorId: 99, out _, out var wrongDevErr));
        Assert.Equal(HardwareErrorCodes.BufferFault, wrongDevErr);

        // Transfer to device -> compute tile CANNOT read or write while DeviceOwned!
        Assert.True(table.TryTransferToDevice(cap, deviceActorId: 2, out var backing, out _));
        Assert.Equal(4, backing[3]);
        Assert.True(table.TryGetOwnership(cap, out var own));
        Assert.Equal(BufferOwnership.DeviceOwned, own);
        Assert.False(table.TryGetComputeSpan(cap, requireWrite: false, out _, out var devOwnedErr));
        Assert.Equal(HardwareErrorCodes.BufferFault, devOwnedErr);
        Assert.False(table.TryFree(cap, 2, out var freeWhileDevOwnedErr));
        Assert.Equal(HardwareErrorCodes.BufferFault, freeWhileDevOwnedErr);

        // Return to compute -> accessible again, then free -> stale handle fails with Revoked
        Assert.True(table.TryReturnToCompute(cap, out _));
        Assert.True(table.TryFree(cap, 2, out _));
        Assert.Equal(0, table.LiveBufferCount);
        Assert.Equal(0UL, table.GetDeviceAllocatedBytes(2));
        Assert.False(table.TryGetComputeSpan(cap, requireWrite: false, out _, out var revokedErr));
        Assert.Equal(HardwareErrorCodes.Revoked, revokedErr);
    }

    [Fact]
    public void RevokedSink_AutoCancelsSubscription_And_FaultInjector_EnforcesIoFailDelayAndPowerOff()
    {
        var faults = new DeterministicFaultInjector();
        var sim = MakeSim(meshWidth: 2, meshHeight: 2, faults: faults);
        var bus = new PeripheralBus(sim);
        var kbd = new KeyboardEdgeActor(bus.Directory.AllocatePeripheralActorId(), bus.Clock, edgeTileId: 1);
        var desc = bus.AttachPeripheral(kbd);
        var claim = bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, argument: desc.DeviceId);
        Assert.True(CapabilityToken.TryReadFrom(claim.PayloadBytes.Span, out var kbdCap));

        // Subscribe with a sink, then terminate the sink -> next key push gets ERR(Revoked) and auto-cancels!
        var sinkCap = bus.RegisterSink(70_050);
        Assert.True(bus.Send(kbdCap, PeripheralCommandIds.Subscribe, PeripheralBus.PackSubscribeArg(KeyboardStreamMask.KeyEvents, 10), sinkCap.ToBytes()).Succeeded);
        Assert.True(kbd.Subscription.IsSubscribed);

        bus.TerminateSink(70_050);
        kbd.InjectKeyEvent(0x04, KeyAction.Down);
        Assert.False(kbd.Subscription.IsSubscribed);

        // FaultInjector: FailIo (seq 0 was Subscribe on edgeTileId=1; seq 1 is this GetKeyboardInfo)
        faults.FailIo(edgeTileId: 1, requestSequence: 1, errorCode: HardwareErrorCodes.Timeout);
        var failResp = bus.Send(kbdCap, InputCommandIds.GetKeyboardInfo);
        Assert.False(failResp.Succeeded);
        Assert.Equal(HardwareErrorCodes.Timeout, failResp.ErrorCode);

        // FaultInjector: GetIoDelaySteps with SendDeferred (seq 2 on edgeTileId=1)
        faults.DelayIo(edgeTileId: 1, requestSequence: 2, delaySteps: 2);
        var deferred = bus.SendDeferred(kbdCap, InputCommandIds.GetKeyboardInfo);
        Assert.False(deferred.IsCompleted);
        Assert.Equal(1, bus.PendingDelayedCommandCount);
        Assert.Equal(0, bus.AdvanceDelayedCommands());
        Assert.False(deferred.IsCompleted);
        Assert.Equal(1, bus.AdvanceDelayedCommands());
        Assert.True(deferred.IsCompleted);
        Assert.True(deferred.Succeeded);
        Assert.True(deferred.Value.Succeeded);

        // FaultInjector: IsTilePoweredOff triggers fail-closed hot-unplug!
        faults.PowerOffTileAtStep(tileId: 1, globalStep: 10);
        Assert.Equal(0, bus.CheckTilePowerFaults(globalStep: 5));
        Assert.Equal(1, bus.CheckTilePowerFaults(globalStep: 10));
        Assert.Equal(DeviceState.Detached, kbd.State);
        Assert.Equal(HardwareErrorCodes.DeviceDisconnected, bus.Send(kbdCap, InputCommandIds.GetKeyboardInfo).ErrorCode);
    }

    [Fact]
    public void CrossGrid_1x1_To_4x4_DeterministicReplay_ReproducesBitIdenticalOutputs()
    {
        // Record session on 1x1 chip
        var sim1 = MakeSim(meshWidth: 1, meshHeight: 1);
        var bus1 = new PeripheralBus(sim1);
        var sink1 = bus1.RegisterSink(80_001);
        var imu1 = new ImuEdgeActor(bus1.Directory.AllocatePeripheralActorId(), bus1.Clock);
        var imuDesc1 = bus1.AttachPeripheral(imu1);
        var claim1 = bus1.Send(bus1.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, argument: imuDesc1.DeviceId);
        Assert.True(CapabilityToken.TryReadFrom(claim1.PayloadBytes.Span, out var imuCap1));
        bus1.Send(imuCap1, InputCommandIds.ConfigureImu, payload: new ImuConfig(100, 8, 1000).Encode());
        bus1.Send(imuCap1, PeripheralCommandIds.Subscribe, PeripheralBus.PackSubscribeArg(ImuStreamMask.Samples, 8), sink1.ToBytes());

        imu1.SetSensorState(1.25f, -2.5f, 9.80665f, 0.1f, -0.2f, 0.3f);
        var sampleNow1 = bus1.Send(imuCap1, InputCommandIds.SampleNow);
        imu1.TickSample();
        var recordedLog = bus1.ExportReplayLog();
        Assert.NotEmpty(recordedLog.IoReplies);
        Assert.NotEmpty(recordedLog.MergeChoices);

        // Replay exact same sequence on a 4x4 chip with DIFFERENT live IMU sensor state!
        var sim4 = MakeSim(meshWidth: 4, meshHeight: 4);
        var bus4 = new PeripheralBus(sim4, replayInput: recordedLog);
        var sink4 = bus4.RegisterSink(80_001);
        var imu4 = new ImuEdgeActor(bus4.Directory.AllocatePeripheralActorId(), bus4.Clock);
        var imuDesc4 = bus4.AttachPeripheral(imu4);
        var claim4 = bus4.Send(bus4.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, argument: imuDesc4.DeviceId);
        Assert.True(CapabilityToken.TryReadFrom(claim4.PayloadBytes.Span, out var imuCap4));
        bus4.Send(imuCap4, InputCommandIds.ConfigureImu, payload: new ImuConfig(100, 8, 1000).Encode());
        bus4.Send(imuCap4, PeripheralCommandIds.Subscribe, PeripheralBus.PackSubscribeArg(ImuStreamMask.Samples, 8), sink4.ToBytes());

        // Set completely different live sensor values on 4x4 chip; replay MUST serve recorded bytes!
        imu4.SetSensorState(99f, 99f, 99f, 9f, 9f, 9f);
        var sampleNow4 = bus4.Send(imuCap4, InputCommandIds.SampleNow);
        imu4.TickSample();

        Assert.Equal(sampleNow1.PayloadBytes.ToArray(), sampleNow4.PayloadBytes.ToArray());
        var evt1 = bus1.DrainSinkEvents(80_001)[0];
        var evt4 = bus4.DrainSinkEvents(80_001)[0];
        Assert.Equal(evt1.Payload.ToArray(), evt4.Payload.ToArray());
    }
}
