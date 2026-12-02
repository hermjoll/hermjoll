using System.Collections.Immutable;
using Laeradr.Isa.Codec;
using Laeradr.Isa.Model;
using Laeradr.Isa.Validator;
using Xunit;

namespace Laeradr.Isa.Tests;

public sealed class IsaValidatorTests
{
    private static LaeradrContainer MakeValidContainer()
    {
        var tpl = new NetTemplate(
            Name: "id",
            ContentHash: ContentHash.Zero,
            RootPortCount: 2,
            Seam: new SeamMetadata(2, 1, 1, PlacementHint.Pin),
            Nodes: [NodeDescriptor.Tag(1)],
            Wires:
            [
                new Wire(PortRef.Root(0), PortRef.Node(0, PortSlot.Principal)),
                new Wire(PortRef.Node(0, PortSlot.Aux0), PortRef.Root(1)),
            ],
            ActivePairs: []);
        tpl = tpl with { ContentHash = LbcCodec.ComputeTemplateHash(tpl) };

        return new LaeradrContainer(
            LbcFormat.CurrentVersion,
            0,
            [],
            [tpl],
            [ConstantChunk.Create(new byte[64], "c0")],
            0);
    }

    [Fact]
    public void Validate_AcceptsValidContainer()
    {
        var result = IsaValidator.Validate(MakeValidContainer());
        Assert.True(result.IsSuccess);
    }

    [Fact]
    public void Validate_RejectsRawCapInUnprivilegedMode_AllowsInPrivilegedBootMode()
    {
        var tpl = new NetTemplate(
            Name: "forge_cap",
            ContentHash: ContentHash.Zero,
            RootPortCount: 1,
            Seam: SeamMetadata.Default,
            Nodes: [NodeDescriptor.Cap(targetId: 1, generation: 1, permissions: 0xFFFF)],
            Wires: [new Wire(PortRef.Root(0), PortRef.Node(0, PortSlot.Principal))],
            ActivePairs: []);
        tpl = tpl with { ContentHash = LbcCodec.ComputeTemplateHash(tpl) };

        var container = new LaeradrContainer(LbcFormat.CurrentVersion, 0, [], [tpl], [], 0);

        var unpriv = IsaValidator.Validate(container);
        Assert.False(unpriv.IsSuccess);
        Assert.Contains(unpriv.Diagnostics, d => d.Code == "VAL020");

        var priv = IsaValidator.Validate(container, ValidationOptions.PrivilegedBootImage);
        Assert.True(priv.IsSuccess);
    }

    [Fact]
    public void Validate_ContainerLevelInvariants()
    {
        var valid = MakeValidContainer();

        Assert.Contains(IsaValidator.Validate(valid with { FormatVersion = 2 }).Diagnostics, d => d.Code == "VAL001");
        Assert.Contains(IsaValidator.Validate(valid with { FeatureFlags = 1 }).Diagnostics, d => d.Code == "VAL002");
        Assert.True(IsaValidator.Validate(valid with { FeatureFlags = 1 }, new ValidationOptions(RequireZeroFeatureFlags: false)).IsSuccess);
        Assert.Contains(IsaValidator.Validate(valid with { EntryTemplateIndex = 5 }).Diagnostics, d => d.Code == "VAL003");

        var badChunkLen = valid with { ConstantChunks = [ConstantChunk.Create(new byte[32], "short")] };
        Assert.Contains(IsaValidator.Validate(badChunkLen).Diagnostics, d => d.Code == "VAL004");

        var badChunkHash = valid with { ConstantChunks = [new ConstantChunk(new ContentHash(1, 2, 3, 4), new byte[64], "bad")] };
        Assert.Contains(IsaValidator.Validate(badChunkHash).Diagnostics, d => d.Code == "VAL005");
    }

    [Fact]
    public void Validate_SeamMetadataAndTemplateHashInvariants()
    {
        var valid = MakeValidContainer();
        var tpl = valid.Templates[0];

        var badHint = valid with { Templates = [tpl with { ContentHash = ContentHash.Zero, Seam = tpl.Seam with { PlacementHint = (PlacementHint)99 } }] };
        Assert.Contains(IsaValidator.Validate(badHint).Diagnostics, d => d.Code == "VAL006");

        var badWidth = valid with { Templates = [tpl with { ContentHash = ContentHash.Zero, Seam = tpl.Seam with { BoundaryWidth = 5 } }] };
        Assert.Contains(IsaValidator.Validate(badWidth).Diagnostics, d => d.Code == "VAL007");

        var badSlots = valid with
        {
            Templates =
            [
                tpl with
                {
                    ContentHash = ContentHash.Zero,
                    Nodes = [NodeDescriptor.Era(), NodeDescriptor.Era()],
                    Wires =
                    [
                        new Wire(PortRef.Root(0), PortRef.Node(0, PortSlot.Principal)),
                        new Wire(PortRef.Root(1), PortRef.Node(1, PortSlot.Principal)),
                    ],
                    Seam = new SeamMetadata(2, 1, 1, PlacementHint.None),
                },
            ],
        };
        Assert.Contains(IsaValidator.Validate(badSlots).Diagnostics, d => d.Code == "VAL008");

        var badHash = valid with { Templates = [tpl with { ContentHash = new ContentHash(9, 9, 9, 9) }] };
        Assert.Contains(IsaValidator.Validate(badHash).Diagnostics, d => d.Code == "VAL009");
    }

