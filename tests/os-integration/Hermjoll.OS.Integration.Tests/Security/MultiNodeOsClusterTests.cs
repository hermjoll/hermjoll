using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using Hermjoll.Network.CacheEngine.Cache;
using Hermjoll.Network.CacheEngine.Store;
using Hermjoll.Network.CacheEngine.Transport;
using Hermjoll.OS.Integration.Tests.Cluster;
using Hermjoll.OS.Microkernel.Boot;
using Hermjoll.OS.Microkernel.Capabilities;
using Hermjoll.OS.Microkernel.Isolation;
using Hermjoll.OS.Persistence.Checkpoints;
using Hermjoll.OS.Persistence.ChipMem;
using Laeradr.Isa.Model;
using Laeradr.Peripherals.Audio.Core;
using Laeradr.Peripherals.Audio.Mixer;
using Laeradr.Peripherals.Bus;
using Laeradr.Peripherals.Display;
using Laeradr.Simulator.Memory;
using Laeradr.Simulator.Tile;
using Xunit;

namespace Hermjoll.OS.Integration.Tests.Security;

public sealed class MultiNodeOsClusterTests
{
    private const string VerdandiFibonacciProgram = """
        func Fib
            n : i32
        yields i32
            if n <= 1 then
                ret n
            else
                ret Fib(n = n - 1) + Fib(n = n - 2)
            end
        end

        func Main yields i32
            ret Fib(n = 10)
        end
        """;

    private const string VerdandiArithmeticProgram = """
        func Compute
            a : i32
            b : i32
        yields i32
            let sum : i32 = a + b
            ret (sum * 3) - 7
        end

        func Main yields i32
            ret Compute(a = 11, b = 13)
        end
        """;

    internal static RegionImage CreateTestRegionImage(byte regionId, int seed, int slotCount = 8)
    {
        var slots = new NodeSlot[slotCount];
        var raw = MemoryMarshal.AsBytes(slots.AsSpan());
        for (var i = 0; i < slotCount; i++)
        {
            var off = i * NodeSlot.ByteSize;
            raw[off] = (byte)NodeKind.ImmI32;
            raw[off + 1] = (byte)(regionId << 2);
            BinaryPrimitives.WriteUInt16LittleEndian(raw.Slice(off + 2, 2), (ushort)(i + 1));
            BinaryPrimitives.WriteUInt32LittleEndian(raw.Slice(off + 4, 4), PortValue.UnwiredRaw);
            BinaryPrimitives.WriteUInt64LittleEndian(raw.Slice(off + 8, 8), (ulong)((seed * 97) + i));
        }

        return new RegionImage(
            regionId,
            sourceTileId: 0,
            MemoryTier.TileSram,
            PlacementHint.None,
            baseSlotOffset: 0,
            slots,
            [],
            [],
            interactions: (ulong)seed,
            residencySteps: 16,
            spillCount: 0);
    }

