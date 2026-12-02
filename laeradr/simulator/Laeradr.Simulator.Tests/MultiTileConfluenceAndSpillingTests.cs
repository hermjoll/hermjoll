using System.Collections.Immutable;
using Laeradr.Isa.Model;
using Laeradr.Simulator.Interconnect;
using Laeradr.Simulator.Memory;
using Laeradr.Simulator.Tile;
using Xunit;

namespace Laeradr.Simulator.Tests;

public sealed class MultiTileConfluenceAndSpillingTests
{
    private static LaeradrContainer BuildParallelSumContainer(int leaves)
    {
        // Balanced binary tree of checked additions over `leaves` constants.
        var nodes = ImmutableArray.CreateBuilder<NodeDescriptor>();
        var wires = ImmutableArray.CreateBuilder<Wire>();

        var currentLevel = new List<PortRef>(leaves);
        for (var i = 0; i < leaves; i++)
        {
            var idx = (uint)nodes.Count;
            nodes.Add(NodeDescriptor.ImmI32(i + 1));
            currentLevel.Add(PortRef.Node(idx, PortSlot.Principal));
        }

        while (currentLevel.Count > 1)
        {
            var nextLevel = new List<PortRef>((currentLevel.Count + 1) / 2);
            for (var i = 0; i < currentLevel.Count; i += 2)
            {
                if (i + 1 >= currentLevel.Count)
                {
                    nextLevel.Add(currentLevel[i]);
                    continue;
                }

                var opIdx = (uint)nodes.Count;
                nodes.Add(NodeDescriptor.OpInt(IntOp.AddChecked));
                wires.Add(new Wire(currentLevel[i], PortRef.Node(opIdx, PortSlot.Principal)));
                wires.Add(new Wire(currentLevel[i + 1], PortRef.Node(opIdx, PortSlot.Aux0)));
                nextLevel.Add(PortRef.Node(opIdx, PortSlot.Aux1));
            }

            currentLevel = nextLevel;
        }

        wires.Add(new Wire(currentLevel[0], PortRef.Root(0)));

        var tpl = new NetTemplate(
            "parallel_sum",
            ContentHash.Zero,
            RootPortCount: 1,
            new SeamMetadata(1, (uint)leaves * 2, (uint)nodes.Count, PlacementHint.Spread),
            nodes.ToImmutable(),
            wires.ToImmutable(),
            []);

        return TileRulesTests.MakeContainer([tpl]);
    }

    [Fact]
    public void Confluence_1x1_2x2_4x4_ProduceIdenticalNormalForms()
    {
        var container = BuildParallelSumContainer(64);
        var expectedSum = 64 * 65 / 2;

        var res1x1 = ChipSimulator.RunContainer(container, new SimulatorConfig(MeshWidth: 1, MeshHeight: 1));
        var res2x2 = ChipSimulator.RunContainer(container, new SimulatorConfig(MeshWidth: 2, MeshHeight: 2));
        var res4x4 = ChipSimulator.RunContainer(container, new SimulatorConfig(MeshWidth: 4, MeshHeight: 4));

        Assert.True(res1x1.ReachedNormalForm);
        Assert.True(res2x2.ReachedNormalForm);
        Assert.True(res4x4.ReachedNormalForm);

        Assert.Equal(expectedSum, res1x1.NormalForm.AsI32());
        Assert.True(res1x1.NormalForm.StructurallyEquals(res2x2.NormalForm));
        Assert.True(res1x1.NormalForm.StructurallyEquals(res4x4.NormalForm));
        Assert.Equal(16, res4x4.PerTileCounters.Length);
    }

    [Fact]
    public void CrossTileProxy_ShipsActiveValueAcrossMeshAndReduces()
    {
        // Template 0: adds two inputs (root.0 + root.1 -> root.2)
        var addTpl = new NetTemplate(
            "add_two",
            ContentHash.Zero,
            RootPortCount: 3,
            SeamMetadata.Default,
            [NodeDescriptor.OpInt(IntOp.AddChecked)],
            [
                new Wire(PortRef.Root(0), PortRef.Node(0, PortSlot.Principal)),
                new Wire(PortRef.Root(1), PortRef.Node(0, PortSlot.Aux0)),
                new Wire(PortRef.Root(2), PortRef.Node(0, PortSlot.Aux1)),
            ],
            []);

        // Template 1: produces constant 17 on root.0
        var c17 = new NetTemplate(
            "const17",
            ContentHash.Zero,
            RootPortCount: 1,
            SeamMetadata.Default,
            [NodeDescriptor.ImmI32(17)],
            [new Wire(PortRef.Node(0, PortSlot.Principal), PortRef.Root(0))],
            []);

        // Template 2: produces constant 25 on root.0
        var c25 = new NetTemplate(
            "const25",
            ContentHash.Zero,
            RootPortCount: 1,
            SeamMetadata.Default,
            [NodeDescriptor.ImmI32(25)],
            [new Wire(PortRef.Node(0, PortSlot.Principal), PortRef.Root(0))],
            []);

        var container = TileRulesTests.MakeContainer([addTpl, c17, c25]);
        var sim = new ChipSimulator(container, new SimulatorConfig(MeshWidth: 4, MeshHeight: 4));

        // Place add_two on tile 0, const17 on tile 5, const25 on tile 15, connected via PROXY stubs!
        var tile0 = sim.GetTile(0);
        var tile5 = sim.GetTile(5);
        var tile15 = sim.GetTile(15);

        var proxyAOn0 = tile0.AllocateProxySlot(new ProxyAddress(5, 0, PortSlot.Principal));
        var proxyBOn0 = tile0.AllocateProxySlot(new ProxyAddress(15, 0, PortSlot.Principal));

        tile0.LoadTemplateWithRoots(
            0,
            [
                PortValue.FromSlot(proxyAOn0, PortSlot.Aux0),
                PortValue.FromSlot(proxyBOn0, PortSlot.Aux0),
                PortValue.FromRoot(0),
            ]);

        var proxyOn5 = tile5.AllocateProxySlot(new ProxyAddress(0, (uint)proxyAOn0, PortSlot.Aux0));
        tile5.LoadTemplateWithRoots(1, [PortValue.FromSlot(proxyOn5, PortSlot.Principal)]);

        var proxyOn15 = tile15.AllocateProxySlot(new ProxyAddress(0, (uint)proxyBOn0, PortSlot.Aux0));
        tile15.LoadTemplateWithRoots(2, [PortValue.FromSlot(proxyOn15, PortSlot.Principal)]);

        var result = sim.Run();
        Assert.True(result.ReachedNormalForm);
        Assert.Equal(42, result.NormalForm.AsI32());
        Assert.True(sim.Router.TotalMessagesSent >= 2);
        Assert.True(sim.Router.TotalHops >= 8); // tile 5 -> 0 (dist 2) + tile 15 -> 0 (dist 6)
    }

