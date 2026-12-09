using Hermjoll.Network.CacheEngine.Store;
using Hermjoll.Network.CacheEngine.Transport;
using Laeradr.Isa.Model;

namespace Hermjoll.Network.CacheEngine.Cache;

/// <summary>
/// Manages proactive RF = k replication via PushBlock, cryptographically verified StorageReceipts,
/// and anti-entropy repair whenever live replicas drop below target_rf.
/// </summary>
public sealed class ReplicationManager
{
    private readonly FlipPeerNode _localNode;
    private readonly PinSet _pinSet;
    private readonly INetworkClock _clock;
    private readonly Dictionary<ContentHash, Dictionary<NodeId, StorageReceipt>> _receipts = [];
    private readonly Lock _gate = new();

    public ReplicationManager(FlipPeerNode localNode, PinSet pinSet, INetworkClock? clock = null)
    {
        ArgumentNullException.ThrowIfNull(localNode);
        ArgumentNullException.ThrowIfNull(pinSet);
        _localNode = localNode;
        _pinSet = pinSet;
        _clock = clock ?? SystemNetworkClock.Instance;
    }

    public int GetVerifiedReplicaCount(ContentHash hash)
    {
        var now = _clock.NowTicks;
        var count = _localNode.Store.Contains(hash) ? 1 : 0;
        lock (_gate)
        {
            if (_receipts.TryGetValue(hash, out var map))
            {
                foreach (var receipt in map.Values)
                {
                    if (receipt.LeaseExpiryTicks == 0 || receipt.LeaseExpiryTicks > now)
                    {
                        count++;
                    }
                }
            }
        }

        return count;
    }

    public IReadOnlyList<StorageReceipt> GetReceipts(ContentHash hash)
    {
        lock (_gate)
        {
            return _receipts.TryGetValue(hash, out var map) ? [.. map.Values] : [];
        }
    }

    /// <summary>
    /// Verifies and records an inbound StorageReceipt; rejects receipts signed by a wrong peer
    /// or mismatched ContentHash without counting them toward target_rf.
    /// </summary>
    public bool TryRecordVerifiedReceipt(ContentHash expectedHash, NodeId expectedPeerNodeId, StorageReceipt receipt)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        if (!receipt.Verify(expectedHash, expectedPeerNodeId))
        {
            return false;
        }

        var now = _clock.NowTicks;
        if (receipt.LeaseExpiryTicks > 0 && receipt.LeaseExpiryTicks <= now)
        {
            return false;
        }

        if (receipt.ByteSize < HermjollObjectCodec.HeaderSize ||
            receipt.ByteSize > HermjollObjectCodec.MaxEnvelopeSize)
        {
            return false;
        }

        if (_localNode.Store.TryGet(expectedHash, out var localObj) &&
            receipt.ByteSize != (uint)localObj.EnvelopeByteLength)
        {
            return false;
        }

        lock (_gate)
        {
            if (!_receipts.TryGetValue(expectedHash, out var map))
            {
                map = [];
                _receipts[expectedHash] = map;
            }

            map[expectedPeerNodeId] = receipt;
        }