    [Fact]
    public void Validate_WiringLinearityInvariants()
    {
        var valid = MakeValidContainer();
        var tpl = valid.Templates[0];

        // VAL025: Self-loop on exact same port
        var selfLoop = valid with
        {
            Templates = [tpl with { ContentHash = ContentHash.Zero, Wires = [new Wire(PortRef.Root(0), PortRef.Root(0))] }],
        };
        Assert.Contains(IsaValidator.Validate(selfLoop).Diagnostics, d => d.Code == "VAL025");

        // VAL021: Out-of-range root port
        var badRoot = valid with
        {
            Templates = [tpl with { ContentHash = ContentHash.Zero, Wires = [new Wire(PortRef.Root(9), PortRef.Node(0, PortSlot.Principal))] }],
        };
        Assert.Contains(IsaValidator.Validate(badRoot).Diagnostics, d => d.Code == "VAL021");

        // VAL022: Non-Principal root slot
        var badRootSlot = valid with
        {
            Templates = [tpl with { ContentHash = ContentHash.Zero, Wires = [new Wire(new PortRef(true, 0, PortSlot.Aux0), PortRef.Node(0, PortSlot.Principal))] }],
        };
        Assert.Contains(IsaValidator.Validate(badRootSlot).Diagnostics, d => d.Code == "VAL022");

        // VAL023: Out-of-range node index
        var badNode = valid with
        {
            Templates = [tpl with { ContentHash = ContentHash.Zero, Wires = [new Wire(PortRef.Root(0), PortRef.Node(99, PortSlot.Principal))] }],
        };
        Assert.Contains(IsaValidator.Validate(badNode).Diagnostics, d => d.Code == "VAL023");

        // VAL024: Port slot exceeding node aux arity
        var badSlot = valid with
        {
            Templates = [tpl with { ContentHash = ContentHash.Zero, Wires = [new Wire(PortRef.Root(0), PortRef.Node(0, PortSlot.Aux1))] }],
        };
        Assert.Contains(IsaValidator.Validate(badSlot).Diagnostics, d => d.Code == "VAL024");

        // VAL026 & VAL028: Dangling root and node ports
        var dangling = valid with
        {
            Templates = [tpl with { ContentHash = ContentHash.Zero, Wires = [] }],
        };
        var danglingDiags = IsaValidator.Validate(dangling).Diagnostics;
        Assert.Contains(danglingDiags, d => d.Code == "VAL026");
        Assert.Contains(danglingDiags, d => d.Code == "VAL028");

        // VAL027 & VAL029: Multiply-wired root and node ports
        var multiWired = valid with
        {
            Templates =
            [
                tpl with
                {
                    ContentHash = ContentHash.Zero,
                    Wires =
                    [
                        new Wire(PortRef.Root(0), PortRef.Node(0, PortSlot.Principal)),
                        new Wire(PortRef.Root(0), PortRef.Node(0, PortSlot.Principal)),
                        new Wire(PortRef.Root(1), PortRef.Node(0, PortSlot.Aux0)),
                    ],
                },
            ],
        };
        var multiDiags = IsaValidator.Validate(multiWired).Diagnostics;
        Assert.Contains(multiDiags, d => d.Code == "VAL027");
        Assert.Contains(multiDiags, d => d.Code == "VAL029");
    }