    [Fact]
    public void ZeroFixupSpilling_TileSramToClusterToOffChipAndRestore_PreservesExactResult()
    {
        var container = BuildParallelSumContainer(32);
        var sim = new ChipSimulator(container, new SimulatorConfig(
            MeshWidth: 2,
            MeshHeight: 2,
            ClusterSramCapacityBytes: 64 * 1024));

        sim.LoadEntry(tileId: 0, regionId: 2);

        // Run a few steps, then spill region 2 to Cluster SRAM, demote to Off-Chip, then restore!
        for (var i = 0; i < 5; i++)
        {
            sim.StepCycle(out _);
        }

        var tier = sim.SpillRegionToMemory(0, 2);
        Assert.Equal(MemoryTier.ClusterSram, tier);
        Assert.Equal(1, sim.Memory.ClusterRegionCount);
        Assert.Equal(0, sim.GetTile(0).LiveSlotCount);

        Assert.True(sim.Memory.DemoteClusterRegionToOffChip(0, 2));
        Assert.Equal(0, sim.Memory.ClusterRegionCount);
        Assert.Equal(1, sim.Memory.OffChipRegionCount);

        Assert.True(sim.RestoreRegionFromMemory(0, 2));
        Assert.Equal(0, sim.Memory.OffChipRegionCount);
        Assert.Equal(1UL, sim.Memory.TotalRestores);

        var result = sim.Run();
        Assert.True(result.ReachedNormalForm);
        Assert.Equal(32 * 33 / 2, result.NormalForm.AsI32());
        Assert.Equal(1UL, result.PerTileCounters[0].RegionSpills);
    }

    [Fact]
    public void CilkWorkStealing_IdleNeighborStealsChildRegionFromBusyTile()
    {
        var container = BuildParallelSumContainer(32);
        var sim = new ChipSimulator(container, new SimulatorConfig(MeshWidth: 2, MeshHeight: 2));

        // Load two regions on tile 0: region 0 (pinned root) and region 3 (stealable child region).
        sim.LoadEntry(tileId: 0, regionId: 0);
        sim.GetTile(0).LoadTemplateWithRoots(0, [PortValue.FromRoot(1)], regionId: 3);

        var result = sim.Run();
        Assert.True(result.ReachedNormalForm);
        Assert.Equal(32 * 33 / 2, result.NormalForm.AsI32());
        Assert.True(result.PerTileCounters[0].RegionSteals >= 1);
    }

    [Fact]
    public void MeshTopology_CoordinatesDistanceAndNeighbors_AreAccurate()
    {
        var mesh = new MeshTopology(4, 4);
        Assert.Equal(16, mesh.TileCount);
        Assert.Equal((3, 3), mesh.GetCoordinates(15));
        Assert.Equal(15, mesh.GetTileId(3, 3));
        Assert.Equal(6, mesh.ManhattanDistance(0, 15));
        Assert.True(mesh.IsEdgeTile(0));
        Assert.False(mesh.IsEdgeTile(5));

        Span<ushort> neighbors = stackalloc ushort[4];
        Assert.Equal(2, mesh.GetNeighbors(0, neighbors));
        Assert.Equal(4, mesh.GetNeighbors(5, neighbors));
    }

    [Fact]
    public void ChipSimulator_RejectsInvalidContainer()
    {
        var invalid = new LaeradrContainer(
            FormatVersion: 999,
            FeatureFlags: 0,
            Imports: [],
            Templates: [],
            ConstantChunks: [],
            EntryTemplateIndex: null);

        Assert.Throws<InvalidOperationException>(() => new ChipSimulator(invalid));
    }
}
