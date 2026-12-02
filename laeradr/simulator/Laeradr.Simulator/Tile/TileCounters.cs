namespace Laeradr.Simulator.Tile;

/// <summary>
/// Immutable snapshot of per-tile local interaction and scheduler counters.
/// </summary>
public readonly record struct TileCounters(
    ushort TileId,
    ulong TotalInteractions,
    ulong Annihilations,
    ulong Commutations,
    ulong Erasures,
    ulong TemplateExpansions,
    ulong DataOps,
    ulong ActorSends,
    ulong ActorMerges,
    int PeakLiveSlots,
    int PeakActiveQueueDepth,
    ulong RegionSplits,
    ulong RegionSteals,
    ulong RegionMerges,
    ulong RegionSpills,
    ulong CrossTileMessages);

/// <summary>
/// Immutable snapshot of per-region execution and locality counters.
/// </summary>
public readonly record struct RegionCounters(
    byte RegionId,
    ushort OwnerTileId,
    ulong Interactions,
    int LiveSlots,
    int PeakLiveSlots,
    int ProxyCount,
    ulong ResidencySteps,
    ulong CrossTileTraffic,
    ulong SpillCount);

internal struct MutableTileCounters
{
    public ulong TotalInteractions;
    public ulong Annihilations;
    public ulong Commutations;
    public ulong Erasures;
    public ulong TemplateExpansions;
    public ulong DataOps;
    public ulong ActorSends;
    public ulong ActorMerges;
    public int PeakLiveSlots;
    public ulong RegionSplits;
    public ulong RegionSteals;
    public ulong RegionMerges;
    public ulong RegionSpills;
    public ulong CrossTileMessages;

    public readonly TileCounters ToSnapshot(ushort tileId, int activePeak) => new(
        tileId,
        TotalInteractions,
        Annihilations,
        Commutations,
        Erasures,
        TemplateExpansions,
        DataOps,
        ActorSends,
        ActorMerges,
        PeakLiveSlots,
        activePeak,
        RegionSplits,
        RegionSteals,
        RegionMerges,
        RegionSpills,
        CrossTileMessages);
}