    internal static (AudioNodeInfo OutputBus, AudioNodeInfo InputA, AudioNodeInfo InputB, AudioNodeInfo TapNode, AudioInputCap CapA, AudioInputCap CapB, AudioTapCap TapCap)
        SetupMultiStreamAudioGraph(VirtualOsNode node)
    {
        var adminCap = node.EnsureAudioDspAdminCap();

        var outResp = node.Bus.Send(
            adminCap,
            AudioDspCommand.CreateNode,
            payload: new CreateNodeRequest(
                AudioNodeKind.OutputBus,
                ChannelCount: 2,
                SampleFormat.Float32Planar,
                EndpointOrTargetId: VirtualAudioClockBackend.DefaultOutputEndpointId).Encode());
        Assert.True(outResp.Succeeded);
        Assert.True(AudioNodeInfo.TryDecode(outResp.PayloadBytes.Span, out var outInfo));

        var inAResp = node.Bus.Send(
            adminCap,
            AudioDspCommand.CreateNode,
            payload: new CreateNodeRequest(AudioNodeKind.InputStream, ChannelCount: 2, SampleFormat.Float32Planar).Encode());
        Assert.True(inAResp.Succeeded);
        Assert.True(AudioNodeInfo.TryDecode(inAResp.PayloadBytes.Span, out var inAInfo));

        var inBResp = node.Bus.Send(
            adminCap,
            AudioDspCommand.CreateNode,
            payload: new CreateNodeRequest(AudioNodeKind.InputStream, ChannelCount: 2, SampleFormat.Float32Planar).Encode());
        Assert.True(inBResp.Succeeded);
        Assert.True(AudioNodeInfo.TryDecode(inBResp.PayloadBytes.Span, out var inBInfo));

        var tapResp = node.Bus.Send(
            adminCap,
            AudioDspCommand.CreateNode,
            payload: new CreateNodeRequest(
                AudioNodeKind.TapNode,
                ChannelCount: 2,
                SampleFormat.Float32Planar,
                EndpointOrTargetId: outInfo.NodeId,
                TapPoint: TapPoint.PostLimiter).Encode());
        Assert.True(tapResp.Succeeded);
        Assert.True(AudioNodeInfo.TryDecode(tapResp.PayloadBytes.Span, out var tapInfo));

        Assert.True(node.Bus.Send(
            adminCap,
            AudioDspCommand.SetRoute,
            payload: new SetRouteRequest(inAInfo.NodeId, outInfo.NodeId, GainLinear: 0.5f, Pan: -0.25f, RampFrames: 0).Encode()).Succeeded);
        Assert.True(node.Bus.Send(
            adminCap,
            AudioDspCommand.SetRoute,
            payload: new SetRouteRequest(inBInfo.NodeId, outInfo.NodeId, GainLinear: 0.5f, Pan: 0.25f, RampFrames: 0).Encode()).Succeeded);

        var capA = new AudioInputCap(node.Bus, node.AudioDsp, adminCap, inAInfo.NodeId, inAInfo.Generation);
        var capB = new AudioInputCap(node.Bus, node.AudioDsp, adminCap, inBInfo.NodeId, inBInfo.Generation);
        var tapCap = new AudioTapCap(node.Bus, node.AudioDsp, adminCap, tapInfo.NodeId, tapInfo.Generation, allowRawBuffers: true);

        return (outInfo, inAInfo, inBInfo, tapInfo, capA, capB, tapCap);
    }

    internal static void FillPlanarSine(PeripheralBus bus, BufferCap buffer, int channels, int frames, float frequencyHz, float amplitude)
    {
        Assert.True(AudioSampleConverter.TryComputeBufferLayout((uint)frames, (ushort)channels, SampleFormat.Float32Planar, out var strideUlong, out _));
        var strideBytes = (int)strideUlong;
        var totalBytes = strideBytes * channels;
        var raw = new byte[totalBytes];
        for (var f = 0; f < frames; f++)
        {
            var sample = MathF.Sin(2.0f * MathF.PI * frequencyHz * f / AudioDspConstants.DefaultSampleRateHz) * amplitude;
            for (var ch = 0; ch < channels; ch++)
            {
                BinaryPrimitives.WriteSingleLittleEndian(raw.AsSpan((ch * strideBytes) + (f * 4), 4), sample);
            }
        }

        Assert.True(bus.Buffers.TryWriteComputeBytes(buffer, offset: 0, raw, out _));
    }

