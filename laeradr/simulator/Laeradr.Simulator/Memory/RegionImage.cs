using Laeradr.Isa.Model;
using Laeradr.Simulator.Tile;

namespace Laeradr.Simulator.Memory;

/// <summary>
/// Zero-fixup contiguous region image for spilling between Tile SRAM, Cluster SRAM, and Off-Chip memory,
/// or migrating a region to another tile. Internal slot indices are preserved verbatim without pointer fixup.
/// </summary>
public sealed class RegionImage
{
    private readonly NodeSlot[] _slots;
    private readonly (int SlotA, int SlotB)[] _activePairs;
    private readonly (int SlotIndex, byte[] Data)[] _chunkPayloads;
    private readonly (int SlotIndex, uint RawTarget)[] _extendedRefTargets;
    private readonly (int SlotIndex, ushort BundleId)[] _extendedRefBundleIds;

    public RegionImage(
        byte regionId,
        ushort sourceTileId,
        MemoryTier tier,
        PlacementHint placementHint,
        int baseSlotOffset,
        NodeSlot[] slots,
        (int SlotA, int SlotB)[] activePairs,
        (int SlotIndex, byte[] Data)[] chunkPayloads,
        ulong interactions,
        ulong residencySteps,
        ulong spillCount,
        (int SlotIndex, uint RawTarget)[]? extendedRefTargets = null,
        (int SlotIndex, ushort BundleId)[]? extendedRefBundleIds = null)
    {
        ArgumentNullException.ThrowIfNull(slots);
        ArgumentNullException.ThrowIfNull(activePairs);
        ArgumentNullException.ThrowIfNull(chunkPayloads);

        RegionId = regionId;
        SourceTileId = sourceTileId;
        Tier = tier;
        PlacementHint = placementHint;
        BaseSlotOffset = baseSlotOffset;
        _slots = slots;
        _activePairs = activePairs;
        _chunkPayloads = chunkPayloads;
        _extendedRefTargets = extendedRefTargets ?? [];
        _extendedRefBundleIds = extendedRefBundleIds ?? [];
        Interactions = interactions;
        ResidencySteps = residencySteps;
        SpillCount = spillCount;
    }

    public byte RegionId { get; }

    public ushort SourceTileId { get; }

    public MemoryTier Tier { get; internal set; }

    public PlacementHint PlacementHint { get; }

    public int BaseSlotOffset { get; }

    public ReadOnlySpan<NodeSlot> Slots => _slots;

    public ReadOnlySpan<(int SlotA, int SlotB)> ActivePairs => _activePairs;

    public ReadOnlySpan<(int SlotIndex, byte[] Data)> ChunkPayloads => _chunkPayloads;

    public ReadOnlySpan<(int SlotIndex, uint RawTarget)> ExtendedRefTargets => _extendedRefTargets;

    public ReadOnlySpan<(int SlotIndex, ushort BundleId)> ExtendedRefBundleIds => _extendedRefBundleIds;

    public int SlotCount => _slots.Length;

    public ulong Interactions { get; }

    public ulong ResidencySteps { get; }

    public ulong SpillCount { get; }

    public int ByteSize => _slots.Length * NodeSlot.ByteSize;
}
