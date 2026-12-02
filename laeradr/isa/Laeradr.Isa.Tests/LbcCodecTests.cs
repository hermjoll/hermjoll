using System.Buffers.Binary;
using System.Collections.Immutable;
using Laeradr.Isa.Codec;
using Laeradr.Isa.Model;
using Xunit;

namespace Laeradr.Isa.Tests;

public sealed class LbcCodecTests
{
    private static LaeradrContainer CreateSampleContainer(
        string? importAlias = "ext_fn",
        string? chunkName = "c0",
        string templateName = "main")
    {
        var chunkBytes = new byte[128];
        for (var i = 0; i < chunkBytes.Length; i++)
        {
            chunkBytes[i] = (byte)(i * 7 + 3);
        }

        var importHash = ContentHash.ComputeSha256("external-bundle-v1"u8);

        var t0 = new NetTemplate(
            Name: templateName,
            ContentHash: ContentHash.Zero,
            RootPortCount: 2,
            Seam: new SeamMetadata(2, 12, 4, PlacementHint.Together),
            Nodes:
            [
                NodeDescriptor.OpInt(IntOp.AddChecked),
                NodeDescriptor.ImmI32(42),
                NodeDescriptor.Era(),
                NodeDescriptor.ChunkConst(0),
            ],
            Wires:
            [
                new Wire(PortRef.Root(0), PortRef.Node(0, PortSlot.Principal)),
                new Wire(PortRef.Node(0, PortSlot.Aux0), PortRef.Node(1, PortSlot.Principal)),
                new Wire(PortRef.Node(0, PortSlot.Aux1), PortRef.Root(1)),
                new Wire(PortRef.Node(2, PortSlot.Principal), PortRef.Node(3, PortSlot.Principal)),
            ],
            ActivePairs: [new ActivePair(2, 3)]);

        t0 = t0 with { ContentHash = LbcCodec.ComputeTemplateHash(t0) };

        return new LaeradrContainer(
            FormatVersion: LbcFormat.CurrentVersion,
            FeatureFlags: 0,
            Imports: [new ImportEntry(importHash, 3, importAlias)],
            Templates: [t0],
            ConstantChunks: [ConstantChunk.Create(chunkBytes, chunkName)],
            EntryTemplateIndex: 0);
    }

    [Fact]
    public void EncodeDecode_RoundTripIsCanonicalAndDeterministic()
    {
        var original = CreateSampleContainer();

        var enc1 = LbcCodec.Encode(original);
        Assert.True(enc1.IsSuccess);
        Assert.NotNull(enc1.Value);

        var dec1 = LbcCodec.Decode(enc1.Value);
        Assert.True(dec1.IsSuccess);
        Assert.NotNull(dec1.Value);

        var enc2 = LbcCodec.Encode(dec1.Value);
        Assert.True(enc2.IsSuccess);
        Assert.Equal(enc1.Value, enc2.Value);
        Assert.Equal(LbcCodec.ComputeContainerHash(enc1.Value), LbcCodec.ComputeContainerHash(enc2.Value!));

        // Verify structural equality of decoded container.
        var decoded = dec1.Value;
        Assert.Equal(original.FormatVersion, decoded.FormatVersion);
        Assert.Equal(original.FeatureFlags, decoded.FeatureFlags);
        Assert.Equal(original.EntryTemplateIndex, decoded.EntryTemplateIndex);
        Assert.Equal<ImportEntry>(original.Imports, decoded.Imports);
        Assert.Single(decoded.Templates);
        Assert.Equal(original.Templates[0].Name, decoded.Templates[0].Name);
        Assert.Equal(original.Templates[0].ContentHash, decoded.Templates[0].ContentHash);
        Assert.Equal(original.Templates[0].RootPortCount, decoded.Templates[0].RootPortCount);
        Assert.Equal(original.Templates[0].Seam, decoded.Templates[0].Seam);
        Assert.Equal<NodeDescriptor>(original.Templates[0].Nodes, decoded.Templates[0].Nodes);
        Assert.Equal<Wire>(original.Templates[0].Wires, decoded.Templates[0].Wires);
        Assert.Equal<ActivePair>(original.Templates[0].ActivePairs, decoded.Templates[0].ActivePairs);
        Assert.Single(decoded.ConstantChunks);
        Assert.Equal(original.ConstantChunks[0].ContentHash, decoded.ConstantChunks[0].ContentHash);
        Assert.Equal(original.ConstantChunks[0].Name, decoded.ConstantChunks[0].Name);
        Assert.True(original.ConstantChunks[0].Data.Span.SequenceEqual(decoded.ConstantChunks[0].Data.Span));
    }

