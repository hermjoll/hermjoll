using System.Buffers.Binary;
using System.Security.Cryptography;
using Laeradr.Isa.Model;

namespace Hermjoll.Network.CacheEngine.Store;

/// <summary>
/// Deterministic content chunker implementing Profile 0x0001 (Fixed 4 KiB) and
/// Profile 0x0002 (Deterministic FastCDC 4 KiB min / 16 KiB avg / 64 KiB max)
/// with balanced fan-out 128 MerkleBranch trees and O(log n) indexed range reading.
/// </summary>
public static class ContentChunker
{
    public const int FixedChunkSize = 4096;
    public const int BranchFanOut = 128;

    public const int FastCdcMinSize = 4096;
    public const int FastCdcAvgSize = 16384;
    public const int FastCdcMaxSize = 65536;

    // Normalized dual masks for 16 KiB average chunk size:
    // MaskS has 15 bits set (strict, before avg_size); MaskL has 13 bits set (lenient, >= avg_size).
    private const ulong FastCdcMaskS = 0x0000D903_0353_0000UL;
    private const ulong FastCdcMaskL = 0x0000D900_0353_0000UL;

    private static ReadOnlySpan<byte> FastCdcGearDomain => "HERMJOLL-FASTCDC-GEAR-V1"u8;

    private static readonly ulong[] GearTable = BuildGearTable();

    public static ReadOnlySpan<ulong> NormativeGearTable => GearTable;

    public static ContentHash ChunkFixed(ReadOnlySpan<byte> data, IContentStore store)
    {
        ArgumentNullException.ThrowIfNull(store);

        if (data.Length <= FixedChunkSize)
        {
            var leaf = HermjollObjectCodec.EncodeRawLeaf(data, (uint)ChunkerProfile.Fixed4KiB);
            return store.Put(leaf);
        }

        var leafCount = (data.Length + FixedChunkSize - 1) / FixedChunkSize;
        var entries = new List<BranchEntry>(leafCount);
        for (var offset = 0; offset < data.Length; offset += FixedChunkSize)
        {
            var chunkLen = Math.Min(FixedChunkSize, data.Length - offset);
            var leaf = HermjollObjectCodec.EncodeRawLeaf(data.Slice(offset, chunkLen), (uint)ChunkerProfile.Fixed4KiB);
            var hash = store.Put(leaf);
            entries.Add(new BranchEntry(hash, (ulong)chunkLen));
        }

        return BuildMerkleTree(entries, ChunkerProfile.Fixed4KiB, store);
    }

    public static ContentHash ChunkFastCdc(ReadOnlySpan<byte> data, IContentStore store)
    {
        ArgumentNullException.ThrowIfNull(store);

        if (data.Length <= FastCdcMinSize)
        {
            var leaf = HermjollObjectCodec.EncodeRawLeaf(data, (uint)ChunkerProfile.FastCdc);
            return store.Put(leaf);
        }

        var entries = new List<BranchEntry>((data.Length / FastCdcAvgSize) + 2);
        var offset = 0;
        while (offset < data.Length)
        {
            var remaining = data[offset..];
            var chunkLen = NextFastCdcCut(remaining);
            var leaf = HermjollObjectCodec.EncodeRawLeaf(remaining[..chunkLen], (uint)ChunkerProfile.FastCdc);
            var hash = store.Put(leaf);
            entries.Add(new BranchEntry(hash, (ulong)chunkLen));
            offset += chunkLen;
        }

        if (entries.Count == 1)
        {
            return entries[0].ChildHash;
        }

        return BuildMerkleTree(entries, ChunkerProfile.FastCdc, store);
    }

    public static IReadOnlyList<int> ComputeFastCdcChunkLengths(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
        {
            return [0];
        }

        var lengths = new List<int>((data.Length / FastCdcAvgSize) + 2);
        var offset = 0;
        while (offset < data.Length)
        {
            var chunkLen = NextFastCdcCut(data[offset..]);
            lengths.Add(chunkLen);
            offset += chunkLen;
        }

        return lengths;
    }

    /// <summary>
    /// Reads <paramref name="length"/> bytes starting at <paramref name="offset"/> from a chunked
    /// Merkle DAG in O(log n) tree hops without fetching sibling subtrees.
    /// </summary>
    public static int ReadRange(
        ContentHash rootHash,
        IContentStore store,
        ulong offset,
        Span<byte> destination)
    {
        ArgumentNullException.ThrowIfNull(store);

        if (destination.IsEmpty)
        {
            return 0;
        }

        var root = store.GetRequired(rootHash);
        if (offset >= root.Header.LogicalSize)
        {
            return 0;
        }

        var remaining = (int)Math.Min((ulong)destination.Length, root.Header.LogicalSize - offset);
        var written = 0;
        var currentOffset = offset;

        while (written < remaining)
        {
            var (leaf, leafLocalOffset) = SeekLeaf(root, store, currentOffset);
            var leafBytes = leaf.Payload.Span;
            var available = leafBytes.Length - leafLocalOffset;
            if (available <= 0)
            {
                throw new StoreException(StoreErrorCode.InvalidEnvelope, "Encountered empty leaf during Merkle range read.");
            }

            var toCopy = Math.Min(available, remaining - written);
            leafBytes.Slice(leafLocalOffset, toCopy).CopyTo(destination.Slice(written, toCopy));
            written += toCopy;
            currentOffset += (ulong)toCopy;
        }

        return written;
    }

