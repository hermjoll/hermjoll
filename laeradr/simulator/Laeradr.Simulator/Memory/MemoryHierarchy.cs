using Laeradr.Simulator.Tile;

namespace Laeradr.Simulator.Memory;

/// <summary>
/// Manages Cluster SRAM, Off-Chip memory backing stores for zero-fixup region spilling,
/// and the linear EXT_MEM word/chunk store.
/// </summary>
public sealed class MemoryHierarchy
{
    private readonly Lock _extLock = new();
    private readonly Dictionary<(ushort TileId, byte RegionId), RegionImage> _clusterSram = [];
    private readonly Dictionary<(ushort TileId, byte RegionId), RegionImage> _offChip = [];
    private readonly Dictionary<ulong, ulong> _extWords = [];
    private readonly Dictionary<ulong, byte[]> _extChunks = [];
    private readonly Dictionary<ulong, byte> _extBytes = [];

    public int ClusterSramCapacityBytes { get; }

    public int ClusterSramUsedBytes { get; private set; }

    public int OffChipUsedBytes { get; private set; }

    public int ClusterRegionCount => _clusterSram.Count;

    public int OffChipRegionCount => _offChip.Count;

    public ulong TotalSpillsToCluster { get; private set; }

    public ulong TotalSpillsToOffChip { get; private set; }

    public ulong TotalRestores { get; private set; }

    public ulong TotalDemandRestores { get; private set; }

    internal void RecordDemandRestore() => TotalDemandRestores++;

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

    public bool TryFindSpilledRegionContainingSlot(ushort tileId, int slotIndex, out byte regionId)
    {
        foreach (var (key, image) in _clusterSram)
        {
            if (key.TileId == tileId && ContainsLiveSlot(image, slotIndex))
            {
                regionId = key.RegionId;
                return true;
            }
        }

        foreach (var (key, image) in _offChip)
        {
            if (key.TileId == tileId && ContainsLiveSlot(image, slotIndex))
            {
                regionId = key.RegionId;
                return true;
            }
        }

        regionId = 0;
        return false;
    }

    public bool TryPeekSpilledRegionSlotCount(ushort tileId, byte regionId, out int slotCount)
    {
        var key = (tileId, regionId);
        if (_clusterSram.TryGetValue(key, out var clusterImg))
        {
            slotCount = clusterImg.SlotCount;
            return true;
        }

        if (_offChip.TryGetValue(key, out var offImg))
        {
            slotCount = offImg.SlotCount;
            return true;
        }

        slotCount = 0;
        return false;
    }

    private static bool ContainsLiveSlot(RegionImage image, int slotIndex)
    {
        var rel = slotIndex - image.BaseSlotOffset;
        return (uint)rel < (uint)image.SlotCount && !image.Slots[rel].IsFree;
    }

    public ulong ExtLoadWord(ulong address)
    {
        lock (_extLock)
        {
            return _extWords.TryGetValue(address, out var value) ? value : 0UL;
        }
    }

    public void ExtStoreWord(ulong address, ulong value)
    {
        lock (_extLock)
        {
            _extWords[address] = value;
        }
    }

    public byte ExtLoadByte(ulong address)
    {
        lock (_extLock)
        {
            return _extBytes.TryGetValue(address, out var value) ? value : (byte)0;
        }
    }

    public void ExtStoreByte(ulong address, byte value)
    {
        lock (_extLock)
        {
            _extBytes[address] = value;
        }
    }

    public uint ExtLoadUInt32(ulong address)
    {
        lock (_extLock)
        {
            uint b0 = _extBytes.TryGetValue(address, out var v0) ? v0 : (byte)0;
            uint b1 = _extBytes.TryGetValue(address + 1, out var v1) ? v1 : (byte)0;
            uint b2 = _extBytes.TryGetValue(address + 2, out var v2) ? v2 : (byte)0;
            uint b3 = _extBytes.TryGetValue(address + 3, out var v3) ? v3 : (byte)0;
            return b0 | (b1 << 8) | (b2 << 16) | (b3 << 24);
        }
    }

    public void ExtStoreUInt32(ulong address, uint value)
    {
        lock (_extLock)
        {
            _extBytes[address] = (byte)(value & 0xFF);
            _extBytes[address + 1] = (byte)((value >> 8) & 0xFF);
            _extBytes[address + 2] = (byte)((value >> 16) & 0xFF);
            _extBytes[address + 3] = (byte)((value >> 24) & 0xFF);
        }
    }

    public void ExtFillZeroBytes(ulong address, int length)
    {
        lock (_extLock)
        {
            for (var i = 0; i < length; i++)
            {
                _extBytes.Remove(address + (ulong)i);
            }
        }
    }

    public void ExtCopyByteRange(ulong dstAddress, ulong srcAddress, int length)
    {
        if (length <= 0)
        {
            return;
        }

        lock (_extLock)
        {
            var temp = new byte[length];
            for (var i = 0; i < length; i++)
            {
                temp[i] = _extBytes.TryGetValue(srcAddress + (ulong)i, out var b) ? b : (byte)0;
            }

            for (var i = 0; i < length; i++)
            {
                _extBytes[dstAddress + (ulong)i] = temp[i];
            }
        }
    }

    public void ExtLoadChunk(ulong address, Span<byte> destination)
    {
        lock (_extLock)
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
    }

    public void ExtStoreChunk(ulong address, ReadOnlySpan<byte> source)
    {
        lock (_extLock)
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
    }

    internal void Reset()
    {
        _clusterSram.Clear();
        _offChip.Clear();
        lock (_extLock)
        {
            _extWords.Clear();
            _extChunks.Clear();
            _extBytes.Clear();
        }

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
