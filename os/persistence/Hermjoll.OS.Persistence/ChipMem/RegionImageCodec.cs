using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using Hermjoll.Network.CacheEngine.Store;
using Laeradr.Isa.Model;
using Laeradr.Simulator.Memory;
using Laeradr.Simulator.Tile;

namespace Hermjoll.OS.Persistence.ChipMem;

/// <summary>
/// Canonical binary codec serializing zero-fixup Laeradr <see cref="RegionImage"/> snapshots
/// into <see cref="HermjollObject"/> payloads (ObjectKind.RegionImage, >= 56-byte metadata header).
/// </summary>
public static class RegionImageCodec
{
    public const int FixedHeaderBytes = 56;
    public const ushort CurrentVersion = 1;
    public const uint TileArchId = 1;
    public const int MaxChunkByteLength = 4096;

    private static ReadOnlySpan<byte> Magic => "HRGN"u8;

    public static byte[] EncodePayload(RegionImage image)
    {
        ArgumentNullException.ThrowIfNull(image);

        var slots = image.Slots;
        var pairs = image.ActivePairs;
        var chunks = image.ChunkPayloads;
        var extRefs = image.ExtendedRefTargets;

        var totalLength = FixedHeaderBytes
            + (slots.Length * NodeSlot.ByteSize)
            + (pairs.Length * 8)
            + (extRefs.Length * 8);

        for (var i = 0; i < chunks.Length; i++)
        {
            totalLength = checked(totalLength + 8 + chunks[i].Data.Length);
        }

        var buffer = new byte[totalLength];
        var span = buffer.AsSpan();

        Magic.CopyTo(span[0..4]);
        BinaryPrimitives.WriteUInt16LittleEndian(span[4..6], CurrentVersion);
        span[6] = image.RegionId;
        span[7] = (byte)image.PlacementHint;
        BinaryPrimitives.WriteUInt16LittleEndian(span[8..10], image.SourceTileId);
        BinaryPrimitives.WriteUInt16LittleEndian(span[10..12], 0);
        BinaryPrimitives.WriteInt32LittleEndian(span[12..16], image.BaseSlotOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(span[16..20], (uint)slots.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(span[20..24], (uint)pairs.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(span[24..28], (uint)chunks.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(span[28..32], (uint)extRefs.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(span[32..40], image.Interactions);
        BinaryPrimitives.WriteUInt64LittleEndian(span[40..48], image.ResidencySteps);
        BinaryPrimitives.WriteUInt64LittleEndian(span[48..56], image.SpillCount);

        var cursor = FixedHeaderBytes;
        if (!slots.IsEmpty)
        {
            var slotBytes = MemoryMarshal.AsBytes(slots);
            slotBytes.CopyTo(span.Slice(cursor, slotBytes.Length));
            cursor += slotBytes.Length;
        }

        for (var i = 0; i < pairs.Length; i++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(span.Slice(cursor, 4), pairs[i].SlotA);
            BinaryPrimitives.WriteInt32LittleEndian(span.Slice(cursor + 4, 4), pairs[i].SlotB);
            cursor += 8;
        }

        for (var i = 0; i < chunks.Length; i++)
        {
            var (slotIdx, data) = chunks[i];
            BinaryPrimitives.WriteInt32LittleEndian(span.Slice(cursor, 4), slotIdx);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(cursor + 4, 4), (uint)data.Length);
            cursor += 8;
            if (data.Length > 0)
            {
                data.AsSpan().CopyTo(span.Slice(cursor, data.Length));
                cursor += data.Length;
            }
        }

        for (var i = 0; i < extRefs.Length; i++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(span.Slice(cursor, 4), extRefs[i].SlotIndex);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(cursor + 4, 4), extRefs[i].RawTarget);
            cursor += 8;
        }

        return buffer;
    }

    public static HermjollObject EncodeObject(RegionImage image, ReadOnlySpan<ContentHash> childLinks = default)
    {
        var payload = EncodePayload(image);
        return HermjollObject.CreateRegionImage(childLinks, payload, TileArchId);
    }

    public static bool TryDecodePayload(
        ReadOnlySpan<byte> payload,
        [NotNullWhen(true)] out RegionImage? image)
    {
        image = null;
        if (payload.Length < FixedHeaderBytes || !payload[0..4].SequenceEqual(Magic))
        {
            return false;
        }

        var version = BinaryPrimitives.ReadUInt16LittleEndian(payload[4..6]);
        if (version != CurrentVersion)
        {
            return false;
        }

        var regionId = payload[6];
        var placementRaw = payload[7];
        if (placementRaw > (byte)PlacementHint.Pin)
        {
            return false;
        }

        var sourceTileId = BinaryPrimitives.ReadUInt16LittleEndian(payload[8..10]);
        var reserved = BinaryPrimitives.ReadUInt16LittleEndian(payload[10..12]);
        if (reserved != 0)
        {
            return false;
        }

        var baseSlotOffset = BinaryPrimitives.ReadInt32LittleEndian(payload[12..16]);
        if (baseSlotOffset < 0)
        {
            return false;
        }

        var slotCount = BinaryPrimitives.ReadUInt32LittleEndian(payload[16..20]);
        var pairCount = BinaryPrimitives.ReadUInt32LittleEndian(payload[20..24]);
        var chunkCount = BinaryPrimitives.ReadUInt32LittleEndian(payload[24..28]);
        var extRefCount = BinaryPrimitives.ReadUInt32LittleEndian(payload[28..32]);
        var interactions = BinaryPrimitives.ReadUInt64LittleEndian(payload[32..40]);
        var residencySteps = BinaryPrimitives.ReadUInt64LittleEndian(payload[40..48]);
        var spillCount = BinaryPrimitives.ReadUInt64LittleEndian(payload[48..56]);

        var cursor = FixedHeaderBytes;
        var slotByteLen = (long)slotCount * NodeSlot.ByteSize;
        if (slotByteLen > payload.Length - cursor)
        {
            return false;
        }

        var slots = new NodeSlot[slotCount];
        if (slotCount > 0)
        {
            var destBytes = MemoryMarshal.AsBytes(slots.AsSpan());
            payload.Slice(cursor, (int)slotByteLen).CopyTo(destBytes);
            cursor += (int)slotByteLen;
        }

        var pairByteLen = (long)pairCount * 8;
        if (pairByteLen > payload.Length - cursor)
        {
            return false;
        }

        var pairs = new (int SlotA, int SlotB)[pairCount];
        for (var i = 0; i < (int)pairCount; i++)
        {
            var slotA = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(cursor, 4));
            var slotB = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(cursor + 4, 4));
            pairs[i] = (slotA, slotB);
            cursor += 8;
        }

        if ((long)chunkCount * 8 > payload.Length - cursor)
        {
            return false;
        }

        var chunks = new (int SlotIndex, byte[] Data)[chunkCount];
        for (var i = 0; i < (int)chunkCount; i++)
        {
            if (payload.Length - cursor < 8)
            {
                return false;
            }

            var slotIdx = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(cursor, 4));
            var dataLen = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(cursor + 4, 4));
            cursor += 8;
            if (dataLen > MaxChunkByteLength || dataLen > (uint)(payload.Length - cursor))
            {
                return false;
            }

            var data = dataLen == 0 ? [] : payload.Slice(cursor, (int)dataLen).ToArray();
            cursor += (int)dataLen;
            chunks[i] = (slotIdx, data);
        }

        var extRefByteLen = (long)extRefCount * 8;
        if (extRefByteLen != payload.Length - cursor)
        {
            return false;
        }

        var extRefs = new (int SlotIndex, uint RawTarget)[extRefCount];
        for (var i = 0; i < (int)extRefCount; i++)
        {
            var slotIdx = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(cursor, 4));
            var rawTarget = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(cursor + 4, 4));
            extRefs[i] = (slotIdx, rawTarget);
            cursor += 8;
        }

        image = new RegionImage(
            regionId,
            sourceTileId,
            MemoryTier.OffChip,
            (PlacementHint)placementRaw,
            baseSlotOffset,
            slots,
            pairs,
            chunks,
            interactions,
            residencySteps,
            spillCount,
            extRefs);
        return true;
    }

    public static bool TryDecodeObject(
        HermjollObject obj,
        [NotNullWhen(true)] out RegionImage? image)
    {
        ArgumentNullException.ThrowIfNull(obj);
        if (obj.Header.Kind != ObjectKind.RegionImage || obj.IsEncrypted)
        {
            image = null;
            return false;
        }

        return TryDecodePayload(obj.Payload.Span, out image);
    }
}