    public static byte[] ReadRange(ContentHash rootHash, IContentStore store, ulong offset, int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        if (length == 0)
        {
            return [];
        }

        var buffer = new byte[length];
        var read = ReadRange(rootHash, store, offset, buffer);
        return read == length ? buffer : buffer[..read];
    }

    private static (HermjollObject Leaf, int LocalOffset) SeekLeaf(
        HermjollObject root,
        IContentStore store,
        ulong targetOffset)
    {
        var current = root;
        var localOffset = targetOffset;
        var depth = 0;

        while (current.Header.Kind == ObjectKind.MerkleBranch)
        {
            if (current.IsEncrypted || (current.Header.Flags & ObjectFlags.CompressedZstd) != 0)
            {
                throw new StoreException(StoreErrorCode.InvalidEnvelope, "Cannot seek through encrypted or compressed MerkleBranch.");
            }

            depth++;
            if (depth > HermjollObjectCodec.MaxMerkleHeight)
            {
                throw new StoreException(StoreErrorCode.HeightLimitExceeded, $"Merkle seek depth exceeded {HermjollObjectCodec.MaxMerkleHeight}.");
            }

            var entries = current.BranchEntries.Span;
            var found = false;
            for (var i = 0; i < entries.Length; i++)
            {
                var childSize = entries[i].SubtreeBytes;
                if (localOffset < childSize)
                {
                    current = store.GetRequired(entries[i].ChildHash);
                    if (current.Header.LogicalSize != childSize)
                    {
                        throw new StoreException(
                            StoreErrorCode.InvalidEnvelope,
                            $"Child {current.Hash} logical_size {current.Header.LogicalSize} does not match parent subtree_bytes {childSize}.");
                    }

                    found = true;
                    break;
                }

                localOffset -= childSize;
            }

            if (!found)
            {
                throw new StoreException(StoreErrorCode.InvalidEnvelope, "Target offset fell outside MerkleBranch subtree bounds.");
            }
        }

        if (current.Header.Kind != ObjectKind.RawLeaf ||
            current.IsEncrypted ||
            (current.Header.Flags & ObjectFlags.CompressedZstd) != 0)
        {
            throw new StoreException(StoreErrorCode.InvalidEnvelope, $"Expected uncompressed plaintext RawLeaf at Merkle terminal, found {current.Header.Kind}.");
        }

        if (localOffset >= (ulong)current.Payload.Length)
        {
            throw new StoreException(StoreErrorCode.InvalidEnvelope, $"Leaf offset {localOffset} exceeds payload length {current.Payload.Length}.");
        }

        return (current, (int)localOffset);
    }

    private static ContentHash BuildMerkleTree(
        List<BranchEntry> level,
        ChunkerProfile profile,
        IContentStore store)
    {
        while (level.Count > 1)
        {
            var nextLevel = new List<BranchEntry>((level.Count + BranchFanOut - 1) / BranchFanOut);
            for (var i = 0; i < level.Count; i += BranchFanOut)
            {
                var count = Math.Min(BranchFanOut, level.Count - i);
                var slice = new BranchEntry[count];
                level.CopyTo(i, slice, 0, count);
                var branch = HermjollObjectCodec.EncodeMerkleBranch(slice, (uint)profile);
                var hash = store.Put(branch);
                nextLevel.Add(new BranchEntry(hash, branch.Header.LogicalSize));
            }

            level = nextLevel;
        }

        return level[0].ChildHash;
    }

    private static int NextFastCdcCut(ReadOnlySpan<byte> remaining)
    {
        var n = remaining.Length;
        if (n <= FastCdcMinSize)
        {
            return n;
        }

        var maxEnd = Math.Min(n, FastCdcMaxSize);
        var normalEnd = Math.Min(maxEnd, FastCdcAvgSize);
        var gear = GearTable;
        ulong fp = 0;

        var i = FastCdcMinSize;
        for (; i < normalEnd; i++)
        {
            fp = (fp << 1) + gear[remaining[i]];
            if ((fp & FastCdcMaskS) == 0)
            {
                return i + 1;
            }
        }

        for (; i < maxEnd; i++)
        {
            fp = (fp << 1) + gear[remaining[i]];
            if ((fp & FastCdcMaskL) == 0)
            {
                return i + 1;
            }
        }

        return maxEnd;
    }

    private static ulong[] BuildGearTable()
    {
        var table = new ulong[256];
        Span<byte> input = stackalloc byte[FastCdcGearDomain.Length + 1];
        FastCdcGearDomain.CopyTo(input);
        Span<byte> digest = stackalloc byte[32];

        for (var i = 0; i < 256; i++)
        {
            input[FastCdcGearDomain.Length] = (byte)i;
            SHA256.HashData(input, digest);
            table[i] = BinaryPrimitives.ReadUInt64LittleEndian(digest[..8]);
        }

        return table;
    }
}
