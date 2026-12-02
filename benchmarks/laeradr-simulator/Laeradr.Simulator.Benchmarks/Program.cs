using System.Collections.Immutable;
using Hermjoll.Benchmarks.Harness;
using Laeradr.Isa.Codec;
using Laeradr.Isa.Model;
using Laeradr.Simulator.Tile;

namespace Laeradr.Simulator.Benchmarks;

internal static class Program
{
    public static int Main()
    {
        IScalingBenchmark[] benchmarks =
        [
            new SingleTileCombinatorBenchmark(),
            new CheckedArithmeticAndRefBenchmark(),
            new MultiTileParallelReductionBenchmark(),
            new RegionSpillingAndMigrationBenchmark(),
        ];

        var results = ScalingBenchmarkRunner.RunAll(benchmarks);
        Console.WriteLine(ScalingBenchmarkRunner.FormatMarkdownTable(results));

        if (!results.All(static r => r.Passed))
        {
            Console.Error.WriteLine("One or more 1x -> 8x Laeradr simulator scaling benchmarks exceeded their ceiling.");
            return 1;
        }

        return 0;
    }

    private static LaeradrContainer MakeContainer(ImmutableArray<NetTemplate> templates)
    {
        var hashed = templates
            .Select(static t => t with { ContentHash = LbcCodec.ComputeTemplateHash(t) })
            .ToImmutableArray();

        return new LaeradrContainer(
            LbcFormat.CurrentVersion,
            FeatureFlags: 0,
            Imports: [],
            Templates: hashed,
            ConstantChunks: [],
            EntryTemplateIndex: 0);
    }

    private sealed class SingleTileCombinatorBenchmark : IScalingBenchmark
    {
        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "laeradr-sim-combinator-1x1",
            BaseSize: 256,
            WarmupIterations: 6,
            MeasuredIterations: 11);

        public object Prepare(int size)
        {
            // Chain of `size` CON-CON annihilations + DUP-CON commutations -> constant 42.
            var nodes = ImmutableArray.CreateBuilder<NodeDescriptor>(size * 6 + 1);
            var wires = ImmutableArray.CreateBuilder<Wire>(size * 5 + 1);

            for (var i = 0; i < size; i++)
            {
                var b = (uint)nodes.Count;
                nodes.Add(NodeDescriptor.Con());
                nodes.Add(NodeDescriptor.Con());
                nodes.Add(NodeDescriptor.Era());
                nodes.Add(NodeDescriptor.Era());
                nodes.Add(NodeDescriptor.Era());
                nodes.Add(NodeDescriptor.Era());

                wires.Add(new Wire(PortRef.Node(b, PortSlot.Principal), PortRef.Node(b + 1, PortSlot.Principal)));
                wires.Add(new Wire(PortRef.Node(b, PortSlot.Aux0), PortRef.Node(b + 2, PortSlot.Principal)));
                wires.Add(new Wire(PortRef.Node(b, PortSlot.Aux1), PortRef.Node(b + 3, PortSlot.Principal)));
                wires.Add(new Wire(PortRef.Node(b + 1, PortSlot.Aux0), PortRef.Node(b + 4, PortSlot.Principal)));
                wires.Add(new Wire(PortRef.Node(b + 1, PortSlot.Aux1), PortRef.Node(b + 5, PortSlot.Principal)));
            }

            var res = (uint)nodes.Count;
            nodes.Add(NodeDescriptor.ImmI32(42));
            wires.Add(new Wire(PortRef.Node(res, PortSlot.Principal), PortRef.Root(0)));

            var tpl = new NetTemplate("comb_chain", ContentHash.Zero, 1, SeamMetadata.Default, nodes.MoveToImmutable(), wires.MoveToImmutable(), []);
            return MakeContainer([tpl]);
        }