    [Fact]
    public async Task ThreeNode_VerifiedBoot_ClaimsAllPeripheralsIncludingAudioDsp_AndConnectsOverFlip()
    {
        using var cluster = new VirtualOsCluster(nodeCount: 3);

        for (var i = 0; i < cluster.Nodes.Count; i++)
        {
            var node = cluster[i];

            // Verify DeviceDirectory discovered & KernelBoot claimed Display, Input/IMU, NIC, and AudioDsp (0x0007)!
            var devices = node.Boot.HardwareManifest.Devices;
            Assert.Contains(devices, static d => d.DeviceKind == DeviceKind.Display);
            Assert.Contains(devices, static d => d.DeviceKind == DeviceKind.NetworkInterface);
            Assert.Contains(devices, static d => d.DeviceKind == DeviceKind.AudioDsp && (ushort)d.DeviceKind == 0x0007);
            Assert.Equal(3, devices.Count(static d => d.DeviceKind == DeviceKind.InputAndSensors));

            // All 6 core Stage-2 services booted with zero Admin and zero DeviceDirectory ambient authority.
            Assert.Equal(6, node.Boot.Services.Count);
            foreach (var (svcName, inv) in node.InitialBootServiceInventories)
            {
                Assert.NotEmpty(inv);
                foreach (var desc in inv)
                {
                    Assert.Equal(CapPermissions.None, desc.EffectivePerms & CapPermissions.Admin);
                    Assert.NotEqual("DeviceDirectory", desc.DisplayLabel);
                }

                if (svcName == KernelBoot.AudioServiceName)
                {
                    Assert.Contains(inv, static d => d.DisplayLabel == "AudioDsp");
                }
                else if (svcName == KernelBoot.FlipRouterServiceName)
                {
                    Assert.Contains(inv, static d => d.DisplayLabel == "NIC");
                }
                else if (svcName == KernelBoot.WorkspaceCompositorServiceName)
                {
                    Assert.Contains(inv, static d => d.ResourceKind == OsResourceKind.DisplaySurface);
                    Assert.Contains(inv, static d => d.DisplayLabel == "Keyboard");
                    Assert.Contains(inv, static d => d.DisplayLabel == "Pointer");
                    Assert.Contains(inv, static d => d.DisplayLabel == "IMU");
                }
            }
        }

        // Full 3-node FLIP handshake mesh over real VirtualSwitchBackend + NicEdgeActor + BufferCap pools!
        var sessions = await cluster.ConnectFullMeshAsync();
        for (var i = 0; i < 3; i++)
        {
            for (var j = 0; j < 3; j++)
            {
                if (i == j)
                {
                    continue;
                }

                Assert.NotNull(sessions[i][j]);
                var pingTask = cluster[i].FlipNode.PingAsync(sessions[i][j]);
                var rtt = await cluster.RunWithDrainAsync(pingTask);
                Assert.True(rtt >= 0);
            }
        }

        Assert.All(cluster.Nodes, static n => Assert.True(n.Underlay.TxFramesSent > 0 && n.Underlay.RxFramesDelivered > 0));
    }

