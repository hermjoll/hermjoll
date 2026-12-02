using System.Buffers.Binary;
using System.Text;
using Laeradr.Isa.Asm;
using Laeradr.Isa.Codec;
using Laeradr.Isa.Model;
using Laeradr.Isa.Validator;
using Xunit;

namespace Laeradr.Isa.Tests;

public sealed class AuditRegressionTests
{
    [Fact]
    public void Decode_RejectsOverlappingTemplatePayloadsAndOverlappingChunks()
    {
        var t0 = new NetTemplate(
            Name: "a",
            ContentHash: ContentHash.Zero,
            RootPortCount: 1,
            Seam: SeamMetadata.Default,
            Nodes: [NodeDescriptor.Era()],
            Wires: [new Wire(PortRef.Root(0), PortRef.Node(0, PortSlot.Principal))],
            ActivePairs: []);
        t0 = t0 with { ContentHash = LbcCodec.ComputeTemplateHash(t0) };

        var t1 = t0 with { Name = "b" };

        var c0 = ConstantChunk.Create(new byte[64], "c0");
        var c1Bytes = new byte[64];
        c1Bytes[0] = 0x55;
        var c1 = ConstantChunk.Create(c1Bytes, "c1");

        var container = new LaeradrContainer(
            LbcFormat.CurrentVersion,
            0,
            [],
            [t0, t1],
            [c0, c1],
            0);

        var valid = LbcCodec.Encode(container).Value!;

        // 1. Point template 1 directory entry to template 0's payload offset (overlap amplification attack).
        var tplDirOff = (int)BinaryPrimitives.ReadUInt32LittleEndian(valid.AsSpan(36, 4));
        var t0PayloadOff = BinaryPrimitives.ReadUInt32LittleEndian(valid.AsSpan(tplDirOff, 4));
        var overlappingTpl = (byte[])valid.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(overlappingTpl.AsSpan(tplDirOff + LbcFormat.TemplateDirEntrySize, 4), t0PayloadOff);

        var tplResult = LbcCodec.Decode(overlappingTpl);
        Assert.False(tplResult.IsSuccess);
        Assert.Contains(tplResult.Diagnostics, d => d.Code == "LBC010");

        // 2. Point chunk 1 directory entry to chunk 0's data offset (overlap amplification attack).
        var chunkDirOff = (int)BinaryPrimitives.ReadUInt32LittleEndian(valid.AsSpan(44, 4));
        var c0DataOff = BinaryPrimitives.ReadUInt32LittleEndian(valid.AsSpan(chunkDirOff + 32, 4));
        var overlappingChunk = (byte[])valid.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(overlappingChunk.AsSpan(chunkDirOff + LbcFormat.ChunkDirEntrySize + 32, 4), c0DataOff);

        var chunkResult = LbcCodec.Decode(overlappingChunk);
        Assert.False(chunkResult.IsSuccess);
        Assert.Contains(chunkResult.Diagnostics, d => d.Code == "LBC013");
    }

    [Fact]
    public void Validate_RejectsHugeRootPortCountWithoutOom()
    {
        var tpl = new NetTemplate(
            Name: "huge_roots",
            ContentHash: ContentHash.Zero,
            RootPortCount: uint.MaxValue,
            Seam: SeamMetadata.Default,
            Nodes: [],
            Wires: [],
            ActivePairs: []);

        var container = new LaeradrContainer(LbcFormat.CurrentVersion, 0, [], [tpl], [], 0);
        var result = IsaValidator.Validate(container);
        Assert.False(result.IsSuccess);
        Assert.Contains(result.Diagnostics, d => d.Code == "VAL026");
    }

    [Fact]
    public void Assemble_RejectsNumericExternalRefWithBit31Set()
    {
        const string source = """
            template @t roots 2
              node n0 : REF(#2147483648)
              wire root.0 <-> n0.p
              wire n0.a0 <-> root.1
            end
            """;

        var result = LasmAssembler.Assemble(source);
        Assert.False(result.IsSuccess);
        Assert.Contains(result.Diagnostics, d => d.Code == "ASM069");
    }

    [Fact]
    public void Assemble_RejectsUintMaxValueRootIndexWithoutWraparound()
    {
        const string source = """
            template @t
              node n0 : ERA
              wire root.4294967295 <-> n0.p
            end
            """;

        var result = LasmAssembler.Assemble(source);
        Assert.False(result.IsSuccess);
        Assert.Contains(result.Diagnostics, d => d.Code == "ASM082");
    }

