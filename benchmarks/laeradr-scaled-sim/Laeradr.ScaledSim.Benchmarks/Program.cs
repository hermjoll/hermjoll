using System.Collections.Immutable;
using System.Diagnostics;
using Hermjoll.Benchmarks.Harness;
using Laeradr.Isa.Codec;
using Laeradr.Isa.Model;
using Laeradr.Peripherals.Bus;
using Laeradr.Peripherals.Display;
using Laeradr.Peripherals.Storage;
using Laeradr.Simulator;
using Laeradr.Simulator.Interconnect;
using Laeradr.Simulator.Memory;
using Laeradr.Simulator.Observability;
using Laeradr.Simulator.Tile;

namespace Laeradr.ScaledSim.Benchmarks;

internal static class Program
{
    public static int Main()
    {
        IScalingBenchmark[] benchmarks =
        [
            new ScaledBsp8x8Benchmark(),
            new ScaledBsp16x16Benchmark(),
            new ScaledDiskDmaBenchmark(),
            new ScaledCryptoAndH3dcBenchmark(),
        ];

        var results = ScalingBenchmarkRunner.RunAll(benchmarks);
        Console.WriteLine(ScalingBenchmarkRunner.FormatMarkdownTable(results));
        Console.WriteLine();
        PrintThroughputProbe();

        if (!results.All(static r => r.Passed))
        {
            Console.Error.WriteLine("One or more 1x -> 8x scaled Laeradr simulator benchmarks exceeded their ceiling.");
            return 1;
        }

        return 0;
    }

    private static void PrintThroughputProbe()
    {
        // Measure steady-state BSP interactions/sec & per-epoch heap allocations on 8x8 and 16x16 meshes.
        var tree = BuildBalancedTreeWithCombinerContainer(4096);
        foreach (var (label, w, h) in new[] { ("8x8 (64 tiles)", 8, 8), ("16x16 (256 tiles)", 16, 16) })
        {
            var sim = new ChipSimulator(
                tree,
                new SimulatorConfig(
                    MeshWidth: w,
                    MeshHeight: h,
                    SlotsPerTile: 16_384,
                    ActiveQueueCapacity: 4096,
                    ValidateContainer: false,
                    EnableSpilling: false));

            // Warm up JIT & BSP workers (2 rounds so CPU turbo & worker pool are warm)
            for (var warm = 0; warm < 2; warm++)
            {
                for (ushort t = 0; t < sim.TileCount; t++)
                {
                    sim.GetTile(t).ResetTileGraph();
                    sim.GetTile(t).LoadEntryTemplate(0, 0);
                }

                while (sim.StepParallelEpoch(epochBatchSize: 256))
                {
                }
            }

            // Reset cleanly and load fresh trees on all tiles, then time strictly steady-state BSP parallel epochs.
            for (ushort t = 0; t < sim.TileCount; t++)
            {
                sim.GetTile(t).ResetTileGraph();
                sim.GetTile(t).LoadEntryTemplate(0, 0);
            }

            var before = sim.GetTile(0).LocalSteps;
            var allocBefore = GC.GetTotalAllocatedBytes(precise: true);
            var startTs = Stopwatch.GetTimestamp();
            var epochs = 0;
            while (sim.StepParallelEpoch(epochBatchSize: 256))
            {
                epochs++;
            }

            var elapsedSec = Stopwatch.GetElapsedTime(startTs).TotalSeconds;
            var allocAfter = GC.GetTotalAllocatedBytes(precise: true);
            var totalInteractions = (sim.GetTile(0).LocalSteps - before) * (ulong)sim.TileCount;
            var mops = (totalInteractions / elapsedSec) / 1_000_000.0;
            Console.WriteLine($"BSP Steady-State Throughput [{label}] ({Environment.ProcessorCount} host cores): {mops:F2} M interactions/sec ({totalInteractions:N0} interactions across {epochs} epochs in {elapsedSec * 1000.0:F2} ms, steady-state alloc={allocAfter - allocBefore} B)");
        }
    }