    [Fact]
    public void Validate_NodeKindAritySubOpRefAndImmediateInvariants()
    {
        static ImmutableArray<IsaDiagnostic> CheckSingleNode(NodeDescriptor node)
        {
            var tpl = new NetTemplate(
                "n",
                ContentHash.Zero,
                RootPortCount: 0,
                SeamMetadata.Default,
                Nodes: [node],
                Wires: [],
                ActivePairs: []);
            var c = new LaeradrContainer(LbcFormat.CurrentVersion, 0, [], [tpl], [], null);
            return IsaValidator.Validate(c).Diagnostics;
        }

        Assert.Contains(CheckSingleNode(new NodeDescriptor((NodeKind)200, 0, 0, 0)), d => d.Code == "VAL010");
        Assert.Contains(CheckSingleNode(new NodeDescriptor(NodeKind.Comb, 3, 0, 0)), d => d.Code == "VAL011");
        Assert.Contains(CheckSingleNode(new NodeDescriptor(NodeKind.Comb, 2, 0, 99)), d => d.Code == "VAL012");
        Assert.Contains(CheckSingleNode(new NodeDescriptor(NodeKind.Ref, 0, 0, 0)), d => d.Code == "VAL011");
        Assert.Contains(CheckSingleNode(NodeDescriptor.Ref(RefTarget.LocalTemplate(5))), d => d.Code == "VAL013");
        Assert.Contains(CheckSingleNode(NodeDescriptor.Ref(RefTarget.ExternalImport(0))), d => d.Code == "VAL013");
        Assert.Contains(CheckSingleNode(new NodeDescriptor(NodeKind.Num64, 0, 99, 0)), d => d.Code == "VAL014");
        Assert.Contains(CheckSingleNode(new NodeDescriptor(NodeKind.Err, 0, 0, 0)), d => d.Code == "VAL014");
        Assert.Contains(CheckSingleNode(new NodeDescriptor(NodeKind.OpInt, 2, 99, 0)), d => d.Code == "VAL014");
        Assert.Contains(CheckSingleNode(new NodeDescriptor(NodeKind.OpBit, 2, 99, 0)), d => d.Code == "VAL014");
        Assert.Contains(CheckSingleNode(new NodeDescriptor(NodeKind.OpCmp, 2, 99, 0)), d => d.Code == "VAL014");
        Assert.Contains(CheckSingleNode(new NodeDescriptor(NodeKind.OpFlt, 2, 99, 0)), d => d.Code == "VAL014");
        Assert.Contains(CheckSingleNode(new NodeDescriptor(NodeKind.Chunk, 0, 99, 0)), d => d.Code == "VAL014");
        Assert.Contains(CheckSingleNode(NodeDescriptor.ChunkConst(5)), d => d.Code == "VAL015");
        Assert.Contains(CheckSingleNode(new NodeDescriptor(NodeKind.Chunk, 0, (ushort)ChunkOp.LoadElem, 0)), d => d.Code == "VAL011");
        Assert.Contains(CheckSingleNode(new NodeDescriptor(NodeKind.Chunk, 2, (ushort)ChunkOp.LoadElem, 1)), d => d.Code == "VAL014");
        Assert.Contains(CheckSingleNode(new NodeDescriptor(NodeKind.Proxy, 1, 1, 0)), d => d.Code == "VAL014");
        Assert.Contains(CheckSingleNode(new NodeDescriptor(NodeKind.ExtMem, 2, 99, 0)), d => d.Code == "VAL014");
        Assert.Contains(CheckSingleNode(new NodeDescriptor(NodeKind.Tag, 1, 1, 0)), d => d.Code == "VAL014");
        Assert.Contains(CheckSingleNode(new NodeDescriptor(NodeKind.Era, 0, 1, 0)), d => d.Code == "VAL014");
        Assert.Contains(CheckSingleNode(new NodeDescriptor(NodeKind.ImmI8, 0, 0, 300)), d => d.Code == "VAL016");
        Assert.Contains(CheckSingleNode(new NodeDescriptor(NodeKind.ImmI16, 0, 0, 70000)), d => d.Code == "VAL016");
        Assert.Contains(CheckSingleNode(new NodeDescriptor(NodeKind.ImmI32, 0, 0, 1UL << 33)), d => d.Code == "VAL016");
        Assert.Contains(CheckSingleNode(new NodeDescriptor(NodeKind.ImmBool, 0, 0, 2)), d => d.Code == "VAL016");
    }

    [Fact]
    public void Validate_ActivePairInvariants()
    {
        var baseTpl = new NetTemplate(
            "ap",
            ContentHash.Zero,
            RootPortCount: 0,
            SeamMetadata.Default,
            Nodes: [NodeDescriptor.Era(), NodeDescriptor.Era()],
            Wires: [new Wire(PortRef.Node(0, PortSlot.Principal), PortRef.Node(1, PortSlot.Principal))],
            ActivePairs: [new ActivePair(0, 1)]);

        var valid = new LaeradrContainer(LbcFormat.CurrentVersion, 0, [], [baseTpl], [], 0);
        Assert.True(IsaValidator.Validate(valid).IsSuccess);

        // VAL030: Invalid/identical active pair
        var selfActive = valid with { Templates = [baseTpl with { ActivePairs = [new ActivePair(0, 0)] }] };
        Assert.Contains(IsaValidator.Validate(selfActive).Diagnostics, d => d.Code == "VAL030");

        // VAL032: Duplicate active pair
        var dupActive = valid with { Templates = [baseTpl with { ActivePairs = [new ActivePair(0, 1), new ActivePair(1, 0)] }] };
        Assert.Contains(IsaValidator.Validate(dupActive).Diagnostics, d => d.Code == "VAL032");

        // VAL031: Not wired principal-to-principal
        var notPrincipal = valid with
        {
            Templates =
            [
                new NetTemplate(
                    "ap2",
                    ContentHash.Zero,
                    RootPortCount: 2,
                    SeamMetadata.Default,
                    Nodes: [NodeDescriptor.Era(), NodeDescriptor.Era()],
                    Wires:
                    [
                        new Wire(PortRef.Root(0), PortRef.Node(0, PortSlot.Principal)),
                        new Wire(PortRef.Root(1), PortRef.Node(1, PortSlot.Principal)),
                    ],
                    ActivePairs: [new ActivePair(0, 1)]),
            ],
        };
        Assert.Contains(IsaValidator.Validate(notPrincipal).Diagnostics, d => d.Code == "VAL031");
    }
}