    [Fact]
    public void CompiledVerdandiCompartments_ExecuteWithIpc_DisplayPresent_AndMultiStreamAudioTap()
    {
        using var cluster = new VirtualOsCluster(nodeCount: 2);
        var node = cluster[0];

        // 1. Compile and execute two real Verdandi .vrd -> .lbc programs inside isolated HermjollOS compartments.
        var (fibHash, fibEntry, _) = node.CompileAndStoreVerdandi(VerdandiFibonacciProgram);
        var (arithHash, arithEntry, _) = node.CompileAndStoreVerdandi(VerdandiArithmeticProgram);

        var budgetA = new BudgetSlice(20_000, 4_096, 256 * 1024, 4, 32, PriorityClass.Interactive, TilePlacement.AutoSpread);
        var budgetB = new BudgetSlice(20_000, 4_096, 256 * 1024, 4, 32, PriorityClass.RealtimeUi, TilePlacement.AutoSpread);

        var spawnA = node.Microkernel.SpawnCompartment(new SpawnRequest(
            CompartmentManager.RootCompartmentId,
            fibHash,
            fibEntry,
            budgetA,
            RestartPolicy.OneForOne,
            [],
            "VerdandiFibApp"));
        var spawnB = node.Microkernel.SpawnCompartment(new SpawnRequest(
            CompartmentManager.RootCompartmentId,
            arithHash,
            arithEntry,
            budgetB,
            RestartPolicy.OneForOne,
            [],
            "VerdandiArithApp"));

        Assert.True(spawnA.Succeeded);
        Assert.True(spawnB.Succeeded);
        Assert.True(node.Microkernel.TryGetCompartment(spawnA.Value!.CompartmentId, out var compA));
        Assert.True(node.Microkernel.TryGetCompartment(spawnB.Value!.CompartmentId, out var compB));

        // Drive hierarchical scheduler until both compiled Verdandi programs reach normal form.
        for (var epoch = 0; epoch < 32 && (compA!.HasRunnableWork || compB!.HasRunnableWork); epoch++)
        {
            node.Microkernel.RunSchedulingEpoch();
        }

        Assert.Equal(55, compA!.LastNormalForm!.AsI32());       // Fib(10) == 55
        Assert.Equal(65, compB!.LastNormalForm!.AsI32());       // (11 + 13) * 3 - 7 == 65

        // 2. Inter-compartment IPC mailbox message exchange between A and B.
        var ipcPayload = Encoding.UTF8.GetBytes($"fib={compA.LastNormalForm.AsI32()}");
        Assert.True(node.Microkernel.SendMessage(compB.Id, compA.Id, opcode: 0x1001, ipcPayload).Succeeded);
        Assert.True(node.Microkernel.TryDequeueMessage(compB.Id, out var deliveredIpc));
        Assert.Equal(compA.Id, deliveredIpc.SenderCompartmentId);
        Assert.Equal("fib=55", Encoding.UTF8.GetString(deliveredIpc.Payload.Span));

        // 3. Display framebuffer allocation, write, present, and VBlank verification.
        var dispCap = node.EnsureDisplayAdminCap();
        const uint width = 64;
        const uint height = 64;
        Assert.True(node.Bus.Send(dispCap, DisplayCommandIds.SetMode, payload: new SetModeRequest(width, height, 60_000, PixelFormat.Rgba8888Srgb).Encode()).Succeeded);
        var stride = DisplayMode.ComputeAlignedStride(width, PixelFormat.Rgba8888Srgb);
        var allocFb = node.Bus.Send(dispCap, DisplayCommandIds.AllocFramebuffer, payload: new AllocFramebufferRequest(width, height, PixelFormat.Rgba8888Srgb).Encode());
        Assert.True(allocFb.Succeeded);
        Assert.True(BufferCap.TryReadFrom(allocFb.PayloadBytes.Span, out var fbCap));
        Assert.True(node.Bus.Buffers.TryGetComputeSpan(fbCap, requireWrite: true, out var fbSpan, out _));
        fbSpan[0] = 0x55;
        fbSpan[1] = 0xAA;
        fbSpan[2] = 0x33;
        fbSpan[3] = 0xFF;

        var presentReq = new PresentBufferRequest(fbCap, width, height, stride, PixelFormat.Rgba8888Srgb, PresentMode.VSync, HasDirtyRect: false, default).Encode();
        Assert.True(node.Bus.Send(dispCap, DisplayCommandIds.PresentBuffer, payload: presentReq).Succeeded);
        Assert.True(node.Display.TriggerVBlank());
        Assert.Equal(0x55, node.Display.FrontBufferSpan[0]);
        Assert.Equal(0xAA, node.Display.FrontBufferSpan[1]);

        // 4. Audio DSP multi-stream playback (two compartments) + isolated AudioTapCap raw & metering inspection!
        var (outInfo, _, _, _, capA, capB, tapCap) = SetupMultiStreamAudioGraph(node);
        const uint frames = AudioDspConstants.DefaultQuantumFrames;

        var meterEvents = new List<AudioMeterEvent>();
        const uint meterSinkId = 78_500;
        var meterSinkCap = node.Bus.RegisterSink(meterSinkId, onEvent: evt =>
        {
            node.Bus.TryDequeueSinkEvent(meterSinkId, out _);
            if (evt.EventTag == AudioEventTag.AudioMeterEvent && AudioMeterEvent.TryDecode(evt.Payload.Span, out var meter))
            {
                meterEvents.Add(meter);
            }
        });
        Assert.True(tapCap.ConfigureMetering(intervalQuanta: 1, includeSpectrum: true).Succeeded);
        Assert.True(tapCap.SubscribeMetering(meterSinkCap, initialCredits: 16).Succeeded);

        var bufAResp = capA.AllocAudioBuffer(frames, 2, SampleFormat.Float32Planar);
        var bufBResp = capB.AllocAudioBuffer(frames, 2, SampleFormat.Float32Planar);
        var tapBufResp = tapCap.AllocAudioBuffer(frames, 2, SampleFormat.Float32Planar);
        Assert.True(bufAResp.Succeeded);
        Assert.True(BufferCap.TryReadFrom(bufAResp.PayloadBytes.Span, out var bufA));
        Assert.True(bufBResp.Succeeded);
        Assert.True(BufferCap.TryReadFrom(bufBResp.PayloadBytes.Span, out var bufB));
        Assert.True(tapBufResp.Succeeded);
        Assert.True(BufferCap.TryReadFrom(tapBufResp.PayloadBytes.Span, out var tapBuf));

        FillPlanarSine(node.Bus, bufA, channels: 2, (int)frames, frequencyHz: 440f, amplitude: 0.6f);
        FillPlanarSine(node.Bus, bufB, channels: 2, (int)frames, frequencyHz: 880f, amplitude: 0.4f);

        var subA = capA.SubmitInputBuffer(bufA, frames, 2, SampleFormat.Float32Planar);
        var subB = capB.SubmitInputBuffer(bufB, frames, 2, SampleFormat.Float32Planar);
        var subTap = tapCap.PostTapBuffer(tapBuf, frames, 2, SampleFormat.Float32Planar);
        Assert.True(subA.Succeeded && subB.Succeeded && subTap.Succeeded);

        Assert.True(node.AudioDsp.TryGetBufferPromise(subTap.ScalarResult, out var tapPromise));

        node.StepAudioQuantum();

        Assert.True(tapPromise!.IsCompleted);
        Assert.True(tapPromise.Succeeded);
        Assert.Equal(frames, tapPromise.Value.FramesTransferred);
        Assert.True(node.AudioDsp.TryComputeNodePlanarSha256(outInfo.NodeId, out var outHash));
        Assert.NotEqual(ContentHash.Zero, outHash);

        // Verify tapped raw audio contains real mixed non-zero PCM signal and inline meter event arrived.
        Assert.True(AudioSampleConverter.TryComputeBufferLayout(frames, 2, SampleFormat.Float32Planar, out _, out var tappedRequiredBytes));
        var tappedBytes = new byte[(int)tappedRequiredBytes];
        Assert.True(node.Bus.Buffers.TryReadComputeBytes(tapPromise.Value.Buffer, 0, tappedBytes, out _));
        var maxAbsSample = 0f;
        for (var f = 0; f < frames; f++)
        {
            var sample = MathF.Abs(BinaryPrimitives.ReadSingleLittleEndian(tappedBytes.AsSpan(f * 4, 4)));
            if (sample > maxAbsSample)
            {
                maxAbsSample = sample;
            }
        }

        Assert.True(maxAbsSample > 0.1f, $"Expected non-silent mixed PCM audio on AudioTapCap, got peak {maxAbsSample}.");
        Assert.NotEmpty(meterEvents);
        Assert.True(meterEvents[0].PeakLTenthsMilli > 500);
        Assert.True(meterEvents[0].ClipAndFlags.HasFlag(AudioMeterFlags.SpectrumValid));

        node.Bus.TerminateSink(meterSinkId);
    }

