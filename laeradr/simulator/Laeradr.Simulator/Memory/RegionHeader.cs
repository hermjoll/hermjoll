using Laeradr.Isa.Model;
using Laeradr.Simulator.Tile;

namespace Laeradr.Simulator.Memory;

public enum MemoryTier
{
    TileSram = 0,
    ClusterSram = 1,
    OffChip = 2,
}

/// <summary>
/// Per-region residency, slot accounting, proxy, and scheduler metadata.
/// </summary>
public sealed class RegionHeader
{
    public RegionHeader(byte regionId, ushort ownerTileId, PlacementHint placementHint = PlacementHint.None)
    {
        RegionId = regionId;
        OwnerTileId = ownerTileId;
        PlacementHint = placementHint;
        Tier = MemoryTier.TileSram;
    }

    public byte RegionId { get; }

    public ushort OwnerTileId { get; internal set; }

    public MemoryTier Tier { get; internal set; }

    public PlacementHint PlacementHint { get; internal set; }

    public int SlotBase { get; internal set; }

    public int SlotCount { get; internal set; }

    public int LiveSlots { get; internal set; }

    public int PeakLiveSlots { get; internal set; }

    public int ActivePairCount { get; internal set; }

    public int ProxyCount { get; internal set; }

    public ulong Interactions { get; internal set; }

    public ulong ResidencySteps { get; internal set; }

    public ulong CrossTileTraffic { get; internal set; }

    public ulong SpillCount { get; internal set; }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    internal void RecordSlotAllocated()
    {
        LiveSlots++;
        if (LiveSlots > PeakLiveSlots)
        {
            PeakLiveSlots = LiveSlots;
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    internal void RecordSlotFreed()
    {
        if (LiveSlots > 0)
        {
            LiveSlots--;
        }
    }

    public RegionCounters ToCounters() => new(
        RegionId,
        OwnerTileId,
        Interactions,
        LiveSlots,
        PeakLiveSlots,
        ProxyCount,
        ResidencySteps,
        CrossTileTraffic,
        SpillCount);
}
