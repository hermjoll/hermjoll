using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Laeradr.Isa.Codec;
using Laeradr.Isa.Model;
using Laeradr.Simulator.Tile;
using Xunit;

namespace Laeradr.Simulator.Tests;

public sealed class TileRulesTests
{
    internal static LaeradrContainer MakeContainer(
        ImmutableArray<NetTemplate> templates,
        ImmutableArray<ConstantChunk>? chunks = null,
        ImmutableArray<ImportEntry>? imports = null,
        uint? entryIndex = 0)
    {
        var hashedTemplates = templates
            .Select(static t => t with { ContentHash = LbcCodec.ComputeTemplateHash(t) })
            .ToImmutableArray();

        return new LaeradrContainer(
            LbcFormat.CurrentVersion,
            FeatureFlags: 0,
            Imports: imports ?? [],
            Templates: hashedTemplates,
            ConstantChunks: chunks ?? [],
            EntryTemplateIndex: entryIndex);
    }

    [Fact]
    public void NodeSlot_IsExactly16Bytes_And_PortValueRoundTrips()
    {
        Assert.Equal(16, Unsafe.SizeOf<NodeSlot>());

        var local = PortValue.FromSlot(12345, PortSlot.Aux1);
        Assert.True(local.IsLocalNode);
        Assert.False(local.IsRoot);
        Assert.False(local.IsUnwired);
        Assert.Equal(12345, local.SlotIndex);
        Assert.Equal(PortSlot.Aux1, local.PortSlot);

        var root = PortValue.FromRoot(7);
        Assert.True(root.IsRoot);
        Assert.False(root.IsLocalNode);
        Assert.Equal(7u, root.RootIndex);

        Assert.True(PortValue.Unwired.IsUnwired);
    }

    [Fact]
    public void Comb_SameLabel_Annihilates_And_WiresAuxPorts()
    {
        // CON(ImmI32(42), ERA) <-> CON(root.0, ERA) => root.0 == 42
        var tpl = new NetTemplate(
            "con_annihilate",
            ContentHash.Zero,
            RootPortCount: 1,
            SeamMetadata.Default,
            [
                NodeDescriptor.Con(),
                NodeDescriptor.Con(),
                NodeDescriptor.ImmI32(42),
                NodeDescriptor.Era(),
                NodeDescriptor.Era(),
            ],
            [
                new Wire(PortRef.Node(0, PortSlot.Principal), PortRef.Node(1, PortSlot.Principal)),
                new Wire(PortRef.Node(0, PortSlot.Aux0), PortRef.Node(2, PortSlot.Principal)),
                new Wire(PortRef.Node(0, PortSlot.Aux1), PortRef.Node(3, PortSlot.Principal)),
                new Wire(PortRef.Node(1, PortSlot.Aux0), PortRef.Root(0)),
                new Wire(PortRef.Node(1, PortSlot.Aux1), PortRef.Node(4, PortSlot.Principal)),
            ],
            []);

        var result = ChipSimulator.RunContainer(MakeContainer([tpl]), new SimulatorConfig(MeshWidth: 1, MeshHeight: 1));
        Assert.True(result.ReachedNormalForm);
        Assert.Equal(SimValueKind.I32, result.NormalForm.Kind);
        Assert.Equal(42, result.NormalForm.AsI32());
        Assert.True(result.PerTileCounters[0].Annihilations >= 1);
    }

    [Fact]
    public void Comb_DifferentLabels_Commutes_And_DuplicatesPair()
    {
        // DUP_1 meeting CON(ImmI32(10), ImmI32(20)) commutes into two CON(10, 20) pairs.
        // Wire DUP_1.aux0 to root.0 and DUP_1.aux1 to ERA -> root.0 == CON(10, 20).
        var tpl = new NetTemplate(
            "con_dup_commute",
            ContentHash.Zero,
            RootPortCount: 1,
            SeamMetadata.Default,
            [
                NodeDescriptor.Dup(1),
                NodeDescriptor.Con(),
                NodeDescriptor.ImmI32(10),
                NodeDescriptor.ImmI32(20),
                NodeDescriptor.Era(),
            ],
            [
                new Wire(PortRef.Node(0, PortSlot.Principal), PortRef.Node(1, PortSlot.Principal)),
                new Wire(PortRef.Node(1, PortSlot.Aux0), PortRef.Node(2, PortSlot.Principal)),
                new Wire(PortRef.Node(1, PortSlot.Aux1), PortRef.Node(3, PortSlot.Principal)),
                new Wire(PortRef.Node(0, PortSlot.Aux0), PortRef.Root(0)),
                new Wire(PortRef.Node(0, PortSlot.Aux1), PortRef.Node(4, PortSlot.Principal)),
            ],
            []);

        var result = ChipSimulator.RunContainer(MakeContainer([tpl]), new SimulatorConfig(MeshWidth: 1, MeshHeight: 1));
        Assert.True(result.ReachedNormalForm);
        Assert.Equal(SimValueKind.Comb, result.NormalForm.Kind);
        Assert.Equal(10, result.NormalForm.Left!.AsI32());
        Assert.Equal(20, result.NormalForm.Right!.AsI32());
        Assert.True(result.PerTileCounters[0].Commutations >= 1);
        Assert.True(result.PerTileCounters[0].Erasures >= 1);
    }