    [Fact]
    public async Task MultiNode_T0ToT3_EncryptedRegionPublication_Replication_AndRemoteDemandFetchExecution()
    {
        using var cluster = new VirtualOsCluster(nodeCount: 3);
        var sessions = await cluster.ConnectFullMeshAsync();
        var producer = cluster[0];
        var pinner = cluster[1];
        var consumer = cluster[2];

        // Compile a real Verdandi program on Node 0 and run it in an isolated compartment.
        var (codeHash, entryIdx, codeBundle) = producer.CompileAndStoreVerdandi(VerdandiArithmeticProgram);
        var compBudget = new BudgetSlice(16_000, 4_096, 256 * 1024, 4, 32, PriorityClass.Interactive, TilePlacement.AutoSpread);
        var spawn = producer.Microkernel.SpawnCompartment(new SpawnRequest(
            CompartmentManager.RootCompartmentId,
            codeHash,
            entryIdx,
            compBudget,
            RestartPolicy.OneForOne,
            [],
            "DistributedWorker"));
        Assert.True(spawn.Succeeded);
        Assert.True(producer.Microkernel.TryGetCompartment(spawn.Value!.CompartmentId, out var comp));

        // Register compartment for orthogonal persistence with AEAD encryption + T3 replication (RF = 2).
        var storageKey = producer.Persistence.RegisterMicrokernelCompartment(
            comp!,
            spawn.Value.ControlCap,
            encryptRegions: true);

        var regionImg0 = CreateTestRegionImage(regionId: 0, seed: 42, slotCount: 8);
        var regionImg1 = CreateTestRegionImage(regionId: 1, seed: 99, slotCount: 8);
        Assert.True(producer.Pager.RegisterRegion(comp!.Id, 0, 0, 8, PinClass.HotChip, isResidentT0: true, isDirty: true, liveImage: regionImg0, targetReplicationFactor: 2).Succeeded);
        Assert.True(producer.Pager.RegisterRegion(comp.Id, 1, 0, 8, PinClass.ReplicatedNet, isResidentT0: true, isDirty: true, liveImage: regionImg1, targetReplicationFactor: 2).Succeeded);

        // Spill region 1 from T0 -> T1 -> T2, then trigger encrypted HCHK checkpoint with T3 replication to Node 1!
        var chkTask = producer.Persistence.TriggerCheckpointAsync(
            comp.Id,
            replicateToT3: true,
            replicationPeers: [sessions[0][1]]);
        var chkRes = await cluster.RunWithDrainAsync(chkTask);
        Assert.True(chkRes.Succeeded);
        Assert.Equal(2u, chkRes.Value!.RegionCount);
        Assert.True(chkRes.Value.Snapshot.IsEncryptedReadCap);

        // Also replicate the Verdandi CodeBundle to Node 1 so Node 2 can demand-fetch BOTH code & region from T3!
        var pushCodeTask = producer.FlipNode.PushBlockAsync(sessions[0][1], codeBundle);
        var pushCodeRes = await cluster.RunWithDrainAsync(pushCodeTask);
        Assert.Equal(QuotaDecisionKind.Allow, pushCodeRes.Decision);
        Assert.True(pinner.T2Store.Contains(codeHash));

        // Obtain region 1's ciphertext hash & ReadCap from producer's pager.
        Assert.True(producer.Pager.TryGetEntry(comp.Id, regionId: 1, out var entry1));
        Assert.True(entry1!.ReadCap.HasValue);
        Assert.True(pinner.T2Store.Contains(entry1.LastCommittedHash));

        // Node 2 (which has NEVER seen the code bundle or region 1 locally!) demand-fetches both over FLIP!
        Assert.False(consumer.T2Store.Contains(codeHash));
        Assert.False(consumer.T2Store.Contains(entry1.LastCommittedHash));

        // Consumer fetches the Verdandi CodeBundle from T3 via TieredRegionStore and executes it locally!
        var fetchedCodeRes = await cluster.RunWithDrainAsync(
            consumer.RegionStore.ReadVerifiedObjectAsync(codeHash, readCap: null, FreshnessMode.StaleWhileRevalidate));
        Assert.True(fetchedCodeRes.Succeeded);
        Assert.Equal(codeHash, fetchedCodeRes.Value!.Hash);

        var remoteSpawn = consumer.Microkernel.SpawnCompartment(new SpawnRequest(
            CompartmentManager.RootCompartmentId,
            codeHash,
            entryIdx,
            compBudget,
            RestartPolicy.OneForOne,
            [],
            "RemoteFetchedWorker"));
        Assert.True(remoteSpawn.Succeeded);
        Assert.True(consumer.Microkernel.TryGetCompartment(remoteSpawn.Value!.CompartmentId, out var remoteComp));
        for (var epoch = 0; epoch < 16 && remoteComp!.HasRunnableWork; epoch++)
        {
            consumer.Microkernel.RunSchedulingEpoch();
        }

        Assert.Equal(65, remoteComp!.LastNormalForm!.AsI32());

        // Consumer registers remote compartment and demand-faults encrypted Region 1 from T3 using its ReadCap!
        consumer.Persistence.RegisterMicrokernelCompartment(remoteComp, remoteSpawn.Value.ControlCap, storageKey: storageKey, encryptRegions: true);
        Assert.True(consumer.Pager.RegisterRegion(remoteComp.Id, 1, 0, 8, PinClass.WarmRam, entry1.LastCommittedHash, entry1.ReadCap, isResidentT0: false).Succeeded);

        var faultTask = consumer.Persistence.HandleRegionFaultAsync(remoteComp.Id, 1, entry1.LastCommittedHash, entry1.ReadCap);
        var faultRes = await cluster.RunWithDrainAsync(faultTask);
        Assert.True(faultRes.Succeeded);
        Assert.Equal(8, faultRes.Value!.SlotCount);
        Assert.Equal(99UL, faultRes.Value.Interactions);
        Assert.True(consumer.RegionStore.QueryStats().T3NetworkFetchCount >= 2);
    }