        return true;
    }

    /// <summary>
    /// Replicates a single object to enough distinct candidate peer sessions to reach <paramref name="targetRf"/>
    /// (counting the local copy as 1).
    /// </summary>
    public async Task<int> ReplicateObjectAsync(
        ContentHash hash,
        int targetRf,
        IReadOnlyList<FlipSession> candidateSessions,
        ulong leaseTicks = 60_000,
        Func<FlipSession, ContentHash, int, ReadOnlyMemory<byte>>? pushPaymentTokenProvider = null)
    {
        ArgumentNullException.ThrowIfNull(candidateSessions);
        if (targetRf <= 1 || !_localNode.Store.TryGet(hash, out var obj))
        {
            return GetVerifiedReplicaCount(hash);
        }

        var neededRemote = targetRf - 1;
        var existingPeers = GetActiveRemotePeers(hash);

        for (var i = 0; i < candidateSessions.Count && existingPeers.Count < neededRemote; i++)
        {
            var peer = candidateSessions[i];
            if (existingPeers.Contains(peer.RemoteNodeId))
            {
                continue;
            }

            var paymentToken = pushPaymentTokenProvider is not null
                ? pushPaymentTokenProvider(peer, hash, obj.EnvelopeByteLength)
                : ReadOnlyMemory<byte>.Empty;
            var pushResult = await _localNode.PushBlockAsync(peer, obj, leaseTicks, paymentToken).ConfigureAwait(false);
            if (pushResult.Decision == QuotaDecisionKind.Allow &&
                pushResult.Receipt is not null &&
                TryRecordVerifiedReceipt(hash, peer.RemoteNodeId, pushResult.Receipt))
            {
                existingPeers.Add(peer.RemoteNodeId);
            }
        }

        return GetVerifiedReplicaCount(hash);
    }

    /// <summary>
    /// Audits all active pins with TargetReplicationFactor > 1 against expired leases or departed peers
    /// and pushes missing blocks to replacement peers until target_rf is restored.
    /// </summary>
    public async Task<int> AuditAndRepairAsync(
        IReadOnlyList<FlipSession> livePeerSessions,
        ulong leaseTicks = 60_000,
        Func<FlipSession, ContentHash, int, ReadOnlyMemory<byte>>? pushPaymentTokenProvider = null)
    {
        ArgumentNullException.ThrowIfNull(livePeerSessions);
        var now = _clock.NowTicks;
        var livePeerIds = new HashSet<NodeId>(livePeerSessions.Count);
        for (var i = 0; i < livePeerSessions.Count; i++)
        {
            livePeerIds.Add(livePeerSessions[i].RemoteNodeId);
        }

        // Prune expired receipts or receipts for departed peers.
        lock (_gate)
        {
            foreach (var map in _receipts.Values)
            {
                var toRemove = new List<NodeId>();
                foreach (var (peerId, receipt) in map)
                {
                    if ((receipt.LeaseExpiryTicks > 0 && receipt.LeaseExpiryTicks <= now) || !livePeerIds.Contains(peerId))
                    {
                        toRemove.Add(peerId);
                    }
                }

                for (var i = 0; i < toRemove.Count; i++)
                {
                    map.Remove(toRemove[i]);
                }
            }
        }

        var requiredRfByBlock = new Dictionary<ContentHash, int>();
        var pins = _pinSet.SnapshotPins();
        for (var i = 0; i < pins.Count; i++)
        {
            var pin = pins[i];
            if (pin.TargetReplicationFactor <= 1)
            {
                continue;
            }

            if (pin.Kind == PinKind.EphemeralLease && pin.LeaseExpiryTicks > 0 && now > pin.LeaseExpiryTicks)
            {
                continue;
            }

            var blockHashes = PinSet.CollectReachableHashes(pin.RootHash, pin.Kind, _localNode.Store);
            foreach (var blockHash in blockHashes)
            {
                if (!requiredRfByBlock.TryGetValue(blockHash, out var existingRf) || pin.TargetReplicationFactor > existingRf)
                {
                    requiredRfByBlock[blockHash] = pin.TargetReplicationFactor;
                }
            }
        }

        var repairedBlocks = 0;
        foreach (var (blockHash, targetRf) in requiredRfByBlock)
        {
            var before = GetVerifiedReplicaCount(blockHash);
            if (before < targetRf)
            {
                var after = await ReplicateObjectAsync(blockHash, targetRf, livePeerSessions, leaseTicks, pushPaymentTokenProvider).ConfigureAwait(false);
                if (after > before)
                {
                    repairedBlocks++;
                }
            }
        }

        return repairedBlocks;
    }

    private HashSet<NodeId> GetActiveRemotePeers(ContentHash hash)
    {
        var now = _clock.NowTicks;
        var set = new HashSet<NodeId>();
        lock (_gate)
        {
            if (_receipts.TryGetValue(hash, out var map))
            {
                foreach (var (peerId, receipt) in map)
                {
                    if (receipt.LeaseExpiryTicks == 0 || receipt.LeaseExpiryTicks > now)
                    {
                        set.Add(peerId);
                    }
                }
            }
        }

        return set;
    }
}