    /// <summary>
    /// Builds a 2-template container:
    /// Template 0: balanced addition tree of <paramref name="leafCount"/> ImmI32(1) leaves wired to Root(0).
    /// Template 1: combiner <c>AddChecked(Root0, Root1) -> Root2</c> used to join paired neighbor tiles across PROXY wires.
    /// </summary>
    private static LaeradrContainer BuildBalancedTreeWithCombinerContainer(int leafCount)
    {
        var nodes = ImmutableArray.CreateBuilder<NodeDescriptor>();
        var wires = ImmutableArray.CreateBuilder<Wire>();
        var level = new List<PortRef>(leafCount);

        for (var i = 0; i < leafCount; i++)
        {
            var idx = (uint)nodes.Count;
            nodes.Add(NodeDescriptor.ImmI32(1));
            level.Add(PortRef.Node(idx, PortSlot.Principal));
        }

        while (level.Count > 1)
        {
            var next = new List<PortRef>((level.Count + 1) / 2);
            for (var i = 0; i < level.Count; i += 2)
            {
                if (i + 1 >= level.Count)
                {
                    next.Add(level[i]);
                    continue;
                }

                var opIdx = (uint)nodes.Count;
                nodes.Add(NodeDescriptor.OpInt(IntOp.AddChecked));
                wires.Add(new Wire(level[i], PortRef.Node(opIdx, PortSlot.Principal)));
                wires.Add(new Wire(level[i + 1], PortRef.Node(opIdx, PortSlot.Aux0)));
                next.Add(PortRef.Node(opIdx, PortSlot.Aux1));
            }

            level = next;
        }

        wires.Add(new Wire(level[0], PortRef.Root(0)));
        var treeTpl = new NetTemplate("bsp_tree", ContentHash.Zero, 1, SeamMetadata.Default, nodes.ToImmutable(), wires.ToImmutable(), []);
        treeTpl = treeTpl with { ContentHash = LbcCodec.ComputeTemplateHash(treeTpl) };

        var joinTpl = new NetTemplate(
            "bsp_cross_tile_join",
            ContentHash.Zero,
            3,
            SeamMetadata.Default,
            [NodeDescriptor.OpInt(IntOp.AddChecked)],
            [
                new Wire(PortRef.Root(0), PortRef.Node(0, PortSlot.Principal)),
                new Wire(PortRef.Root(1), PortRef.Node(0, PortSlot.Aux0)),
                new Wire(PortRef.Node(0, PortSlot.Aux1), PortRef.Root(2)),
            ],
            []);
        joinTpl = joinTpl with { ContentHash = LbcCodec.ComputeTemplateHash(joinTpl) };

        return new LaeradrContainer(LbcFormat.CurrentVersion, 0, [], [treeTpl, joinTpl], [], 0);
    }