    [Fact]
    public void CrossGrid_1x1_Vs_4x4_Determinism_AndCleanClusterTeardown()
    {
        static (int FibResult, ContentHash AudioOutputHash, ContentHash RegionPlaintextHash) RunGrid(int meshWidth, int meshHeight)
        {
            using var cluster = new VirtualOsCluster(
                nodeCount: 2,
                meshWidth: meshWidth,
                meshHeight: meshHeight,
                rngSeed: 0x1234_5678_9ABC_DEF0UL);
            var node = cluster[0];

            var (fibHash, fibEntry, _) = node.CompileAndStoreVerdandi(VerdandiFibonacciProgram);
            var budget = new BudgetSlice(20_000, 4_096, 256 * 1024, 4, 32, PriorityClass.Interactive, TilePlacement.AutoSpread);
            var sp = node.Microkernel.SpawnCompartment(new SpawnRequest(
                CompartmentManager.RootCompartmentId,
                fibHash,
                fibEntry,
                budget,
                RestartPolicy.OneForOne,
                [],
                "DeterminismWorker"));
            Assert.True(sp.Succeeded);
            Assert.True(node.Microkernel.TryGetCompartment(sp.Value!.CompartmentId, out var comp));
            for (var e = 0; e < 32 && comp!.HasRunnableWork; e++)
            {
                node.Microkernel.RunSchedulingEpoch();
            }

            var fibResult = comp!.LastNormalForm!.AsI32();

            // Deterministic Audio DSP mix output across 1x1 vs 4x4 grids.
            var (outInfo, _, _, _, capA, capB, _) = SetupMultiStreamAudioGraph(node);
            const uint frames = AudioDspConstants.DefaultQuantumFrames;
            Assert.True(BufferCap.TryReadFrom(capA.AllocAudioBuffer(frames, 2, SampleFormat.Float32Planar).PayloadBytes.Span, out var bufA));
            Assert.True(BufferCap.TryReadFrom(capB.AllocAudioBuffer(frames, 2, SampleFormat.Float32Planar).PayloadBytes.Span, out var bufB));
            FillPlanarSine(node.Bus, bufA, 2, (int)frames, 440f, 0.5f);
            FillPlanarSine(node.Bus, bufB, 2, (int)frames, 660f, 0.35f);
            Assert.True(capA.SubmitInputBuffer(bufA, frames, 2, SampleFormat.Float32Planar).Succeeded);
            Assert.True(capB.SubmitInputBuffer(bufB, frames, 2, SampleFormat.Float32Planar).Succeeded);
            node.StepAudioQuantum();
            Assert.True(node.AudioDsp.TryComputeNodePlanarSha256(outInfo.NodeId, out var audioHash));

            // Deterministic unencrypted RegionImage encoding hash.
            var region = CreateTestRegionImage(regionId: 0, seed: 777, slotCount: 8);
            var regObj = RegionImageCodec.EncodeObject(region);

            // Verify clean dispose is idempotent and leaves zero attached NICs/AudioDSPs.
            var nicId = node.NicDeviceId;
            var audioId = node.AudioDspDeviceId;
            cluster.Dispose();
            cluster.Dispose(); // idempotent double-dispose safety
            Assert.Equal(DeviceState.Detached, node.Nic.State);
            Assert.Equal(DeviceState.Detached, node.AudioDsp.State);
            Assert.True(nicId > 0 && audioId > 0);

            return (fibResult, audioHash, regObj.Hash);
        }

        var grid1x1 = RunGrid(1, 1);
        var grid4x4 = RunGrid(4, 4);

        Assert.Equal(55, grid1x1.FibResult);
        Assert.Equal(grid1x1.FibResult, grid4x4.FibResult);
        Assert.Equal(grid1x1.AudioOutputHash, grid4x4.AudioOutputHash);
        Assert.Equal(grid1x1.RegionPlaintextHash, grid4x4.RegionPlaintextHash);
    }
}
