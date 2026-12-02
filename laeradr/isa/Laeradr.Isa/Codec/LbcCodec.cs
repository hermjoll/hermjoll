using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Text;
using Laeradr.Isa.Model;

namespace Laeradr.Isa.Codec;

/// <summary>
/// Deterministic, canonical fixed-width little-endian encoder and decoder for Laeradr Binary Containers (.lbc).
/// </summary>
public static class LbcCodec
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static ContentHash ComputeTemplateHash(NetTemplate template)
    {
        ArgumentNullException.ThrowIfNull(template);

        var nodes = template.Nodes.IsDefault ? [] : template.Nodes;
        var wires = template.Wires.IsDefault ? [] : template.Wires;
        var activePairs = template.ActivePairs.IsDefault ? [] : template.ActivePairs;

        var bodyLength = checked(
            (LbcFormat.TemplateHeaderSize - LbcFormat.TemplateCanonicalBodyHeaderOffset)
            + (nodes.Length * LbcFormat.NodeRecordSize)
            + (wires.Length * LbcFormat.WireRecordSize)
            + (activePairs.Length * LbcFormat.ActivePairRecordSize));

        var rented = ArrayPool<byte>.Shared.Rent(bodyLength);
        try
        {
            var span = rented.AsSpan(0, bodyLength);
            WriteTemplateCanonicalBody(span, template.RootPortCount, template.Seam, nodes, wires, activePairs);
            return ContentHash.ComputeSha256(span);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    public static ContentHash ComputeContainerHash(ReadOnlySpan<byte> lbcBytes) =>
        ContentHash.ComputeSha256(lbcBytes);

    public static IsaResult<byte[]> Encode(LaeradrContainer container)
    {
        ArgumentNullException.ThrowIfNull(container);

        var diagnostics = ImmutableArray.CreateBuilder<IsaDiagnostic>();

        if (container.FormatVersion != LbcFormat.CurrentVersion)
        {
            diagnostics.Add(new IsaDiagnostic(
                "LBC101",
                DiagnosticSeverity.Error,
                $"Unsupported .lbc format version {container.FormatVersion}; expected {LbcFormat.CurrentVersion}."));
        }

        var imports = container.Imports.IsDefault ? [] : container.Imports;
        var templates = container.Templates.IsDefault ? [] : container.Templates;
        var chunks = container.ConstantChunks.IsDefault ? [] : container.ConstantChunks;

        if (container.EntryTemplateIndex is uint entryIdx && entryIdx >= (uint)templates.Length)
        {
            diagnostics.Add(new IsaDiagnostic(
                "LBC102",
                DiagnosticSeverity.Error,
                $"Entry template index {entryIdx} is out of range for {templates.Length} template(s)."));
        }

        // Pre-encode string pool for import aliases and chunk names.
        var stringPoolBytes = new List<byte>();
        var importNameSlices = new (uint Offset, uint Length)[imports.Length];
        for (var i = 0; i < imports.Length; i++)
        {
            var alias = imports[i].Alias;
            if (!string.IsNullOrEmpty(alias))
            {
                var offset = checked((uint)stringPoolBytes.Count);
                var utf8 = StrictUtf8.GetBytes(alias);
                stringPoolBytes.AddRange(utf8);
                importNameSlices[i] = (offset, checked((uint)utf8.Length));
            }
        }

        var chunkNameSlices = new (uint Offset, uint Length)[chunks.Length];
        for (var i = 0; i < chunks.Length; i++)
        {
            var chunk = chunks[i];
            if (chunk.Data.Length == 0 || (chunk.Data.Length % LbcFormat.ChunkAlignment) != 0)
            {
                diagnostics.Add(new IsaDiagnostic(
                    "LBC103",
                    DiagnosticSeverity.Error,
                    $"Constant chunk {i} length {chunk.Data.Length} must be a positive multiple of {LbcFormat.ChunkAlignment} bytes."));
            }

            if (!string.IsNullOrEmpty(chunk.Name))
            {
                var offset = checked((uint)stringPoolBytes.Count);
                var utf8 = StrictUtf8.GetBytes(chunk.Name);
                stringPoolBytes.AddRange(utf8);
                chunkNameSlices[i] = (offset, checked((uint)utf8.Length));
            }
        }

        // Pre-compute template payload sizes and UTF-8 names.
        var templateNamesUtf8 = new byte[templates.Length][];
        var templatePayloadSizes = new int[templates.Length];
        for (var i = 0; i < templates.Length; i++)
        {
            var tpl = templates[i];
            var nodes = tpl.Nodes.IsDefault ? [] : tpl.Nodes;
            var wires = tpl.Wires.IsDefault ? [] : tpl.Wires;
            var activePairs = tpl.ActivePairs.IsDefault ? [] : tpl.ActivePairs;
            var nameBytes = string.IsNullOrEmpty(tpl.Name) ? [] : StrictUtf8.GetBytes(tpl.Name);
            templateNamesUtf8[i] = nameBytes;

            var paddedNameLen = LbcFormat.AlignUpInt(nameBytes.Length, 4);
            templatePayloadSizes[i] = checked(
                LbcFormat.TemplateHeaderSize
                + (nodes.Length * LbcFormat.NodeRecordSize)
                + (wires.Length * LbcFormat.WireRecordSize)
                + (activePairs.Length * LbcFormat.ActivePairRecordSize)
                + paddedNameLen);
        }

        if (diagnostics.Count > 0)
        {
            return IsaResult.Fail<byte[]>(diagnostics.ToImmutable());
        }

        // Compute section offsets (all fixed-width little-endian, chunk data 64-byte aligned).
        ulong cursor = LbcFormat.FileHeaderSize;
        var importTableOffset = cursor;
        cursor = checked(cursor + ((ulong)imports.Length * LbcFormat.ImportEntrySize));

        var templateDirOffset = cursor;
        cursor = checked(cursor + ((ulong)templates.Length * LbcFormat.TemplateDirEntrySize));

        var templatePayloadsOffset = cursor;
        var templateOffsets = new uint[templates.Length];
        for (var i = 0; i < templates.Length; i++)
        {
            templateOffsets[i] = checked((uint)cursor);
            cursor = checked(cursor + (ulong)templatePayloadSizes[i]);
        }

        var chunkDirOffset = cursor;
        cursor = checked(cursor + ((ulong)chunks.Length * LbcFormat.ChunkDirEntrySize));

        var stringPoolOffset = cursor;
        cursor = checked(cursor + (ulong)stringPoolBytes.Count);

        var chunkDataOffset = LbcFormat.AlignUp(cursor, LbcFormat.ChunkAlignment);
        cursor = chunkDataOffset;

        var chunkDataOffsets = new uint[chunks.Length];
        for (var i = 0; i < chunks.Length; i++)
        {
            chunkDataOffsets[i] = checked((uint)cursor);
            cursor = checked(cursor + (ulong)chunks[i].Data.Length);
        }

        if (cursor > int.MaxValue)
        {
            return IsaResult.Fail<byte[]>(new IsaDiagnostic(
                "LBC104",
                DiagnosticSeverity.Error,
                $"Encoded container size {cursor} exceeds maximum supported byte array length."));
        }

        var totalLength = (int)cursor;
        var output = new byte[totalLength];
        var span = output.AsSpan();

        // 1. Write 64-byte File Header.
        LbcFormat.Magic.CopyTo(span[0..8]);
        BinaryPrimitives.WriteUInt32LittleEndian(span[8..12], container.FormatVersion);
        BinaryPrimitives.WriteUInt32LittleEndian(span[12..16], container.FeatureFlags);
        BinaryPrimitives.WriteUInt32LittleEndian(span[16..20], checked((uint)imports.Length));
        BinaryPrimitives.WriteUInt32LittleEndian(span[20..24], checked((uint)templates.Length));
        BinaryPrimitives.WriteUInt32LittleEndian(span[24..28], checked((uint)chunks.Length));
        BinaryPrimitives.WriteUInt32LittleEndian(span[28..32], container.EntryTemplateIndex ?? LbcFormat.NoEntryTemplate);
        BinaryPrimitives.WriteUInt32LittleEndian(span[32..36], checked((uint)importTableOffset));
        BinaryPrimitives.WriteUInt32LittleEndian(span[36..40], checked((uint)templateDirOffset));
        BinaryPrimitives.WriteUInt32LittleEndian(span[40..44], checked((uint)templatePayloadsOffset));
        BinaryPrimitives.WriteUInt32LittleEndian(span[44..48], checked((uint)chunkDirOffset));
        BinaryPrimitives.WriteUInt32LittleEndian(span[48..52], checked((uint)stringPoolOffset));
        BinaryPrimitives.WriteUInt32LittleEndian(span[52..56], checked((uint)chunkDataOffset));
        BinaryPrimitives.WriteUInt64LittleEndian(span[56..64], (ulong)totalLength);

        // 2. Write Import Table.
        var pos = (int)importTableOffset;
        for (var i = 0; i < imports.Length; i++)
        {
            var entry = imports[i];
            entry.Hash.WriteTo(span.Slice(pos, ContentHash.ByteLength));
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(pos + 32, 4), entry.MemberIndex);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(pos + 36, 4), importNameSlices[i].Offset);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(pos + 40, 4), importNameSlices[i].Length);
            pos += LbcFormat.ImportEntrySize;
        }

        // 3. Write Template Directory.
        pos = (int)templateDirOffset;
        for (var i = 0; i < templates.Length; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(pos, 4), templateOffsets[i]);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(pos + 4, 4), checked((uint)templatePayloadSizes[i]));
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(pos + 8, 4), checked((uint)i));
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(pos + 12, 4), 0u);
            pos += LbcFormat.TemplateDirEntrySize;
        }

        // 4. Write Template Payloads.
        for (var i = 0; i < templates.Length; i++)
        {
            var tpl = templates[i];
            var nodes = tpl.Nodes.IsDefault ? [] : tpl.Nodes;
            var wires = tpl.Wires.IsDefault ? [] : tpl.Wires;
            var activePairs = tpl.ActivePairs.IsDefault ? [] : tpl.ActivePairs;
            var nameBytes = templateNamesUtf8[i];

            var payloadStart = (int)templateOffsets[i];
            var payloadSpan = span.Slice(payloadStart, templatePayloadSizes[i]);

            BinaryPrimitives.WriteUInt32LittleEndian(payloadSpan.Slice(32, 4), checked((uint)nameBytes.Length));

            var canonicalBodyLen =
                (LbcFormat.TemplateHeaderSize - LbcFormat.TemplateCanonicalBodyHeaderOffset)
                + (nodes.Length * LbcFormat.NodeRecordSize)
                + (wires.Length * LbcFormat.WireRecordSize)
                + (activePairs.Length * LbcFormat.ActivePairRecordSize);

            var canonicalBodySpan = payloadSpan.Slice(LbcFormat.TemplateCanonicalBodyHeaderOffset, canonicalBodyLen);
            WriteTemplateCanonicalBody(canonicalBodySpan, tpl.RootPortCount, tpl.Seam, nodes, wires, activePairs);

            // Compute and store canonical SHA-256 content hash over structural body.
            var hash = ContentHash.ComputeSha256(canonicalBodySpan);
            hash.WriteTo(payloadSpan[0..ContentHash.ByteLength]);

            // Write optional template name after structural body (remaining padding bytes are already zero).
            if (nameBytes.Length > 0)
            {
                nameBytes.CopyTo(payloadSpan.Slice(LbcFormat.TemplateCanonicalBodyHeaderOffset + canonicalBodyLen, nameBytes.Length));
            }
        }

        // 5. Write Constant Chunk Directory.
        pos = (int)chunkDirOffset;
        for (var i = 0; i < chunks.Length; i++)
        {
            var chunk = chunks[i];
            var chunkHash = ContentHash.ComputeSha256(chunk.Data.Span);
            chunkHash.WriteTo(span.Slice(pos, ContentHash.ByteLength));
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(pos + 32, 4), chunkDataOffsets[i]);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(pos + 36, 4), checked((uint)chunk.Data.Length));
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(pos + 40, 4), chunkNameSlices[i].Offset);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(pos + 44, 4), chunkNameSlices[i].Length);
            pos += LbcFormat.ChunkDirEntrySize;
        }

        // 6. Write String Pool (padding up to ChunkDataOffset is already zero).
        if (stringPoolBytes.Count > 0)
        {
            stringPoolBytes.CopyTo(output, (int)stringPoolOffset);
        }

        // 7. Write 64-byte aligned Constant Chunks.
        for (var i = 0; i < chunks.Length; i++)
        {
            chunks[i].Data.Span.CopyTo(span.Slice((int)chunkDataOffsets[i], chunks[i].Data.Length));
        }

        return IsaResult.Ok(output);
    }

    public static IsaResult<LaeradrContainer> Decode(ReadOnlySpan<byte> data)
    {
        if (data.Length < LbcFormat.FileHeaderSize)
        {
            return IsaResult.Fail<LaeradrContainer>(new IsaDiagnostic(
                "LBC001",
                DiagnosticSeverity.Error,
                $"Input too short ({data.Length} bytes); minimum .lbc header size is {LbcFormat.FileHeaderSize} bytes.",
                ByteOffset: 0));
        }

        if (!data[0..LbcFormat.MagicLength].SequenceEqual(LbcFormat.Magic))
        {
            return IsaResult.Fail<LaeradrContainer>(new IsaDiagnostic(
                "LBC002",
                DiagnosticSeverity.Error,
                "Invalid .lbc magic header; expected 'LAERADR\\0'.",
                ByteOffset: 0));
        }

        var version = BinaryPrimitives.ReadUInt32LittleEndian(data[8..12]);
        if (version != LbcFormat.CurrentVersion)
        {
            return IsaResult.Fail<LaeradrContainer>(new IsaDiagnostic(
                "LBC003",
                DiagnosticSeverity.Error,
                $"Unsupported .lbc format version {version}; expected {LbcFormat.CurrentVersion}.",
                ByteOffset: 8));
        }

        var featureFlags = BinaryPrimitives.ReadUInt32LittleEndian(data[12..16]);
        var importCount = BinaryPrimitives.ReadUInt32LittleEndian(data[16..20]);
        var templateCount = BinaryPrimitives.ReadUInt32LittleEndian(data[20..24]);
        var chunkCount = BinaryPrimitives.ReadUInt32LittleEndian(data[24..28]);
        var rawEntryIndex = BinaryPrimitives.ReadUInt32LittleEndian(data[28..32]);
        var importTableOffset = BinaryPrimitives.ReadUInt32LittleEndian(data[32..36]);
        var templateDirOffset = BinaryPrimitives.ReadUInt32LittleEndian(data[36..40]);
        var templatePayloadsOffset = BinaryPrimitives.ReadUInt32LittleEndian(data[40..44]);
        var chunkDirOffset = BinaryPrimitives.ReadUInt32LittleEndian(data[44..48]);
        var stringPoolOffset = BinaryPrimitives.ReadUInt32LittleEndian(data[48..52]);
        var chunkDataOffset = BinaryPrimitives.ReadUInt32LittleEndian(data[52..56]);
        var totalFileLength = BinaryPrimitives.ReadUInt64LittleEndian(data[56..64]);

        if (totalFileLength != (ulong)data.Length)
        {
            return IsaResult.Fail<LaeradrContainer>(new IsaDiagnostic(
                "LBC004",
                DiagnosticSeverity.Error,
                $"Declared file length {totalFileLength} does not match actual buffer length {data.Length}.",
                ByteOffset: 56));
        }

        uint? entryTemplateIndex = rawEntryIndex == LbcFormat.NoEntryTemplate ? null : rawEntryIndex;
        if (entryTemplateIndex is uint eIdx && eIdx >= templateCount)
        {
            return IsaResult.Fail<LaeradrContainer>(new IsaDiagnostic(
                "LBC005",
                DiagnosticSeverity.Error,
                $"Entry template index {eIdx} is out of range for {templateCount} template(s).",
                ByteOffset: 28));
        }

        // Validate section offsets with 64-bit arithmetic to prevent integer overflow.
        var fileLen = (ulong)data.Length;
        var importTableEnd = importTableOffset + ((ulong)importCount * LbcFormat.ImportEntrySize);
        var templateDirEnd = templateDirOffset + ((ulong)templateCount * LbcFormat.TemplateDirEntrySize);
        var chunkDirEnd = chunkDirOffset + ((ulong)chunkCount * LbcFormat.ChunkDirEntrySize);

        if (importTableOffset < LbcFormat.FileHeaderSize
            || importTableEnd > templateDirOffset
            || templateDirEnd > templatePayloadsOffset
            || templatePayloadsOffset > chunkDirOffset
            || chunkDirEnd > stringPoolOffset
            || stringPoolOffset > chunkDataOffset
            || chunkDataOffset > fileLen)
        {
            return IsaResult.Fail<LaeradrContainer>(new IsaDiagnostic(
                "LBC006",
                DiagnosticSeverity.Error,
                "Malformed .lbc section layout: overlapping, out-of-order, or out-of-bounds section offsets.",
                ByteOffset: 32));
        }

        if ((chunkDataOffset % LbcFormat.ChunkAlignment) != 0)
        {
            return IsaResult.Fail<LaeradrContainer>(new IsaDiagnostic(
                "LBC007",
                DiagnosticSeverity.Error,
                $"Constant chunk data offset {chunkDataOffset} is not {LbcFormat.ChunkAlignment}-byte aligned.",
                ByteOffset: 52));
        }

        var stringPoolSpan = data.Slice((int)stringPoolOffset, (int)(chunkDataOffset - stringPoolOffset));

        // 1. Decode Import Table.
        var importsBuilder = ImmutableArray.CreateBuilder<ImportEntry>((int)importCount);
        for (uint i = 0; i < importCount; i++)
        {
            var entryOffset = (int)(importTableOffset + (i * LbcFormat.ImportEntrySize));
            var hash = ContentHash.FromBytes(data.Slice(entryOffset, ContentHash.ByteLength));
            var memberIndex = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(entryOffset + 32, 4));
            var nameOffset = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(entryOffset + 36, 4));
            var nameLength = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(entryOffset + 40, 4));

            if (!TryReadPoolString(stringPoolSpan, nameOffset, nameLength, entryOffset + 36, out var alias, out var strDiag))
            {
                return IsaResult.Fail<LaeradrContainer>(strDiag!);
            }

            importsBuilder.Add(new ImportEntry(hash, memberIndex, alias));
        }

        // 2. Decode Templates via Template Directory (enforcing monotonic non-overlapping offsets).
        var templatesBuilder = ImmutableArray.CreateBuilder<NetTemplate>((int)templateCount);
        ulong expectedTemplateOffset = templatePayloadsOffset;
        for (uint i = 0; i < templateCount; i++)
        {
            var dirOffset = (int)(templateDirOffset + (i * LbcFormat.TemplateDirEntrySize));
            var payloadOffset = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(dirOffset, 4));
            var payloadLength = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(dirOffset + 4, 4));
            var memberIndex = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(dirOffset + 8, 4));
            var reserved = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(dirOffset + 12, 4));

            if (memberIndex != i)
            {
                return IsaResult.Fail<LaeradrContainer>(new IsaDiagnostic(
                    "LBC008",
                    DiagnosticSeverity.Error,
                    $"Template directory entry {i} has mismatched member index {memberIndex}.",
                    ByteOffset: dirOffset + 8,
                    TemplateIndex: (int)i));
            }

            if (reserved != 0)
            {
                return IsaResult.Fail<LaeradrContainer>(new IsaDiagnostic(
                    "LBC009",
                    DiagnosticSeverity.Error,
                    $"Template directory entry {i} has non-zero reserved field {reserved}.",
                    ByteOffset: dirOffset + 12,
                    TemplateIndex: (int)i));
            }

            if (payloadOffset < expectedTemplateOffset
                || payloadLength < LbcFormat.TemplateHeaderSize
                || (ulong)payloadOffset + payloadLength > chunkDirOffset)
            {
                return IsaResult.Fail<LaeradrContainer>(new IsaDiagnostic(
                    "LBC010",
                    DiagnosticSeverity.Error,
                    $"Template {i} payload range [{payloadOffset}..{(ulong)payloadOffset + payloadLength}) is overlapping, out-of-order, or out of bounds.",
                    ByteOffset: dirOffset,
                    TemplateIndex: (int)i));
            }

            expectedTemplateOffset = (ulong)payloadOffset + payloadLength;

            var templateResult = DecodeTemplate(
                data.Slice((int)payloadOffset, (int)payloadLength),
                payloadOffset,
                (int)i);
            if (!templateResult.IsSuccess)
            {
                return IsaResult.Fail<LaeradrContainer>(templateResult.Diagnostics);
            }

            templatesBuilder.Add(templateResult.Value!);
        }

        // 3. Decode Constant Chunks (enforcing monotonic non-overlapping 64-byte aligned offsets).
        var chunksBuilder = ImmutableArray.CreateBuilder<ConstantChunk>((int)chunkCount);
        ulong expectedChunkOffset = chunkDataOffset;
        for (uint i = 0; i < chunkCount; i++)
        {
            var dirOffset = (int)(chunkDirOffset + (i * LbcFormat.ChunkDirEntrySize));
            var storedHash = ContentHash.FromBytes(data.Slice(dirOffset, ContentHash.ByteLength));
            var dataOffset = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(dirOffset + 32, 4));
            var dataLength = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(dirOffset + 36, 4));
            var nameOffset = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(dirOffset + 40, 4));
            var nameLength = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(dirOffset + 44, 4));

            if ((dataOffset % LbcFormat.ChunkAlignment) != 0)
            {
                return IsaResult.Fail<LaeradrContainer>(new IsaDiagnostic(
                    "LBC011",
                    DiagnosticSeverity.Error,
                    $"Constant chunk {i} data offset {dataOffset} is not {LbcFormat.ChunkAlignment}-byte aligned.",
                    ByteOffset: dirOffset + 32));
            }

            if (dataLength == 0 || (dataLength % LbcFormat.ChunkAlignment) != 0)
            {
                return IsaResult.Fail<LaeradrContainer>(new IsaDiagnostic(
                    "LBC012",
                    DiagnosticSeverity.Error,
                    $"Constant chunk {i} length {dataLength} must be a positive multiple of {LbcFormat.ChunkAlignment} bytes.",
                    ByteOffset: dirOffset + 36));
            }

            if (dataOffset < expectedChunkOffset || (ulong)dataOffset + dataLength > fileLen)
            {
                return IsaResult.Fail<LaeradrContainer>(new IsaDiagnostic(
                    "LBC013",
                    DiagnosticSeverity.Error,
                    $"Constant chunk {i} data range [{dataOffset}..{(ulong)dataOffset + dataLength}) is overlapping, out-of-order, or out of bounds.",
                    ByteOffset: dirOffset + 32));
            }

            expectedChunkOffset = (ulong)dataOffset + dataLength;

            if (!TryReadPoolString(stringPoolSpan, nameOffset, nameLength, dirOffset + 40, out var chunkName, out var strDiag))
            {
                return IsaResult.Fail<LaeradrContainer>(strDiag!);
            }

            var chunkBytes = data.Slice((int)dataOffset, (int)dataLength).ToArray();
            var computedHash = ContentHash.ComputeSha256(chunkBytes);
            if (computedHash != storedHash)
            {
                return IsaResult.Fail<LaeradrContainer>(new IsaDiagnostic(
                    "LBC014",
                    DiagnosticSeverity.Error,
                    $"Constant chunk {i} SHA-256 content hash mismatch.",
                    ByteOffset: dirOffset));
            }

            chunksBuilder.Add(new ConstantChunk(storedHash, chunkBytes, chunkName));
        }

        return IsaResult.Ok(new LaeradrContainer(
            version,
            featureFlags,
            importsBuilder.MoveToImmutable(),
            templatesBuilder.MoveToImmutable(),
            chunksBuilder.MoveToImmutable(),
            entryTemplateIndex));
    }

    private static IsaResult<NetTemplate> DecodeTemplate(ReadOnlySpan<byte> payload, long fileOffset, int templateIndex)
    {
        var storedHash = ContentHash.FromBytes(payload[0..ContentHash.ByteLength]);
        var nameLength = BinaryPrimitives.ReadUInt32LittleEndian(payload[32..36]);
        var rootPortCount = BinaryPrimitives.ReadUInt32LittleEndian(payload[36..40]);
        var nodeCount = BinaryPrimitives.ReadUInt32LittleEndian(payload[40..44]);
        var wireCount = BinaryPrimitives.ReadUInt32LittleEndian(payload[44..48]);
        var activePairCount = BinaryPrimitives.ReadUInt32LittleEndian(payload[48..52]);
        var boundaryWidth = BinaryPrimitives.ReadUInt16LittleEndian(payload[52..54]);
        var rawPlacementHint = payload[54];
        var headerReserved = payload[55];
        var estimatedWork = BinaryPrimitives.ReadUInt32LittleEndian(payload[56..60]);
        var estimatedSlots = BinaryPrimitives.ReadUInt32LittleEndian(payload[60..64]);

        if (headerReserved != 0)
        {
            return IsaResult.Fail<NetTemplate>(new IsaDiagnostic(
                "LBC015",
                DiagnosticSeverity.Error,
                $"Template {templateIndex} header has non-zero reserved byte {headerReserved}.",
                ByteOffset: fileOffset + 55,
                TemplateIndex: templateIndex));
        }

        var nodesBytes = (ulong)nodeCount * LbcFormat.NodeRecordSize;
        var wiresBytes = (ulong)wireCount * LbcFormat.WireRecordSize;
        var activePairsBytes = (ulong)activePairCount * LbcFormat.ActivePairRecordSize;
        var paddedNameBytes = LbcFormat.AlignUp(nameLength, 4);

        var expectedLen = LbcFormat.TemplateHeaderSize + nodesBytes + wiresBytes + activePairsBytes + paddedNameBytes;
        if (expectedLen != (ulong)payload.Length)
        {
            return IsaResult.Fail<NetTemplate>(new IsaDiagnostic(
                "LBC016",
                DiagnosticSeverity.Error,
                $"Template {templateIndex} payload length {payload.Length} does not match expected {expectedLen}.",
                ByteOffset: fileOffset,
                TemplateIndex: templateIndex));
        }

        var canonicalBodyLen = (int)(
            (LbcFormat.TemplateHeaderSize - LbcFormat.TemplateCanonicalBodyHeaderOffset)
            + nodesBytes
            + wiresBytes
            + activePairsBytes);

        var computedHash = ContentHash.ComputeSha256(
            payload.Slice(LbcFormat.TemplateCanonicalBodyHeaderOffset, canonicalBodyLen));
        if (computedHash != storedHash)
        {
            return IsaResult.Fail<NetTemplate>(new IsaDiagnostic(
                "LBC017",
                DiagnosticSeverity.Error,
                $"Template {templateIndex} SHA-256 content hash mismatch.",
                ByteOffset: fileOffset,
                TemplateIndex: templateIndex));
        }

        var cursor = LbcFormat.TemplateHeaderSize;

        // Decode Node Table.
        var nodes = ImmutableArray.CreateBuilder<NodeDescriptor>((int)nodeCount);
        for (uint n = 0; n < nodeCount; n++)
        {
            var kind = (NodeKind)payload[cursor];
            var auxCount = payload[cursor + 1];
            var subOpOrLabel = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(cursor + 2, 2));
            var reserved = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(cursor + 4, 4));
            var nodePayload = BinaryPrimitives.ReadUInt64LittleEndian(payload.Slice(cursor + 8, 8));

            if (reserved != 0)
            {
                return IsaResult.Fail<NetTemplate>(new IsaDiagnostic(
                    "LBC018",
                    DiagnosticSeverity.Error,
                    $"Template {templateIndex} node {n} has non-zero reserved field {reserved}.",
                    ByteOffset: fileOffset + cursor + 4,
                    TemplateIndex: templateIndex));
            }

            nodes.Add(new NodeDescriptor(kind, auxCount, subOpOrLabel, nodePayload));
            cursor += LbcFormat.NodeRecordSize;
        }

        // Decode Wire Table.
        var wires = ImmutableArray.CreateBuilder<Wire>((int)wireCount);
        for (uint w = 0; w < wireCount; w++)
        {
            if (!TryReadPortRef(payload.Slice(cursor, 8), fileOffset + cursor, templateIndex, out var portA, out var diagA))
            {
                return IsaResult.Fail<NetTemplate>(diagA!);
            }

            if (!TryReadPortRef(payload.Slice(cursor + 8, 8), fileOffset + cursor + 8, templateIndex, out var portB, out var diagB))
            {
                return IsaResult.Fail<NetTemplate>(diagB!);
            }

            wires.Add(new Wire(portA, portB));
            cursor += LbcFormat.WireRecordSize;
        }

        // Decode Active Pair Table.
        var activePairs = ImmutableArray.CreateBuilder<ActivePair>((int)activePairCount);
        for (uint a = 0; a < activePairCount; a++)
        {
            var nodeA = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(cursor, 4));
            var nodeB = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(cursor + 4, 4));
            activePairs.Add(new ActivePair(nodeA, nodeB));
            cursor += LbcFormat.ActivePairRecordSize;
        }

        // Decode optional UTF-8 template name.
        string name;
        if (nameLength == 0)
        {
            name = string.Empty;
        }
        else
        {
            try
            {
                name = StrictUtf8.GetString(payload.Slice(cursor, (int)nameLength));
            }
            catch (DecoderFallbackException)
            {
                return IsaResult.Fail<NetTemplate>(new IsaDiagnostic(
                    "LBC019",
                    DiagnosticSeverity.Error,
                    $"Template {templateIndex} name contains invalid UTF-8 bytes.",
                    ByteOffset: fileOffset + cursor,
                    TemplateIndex: templateIndex));
            }
        }

        var seam = new SeamMetadata(
            boundaryWidth,
            estimatedWork,
            estimatedSlots,
            (PlacementHint)rawPlacementHint);

        return IsaResult.Ok(new NetTemplate(
            name,
            storedHash,
            rootPortCount,
            seam,
            nodes.MoveToImmutable(),
            wires.MoveToImmutable(),
            activePairs.MoveToImmutable()));
    }

    private static void WriteTemplateCanonicalBody(
        Span<byte> destination,
        uint rootPortCount,
        SeamMetadata seam,
        ImmutableArray<NodeDescriptor> nodes,
        ImmutableArray<Wire> wires,
        ImmutableArray<ActivePair> activePairs)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(destination[0..4], rootPortCount);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[4..8], checked((uint)nodes.Length));
        BinaryPrimitives.WriteUInt32LittleEndian(destination[8..12], checked((uint)wires.Length));
        BinaryPrimitives.WriteUInt32LittleEndian(destination[12..16], checked((uint)activePairs.Length));
        BinaryPrimitives.WriteUInt16LittleEndian(destination[16..18], seam.BoundaryWidth);
        destination[18] = checked((byte)seam.PlacementHint);
        destination[19] = 0;
        BinaryPrimitives.WriteUInt32LittleEndian(destination[20..24], seam.EstimatedWork);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[24..28], seam.EstimatedSlots);

        var cursor = 28;
        foreach (var node in nodes)
        {
            destination[cursor] = checked((byte)node.Kind);
            destination[cursor + 1] = node.AuxCount;
            BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(cursor + 2, 2), node.SubOpOrLabel);
            BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(cursor + 4, 4), 0u);
            BinaryPrimitives.WriteUInt64LittleEndian(destination.Slice(cursor + 8, 8), node.Payload);
            cursor += LbcFormat.NodeRecordSize;
        }

        foreach (var wire in wires)
        {
            WritePortRef(destination.Slice(cursor, 8), wire.A);
            WritePortRef(destination.Slice(cursor + 8, 8), wire.B);
            cursor += LbcFormat.WireRecordSize;
        }

        foreach (var pair in activePairs)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(cursor, 4), pair.NodeA);
            BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(cursor + 4, 4), pair.NodeB);
            cursor += LbcFormat.ActivePairRecordSize;
        }
    }

    private static void WritePortRef(Span<byte> destination, PortRef port)
    {
        destination[0] = port.IsRoot ? (byte)1 : (byte)0;
        destination[1] = checked((byte)port.Slot);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[2..4], 0);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[4..8], port.Index);
    }

    private static bool TryReadPortRef(
        ReadOnlySpan<byte> source,
        long fileOffset,
        int templateIndex,
        out PortRef port,
        out IsaDiagnostic? diagnostic)
    {
        var isRootByte = source[0];
        var slotByte = source[1];
        var reserved = BinaryPrimitives.ReadUInt16LittleEndian(source[2..4]);
        var index = BinaryPrimitives.ReadUInt32LittleEndian(source[4..8]);

        if (isRootByte > 1)
        {
            port = default;
            diagnostic = new IsaDiagnostic(
                "LBC020",
                DiagnosticSeverity.Error,
                $"Invalid port reference IsRoot flag {isRootByte}; expected 0 or 1.",
                ByteOffset: fileOffset,
                TemplateIndex: templateIndex);
            return false;
        }

        if (slotByte > (byte)PortSlot.Aux1)
        {
            port = default;
            diagnostic = new IsaDiagnostic(
                "LBC021",
                DiagnosticSeverity.Error,
                $"Invalid port slot {slotByte}; expected 0 (Principal), 1 (Aux0), or 2 (Aux1).",
                ByteOffset: fileOffset + 1,
                TemplateIndex: templateIndex);
            return false;
        }

        if (reserved != 0)
        {
            port = default;
            diagnostic = new IsaDiagnostic(
                "LBC022",
                DiagnosticSeverity.Error,
                $"Port reference has non-zero reserved field {reserved}.",
                ByteOffset: fileOffset + 2,
                TemplateIndex: templateIndex);
            return false;
        }

        port = new PortRef(isRootByte == 1, index, (PortSlot)slotByte);
        diagnostic = null;
        return true;
    }

    private static bool TryReadPoolString(
        ReadOnlySpan<byte> stringPool,
        uint offset,
        uint length,
        long fileOffset,
        out string? value,
        out IsaDiagnostic? diagnostic)
    {
        if (length == 0)
        {
            value = null;
            diagnostic = null;
            return true;
        }

        if ((ulong)offset + length > (ulong)stringPool.Length)
        {
            value = null;
            diagnostic = new IsaDiagnostic(
                "LBC023",
                DiagnosticSeverity.Error,
                $"String pool slice [{offset}..{(ulong)offset + length}) exceeds pool length {stringPool.Length}.",
                ByteOffset: fileOffset);
            return false;
        }

        try
        {
            value = StrictUtf8.GetString(stringPool.Slice((int)offset, (int)length));
            diagnostic = null;
            return true;
        }
        catch (DecoderFallbackException)
        {
            value = null;
            diagnostic = new IsaDiagnostic(
                "LBC024",
                DiagnosticSeverity.Error,
                "String pool entry contains invalid UTF-8 bytes.",
                ByteOffset: fileOffset);
            return false;
        }
    }
}
