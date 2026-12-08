using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using Hermjoll.HardwareNetwork.Tests.VirtualNet;
using Hermjoll.Network.CacheEngine.Store;
using Hermjoll.Network.CacheEngine.Transport;
using Laeradr.Isa.Codec;
using Laeradr.Isa.Model;
using Laeradr.Isa.Validator;
using Laeradr.Peripherals.Bus;
using Laeradr.Peripherals.Display;
using Laeradr.Peripherals.Input;
using Laeradr.Peripherals.Nic;
using Laeradr.Simulator;
using Laeradr.Simulator.Observability;
using Laeradr.Simulator.Tile;
using Verdandi.Compiler;
using Xunit;

namespace Hermjoll.HardwareNetwork.Tests.E2E;

public sealed class HardwareIoEndToEndTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task VerdandiCompile_CodeBundleOverNic_Execute1x1And4x4_RenderToDisplayWithDirtyRect_ExactSha256()
    {
        const string verdandiSource = """
            func MixChannel
                a : i32
                b : i32
            yields i32
                ret (a * 3) + (b * 2)
            end

            func Main yields i32
                let baseVal = MixChannel(a = 25, b = 15)
                ret baseVal + 42
            end
            """;

        // 1. Compile real Verdandi source into a validated .lbc container.
        var compiled = VerdandiCompiler.Compile(verdandiSource, new CompilerOptions(ValidateOutput: true));
        Assert.False(compiled.HasErrors, string.Join(Environment.NewLine, compiled.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));
        Assert.False(compiled.LbcBytes.IsEmpty);
        Assert.NotNull(compiled.Container);

        // 2. Store compiled .lbc as an immutable content-addressed CodeBundle on Node 0.
        using var cluster = new VirtualHardwareCluster(nodeCount: 2);
        var codeBundle = HermjollObject.CreateCodeBundle([], compiled.LbcBytes.Span, lbcFormatVersion: LbcFormat.CurrentVersion);
        cluster[0].Cache.PutLocal(codeBundle);

        await cluster.ConnectAsync(1, 0).ConfigureAwait(true);

        // 3. Fetch & verify CodeBundle by ContentHash across NicEdgeActor -> VirtualSwitchBackend -> NicFlipUnderlay -> TieredCacheEngine.
        var fetchTask = cluster[1].Cache.GetAsync(codeBundle.Hash);
        cluster.DrainCluster(() => fetchTask.IsCompleted);
        var fetched = await fetchTask.WaitAsync(TestTimeout).ConfigureAwait(true);

        Assert.NotNull(fetched);
        Assert.Equal(ObjectKind.CodeBundle, fetched!.Header.Kind);
        Assert.Equal(codeBundle.Hash, fetched.Hash);
        Assert.True(compiled.LbcBytes.Span.SequenceEqual(fetched.Payload.Span));

        // 4. Decode .lbc on Node 1, validate, and execute on BOTH 1x1 and 4x4 ChipSimulator tile grids.
        var decoded = LbcCodec.Decode(fetched.Payload.Span);
        Assert.True(decoded.IsSuccess);
        var validation = IsaValidator.Validate(decoded.Value!);
        Assert.True(validation.IsSuccess);

        var (result1x1, return1x1) = VirtualHardwareNode.ExecuteContainer(decoded.Value!, meshWidth: 1, meshHeight: 1);
        var (result4x4, return4x4) = VirtualHardwareNode.ExecuteContainer(decoded.Value!, meshWidth: 4, meshHeight: 4);

        Assert.True(result1x1.ReachedNormalForm);
        Assert.True(result4x4.ReachedNormalForm);
        Assert.True(return1x1.StructurallyEquals(return4x4));
        Assert.Equal(SimValueKind.I32, return1x1.Kind);
        var computedValue = return1x1.AsI32();
        Assert.Equal(147, computedValue);

        // 5. Render computed RGBA output into Node 1's DisplayEdgeActor via linear BufferCap + PresentBuffer(VSync) + dirty_rect.
        const uint width = 128;
        const uint height = 64;
        var bus = cluster[1].Bus;
        var dispCap = cluster[1].DisplayCap;
        var display = cluster[1].Display;

        var modeResp = bus.Send(
            dispCap,
            DisplayCommandIds.SetMode,
            payload: new SetModeRequest(width, height, 60_000, PixelFormat.Rgba8888Srgb).Encode());
        Assert.True(modeResp.Succeeded);
        var stride = DisplayMode.ComputeAlignedStride(width, PixelFormat.Rgba8888Srgb);

        var allocResp = bus.Send(
            dispCap,
            DisplayCommandIds.AllocFramebuffer,
            payload: new AllocFramebufferRequest(width, height, PixelFormat.Rgba8888Srgb).Encode());
        Assert.True(allocResp.Succeeded);
        Assert.True(BufferCap.TryReadFrom(allocResp.PayloadBytes.Span, out var fbCap));

        // Frame 1: Full-frame fill derived from Verdandi computed result (147).
        var baseR = (byte)computedValue;
        var baseG = (byte)(computedValue ^ 0x55);
        var baseB = (byte)(computedValue / 2);
        const byte baseA = 255;

        var expectedFront = new byte[stride * height];
        FillRectRgba(expectedFront, (int)stride, 0, 0, (int)width, (int)height, baseR, baseG, baseB, baseA);
        Assert.True(bus.Buffers.TryWriteComputeBytes(fbCap, 0, expectedFront, out _));

        var presentFullResp = bus.Send(
            dispCap,
            DisplayCommandIds.PresentBuffer,
            payload: new PresentBufferRequest(
                fbCap,
                width,
                height,
                stride,
                PixelFormat.Rgba8888Srgb,
                PresentMode.VSync,
                HasDirtyRect: false,
                default).Encode());
        Assert.True(presentFullResp.Succeeded);
        Assert.True(bus.Buffers.TryGetOwnership(fbCap, out var ownInFlight) && ownInFlight == BufferOwnership.DeviceOwned);
        Assert.True(display.TryGetPresentPromise(presentFullResp.ScalarResult, out var fullPromise));
        Assert.True(display.TriggerVBlank());
        Assert.True(fullPromise!.IsCompleted && fullPromise.Succeeded);
        Assert.Equal(PresentStatus.Displayed, fullPromise.Value.Status);
        Assert.True(bus.Buffers.TryGetOwnership(fbCap, out var ownReturned) && ownReturned == BufferOwnership.ComputeOwned);

        // Frame 2: Partial dirty_rect update (write sentinel outside dirty_rect to verify strict dirty_rect clipping).
        var dirty = new DirtyRect(X: 16, Y: 12, Width: 32, Height: 20);
        var patchR = (byte)((computedValue + 50) & 0xFF);
        var patchG = (byte)((computedValue + 90) & 0xFF);
        var patchB = (byte)((computedValue + 10) & 0xFF);

        Assert.True(bus.Buffers.TryGetComputeSpan(fbCap, requireWrite: true, out var fbSpan, out _));
        FillRectRgba(fbSpan, (int)stride, 0, 0, 8, 8, 0xFF, 0x00, 0xFF, 0xFF); // Outside dirty_rect: MUST NOT blit!
        FillRectRgba(fbSpan, (int)stride, (int)dirty.X, (int)dirty.Y, (int)dirty.Width, (int)dirty.Height, patchR, patchG, patchB, 255);
        FillRectRgba(expectedFront, (int)stride, (int)dirty.X, (int)dirty.Y, (int)dirty.Width, (int)dirty.Height, patchR, patchG, patchB, 255);

        var presentDirtyResp = bus.Send(
            dispCap,
            DisplayCommandIds.PresentBuffer,
            payload: new PresentBufferRequest(
                fbCap,
                width,
                height,
                stride,
                PixelFormat.Rgba8888Srgb,
                PresentMode.VSync,
                HasDirtyRect: true,
                dirty).Encode());
        Assert.True(presentDirtyResp.Succeeded);
        Assert.True(display.TryGetPresentPromise(presentDirtyResp.ScalarResult, out var dirtyPromise));
        Assert.True(display.TriggerVBlank());
        Assert.True(dirtyPromise!.IsCompleted && dirtyPromise.Succeeded);
        Assert.Equal(PresentStatus.Displayed, dirtyPromise.Value.Status);

        var expectedSha256 = ContentHash.ComputeSha256(expectedFront);
        Assert.Equal(expectedSha256, display.ComputeFrontBufferSha256());
    }

    [Fact]
    public void InteractiveInputAnd6AxisImu_ComputeToDisplay_And_CrossGrid1x1Vs4x4ReplayVerification()
    {
        // Live recording run on 4x4 tile grid.
        var live4x4 = RunInteractiveIoPipeline(meshWidth: 4, meshHeight: 4, replayInput: null, perturbLiveSensors: false);
        Assert.True(live4x4.ReplayLog.MergeChoices.Length > 0);
        Assert.True(live4x4.ReplayLog.IoReplies.Length > 0);

        // Verify Pointer motion-before-button ordering barrier under zero-credit pressure!
        var pointerKinds = live4x4.DeliveredPointerKinds;
        Assert.Equal(
            [InputEventKinds.PointerMotionAbs, InputEventKinds.PointerButton, InputEventKinds.PointerButton],
            pointerKinds);
        Assert.Equal(2U, live4x4.CoalescedMotionCount);

        // Deterministic replay on BOTH 1x1 and 4x4 grids even with perturbed live sensor inputs.
        var replay1x1 = RunInteractiveIoPipeline(meshWidth: 1, meshHeight: 1, replayInput: live4x4.ReplayLog, perturbLiveSensors: true);
        var replay4x4 = RunInteractiveIoPipeline(meshWidth: 4, meshHeight: 4, replayInput: live4x4.ReplayLog, perturbLiveSensors: true);

        Assert.Equal(live4x4.FrontBufferHash, replay1x1.FrontBufferHash);
        Assert.Equal(live4x4.FrontBufferHash, replay4x4.FrontBufferHash);
        Assert.Equal(live4x4.SampledImu, replay1x1.SampledImu);
        Assert.Equal(live4x4.SampledImu, replay4x4.SampledImu);
        Assert.Equal(live4x4.ReplayLog.MergeChoices.Length, replay1x1.ReplayLog.MergeChoices.Length);
        Assert.Equal(live4x4.ReplayLog.IoReplies.Length, replay1x1.ReplayLog.IoReplies.Length);

        for (var i = 0; i < live4x4.ReplayLog.MergeChoices.Length; i++)
        {
            Assert.Equal(live4x4.ReplayLog.MergeChoices[i], replay1x1.ReplayLog.MergeChoices[i]);
            Assert.Equal(live4x4.ReplayLog.MergeChoices[i], replay4x4.ReplayLog.MergeChoices[i]);
        }

        for (var i = 0; i < live4x4.ReplayLog.IoReplies.Length; i++)
        {
            Assert.Equal(live4x4.ReplayLog.IoReplies[i].EdgeTileId, replay1x1.ReplayLog.IoReplies[i].EdgeTileId);
            Assert.Equal(live4x4.ReplayLog.IoReplies[i].RequestSequence, replay1x1.ReplayLog.IoReplies[i].RequestSequence);
            Assert.Equal(live4x4.ReplayLog.IoReplies[i].Succeeded, replay1x1.ReplayLog.IoReplies[i].Succeeded);
            Assert.True(live4x4.ReplayLog.IoReplies[i].PayloadBytes.Span.SequenceEqual(replay1x1.ReplayLog.IoReplies[i].PayloadBytes.Span));
            Assert.True(live4x4.ReplayLog.IoReplies[i].PayloadBytes.Span.SequenceEqual(replay4x4.ReplayLog.IoReplies[i].PayloadBytes.Span));
        }
    }

    [Fact]
    public async Task LiveHotUnplugNic_DeviceDetachedAndCleanBufferReclamation_And_CapabilityConfinementNegativeControls()
    {
        // Part 1: Attenuated Read-only NicCap blocked from transmitting + Live Hot-Unplug mid-session.
        using (var cluster = new VirtualHardwareCluster(nodeCount: 2))
        {
            var node0 = cluster[0];
            var node1 = cluster[1];
            await cluster.ConnectAsync(0, 1).ConfigureAwait(true);

            // Attenuate NicCap to Read-only (no Write/Admin) -> GetNicInfo succeeds, Transmit & Configure fail closed!
            var readOnlyNicCap = node0.NicCap.Attenuate(CapPermissions.Send | CapPermissions.Read);
            Assert.True(node0.Bus.Send(readOnlyNicCap, NicCommandIds.GetNicInfo).Succeeded);

            var scratchAlloc = node0.Bus.Send(node0.NicCap, NicCommandIds.AllocPacketBuffer, argument: 1536);
            Assert.True(scratchAlloc.Succeeded);
            Assert.True(BufferCap.TryReadFrom(scratchAlloc.PayloadBytes.Span, out var txCap));

            var txDenied = node0.Bus.Send(
                readOnlyNicCap,
                NicCommandIds.TransmitBuffer,
                payload: new TransmitBufferRequest(txCap, new TxMeta(node1.HwAddr, NicProtocolTags.Flip, 0, 64)).Encode());
            Assert.False(txDenied.Succeeded);
            Assert.Equal(HardwareErrorCodes.PermissionDenied, txDenied.ErrorCode);

            var inlinePayload = new byte[TxMeta.ByteSize + 8];
            new TxMeta(node1.HwAddr, NicProtocolTags.Flip, 0, 8).WriteTo(inlinePayload);
            var inlineDenied = node0.Bus.Send(readOnlyNicCap, NicCommandIds.TransmitInline, payload: inlinePayload);
            Assert.False(inlineDenied.Succeeded);
            Assert.Equal(HardwareErrorCodes.PermissionDenied, inlineDenied.ErrorCode);

            var cfgDenied = node0.Bus.Send(readOnlyNicCap, NicCommandIds.ConfigureNic, payload: new NicConfig(2048, NicConfig.KeepPromiscuous, 0).Encode());
            Assert.False(cfgDenied.Succeeded);
            Assert.Equal(HardwareErrorCodes.PermissionDenied, cfgDenied.ErrorCode);

            // Subscribe supervisor to DeviceDirectory for hot-unplug event verification.
            const uint supervisorActorId = 75_000;
            var supCap = node0.Bus.RegisterSink(supervisorActorId);
            var subDir = node0.Bus.Send(
                node0.Bus.RootDirectoryCap,
                PeripheralCommandIds.Subscribe,
                PeripheralBus.PackSubscribeArg(DeviceDirectoryStreamMask.All, 32),
                supCap.ToBytes());
            Assert.True(subDir.Succeeded);
            Assert.True(node0.Bus.Buffers.GetDeviceAllocatedBytes(node0.Nic.ActorId) > 0);

            // Hot-unplug NIC mid-session!
            Assert.True(node0.DetachNic());

            // 1. DeviceDirectory pushed DeviceDetached event.
            var dirEvents = node0.Bus.DrainSinkEvents(supervisorActorId);
            Assert.Contains(dirEvents, e => e.EventTag == DeviceDirectoryEventTag.DeviceDetached);
            var detachedEvt = DeviceDetachedEvent.Decode(dirEvents.First(static e => e.EventTag == DeviceDirectoryEventTag.DeviceDetached).Payload.Span);
            Assert.Equal(node0.NicDeviceId, detachedEvt.DeviceId);
            Assert.Equal(node0.Nic.ActorId, detachedEvt.ActorId);

            // 2. Subsequent operations on NicCap fail closed with ERR(DeviceDisconnected).
            var postDetachInfo = node0.Bus.Send(node0.NicCap, NicCommandIds.GetNicInfo);
            Assert.False(postDetachInfo.Succeeded);
            Assert.Equal(HardwareErrorCodes.DeviceDisconnected, postDetachInfo.ErrorCode);

            node0.Underlay.Send(node1.L2Endpoint, "after-unplug"u8);
            Assert.Equal(HardwareErrorCodes.DeviceDisconnected, node0.Underlay.LastTxErrorCode);
            Assert.True(node0.Underlay.TxFramesFailed > 0);

            // 3. Clean BufferCap reclamation: zero allocated bytes remain for NIC, and stale txCap fails with ERR(Revoked).
            Assert.Equal(0UL, node0.Bus.Buffers.GetDeviceAllocatedBytes(node0.Nic.ActorId));
            Assert.False(node0.Bus.Buffers.TryGetComputeSpan(txCap, requireWrite: false, out _, out var bufErr));
            Assert.Equal(HardwareErrorCodes.Revoked, bufErr);
        }

        // Part 2: Tampered block payload rejection (BlockSackStatus.HashMismatch never pollutes TieredCacheEngine).
        var honestBlock = HermjollObject.CreateRawLeaf(new byte[8192]);
        var corruptPayload = new byte[8192];
        corruptPayload[123] = 0xAA;
        var corruptBlock = HermjollObject.CreateRawLeaf(corruptPayload);
        Assert.NotEqual(honestBlock.Hash, corruptBlock.Hash);

        var maliciousStore = new MismatchedBlockContentStore(honestBlock.Hash, corruptBlock);
        using (var cluster = new VirtualHardwareCluster(
            nodeCount: 2,
            customStoreFactory: idx => idx == 0 ? maliciousStore : null))
        {
            await cluster.ConnectAsync(1, 0).ConfigureAwait(true);

            var fetchTask = cluster[1].Cache.GetAsync(honestBlock.Hash);
            cluster.DrainCluster(() => fetchTask.IsCompleted);
            var result = await fetchTask.WaitAsync(TestTimeout).ConfigureAwait(true);

            Assert.Null(result);
            Assert.True(cluster[1].FlipNode.HashMismatchSacksSent >= 1, "Receiver must emit BlockSackStatus.HashMismatch.");
            Assert.True(cluster[0].FlipNode.HashMismatchSacksReceived >= 1, "Sender must observe BlockSackStatus.HashMismatch.");
            Assert.False(cluster[1].Cache.T1Cache.Contains(honestBlock.Hash));
            Assert.False(cluster[1].Cache.T1Cache.Contains(corruptBlock.Hash));
            Assert.False(cluster[1].Store.Contains(honestBlock.Hash));
            Assert.False(cluster[1].Store.Contains(corruptBlock.Hash));
        }

        // Part 3: Wire-level AEAD bit-flip tampering over NIC backend -> dropped with DroppedAuthPackets > 0!
        var tamperBackend = new WireBitFlipBackend(new VirtualSwitchBackend());
        var wireClock = new VirtualNetworkClock();
        var wireRng = new DeterministicNetworkRng(0xBADC0FFEUL);
        using (var server = new VirtualHardwareNode(new VirtualHardwareNodeOptions(
            HwAddr: 0x0000_0000_0003_0001UL,
            LinkBackend: tamperBackend,
            NetworkClock: wireClock,
            NetworkRng: wireRng,
            Name: "AuthServer")))
        using (var client = new VirtualHardwareNode(new VirtualHardwareNodeOptions(
            HwAddr: 0x0000_0000_0003_0002UL,
            LinkBackend: tamperBackend,
            NetworkClock: wireClock,
            NetworkRng: wireRng,
            Name: "AuthClient")))
        {
            var block = HermjollObject.CreateRawLeaf("wire-auth-protected"u8);
            server.Cache.PutLocal(block);

            var connTask = client.FlipNode.ConnectAsync(server.L2Endpoint);
            await connTask.WaitAsync(TestTimeout).ConfigureAwait(true);

            // Corrupt 1 bit on the next encrypted SessionData packet sent from server -> client!
            tamperBackend.FlipNextSessionDataFrom(server.HwAddr);

            var fetchTask = client.Cache.GetAsync(block.Hash);
            for (var i = 0; i < 60 && !fetchTask.IsCompleted; i++)
            {
                wireClock.AdvanceMilliseconds(50);
                client.FlipNode.Tick();
                server.FlipNode.Tick();
            }

            // Corrupted frame dropped by AEAD without polluting cache; RTO retry delivers genuine verified block!
            var verified = await fetchTask.WaitAsync(TestTimeout).ConfigureAwait(true);
            Assert.NotNull(verified);
            Assert.Equal(block.Hash, verified!.Hash);
            Assert.True(client.FlipNode.DroppedAuthPackets >= 1);
        }
    }

    [Fact]
    public async Task TransparentCausalActorMigration_AcrossSimulatedNics_ZeroLossOrReordering()
    {
        using var cluster = new VirtualHardwareCluster(nodeCount: 3);

        // Pre-connect Node 2 (sender C) to Node 0 (A) and Node 1 (B).
        await cluster.ConnectAsync(2, 0).ConfigureAwait(true);
        await cluster.ConnectAsync(2, 1).ConfigureAwait(true);

        var actorKey = SigningKeyPair.Generate(SigAlg.Ed25519);
        var senderKey = SigningKeyPair.Generate(SigAlg.Ed25519);
        var senderAddr = FlipAddr.Derive(senderKey.Algorithm, senderKey.PublicKey.Span);

        var delivered = new List<string>();
        var actorAddr = cluster[0].FlipNode.RegisterActor(
            actorKey,
            routeEpoch: 1,
            m => delivered.Add($"A:{m.CausalSeq}:{Encoding.UTF8.GetString(m.Payload.Span)}"));

        // Node C discovers migratory actor via L2 broadcast LOCATE / HEREIS over NicEdgeActor.
        var locTask = cluster[2].FlipNode.LocateActorAsync(actorAddr);
        cluster.DrainCluster(() => locTask.IsCompleted);
        var proofA = await locTask.WaitAsync(TestTimeout).ConfigureAwait(true);
        Assert.Equal(cluster[0].FlipNode.NodeId, proofA.HostNodeId);

        // Stream causal messages 1..5 while actor resides on Node A.
        var batchA = new Task<bool>[5];
        for (var i = 0; i < 5; i++)
        {
            var text = $"msg-{i + 1}";
            batchA[i] = cluster[2].FlipNode.SendActorMessageAsync(actorAddr, senderAddr, Encoding.UTF8.GetBytes(text));
        }

        cluster.DrainCluster(() => batchA.All(static t => t.IsCompleted));
        Assert.All(await Task.WhenAll(batchA).WaitAsync(TestTimeout).ConfigureAwait(true), Assert.True);

        // Migrate actor (linear endpoint key + causal watermarks + routeEpoch = 2) from Node A -> Node B!
        var watermarks = cluster[0].FlipNode.UnregisterActor(actorAddr, migratedToHost: cluster[1].FlipNode.NodeId, newRouteEpoch: 2);
        cluster[1].FlipNode.RegisterActor(
            actorKey,
            routeEpoch: 2,
            m => delivered.Add($"B:{m.CausalSeq}:{Encoding.UTF8.GetString(m.Payload.Span)}"),
            watermarks);

        // Node C continues streaming messages 6..12 with stale route to A -> ActorNotHere -> LOCATE -> HEREIS -> Node B!
        var batchB = new Task<bool>[7];
        for (var i = 0; i < 7; i++)
        {
            var text = $"msg-{i + 6}";
            batchB[i] = cluster[2].FlipNode.SendActorMessageAsync(actorAddr, senderAddr, Encoding.UTF8.GetBytes(text));
        }

        cluster.DrainCluster(() => batchB.All(static t => t.IsCompleted), maxSteps: 200, stepMs: 30);
        Assert.All(await Task.WhenAll(batchB).WaitAsync(TestTimeout).ConfigureAwait(true), Assert.True);

        Assert.True(cluster[2].FlipNode.RouteTable.TryLookup(actorAddr, cluster.Clock.NowTicks, out var updatedRoute));
        Assert.Equal(cluster[1].FlipNode.NodeId, updatedRoute.HostNodeId);
        Assert.Equal(2UL, updatedRoute.RouteEpoch);

        var expected = Enumerable.Range(1, 5)
            .Select(static i => string.Create(CultureInfo.InvariantCulture, $"A:{i}:msg-{i}"))
            .Concat(Enumerable.Range(6, 7).Select(static i => string.Create(CultureInfo.InvariantCulture, $"B:{i}:msg-{i}")))
            .ToArray();
        Assert.Equal(expected, delivered);

        for (var i = 0; i < cluster.Nodes.Count; i++)
        {
            Assert.Equal(0UL, cluster[i].Nic.StatsSnapshot.RxDroppedNoCredit);
            Assert.Equal(0UL, cluster[i].Nic.StatsSnapshot.RxDroppedNoBuffer);
        }
    }

    private sealed record InteractivePipelineRun(
        ReplayLog ReplayLog,
        ContentHash FrontBufferHash,
        IReadOnlyList<ushort> DeliveredPointerKinds,
        uint CoalescedMotionCount,
        ImuSample SampledImu);

    private static InteractivePipelineRun RunInteractiveIoPipeline(
        int meshWidth,
        int meshHeight,
        ReplayLog? replayInput,
        bool perturbLiveSensors)
    {
        var vswitch = new VirtualSwitchBackend();
        using var node = new VirtualHardwareNode(new VirtualHardwareNodeOptions(
            HwAddr: 0x0000_5555_0000_0001UL,
            LinkBackend: vswitch,
            MeshWidth: meshWidth,
            MeshHeight: meshHeight,
            ReplayInput: replayInput,
            Name: $"Replay{meshWidth}x{meshHeight}"));

        var bus = node.Bus;
        const uint kbdSinkId = 71_001;
        const uint ptrSinkId = 71_002;
        const uint imuSinkId = 71_003;
        var kbdSink = bus.RegisterSink(kbdSinkId);
        var ptrSink = bus.RegisterSink(ptrSinkId);
        var imuSink = bus.RegisterSink(imuSinkId);

        Assert.True(bus.Send(node.KeyboardCap, PeripheralCommandIds.Subscribe, PeripheralBus.PackSubscribeArg(KeyboardStreamMask.KeyEvents, 32), kbdSink.ToBytes()).Succeeded);
        // Subscribe pointer with 0 credits first to exercise motion coalescing + strict motion-before-button barrier!
        Assert.True(bus.Send(node.PointerCap, PeripheralCommandIds.Subscribe, PeripheralBus.PackSubscribeArg(PointerStreamMask.All, 0), ptrSink.ToBytes()).Succeeded);
        Assert.True(bus.Send(node.ImuCap, PeripheralCommandIds.Subscribe, PeripheralBus.PackSubscribeArg(ImuStreamMask.Samples, 32), imuSink.ToBytes()).Succeeded);
        Assert.True(bus.Send(node.ImuCap, InputCommandIds.ConfigureImu, payload: new ImuConfig(SampleRateHz: 200, AccelRangeG: 8, GyroRangeDps: 1000).Encode()).Succeeded);

        // 1. Feed Keyboard HID events.
        bus.Clock.Advance(5);
        node.Keyboard.InjectKeyEvent(hidUsage: 0x04, KeyAction.Down, KeyModifiers.LShift, utf8Codepoint: 'A');
        bus.Clock.Advance(5);
        node.Keyboard.InjectKeyEvent(hidUsage: 0x04, KeyAction.Up, KeyModifiers.None, utf8Codepoint: 0);

        // 2. Feed Pointer motion + click while credits == 0, then grant credits to verify barrier.
        bus.Clock.Advance(5);
        node.Pointer.InjectMotionAbs(10, 20);
        node.Pointer.InjectMotionAbs(30, 40);
        node.Pointer.InjectMotionAbs(50, 60);
        node.Pointer.InjectButton(buttonId: 0, isDown: true);
        node.Pointer.InjectButton(buttonId: 0, isDown: false);
        Assert.True(bus.Send(node.PointerCap, PeripheralCommandIds.GrantCredits, PeripheralBus.PackSubscribeArg(PointerStreamMask.All, 16)).Succeeded);

        // 3. Feed 6-axis IMU reading (intentionally perturbed on replay runs to prove ReplayPlayer determinism!).
        bus.Clock.Advance(5);
        if (perturbLiveSensors)
        {
            node.Imu.SetSensorState(1.23f, 4.56f, 7.89f, -2.0f, 3.0f, -4.0f);
        }
        else
        {
            var (ax, ay, az) = ImuEdgeActor.ComputeGravityFromEulerDegrees(pitchDeg: 30f, rollDeg: -15f);
            node.Imu.SetSensorState(ax, ay, az, gx: 0.25f, gy: -0.50f, gz: 1.00f);
        }

        Assert.True(node.Imu.TickSample());
        var sampleResp = bus.Send(node.ImuCap, InputCommandIds.SampleNow);
        Assert.True(sampleResp.Succeeded);
        var sampledImu = ImuSample.Decode(sampleResp.PayloadBytes.Span);

        // Drain all pushed events and verify decoded payloads.
        var kbdEvents = bus.DrainSinkEvents(kbdSinkId);
        var ptrEvents = bus.DrainSinkEvents(ptrSinkId);
        var imuEvents = bus.DrainSinkEvents(imuSinkId);
        Assert.Equal(2, kbdEvents.Count);
        Assert.Equal(3, ptrEvents.Count);
        Assert.Single(imuEvents);

        var keyDown = KeyEvent.Decode(kbdEvents[0].Payload.Span);
        var ptrKinds = ptrEvents.Select(static e => e.EventTag).ToArray();
        var motionEvt = PointerMotionAbsEvent.Decode(ptrEvents[0].Payload.Span);
        var imuEvt = ImuSampleEvent.Decode(imuEvents[0].Payload.Span);

        // 4. Render computed RGBA output derived from Keyboard + Pointer + 6-Axis IMU into DisplayEdgeActor.
        const uint width = 64;
        const uint height = 64;
        Assert.True(bus.Send(node.DisplayCap, DisplayCommandIds.SetMode, payload: new SetModeRequest(width, height, 60_000, PixelFormat.Rgba8888Srgb).Encode()).Succeeded);
        var stride = DisplayMode.ComputeAlignedStride(width, PixelFormat.Rgba8888Srgb);
        var fbAlloc = bus.Send(node.DisplayCap, DisplayCommandIds.AllocFramebuffer, payload: new AllocFramebufferRequest(width, height, PixelFormat.Rgba8888Srgb).Encode());
        Assert.True(fbAlloc.Succeeded);
        Assert.True(BufferCap.TryReadFrom(fbAlloc.PayloadBytes.Span, out var fbCap));

        var r = (byte)((keyDown.Utf8Codepoint + motionEvt.X) & 0xFF);
        var g = (byte)((motionEvt.Y + (uint)Math.Abs((int)(imuEvt.Ay * 10f))) & 0xFF);
        var b = (byte)((uint)Math.Abs((int)(sampledImu.Gz * 100f)) & 0xFF);

        Assert.True(bus.Buffers.TryGetComputeSpan(fbCap, requireWrite: true, out var span, out _));
        FillRectRgba(span, (int)stride, 0, 0, (int)width, (int)height, r, g, b, 255);

        Assert.True(bus.Send(
            node.DisplayCap,
            DisplayCommandIds.PresentBuffer,
            payload: new PresentBufferRequest(
                fbCap,
                width,
                height,
                stride,
                PixelFormat.Rgba8888Srgb,
                PresentMode.VSync,
                HasDirtyRect: false,
                default).Encode()).Succeeded);
        Assert.True(node.Display.TriggerVBlank());

        return new InteractivePipelineRun(
            bus.ExportReplayLog(),
            node.Display.ComputeFrontBufferSha256(),
            ptrKinds,
            motionEvt.CoalescedCount,
            sampledImu);
    }

    private static void FillRectRgba(
        Span<byte> buffer,
        int stride,
        int x,
        int y,
        int width,
        int height,
        byte r,
        byte g,
        byte b,
        byte a)
    {
        for (var row = y; row < y + height; row++)
        {
            var rowStart = (row * stride) + (x * 4);
            for (var col = 0; col < width; col++)
            {
                var p = rowStart + (col * 4);
                buffer[p] = r;
                buffer[p + 1] = g;
                buffer[p + 2] = b;
                buffer[p + 3] = a;
            }
        }
    }

    /// <summary>
    /// Malicious test store that returns a different object when asked for <see cref="_targetHash"/>,
    /// triggering <see cref="BlockSackStatus.HashMismatch"/> at the receiver.
    /// </summary>
    private sealed class MismatchedBlockContentStore : IContentStore
    {
        private readonly ContentHash _targetHash;
        private readonly HermjollObject _corruptObject;
        private readonly InMemoryContentStore _inner = new();

        public MismatchedBlockContentStore(ContentHash targetHash, HermjollObject corruptObject)
        {
            _targetHash = targetHash;
            _corruptObject = corruptObject;
        }

        public int Count => _inner.Count + 1;

        public long TotalBytes => _inner.TotalBytes + _corruptObject.EnvelopeByteLength;

        public bool Contains(ContentHash hash) => hash == _targetHash || _inner.Contains(hash);

        public ContentHash Put(HermjollObject obj) => _inner.Put(obj);

        public ContentHash PutVerified(ReadOnlySpan<byte> rawEnvelope, ContentHash? expectedHash = null) =>
            _inner.PutVerified(rawEnvelope, expectedHash);

        public bool TryGet(ContentHash hash, [NotNullWhen(true)] out HermjollObject? obj)
        {
            if (hash == _targetHash)
            {
                obj = _corruptObject;
                return true;
            }

            return _inner.TryGet(hash, out obj);
        }

        public HermjollObject GetRequired(ContentHash hash) =>
            TryGet(hash, out var obj) ? obj : throw new StoreException(StoreErrorCode.NotFound, $"Missing {hash}");

        public bool Remove(ContentHash hash) => _inner.Remove(hash);

        public IReadOnlyCollection<ContentHash> EnumerateHashes() => [.. _inner.EnumerateHashes(), _targetHash];
    }

    /// <summary>
    /// Wraps <see cref="VirtualSwitchBackend"/> to inject a single deterministic 1-bit wire flip
    /// on an encrypted FLIP <see cref="PacketKind.SessionData"/> frame.
    /// </summary>
    private sealed class WireBitFlipBackend : INicLinkBackend
    {
        private readonly VirtualSwitchBackend _inner;
        private ulong? _flipNextFromAddr;

        public WireBitFlipBackend(VirtualSwitchBackend inner)
        {
            _inner = inner;
        }

        public bool IsLinkUp => _inner.IsLinkUp;

        public uint LinkSpeedMbps => _inner.LinkSpeedMbps;

        public void FlipNextSessionDataFrom(ulong srcAddr) => _flipNextFromAddr = srcAddr;

        public void AttachEndpoint(ulong hwAddr, ushort edgeTileId, Action<NicFrameHeader, ReadOnlyMemory<byte>> onReceiveFrame) =>
            _inner.AttachEndpoint(hwAddr, edgeTileId, onReceiveFrame);

        public void DetachEndpoint(ulong hwAddr) => _inner.DetachEndpoint(hwAddr);

        public TxStatus Transmit(NicFrameHeader header, ReadOnlySpan<byte> payload, ulong txSequence)
        {
            if (_flipNextFromAddr.HasValue
                && header.SrcAddr == _flipNextFromAddr.Value
                && payload.Length > FlipWireHeader.ByteLength
                && FlipWireCodec.TryDecodeHeader(payload, out var flipHdr)
                && flipHdr.Kind == PacketKind.SessionData)
            {
                _flipNextFromAddr = null;
                var corrupted = payload.ToArray();
                corrupted[FlipWireHeader.ByteLength] ^= 0x01;
                return _inner.Transmit(header, corrupted, txSequence);
            }

            return _inner.Transmit(header, payload, txSequence);
        }
    }
}