    private static void LoadPairedCrossTileWorkload(ChipSimulator sim)
    {
        for (ushort t = 0; t < sim.TileCount; t++)
        {
            sim.GetTile(t).ResetTileGraph();
        }

        // Pair every adjacent (even, odd) tile across a PROXY seam so every epoch exercises both
        // Phase A parallel tile-local reduction AND Phase B canonical cross-tile PROXY/INTERACT routing.
        Span<PortValue> joinRoots = stackalloc PortValue[3];
        Span<PortValue> localTreeRoot = stackalloc PortValue[1];
        Span<PortValue> remoteTreeRoot = stackalloc PortValue[1];

        for (ushort evenTileId = 0; evenTileId < sim.TileCount; evenTileId += 2)
        {
            var oddTileId = (ushort)(evenTileId + 1);
            var evenTile = sim.GetTile(evenTileId);
            var oddTile = sim.GetTile(oddTileId);

            // Local stub on evenTile receiving oddTile's reduced value over a PROXY seam.
            var stubOnEven = evenTile.AllocateProxySlot(new ProxyAddress(oddTileId, 0, PortSlot.Principal), regionId: 0);
            // Remote sender proxy on oddTile targeting evenTile's stub Aux0 port.
            var proxyOnOdd = oddTile.AllocateProxySlot(new ProxyAddress(evenTileId, (uint)stubOnEven, PortSlot.Aux0), regionId: 0);

            // Wire join template on evenTile: Root0 = local tree, Root1 = proxy stub, Root2 = tile Root(0).
            joinRoots[0] = PortValue.FromSlot(stubOnEven, PortSlot.Aux0);
            joinRoots[1] = PortValue.FromRoot(1); // temporary link target for local tree
            joinRoots[2] = PortValue.FromRoot(0);
            evenTile.LoadTemplateWithRoots(1, joinRoots, regionId: 0);

            // Wire local balanced tree into join's Aux0 (currently wired to Root(1)).
            var joinInputPort = evenTile.GetRootPort(1);
            localTreeRoot[0] = joinInputPort;
            evenTile.LoadTemplateWithRoots(0, localTreeRoot, regionId: 0);

            // Wire oddTile's balanced tree into proxyOnOdd's Principal port (triggers cross-tile INTERACT!).
            remoteTreeRoot[0] = PortValue.FromSlot(proxyOnOdd, PortSlot.Principal);
            oddTile.LoadTemplateWithRoots(0, remoteTreeRoot, regionId: 0);
        }
    }

    private sealed class ScaledBsp8x8Benchmark : IScalingBenchmark
    {
        private sealed record BenchState(ChipSimulator Sim);

        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "laeradr-scaled-bsp-8x8",
            BaseSize: 256,
            WarmupIterations: 6,
            MeasuredIterations: 11);

        public object Prepare(int size)
        {
            var container = BuildBalancedTreeWithCombinerContainer(size);
            var sim = new ChipSimulator(
                container,
                new SimulatorConfig(
                    MeshWidth: 8,
                    MeshHeight: 8,
                    SlotsPerTile: (size * 4) + 256,
                    ActiveQueueCapacity: 4096,
                    ValidateContainer: false,
                    EnableSpilling: false));
            return new BenchState(sim);
        }