    [Fact]
    public void Assemble_HandlesEscapedQuotesInStringsAndRejectsMalformedQuotes()
    {
        const string validSource = """
            chunk @escaped str "hello \"world\"; // not a comment \\ end\n" ; trailing comment
            template @t roots 1
              node n0 : CHUNK.CONST(@escaped)
              wire root.0 <-> n0.p
            end
            """;

        var ok = LasmAssembler.Assemble(validSource);
        Assert.True(ok.IsSuccess, string.Join('\n', ok.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var expected = Encoding.UTF8.GetBytes("hello \"world\"; // not a comment \\ end\n");
        Assert.True(ok.Value!.ConstantChunks[0].Data.Span[..expected.Length].SequenceEqual(expected));

        // Unescaped internal quote / trailing junk / unknown escape / dangling backslash must fail.
        Assert.Contains(LasmAssembler.Assemble("chunk @a str \"foo\"bar\"").Diagnostics, d => d.Code == "ASM036");
        Assert.Contains(LasmAssembler.Assemble("chunk @a str \"foo\" junk").Diagnostics, d => d.Code == "ASM036");
        Assert.Contains(LasmAssembler.Assemble("chunk @a str \"foo\\xbar\"").Diagnostics, d => d.Code == "ASM036");
        Assert.Contains(LasmAssembler.Assemble("chunk @a str \"foo\\\"").Diagnostics, d => d.Code == "ASM036");
        Assert.Contains(LasmAssembler.Assemble("chunk @a hex \"00\" \"11\"").Diagnostics, d => d.Code == "ASM032");
    }

    [Fact]
    public void DisassembleAssemble_AnonymousEntitiesAlongsideCollidingExplicitNamesRoundTripLosslessly()
    {
        var h0 = ContentHash.ComputeSha256("anon-imp"u8);
        var h1 = ContentHash.ComputeSha256("named-imp"u8);

        var c0Bytes = new byte[64];
        c0Bytes[0] = 0x11;
        var c1Bytes = new byte[64];
        c1Bytes[0] = 0x22;

        // Index 0 of imports/chunks/templates are anonymous (null / "");
        // index 1 uses the exact names ("imp0", "c0", "t0") that naive synthesis would collide with!
        var t0 = new NetTemplate(
            Name: string.Empty,
            ContentHash: ContentHash.Zero,
            RootPortCount: 2,
            Seam: SeamMetadata.Default,
            Nodes:
            [
                NodeDescriptor.Ref(RefTarget.ExternalImport(0)),
                NodeDescriptor.ChunkConst(0),
            ],
            Wires:
            [
                new Wire(PortRef.Root(0), PortRef.Node(0, PortSlot.Principal)),
                new Wire(PortRef.Node(0, PortSlot.Aux0), PortRef.Node(1, PortSlot.Principal)),
                new Wire(PortRef.Root(1), PortRef.Root(1)),
            ],
            ActivePairs: []);
        // Fix wiring on t0 so it is also valid under IsaValidator:
        t0 = new NetTemplate(
            Name: string.Empty,
            ContentHash: ContentHash.Zero,
            RootPortCount: 1,
            Seam: SeamMetadata.Default,
            Nodes:
            [
                NodeDescriptor.Ref(RefTarget.ExternalImport(0)),
                NodeDescriptor.ChunkConst(0),
            ],
            Wires:
            [
                new Wire(PortRef.Root(0), PortRef.Node(0, PortSlot.Principal)),
                new Wire(PortRef.Node(0, PortSlot.Aux0), PortRef.Node(1, PortSlot.Principal)),
            ],
            ActivePairs: []);
        t0 = t0 with { ContentHash = LbcCodec.ComputeTemplateHash(t0) };

        var t1 = new NetTemplate(
            Name: "t0",
            ContentHash: ContentHash.Zero,
            RootPortCount: 2,
            Seam: SeamMetadata.Default,
            Nodes:
            [
                NodeDescriptor.Ref(RefTarget.LocalTemplate(0), auxCount: 2),
                NodeDescriptor.Ref(RefTarget.ExternalImport(1)),
                NodeDescriptor.ChunkConst(1),
            ],
            Wires:
            [
                new Wire(PortRef.Root(0), PortRef.Node(0, PortSlot.Principal)),
                new Wire(PortRef.Node(0, PortSlot.Aux0), PortRef.Node(1, PortSlot.Principal)),
                new Wire(PortRef.Node(1, PortSlot.Aux0), PortRef.Node(2, PortSlot.Principal)),
                new Wire(PortRef.Node(0, PortSlot.Aux1), PortRef.Root(1)),
            ],
            ActivePairs: []);
        t1 = t1 with { ContentHash = LbcCodec.ComputeTemplateHash(t1) };

        var original = new LaeradrContainer(
            LbcFormat.CurrentVersion,
            0,
            [new ImportEntry(h0, 0, null), new ImportEntry(h1, 1, "imp0")],
            [t0, t1],
            [ConstantChunk.Create(c0Bytes, null), ConstantChunk.Create(c1Bytes, "c0")],
            EntryTemplateIndex: 0);

        Assert.True(IsaValidator.Validate(original).IsSuccess);

        var lasm1 = LasmDisassembler.Disassemble(original);
        var reassembled = LasmAssembler.Assemble(lasm1);
        Assert.True(reassembled.IsSuccess, string.Join('\n', reassembled.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var container2 = reassembled.Value!;
        Assert.True(IsaValidator.Validate(container2).IsSuccess);

        // Verify anonymous names were preserved verbatim (null / ""), NOT mutated!
        Assert.Null(container2.Imports[0].Alias);
        Assert.Equal("imp0", container2.Imports[1].Alias);
        Assert.Null(container2.ConstantChunks[0].Name);
        Assert.Equal("c0", container2.ConstantChunks[1].Name);
        Assert.Equal(string.Empty, container2.Templates[0].Name);
        Assert.Equal("t0", container2.Templates[1].Name);
        Assert.Equal(0u, container2.EntryTemplateIndex);

        // Verify byte-for-byte binary and canonical .lasm equality.
        var bin1 = LbcCodec.Encode(original).Value!;
        var bin2 = LbcCodec.Encode(container2).Value!;
        Assert.Equal(bin1, bin2);

        var decoded = LbcCodec.Decode(bin2).Value!;
        Assert.Equal(lasm1, LasmDisassembler.Disassemble(decoded));
    }
}
