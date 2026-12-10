using Laeradr.Simulator.Tile;

namespace Laeradr.Simulator.Memory;

/// <summary>
/// Manages Cluster SRAM, Off-Chip memory backing stores for zero-fixup region spilling,
/// and the linear EXT_MEM word/chunk store.
/// </summary>
public sealed class MemoryHierarchy
{
    private readonly Dictionary<(ushort TileId, byte RegionId), RegionImage> _clusterSram = [];
    private readonly Dictionary<(ushort TileId, byte RegionId), RegionImage> _offChip = [];
    private readonly Dictionary<ulong, ulong> _extWords = [];
    private readonly Dictionary<ulong, byte[]> _extChunks = [];

    public int ClusterSramCapacityBytes { get; }

    public int ClusterSramUsedBytes { get; private set; }

    public int OffChipUsedBytes { get; private set; }

    public int ClusterRegionCount => _clusterSram.Count;

    public int OffChipRegionCount => _offChip.Count;

    public ulong TotalSpillsToCluster { get; private set; }

    public ulong TotalSpillsToOffChip { get; private set; }

    public ulong TotalRestores { get; private set; }

    public MemoryHierarchy(int clusterSramCapacityBytes = 4 * 1024 * 1024)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(clusterSramCapacityBytes, NodeSlot.ByteSize);
        ClusterSramCapacityBytes = clusterSramCapacityBytes;
    }

    public MemoryTier StoreSpilledRegion(RegionImage image)
    {
        ArgumentNullException.ThrowIfNull(image);
        var key = (image.SourceTileId, image.RegionId);

        RemoveExisting(key);

        if (ClusterSramUsedBytes + image.ByteSize <= ClusterSramCapacityBytes)
        {
            image.Tier = MemoryTier.ClusterSram;
            _clusterSram[key] = image;
            ClusterSramUsedBytes += image.ByteSize;
            TotalSpillsToCluster++;
            return MemoryTier.ClusterSram;
        }

        // Demote oldest cluster image or place directly off-chip.
        image.Tier = MemoryTier.OffChip;
        _offChip[key] = image;
        OffChipUsedBytes += image.ByteSize;
        TotalSpillsToOffChip++;
        return MemoryTier.OffChip;
    }

    public bool DemoteClusterRegionToOffChip(ushort tileId, byte regionId)
    {
        var key = (tileId, regionId);
        if (!_clusterSram.Remove(key, out var image))
        {
            return false;
        }

        ClusterSramUsedBytes -= image.ByteSize;
        image.Tier = MemoryTier.OffChip;
        _offChip[key] = image;
        OffChipUsedBytes += image.ByteSize;
        TotalSpillsToOffChip++;
        return true;
    }

    public bool TryTakeSpilledRegion(ushort tileId, byte regionId, out RegionImage? image)
    {
        var key = (tileId, regionId);
        if (_clusterSram.Remove(key, out image))
        {
            ClusterSramUsedBytes -= image.ByteSize;
            TotalRestores++;
            return true;
        }

        if (_offChip.Remove(key, out image))
        {
            OffChipUsedBytes -= image.ByteSize;
            TotalRestores++;
            return true;
        }

        image = null;
        return false;
    }

    public bool HasSpilledRegion(ushort tileId, byte regionId)
    {
        var key = (tileId, regionId);
        return _clusterSram.ContainsKey(key) || _offChip.ContainsKey(key);
    }

    public ulong ExtLoadWord(ulong address) =>
        _extWords.TryGetValue(address, out var value) ? value : 0UL;

    public void ExtStoreWord(ulong address, ulong value) =>
        _extWords[address] = value;

    public void ExtLoadChunk(ulong address, Span<byte> destination)
    {
        if (_extChunks.TryGetValue(address, out var data))
        {
            var len = Math.Min(data.Length, destination.Length);
            data.AsSpan(0, len).CopyTo(destination);
            if (len < destination.Length)
            {
                destination[len..].Clear();
            }
        }
        else
        {
            destination.Clear();
        }
    }

    public void ExtStoreChunk(ulong address, ReadOnlySpan<byte> source)
    {
        if (!_extChunks.TryGetValue(address, out var buffer) || buffer.Length != ChunkPool.ChunkSizeBytes)
        {
            buffer = new byte[ChunkPool.ChunkSizeBytes];
            _extChunks[address] = buffer;
        }

        var len = Math.Min(source.Length, buffer.Length);
        source[..len].CopyTo(buffer);
        if (len < buffer.Length)
        {
            buffer.AsSpan(len).Clear();
        }
    }

    internal void Reset()
    {
        _clusterSram.Clear();
        _offChip.Clear();
        _extWords.Clear();
        _extChunks.Clear();
        ClusterSramUsedBytes = 0;
        OffChipUsedBytes = 0;
    }

    private void RemoveExisting((ushort TileId, byte RegionId) key)
    {
        if (_clusterSram.Remove(key, out var existingCluster))
        {
            ClusterSramUsedBytes -= existingCluster.ByteSize;
        }

        if (_offChip.Remove(key, out var existingOffChip))
        {
            OffChipUsedBytes -= existingOffChip.ByteSize;
        }
    }
}