        public long Run(int size, object? state)
        {
            var s = (BenchState)state!;
            LoadPairedCrossTileWorkload(s.Sim);
            var res = s.Sim.RunParallel(maxSteps: 1_000_000, epochBatchSize: 128);
            return (long)res.TotalInteractions + res.NormalForm.AsI32();
        }
    }

    private sealed class ScaledBsp16x16Benchmark : IScalingBenchmark
    {
        private sealed record BenchState(ChipSimulator Sim);

        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "laeradr-scaled-bsp-16x16",
            BaseSize: 64,
            WarmupIterations: 6,
            MeasuredIterations: 11);

        public object Prepare(int size)
        {
            var container = BuildBalancedTreeWithCombinerContainer(size);
            var sim = new ChipSimulator(
                container,
                new SimulatorConfig(
                    MeshWidth: 16,
                    MeshHeight: 16,
                    SlotsPerTile: (size * 4) + 256,
                    ActiveQueueCapacity: 2048,
                    ValidateContainer: false,
                    EnableSpilling: false));
            return new BenchState(sim);
        }

        public long Run(int size, object? state)
        {
            var s = (BenchState)state!;
            LoadPairedCrossTileWorkload(s.Sim);
            var res = s.Sim.RunParallel(maxSteps: 1_000_000, epochBatchSize: 128);
            return (long)res.TotalInteractions + res.NormalForm.AsI32();
        }
    }

    private sealed class ScaledDiskDmaBenchmark : IScalingBenchmark
    {
        private sealed record DiskBenchState(
            DiskEdgeActor Disk,
            PeripheralBus Bus,
            CapabilityToken DiskCap,
            BufferCap DmaBuf,
            byte[][] WritePayloads,
            byte[][] ReadPayloads) : IDisposable
        {
            public void Dispose() => Disk.Dispose();
        }

        // Sized at 192 -> 1536 blocks (1.64 MiB -> 12.66 MiB disk + DMA reply footprint) so both
        // 1x and 8x reside strictly inside L3 cache across 512 KiB-1.25 MiB L2 / 16-32 MiB L3 CPUs
        // without straddling the L3 -> DRAM cliff (previously 512 -> 4096 hit 33.3 MiB at 8x).
        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "laeradr-scaled-disk-dma",
            BaseSize: 192,
            WarmupIterations: 6,
            MeasuredIterations: 11);

        public object Prepare(int size)
        {
            var bus = new PeripheralBus(new ActorDirectory(), new ClockEdgeActor(), enableReplayRecording: false);
            DiskEdgeActor? disk = new DiskEdgeActor(bus.Directory.AllocatePeripheralActorId(), bus.Buffers, blockCount: (ulong)(size + 16));
            try
            {
                var desc = bus.AttachPeripheral(disk);
                var claim = bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, desc.DeviceId);
                CapabilityToken.TryReadFrom(claim.PayloadBytes.Span, out var cap);
                var alloc = bus.Send(cap, DiskCommandIds.AllocBuffer, argument: DiskEdgeActor.BlockSize);
                BufferCap.TryReadFrom(alloc.PayloadBytes.Span, out var buf);

                if (bus.Buffers.TryGetComputeSpan(buf, requireWrite: true, out var span, out _))
                {
                    for (var i = 0; i < span.Length; i++)
                    {
                        span[i] = (byte)(i & 0xFF);
                    }
                }

                var writeReqs = new byte[size][];
                var readReqs = new byte[size][];
                for (var blk = 0; blk < size; blk++)
                {
                    writeReqs[blk] = new DiskBlockIoRequest(buf, StartBlock: (ulong)blk, BlockCount: 1).Encode();
                    readReqs[blk] = new DiskBlockIoRequest(buf, StartBlock: (ulong)blk, BlockCount: 1).Encode();
                }

                var state = new DiskBenchState(disk, bus, cap, buf, writeReqs, readReqs);
                disk = null;
                return state;
            }
            finally
            {
                disk?.Dispose();
            }
        }

        public long Run(int size, object? state)
        {
            var s = (DiskBenchState)state!;
            long total = 0;
            for (var blk = 0; blk < size; blk++)
            {
                var w = s.Bus.Send(s.DiskCap, DiskCommandIds.WriteBlocks, payload: s.WritePayloads[blk]);
                var r = s.Bus.Send(s.DiskCap, DiskCommandIds.ReadBlocks, payload: s.ReadPayloads[blk]);
                total += (long)(w.ScalarResult + r.ScalarResult);
            }

            return total;
        }
    }

    private sealed class ScaledCryptoAndH3dcBenchmark : IScalingBenchmark
    {
        private sealed record CryptoH3dcState(
            PeripheralBus Bus,
            CapabilityToken CryptoCap,
            CapabilityToken DisplayCap,
            BufferCap CryptoInBuf,
            BufferCap CryptoOutBuf,
            byte[] ShaDmaEnvelope,
            byte[] SealDmaEnvelope,
            BufferCap CmdBuf,
            BufferCap FbBuf,
            byte[] SubmitPayload);

        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "laeradr-scaled-crypto-h3dc",
            BaseSize: 40,
            WarmupIterations: 6,
            MeasuredIterations: 11);

        public object Prepare(int size)
        {
            var clock = new ClockEdgeActor();
            var bus = new PeripheralBus(new ActorDirectory(), clock, enableReplayRecording: false);

            var crypto = new CryptoEdgeActor(bus.Directory.AllocatePeripheralActorId(), bus.Buffers);
            var cDesc = bus.AttachPeripheral(crypto);
            CapabilityToken.TryReadFrom(bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, cDesc.DeviceId).PayloadBytes.Span, out var cryptoCap);

            var dataLen = (uint)(size * 512);
            BufferCap.TryReadFrom(bus.Send(cryptoCap, CryptoCommandIds.AllocBuffer, argument: dataLen + 128).PayloadBytes.Span, out var cIn);
            BufferCap.TryReadFrom(bus.Send(cryptoCap, CryptoCommandIds.AllocBuffer, argument: dataLen + 128).PayloadBytes.Span, out var cOut);

            var key = new byte[32];
            var nonce = new byte[12];
            var pt = new byte[(int)dataLen];
            for (var i = 0; i < pt.Length; i++)
            {
                pt[i] = (byte)(i * 17);
            }

            var sealPayload = CryptoWireCodec.EncodeChaChaSeal(key, nonce, ReadOnlySpan<byte>.Empty, pt);
            bus.Buffers.TryWriteComputeBytes(cIn, 0, sealPayload, out _);

            var shaEnv = new CryptoDmaEnvelope(cIn, 0, dataLen, cOut, 0, 64).Encode();
            var sealEnv = new CryptoDmaEnvelope(cIn, 0, (uint)sealPayload.Length, cOut, 0, dataLen + 64).Encode();

            var display = new DisplayEdgeActor(
                bus.Directory.AllocatePeripheralActorId(),
                bus.Buffers,
                clock,
                features: DisplayFeatures.DirtyRect | DisplayFeatures.Mailbox | DisplayFeatures.CommandList | DisplayFeatures.DynamicResize);
            var dDesc = bus.AttachPeripheral(display);
            CapabilityToken.TryReadFrom(bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, dDesc.DeviceId).PayloadBytes.Span, out var dispCap);
            bus.Send(dispCap, DisplayCommandIds.SetMode, payload: new SetModeRequest(256, 256, 60_000, PixelFormat.Rgba8888Srgb).Encode());

            BufferCap.TryReadFrom(bus.Send(dispCap, DisplayCommandIds.AllocFramebuffer, payload: new AllocFramebufferRequest(256, 256, PixelFormat.Rgba8888Srgb).Encode()).PayloadBytes.Span, out var fbBuf);
            BufferCap.TryReadFrom(bus.Send(dispCap, DisplayCommandIds.AllocFramebuffer, payload: new AllocFramebufferRequest(256, 64, PixelFormat.Rgba8888Srgb).Encode()).PayloadBytes.Span, out var cmdBuf);

            var builder = new H3dcCommandBufferBuilder(256, 256, 0xFF101820u);
            builder.AddClear(0xFF101820u);
            for (var i = 0; i < size; i++)
            {
                var x = (i * 13) % 200;
                var y = (i * 19) % 200;
                builder.AddDrawRoundedRectQuad(x, y, 40, 28, cornerRadius: 5f, rgba: 0xCC4488EEu);
            }

            var cmdBytes = builder.Build();
            bus.Buffers.TryWriteComputeBytes(cmdBuf, 0, cmdBytes, out _);
            var submitPayload = new SubmitCommandListRequest(cmdBuf, fbBuf, (uint)cmdBytes.Length, H3dcEdgeRasterizer.SchemaVersion).Encode();

            return new CryptoH3dcState(bus, cryptoCap, dispCap, cIn, cOut, shaEnv, sealEnv, cmdBuf, fbBuf, submitPayload);
        }

        public long Run(int size, object? state)
        {
            var s = (CryptoH3dcState)state!;
            var h = s.Bus.Send(s.CryptoCap, CryptoCommandIds.Sha256, CryptoDispatchMode.DmaBuffers, s.ShaDmaEnvelope);
            var e = s.Bus.Send(s.CryptoCap, CryptoCommandIds.ChaCha20Poly1305Seal, CryptoDispatchMode.DmaBuffers, s.SealDmaEnvelope);
            var d = s.Bus.Send(s.DisplayCap, DisplayCommandIds.SubmitCommandList, payload: s.SubmitPayload);
            return (long)(h.ScalarResult + e.ScalarResult + d.ScalarResult);
        }
    }
}