    [Theory]
    [InlineData(null, null, "")]
    [InlineData("a", "b", "c")]
    [InlineData("import_alias_long_1234567890", "chunk_name_0123456789abcdef", "template_with_varied_length")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "bb", "t")]
    public void EncodeDecode_Maintains64ByteChunkAlignmentForVariedStringPoolLengths(
        string? importAlias,
        string? chunkName,
        string templateName)
    {
        var container = CreateSampleContainer(importAlias, chunkName, templateName);
        var encoded = LbcCodec.Encode(container);
        Assert.True(encoded.IsSuccess);

        var bytes = encoded.Value!;
        var chunkDataOffset = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(52, 4));
        Assert.Equal(0u, chunkDataOffset % 64u);

        var chunkDirOffset = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(44, 4));
        var firstChunkDataOffset = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan((int)chunkDirOffset + 32, 4));
        Assert.Equal(0u, firstChunkDataOffset % 64u);

        var decoded = LbcCodec.Decode(bytes);
        Assert.True(decoded.IsSuccess);
        Assert.Equal(importAlias, decoded.Value!.Imports[0].Alias);
        Assert.Equal(chunkName, decoded.Value.ConstantChunks[0].Name);
        Assert.Equal(templateName, decoded.Value.Templates[0].Name);
    }

    [Fact]
    public void Encode_RejectsInvalidVersionEntryAndChunkLength()
    {
        var badVersion = CreateSampleContainer() with { FormatVersion = 99 };
        Assert.Contains(LbcCodec.Encode(badVersion).Diagnostics, d => d.Code == "LBC101");

        var badEntry = CreateSampleContainer() with { EntryTemplateIndex = 5 };
        Assert.Contains(LbcCodec.Encode(badEntry).Diagnostics, d => d.Code == "LBC102");

        var badChunk = CreateSampleContainer() with
        {
            ConstantChunks = [ConstantChunk.Create(new byte[17], "bad")],
        };
        Assert.Contains(LbcCodec.Encode(badChunk).Diagnostics, d => d.Code == "LBC103");
    }

    [Fact]
    public void Decode_RejectsMalformedHeaderConditions()
    {
        var valid = LbcCodec.Encode(CreateSampleContainer()).Value!;

        // LBC001: Truncated header
        Assert.Contains(LbcCodec.Decode(valid.AsSpan(0, 10)).Diagnostics, d => d.Code == "LBC001");

        // LBC002: Bad magic
        var badMagic = (byte[])valid.Clone();
        badMagic[0] = (byte)'X';
        Assert.Contains(LbcCodec.Decode(badMagic).Diagnostics, d => d.Code == "LBC002");

        // LBC003: Bad version
        var badVersion = (byte[])valid.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(badVersion.AsSpan(8, 4), 2u);
        Assert.Contains(LbcCodec.Decode(badVersion).Diagnostics, d => d.Code == "LBC003");

        // LBC004: File length mismatch (truncated & trailing)
        Assert.Contains(LbcCodec.Decode(valid.AsSpan(0, valid.Length - 1)).Diagnostics, d => d.Code == "LBC004");
        var trailing = new byte[valid.Length + 1];
        valid.CopyTo(trailing, 0);
        Assert.Contains(LbcCodec.Decode(trailing).Diagnostics, d => d.Code == "LBC004");

        // LBC005: Out of range entry index
        var badEntry = (byte[])valid.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(badEntry.AsSpan(28, 4), 10u);
        Assert.Contains(LbcCodec.Decode(badEntry).Diagnostics, d => d.Code == "LBC005");

        // LBC006: Overlapping/out-of-order section offsets
        var badOffsets = (byte[])valid.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(badOffsets.AsSpan(32, 4), 16u);
        Assert.Contains(LbcCodec.Decode(badOffsets).Diagnostics, d => d.Code == "LBC006");

        // LBC007: Unaligned chunk data offset
        var unalignedChunkData = (byte[])valid.Clone();
        var curChunkDataOff = BinaryPrimitives.ReadUInt32LittleEndian(unalignedChunkData.AsSpan(52, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(unalignedChunkData.AsSpan(52, 4), curChunkDataOff - 1);
        Assert.Contains(LbcCodec.Decode(unalignedChunkData).Diagnostics, d => d.Code == "LBC007");
    }

    [Fact]
    public void Decode_RejectsCorruptedDirectoriesPayloadsAndHashes()
    {
        var valid = LbcCodec.Encode(CreateSampleContainer()).Value!;
        var tplDirOff = (int)BinaryPrimitives.ReadUInt32LittleEndian(valid.AsSpan(36, 4));
        var tplPayloadOff = (int)BinaryPrimitives.ReadUInt32LittleEndian(valid.AsSpan(tplDirOff, 4));
        var chunkDirOff = (int)BinaryPrimitives.ReadUInt32LittleEndian(valid.AsSpan(44, 4));
        var strPoolOff = (int)BinaryPrimitives.ReadUInt32LittleEndian(valid.AsSpan(48, 4));

        // LBC008: Mismatched member index in template dir
        var badMember = (byte[])valid.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(badMember.AsSpan(tplDirOff + 8, 4), 99u);
        Assert.Contains(LbcCodec.Decode(badMember).Diagnostics, d => d.Code == "LBC008");

        // LBC009: Non-zero reserved in template dir
        var badDirRes = (byte[])valid.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(badDirRes.AsSpan(tplDirOff + 12, 4), 1u);
        Assert.Contains(LbcCodec.Decode(badDirRes).Diagnostics, d => d.Code == "LBC009");

        // LBC010: Template payload out of bounds
        var badTplBounds = (byte[])valid.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(badTplBounds.AsSpan(tplDirOff + 4, 4), 10u);
        Assert.Contains(LbcCodec.Decode(badTplBounds).Diagnostics, d => d.Code == "LBC010");

        // LBC015: Template header reserved byte non-zero
        var badTplHdrRes = (byte[])valid.Clone();
        badTplHdrRes[tplPayloadOff + 55] = 1;
        Assert.Contains(LbcCodec.Decode(badTplHdrRes).Diagnostics, d => d.Code == "LBC015");

        // LBC016: Template payload length mismatch
        var badTplLen = (byte[])valid.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(badTplLen.AsSpan(tplPayloadOff + 40, 4), 999u);
        Assert.Contains(LbcCodec.Decode(badTplLen).Diagnostics, d => d.Code == "LBC016");

        // LBC017: Template content hash mismatch
        var badTplHash = (byte[])valid.Clone();
        badTplHash[tplPayloadOff] ^= 0xFF;
        Assert.Contains(LbcCodec.Decode(badTplHash).Diagnostics, d => d.Code == "LBC017");

        // LBC018: Node reserved field non-zero (recompute template hash so we reach LBC018)
        var badNodeRes = (byte[])valid.Clone();
        var tplPayloadLen = (int)BinaryPrimitives.ReadUInt32LittleEndian(valid.AsSpan(tplDirOff + 4, 4));
        var nameLen = (int)BinaryPrimitives.ReadUInt32LittleEndian(valid.AsSpan(tplPayloadOff + 32, 4));
        var bodyLen = tplPayloadLen - LbcFormat.TemplateCanonicalBodyHeaderOffset - LbcFormat.AlignUpInt(nameLen, 4);
        BinaryPrimitives.WriteUInt32LittleEndian(badNodeRes.AsSpan(tplPayloadOff + LbcFormat.TemplateHeaderSize + 4, 4), 1u);
        ContentHash.ComputeSha256(badNodeRes.AsSpan(tplPayloadOff + LbcFormat.TemplateCanonicalBodyHeaderOffset, bodyLen))
            .WriteTo(badNodeRes.AsSpan(tplPayloadOff, ContentHash.ByteLength));
        Assert.Contains(LbcCodec.Decode(badNodeRes).Diagnostics, d => d.Code == "LBC018");

        // LBC019: Invalid UTF-8 in template name
        var badTplName = (byte[])valid.Clone();
        badTplName[tplPayloadOff + LbcFormat.TemplateCanonicalBodyHeaderOffset + bodyLen] = 0xFF;
        Assert.Contains(LbcCodec.Decode(badTplName).Diagnostics, d => d.Code == "LBC019");

        // LBC020 / LBC021 / LBC022: Invalid PortRef fields (recompute template hash)
        var wireStart = tplPayloadOff + LbcFormat.TemplateHeaderSize + (4 * LbcFormat.NodeRecordSize);
        var badIsRoot = (byte[])valid.Clone();
        badIsRoot[wireStart] = 2;
        ContentHash.ComputeSha256(badIsRoot.AsSpan(tplPayloadOff + LbcFormat.TemplateCanonicalBodyHeaderOffset, bodyLen))
            .WriteTo(badIsRoot.AsSpan(tplPayloadOff, ContentHash.ByteLength));
        Assert.Contains(LbcCodec.Decode(badIsRoot).Diagnostics, d => d.Code == "LBC020");

        var badSlot = (byte[])valid.Clone();
        badSlot[wireStart + 1] = 5;
        ContentHash.ComputeSha256(badSlot.AsSpan(tplPayloadOff + LbcFormat.TemplateCanonicalBodyHeaderOffset, bodyLen))
            .WriteTo(badSlot.AsSpan(tplPayloadOff, ContentHash.ByteLength));
        Assert.Contains(LbcCodec.Decode(badSlot).Diagnostics, d => d.Code == "LBC021");

        var badPortRes = (byte[])valid.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(badPortRes.AsSpan(wireStart + 2, 2), 7);
        ContentHash.ComputeSha256(badPortRes.AsSpan(tplPayloadOff + LbcFormat.TemplateCanonicalBodyHeaderOffset, bodyLen))
            .WriteTo(badPortRes.AsSpan(tplPayloadOff, ContentHash.ByteLength));
        Assert.Contains(LbcCodec.Decode(badPortRes).Diagnostics, d => d.Code == "LBC022");

        // LBC011 / LBC012 / LBC013 / LBC014: Chunk directory corruptions
        var badChunkAlign = (byte[])valid.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(badChunkAlign.AsSpan(chunkDirOff + 32, 4), 65u);
        Assert.Contains(LbcCodec.Decode(badChunkAlign).Diagnostics, d => d.Code == "LBC011");

        var badChunkLen = (byte[])valid.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(badChunkLen.AsSpan(chunkDirOff + 36, 4), 10u);
        Assert.Contains(LbcCodec.Decode(badChunkLen).Diagnostics, d => d.Code == "LBC012");

        var badChunkBounds = (byte[])valid.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(badChunkBounds.AsSpan(chunkDirOff + 36, 4), 4096u);
        Assert.Contains(LbcCodec.Decode(badChunkBounds).Diagnostics, d => d.Code == "LBC013");

        var badChunkHash = (byte[])valid.Clone();
        badChunkHash[chunkDirOff] ^= 0xAA;
        Assert.Contains(LbcCodec.Decode(badChunkHash).Diagnostics, d => d.Code == "LBC014");

        // LBC023 / LBC024: String pool corruptions
        var badStrSlice = (byte[])valid.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(badStrSlice.AsSpan(chunkDirOff + 44, 4), 9999u);
        Assert.Contains(LbcCodec.Decode(badStrSlice).Diagnostics, d => d.Code == "LBC023");

        var badStrUtf8 = (byte[])valid.Clone();
        badStrUtf8[strPoolOff] = 0xFF;
        Assert.Contains(LbcCodec.Decode(badStrUtf8).Diagnostics, d => d.Code == "LBC024");
    }

    [Fact]
    public void Decode_FuzzBoundarySweepNeverThrowsUnhandledExceptions()
    {
        var valid = LbcCodec.Encode(CreateSampleContainer()).Value!;

        // Every prefix truncation 0..len-1 must fail cleanly without throwing.
        for (var len = 0; len < valid.Length; len++)
        {
            var res = LbcCodec.Decode(valid.AsSpan(0, len));
            Assert.False(res.IsSuccess);
            Assert.NotEmpty(res.Diagnostics);
        }

        // Flipping every single byte must never throw an exception.
        var mutated = new byte[valid.Length];
        for (var i = 0; i < valid.Length; i++)
        {
            valid.CopyTo(mutated, 0);
            mutated[i] ^= 0xFF;
            var res = LbcCodec.Decode(mutated);
            Assert.NotNull(res);
        }
    }
}