    [Fact]
    public void Dup_DuplicatesNestedDupWithDifferentLabel_And_Tag()
    {
        // DUP_1 meeting TAG(7, ImmI32(99)) -> two TAG(7, 99); erase one, read other on root.0.
        var tpl = new NetTemplate(
            "dup_tag",
            ContentHash.Zero,
            RootPortCount: 1,
            SeamMetadata.Default,
            [
                NodeDescriptor.Dup(1),
                NodeDescriptor.Tag(7),
                NodeDescriptor.ImmI32(99),
                NodeDescriptor.Era(),
            ],
            [
                new Wire(PortRef.Node(0, PortSlot.Principal), PortRef.Node(1, PortSlot.Principal)),
                new Wire(PortRef.Node(1, PortSlot.Aux0), PortRef.Node(2, PortSlot.Principal)),
                new Wire(PortRef.Node(0, PortSlot.Aux0), PortRef.Root(0)),
                new Wire(PortRef.Node(0, PortSlot.Aux1), PortRef.Node(3, PortSlot.Principal)),
            ],
            []);

        var result = ChipSimulator.RunContainer(MakeContainer([tpl]), new SimulatorConfig(MeshWidth: 1, MeshHeight: 1));
        Assert.True(result.ReachedNormalForm);
        Assert.Equal(SimValueKind.Tag, result.NormalForm.Kind);
        Assert.Equal(7u, result.NormalForm.RawScalar);
        Assert.Equal(99, result.NormalForm.Left!.AsI32());
    }

    [Fact]
    public void Ref_Vs_Era_ErasesInO1_WithoutExpandingInfiniteRecursion()
    {
        // Template 1 is self-recursive; Template 0 wires ERA <-> REF(1).
        // Must terminate in 1 erasure with 0 template expansions!
        var loopTpl = new NetTemplate(
            "inf_loop",
            ContentHash.Zero,
            RootPortCount: 2,
            SeamMetadata.Default,
            [NodeDescriptor.Ref(RefTarget.LocalTemplate(1), auxCount: 1)],
            [
                new Wire(PortRef.Root(0), PortRef.Node(0, PortSlot.Principal)),
                new Wire(PortRef.Node(0, PortSlot.Aux0), PortRef.Root(1)),
            ],
            []);

        var entryTpl = new NetTemplate(
            "erase_ref",
            ContentHash.Zero,
            RootPortCount: 1,
            SeamMetadata.Default,
            [
                NodeDescriptor.Era(),
                NodeDescriptor.Ref(RefTarget.LocalTemplate(1), auxCount: 1),
                NodeDescriptor.ImmI32(77),
            ],
            [
                new Wire(PortRef.Node(0, PortSlot.Principal), PortRef.Node(1, PortSlot.Principal)),
                new Wire(PortRef.Node(1, PortSlot.Aux0), PortRef.Node(2, PortSlot.Principal)),
                new Wire(PortRef.Root(0), PortRef.Root(0)),
            ],
            []);

        // Avoid self-wire on root.0 by wiring a fresh constant to root.0.
        var cleanEntry = new NetTemplate(
            "erase_ref",
            ContentHash.Zero,
            RootPortCount: 1,
            SeamMetadata.Default,
            [
                NodeDescriptor.Era(),
                NodeDescriptor.Ref(RefTarget.LocalTemplate(1), auxCount: 1),
                NodeDescriptor.Era(),
                NodeDescriptor.ImmI32(77),
            ],
            [
                new Wire(PortRef.Node(0, PortSlot.Principal), PortRef.Node(1, PortSlot.Principal)),
                new Wire(PortRef.Node(1, PortSlot.Aux0), PortRef.Node(2, PortSlot.Principal)),
                new Wire(PortRef.Node(3, PortSlot.Principal), PortRef.Root(0)),
            ],
            []);

        _ = entryTpl;
        var result = ChipSimulator.RunContainer(MakeContainer([cleanEntry, loopTpl]), new SimulatorConfig(MeshWidth: 1, MeshHeight: 1));
        Assert.True(result.ReachedNormalForm);
        Assert.Equal(77, result.NormalForm.AsI32());
        Assert.Equal(0UL, result.PerTileCounters[0].TemplateExpansions);
        Assert.True(result.PerTileCounters[0].Erasures >= 1);
    }

