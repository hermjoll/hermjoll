using System.Collections.Immutable;
using Laeradr.Isa.Model;

namespace Laeradr.Simulator.Observability;

/// <summary>
/// Full-trace entry recording a single interaction (tile_id, local_step, kind_a, kind_b, region_id).
/// </summary>
public readonly record struct FullTraceEntry(
    ushort TileId,
    ulong LocalStep,
    NodeKind KindA,
    NodeKind KindB,
    byte RegionId);

/// <summary>
/// Optional full-trace recorder enabled only when deep debugging or unit-test inspection is requested.
/// </summary>
public sealed class FullTraceRecorder
{
    private readonly List<FullTraceEntry> _entries = [];

    public int Count => _entries.Count;

    public void Record(ushort tileId, ulong localStep, NodeKind kindA, NodeKind kindB, byte regionId) =>
        _entries.Add(new FullTraceEntry(tileId, localStep, kindA, kindB, regionId));

    public ImmutableArray<FullTraceEntry> ToImmutableArray() => [.. _entries];
}