        public long Run(int size, object? state)
        {
            var container = (LaeradrContainer)state!;
            var config = new SimulatorConfig(
                MeshWidth: 1,
                MeshHeight: 1,
                SlotsPerTile: (size * 8) + 64,
                ActiveQueueCapacity: 4096,
                ValidateContainer: false,
                EnableSpilling: false);

            var res = ChipSimulator.RunContainer(container, config);
            return (long)res.TotalInteractions + res.NormalForm.AsI32();
        }
    }

    private sealed class CheckedArithmeticAndRefBenchmark : IScalingBenchmark
    {
        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "laeradr-sim-arith-ref-1x1",
            BaseSize: 256,
            WarmupIterations: 6,
            MeasuredIterations: 11);

        public object Prepare(int size)
        {
            // Template 1 (@inc): root.0 + 1 -> root.1
            var incTpl = new NetTemplate(
                "inc",
                ContentHash.Zero,
                RootPortCount: 2,
                SeamMetadata.Default,
                [
                    NodeDescriptor.OpInt(IntOp.AddChecked),
                    NodeDescriptor.ImmI32(1),
                ],
                [
                    new Wire(PortRef.Root(0), PortRef.Node(0, PortSlot.Principal)),
                    new Wire(PortRef.Node(0, PortSlot.Aux0), PortRef.Node(1, PortSlot.Principal)),
                    new Wire(PortRef.Node(0, PortSlot.Aux1), PortRef.Root(1)),
                ],
                []);

            // Entry: 0 -> REF(@inc) -> REF(@inc) -> ... (`size` times) -> root.0
            var nodes = ImmutableArray.CreateBuilder<NodeDescriptor>(size + 1);
            var wires = ImmutableArray.CreateBuilder<Wire>(size + 1);
            nodes.Add(NodeDescriptor.ImmI32(0));
            var prev = PortRef.Node(0, PortSlot.Principal);

            for (var i = 0; i < size; i++)
            {
                var refIdx = (uint)nodes.Count;
                nodes.Add(NodeDescriptor.Ref(RefTarget.LocalTemplate(1), auxCount: 1));
                wires.Add(new Wire(prev, PortRef.Node(refIdx, PortSlot.Principal)));
                prev = PortRef.Node(refIdx, PortSlot.Aux0);
            }

            wires.Add(new Wire(prev, PortRef.Root(0)));
            var entryTpl = new NetTemplate("ref_chain", ContentHash.Zero, 1, SeamMetadata.Default, nodes.MoveToImmutable(), wires.MoveToImmutable(), []);
            return MakeContainer([entryTpl, incTpl]);
        }

        public long Run(int size, object? state)
        {
            var container = (LaeradrContainer)state!;
            var config = new SimulatorConfig(
                MeshWidth: 1,
                MeshHeight: 1,
                SlotsPerTile: (size * 4) + 128,
                ActiveQueueCapacity: 1024,
                ValidateContainer: false,
                EnableSpilling: false);

            var res = ChipSimulator.RunContainer(container, config);
            return (long)res.TotalInteractions + res.NormalForm.AsI32();
        }
    }

    private sealed class MultiTileParallelReductionBenchmark : IScalingBenchmark
    {
        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "laeradr-sim-multitile-4x4",
            BaseSize: 64,
            WarmupIterations: 6,
            MeasuredIterations: 11);

        public object Prepare(int size)
        {
            // Template 0: balanced binary tree of `size` additions (runs independently on each of 16 tiles in 4x4 mesh!).
            var nodes = ImmutableArray.CreateBuilder<NodeDescriptor>();
            var wires = ImmutableArray.CreateBuilder<Wire>();
            var level = new List<PortRef>(size);

            for (var i = 0; i < size; i++)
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
            var tpl = new NetTemplate("tile_tree", ContentHash.Zero, 1, SeamMetadata.Default, nodes.ToImmutable(), wires.ToImmutable(), []);
            return MakeContainer([tpl]);
        }

        public long Run(int size, object? state)
        {
            var container = (LaeradrContainer)state!;
            var config = new SimulatorConfig(
                MeshWidth: 4,
                MeshHeight: 4,
                SlotsPerTile: (size * 4) + 64,
                ActiveQueueCapacity: 1024,
                ValidateContainer: false,
                EnableSpilling: false);

            var sim = new ChipSimulator(container, config);
            for (ushort t = 0; t < sim.TileCount; t++)
            {
                sim.GetTile(t).LoadEntryTemplate(0, regionId: 0);
            }

            var res = sim.Run();
            return (long)res.TotalInteractions + res.NormalForm.AsI32();
        }
    }

    private sealed class RegionSpillingAndMigrationBenchmark : IScalingBenchmark
    {
        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "laeradr-sim-spill-migrate",
            BaseSize: 32,
            WarmupIterations: 6,
            MeasuredIterations: 11);

        public object Prepare(int size)
        {
            var nodes = ImmutableArray.CreateBuilder<NodeDescriptor>(size * 3);
            var wires = ImmutableArray.CreateBuilder<Wire>(size * 2 + 1);
            nodes.Add(NodeDescriptor.ImmI32(0));
            var prev = PortRef.Node(0, PortSlot.Principal);

            for (var i = 0; i < size; i++)
            {
                var opIdx = (uint)nodes.Count;
                nodes.Add(NodeDescriptor.OpInt(IntOp.AddChecked));
                var cIdx = (uint)nodes.Count;
                nodes.Add(NodeDescriptor.ImmI32(1));
                wires.Add(new Wire(prev, PortRef.Node(opIdx, PortSlot.Principal)));
                wires.Add(new Wire(PortRef.Node(opIdx, PortSlot.Aux0), PortRef.Node(cIdx, PortSlot.Principal)));
                prev = PortRef.Node(opIdx, PortSlot.Aux1);
            }

            wires.Add(new Wire(prev, PortRef.Root(0)));
            var tpl = new NetTemplate("spill_chain", ContentHash.Zero, 1, SeamMetadata.Default, nodes.ToImmutable(), wires.ToImmutable(), []);
            return MakeContainer([tpl]);
        }

        public long Run(int size, object? state)
        {
            var container = (LaeradrContainer)state!;
            var config = new SimulatorConfig(
                MeshWidth: 2,
                MeshHeight: 2,
                SlotsPerTile: (size * 4) + 64,
                ActiveQueueCapacity: 512,
                ValidateContainer: false,
                EnableSpilling: false);

            var sim = new ChipSimulator(container, config);
            sim.LoadEntry(tileId: 0, regionId: 1);
            sim.RegisterActor(actorId: 100, hostTileId: 0);
            sim.MigrateActor(actorId: 100, targetTileId: 3);

            // Exercise zero-fixup spill -> Cluster SRAM -> Off-Chip -> Restore mid-reduction.
            sim.StepCycle(out _);
            sim.SpillRegionToMemory(0, 1);
            sim.Memory.DemoteClusterRegionToOffChip(0, 1);
            sim.RestoreRegionFromMemory(0, 1);

            var res = sim.Run();
            return (long)res.TotalInteractions + res.NormalForm.AsI32();
        }
    }
}