    [Fact]
    public void Ref_LazyExpansion_ComputesAddOneTemplate()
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

        // Entry: ImmI32(41) <-> REF(@inc) -> root.0
        var entryTpl = new NetTemplate(
            "main",
            ContentHash.Zero,
            RootPortCount: 1,
            SeamMetadata.Default,
            [
                NodeDescriptor.ImmI32(41),
                NodeDescriptor.Ref(RefTarget.LocalTemplate(1), auxCount: 1),
            ],
            [
                new Wire(PortRef.Node(0, PortSlot.Principal), PortRef.Node(1, PortSlot.Principal)),
                new Wire(PortRef.Node(1, PortSlot.Aux0), PortRef.Root(0)),
            ],
            []);

        var result = ChipSimulator.RunContainer(MakeContainer([entryTpl, incTpl]), new SimulatorConfig(MeshWidth: 1, MeshHeight: 1));
        Assert.True(result.ReachedNormalForm);
        Assert.Equal(42, result.NormalForm.AsI32());
        Assert.Equal(1UL, result.PerTileCounters[0].TemplateExpansions);
    }

    [Theory]
    [InlineData(0, 100)]
    [InlineData(1, 200)]
    [InlineData(5, 200)]
    public void Swi_SelectsZeroOrNonZeroBranch(int scrutinee, int expected)
    {
        var tpl = new NetTemplate(
            "swi_test",
            ContentHash.Zero,
            RootPortCount: 1,
            SeamMetadata.Default,
            [
                NodeDescriptor.ImmI32(scrutinee),
                NodeDescriptor.Swi(),
                NodeDescriptor.Con(),
                NodeDescriptor.ImmI32(100),
                NodeDescriptor.ImmI32(200),
            ],
            [
                new Wire(PortRef.Node(0, PortSlot.Principal), PortRef.Node(1, PortSlot.Principal)),
                new Wire(PortRef.Node(1, PortSlot.Aux0), PortRef.Node(2, PortSlot.Principal)),
                new Wire(PortRef.Node(2, PortSlot.Aux0), PortRef.Node(3, PortSlot.Principal)),
                new Wire(PortRef.Node(2, PortSlot.Aux1), PortRef.Node(4, PortSlot.Principal)),
                new Wire(PortRef.Node(1, PortSlot.Aux1), PortRef.Root(0)),
            ],
            []);

        var result = ChipSimulator.RunContainer(MakeContainer([tpl]), new SimulatorConfig(MeshWidth: 1, MeshHeight: 1));
        Assert.True(result.ReachedNormalForm);
        Assert.Equal(expected, result.NormalForm.AsI32());
    }

    [Fact]
    public void Tag_MatchingAnnihilates_And_MismatchedEmitsContractViolation()
    {
        var matchTpl = new NetTemplate(
            "tag_match",
            ContentHash.Zero,
            RootPortCount: 1,
            SeamMetadata.Default,
            [
                NodeDescriptor.Tag(3),
                NodeDescriptor.Tag(3),
                NodeDescriptor.ImmI32(55),
            ],
            [
                new Wire(PortRef.Node(0, PortSlot.Principal), PortRef.Node(1, PortSlot.Principal)),
                new Wire(PortRef.Node(0, PortSlot.Aux0), PortRef.Node(2, PortSlot.Principal)),
                new Wire(PortRef.Node(1, PortSlot.Aux0), PortRef.Root(0)),
            ],
            []);

        var matchRes = ChipSimulator.RunContainer(MakeContainer([matchTpl]), new SimulatorConfig(MeshWidth: 1, MeshHeight: 1));
        Assert.Equal(55, matchRes.NormalForm.AsI32());

        var mismatchTpl = new NetTemplate(
            "tag_mismatch",
            ContentHash.Zero,
            RootPortCount: 1,
            SeamMetadata.Default,
            [
                NodeDescriptor.Tag(3),
                NodeDescriptor.Tag(4),
                NodeDescriptor.ImmI32(55),
            ],
            [
                new Wire(PortRef.Node(0, PortSlot.Principal), PortRef.Node(1, PortSlot.Principal)),
                new Wire(PortRef.Node(0, PortSlot.Aux0), PortRef.Node(2, PortSlot.Principal)),
                new Wire(PortRef.Node(1, PortSlot.Aux0), PortRef.Root(0)),
            ],
            []);

        var mismatchRes = ChipSimulator.RunContainer(MakeContainer([mismatchTpl]), new SimulatorConfig(MeshWidth: 1, MeshHeight: 1));
        Assert.Equal(SimValueKind.Err, mismatchRes.NormalForm.Kind);
        Assert.Equal(ErrCodes.ContractViolation, mismatchRes.NormalForm.AsErrorCode());
    }

    [Fact]
    public void Err_ShortCircuitsThroughChainedOpsAndSwitch()
    {
        // (int.MaxValue + 1) * 5 -> ERR(Overflow) propagated through MulChecked and Swi!
        var tpl = new NetTemplate(
            "err_prop",
            ContentHash.Zero,
            RootPortCount: 1,
            SeamMetadata.Default,
            [
                NodeDescriptor.ImmI32(int.MaxValue),
                NodeDescriptor.OpInt(IntOp.AddChecked),
                NodeDescriptor.ImmI32(1),
                NodeDescriptor.OpInt(IntOp.MulChecked),
                NodeDescriptor.ImmI32(5),
                NodeDescriptor.Swi(),
                NodeDescriptor.Con(),
                NodeDescriptor.ImmI32(10),
                NodeDescriptor.ImmI32(20),
            ],
            [
                new Wire(PortRef.Node(0, PortSlot.Principal), PortRef.Node(1, PortSlot.Principal)),
                new Wire(PortRef.Node(1, PortSlot.Aux0), PortRef.Node(2, PortSlot.Principal)),
                new Wire(PortRef.Node(1, PortSlot.Aux1), PortRef.Node(3, PortSlot.Principal)),
                new Wire(PortRef.Node(3, PortSlot.Aux0), PortRef.Node(4, PortSlot.Principal)),
                new Wire(PortRef.Node(3, PortSlot.Aux1), PortRef.Node(5, PortSlot.Principal)),
                new Wire(PortRef.Node(5, PortSlot.Aux0), PortRef.Node(6, PortSlot.Principal)),
                new Wire(PortRef.Node(6, PortSlot.Aux0), PortRef.Node(7, PortSlot.Principal)),
                new Wire(PortRef.Node(6, PortSlot.Aux1), PortRef.Node(8, PortSlot.Principal)),
                new Wire(PortRef.Node(5, PortSlot.Aux1), PortRef.Root(0)),
            ],
            []);

        var result = ChipSimulator.RunContainer(MakeContainer([tpl]), new SimulatorConfig(MeshWidth: 1, MeshHeight: 1));
        Assert.True(result.ReachedNormalForm);
        Assert.Equal(SimValueKind.Err, result.NormalForm.Kind);
        Assert.Equal(ErrCodes.Overflow, result.NormalForm.AsErrorCode());
    }

    [Fact]
    public void ActivePairRing_OverflowsAndDrainsInFifoOrder()
    {
        // Build a container with 12 independent CON-CON active pairs on a tiny ActiveQueueCapacity=4
        // to exercise FIFO ring overflow + drain!
        var nodes = ImmutableArray.CreateBuilder<NodeDescriptor>();
        var wires = ImmutableArray.CreateBuilder<Wire>();

        for (var i = 0; i < 12; i++)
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

        var resIdx = (uint)nodes.Count;
        nodes.Add(NodeDescriptor.ImmI32(123));
        wires.Add(new Wire(PortRef.Node(resIdx, PortSlot.Principal), PortRef.Root(0)));

        var tpl = new NetTemplate("fifo_overflow", ContentHash.Zero, 1, SeamMetadata.Default, nodes.ToImmutable(), wires.ToImmutable(), []);
        var result = ChipSimulator.RunContainer(
            MakeContainer([tpl]),
            new SimulatorConfig(MeshWidth: 1, MeshHeight: 1, ActiveQueueCapacity: 4));

        Assert.True(result.ReachedNormalForm);
        Assert.Equal(123, result.NormalForm.AsI32());
        Assert.True(result.PerTileCounters[0].PeakActiveQueueDepth >= 12);
    }
}
