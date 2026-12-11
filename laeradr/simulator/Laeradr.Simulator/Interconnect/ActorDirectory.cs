using Laeradr.Simulator.Observability;

namespace Laeradr.Simulator.Interconnect;

public sealed class ActorEntry
{
    public ActorEntry(uint actorId, ushort hostTileId, uint generation, IEdgeTileActor? edgeActor = null)
    {
        ActorId = actorId;
        HostTileId = hostTileId;
        Generation = generation;
        IsAlive = true;
        EdgeActor = edgeActor;
    }

    public uint ActorId { get; }

    public ushort HostTileId { get; internal set; }

    public uint Generation { get; internal set; }

    public bool IsAlive { get; internal set; }

    public IEdgeTileActor? EdgeActor { get; }

    public int MailboxSlot { get; internal set; } = -1;

    public ulong NextMergeSequence { get; internal set; }

    public ulong NextIoRequestSequence { get; internal set; }

    public bool IsEdgeActor => EdgeActor is not null;
}

/// <summary>
/// Tracks chip-wide actors, capability generations (O(1) revocation), and the lightweight
/// intra-chip forwarding table so SEND_MSG routes transparently when actors migrate between tiles.
/// </summary>
public sealed class ActorDirectory
{
    private readonly Dictionary<uint, ActorEntry> _actors = [];
    private readonly Dictionary<(ushort OldTileId, uint ActorId), ushort> _forwardingTable = [];
    private readonly Dictionary<ushort, ulong> _edgeIoSequences = [];
    private long _totalForwardedDeliveries;

    public int Count => _actors.Count;

    public ulong TotalMigrations { get; private set; }

    public ulong TotalForwardedDeliveries => (ulong)Volatile.Read(ref _totalForwardedDeliveries);

    /// <summary>
    /// Allocates a strictly monotonic per-edge-tile I/O request sequence (0, 1, 2, ...) so multiple
    /// edge actors hosted on the same <paramref name="edgeTileId"/> never collide in <c>ReplayLog.IoReplies</c>.
    /// </summary>
    public ulong AllocateEdgeIoSequence(ushort edgeTileId)
    {
        var seq = _edgeIoSequences.GetValueOrDefault(edgeTileId);
        _edgeIoSequences[edgeTileId] = seq + 1;
        return seq;
    }

    public ActorEntry RegisterActor(uint actorId, ushort hostTileId, uint initialGeneration = 1)
    {
        var entry = new ActorEntry(actorId, hostTileId, initialGeneration);
        _actors[actorId] = entry;
        return entry;
    }

    public ActorEntry RegisterEdgeActor(IEdgeTileActor edgeActor, uint initialGeneration = 1)
    {
        ArgumentNullException.ThrowIfNull(edgeActor);
        var entry = new ActorEntry(edgeActor.ActorId, edgeActor.EdgeTileId, initialGeneration, edgeActor);
        _actors[edgeActor.ActorId] = entry;
        return entry;
    }

    public bool TryGetActor(uint actorId, out ActorEntry? entry) =>
        _actors.TryGetValue(actorId, out entry);

    public bool IsCapabilityValid(uint actorId, uint generation) =>
        _actors.TryGetValue(actorId, out var entry) && entry.IsAlive && entry.Generation == generation;

    /// <summary>
    /// O(1) bulk/actor capability revocation by bumping the actor's hardware generation/epoch.
    /// </summary>
    public bool RevokeActorCapabilities(uint actorId)
    {
        if (!_actors.TryGetValue(actorId, out var entry))
        {
            return false;
        }

        entry.Generation++;
        return true;
    }

    /// <summary>
    /// Terminates an actor and bumps its generation so all stale CAPs fail with ERR(Revoked).
    /// </summary>
    public bool TerminateActor(uint actorId)
    {
        if (!_actors.TryGetValue(actorId, out var entry))
        {
            return false;
        }

        entry.IsAlive = false;
        entry.Generation++;
        return true;
    }

    /// <summary>
    /// Migrates an actor to a new tile and installs a lightweight forwarding entry from the old tile.
    /// </summary>
    public bool MigrateActor(uint actorId, ushort newHostTileId)
    {
        if (!_actors.TryGetValue(actorId, out var entry) || !entry.IsAlive || entry.IsEdgeActor)
        {
            return false;
        }

        var oldTileId = entry.HostTileId;
        if (oldTileId == newHostTileId)
        {
            return true;
        }

        _forwardingTable[(oldTileId, actorId)] = newHostTileId;
        entry.HostTileId = newHostTileId;
        TotalMigrations++;
        return true;
    }

    /// <summary>
    /// Resolves the current tile hosting an actor, following any forwarding entries installed by migration.
    /// </summary>
    public ushort ResolveActorTile(uint actorId, ushort hintedTileId, out bool wasForwarded)
    {
        wasForwarded = false;
        var current = hintedTileId;
        var hops = 0;

        while (_forwardingTable.TryGetValue((current, actorId), out var nextTile) && hops < 16)
        {
            current = nextTile;
            wasForwarded = true;
            hops++;
        }

        if (wasForwarded)
        {
            Interlocked.Increment(ref _totalForwardedDeliveries);
        }

        if (_actors.TryGetValue(actorId, out var entry))
        {
            if (entry.HostTileId != current)
            {
                wasForwarded = true;
                Interlocked.Increment(ref _totalForwardedDeliveries);
            }

            return entry.HostTileId;
        }

        return current;
    }

    internal void ResetForContainer()
    {
        foreach (var entry in _actors.Values)
        {
            entry.MailboxSlot = -1;
        }

        _forwardingTable.Clear();
    }
}
