using System.Numerics;
using Laeradr.Isa.Model;

namespace Hermjoll.Network.CacheEngine.Transport;

public readonly record struct DhtPeerRecord(NodeId NodeId, UnderlayEndpoint Endpoint, ulong LastSeenTicks);

public readonly record struct ProviderRecord(NodeId PeerNodeId, UnderlayEndpoint Endpoint, ulong ExpiresAtTicks, uint RttHintMs);

/// <summary>
/// Bounded Kademlia-style XOR-distance routing table over the 256-bit NodeId space
/// (k = 20 peers per bucket, <= 256 buckets, alpha = 3) plus ContentHash provider index.
/// </summary>
public sealed class XorDht
{
    public const int BucketSizeK = 20;
    public const int BucketCount = 256;
    public const int ConcurrencyAlpha = 3;
    public const int DefaultMaxTrackedProviderKeys = 4096;

    private readonly Lock _gate = new();
    private readonly NodeId _localNodeId;
    private readonly int _maxTrackedProviderKeys;
    private readonly List<DhtPeerRecord>[] _buckets = new List<DhtPeerRecord>[BucketCount];
    private readonly Dictionary<ContentHash, (LinkedListNode<ContentHash> LruNode, List<ProviderRecord> Records)> _providers = new();
    private readonly LinkedList<ContentHash> _providerLru = new();

    public XorDht(NodeId localNodeId, int maxTrackedProviderKeys = DefaultMaxTrackedProviderKeys)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxTrackedProviderKeys, 1);
        _localNodeId = localNodeId;
        _maxTrackedProviderKeys = maxTrackedProviderKeys;
        for (var i = 0; i < BucketCount; i++)
        {
            _buckets[i] = [];
        }
    }

    public NodeId LocalNodeId => _localNodeId;

    public int MaxTrackedProviderKeys => _maxTrackedProviderKeys;

    public int TrackedProviderKeyCount
    {
        get
        {
            lock (_gate)
            {
                return _providers.Count;
            }
        }
    }

    public int TotalPeers
    {
        get
        {
            lock (_gate)
            {
                var count = 0;
                for (var i = 0; i < BucketCount; i++)
                {
                    count += _buckets[i].Count;
                }

                return count;
            }
        }
    }

    public static int BucketIndex(NodeId a, NodeId b)
    {
        var x3 = a.Value.Word3 ^ b.Value.Word3;
        if (x3 != 0)
        {
            return 255 - BitOperations.LeadingZeroCount(x3);
        }

        var x2 = a.Value.Word2 ^ b.Value.Word2;
        if (x2 != 0)
        {
            return 191 - BitOperations.LeadingZeroCount(x2);
        }

        var x1 = a.Value.Word1 ^ b.Value.Word1;
        if (x1 != 0)
        {
            return 127 - BitOperations.LeadingZeroCount(x1);
        }

        var x0 = a.Value.Word0 ^ b.Value.Word0;
        if (x0 != 0)
        {
            return 63 - BitOperations.LeadingZeroCount(x0);
        }

        return -1;
    }

    public static int CompareXorDistance(ContentHash target, ContentHash left, ContentHash right)
    {
        var l3 = target.Word3 ^ left.Word3;
        var r3 = target.Word3 ^ right.Word3;
        if (l3 != r3)
        {
            return l3.CompareTo(r3);
        }

        var l2 = target.Word2 ^ left.Word2;
        var r2 = target.Word2 ^ right.Word2;
        if (l2 != r2)
        {
            return l2.CompareTo(r2);
        }

        var l1 = target.Word1 ^ left.Word1;
        var r1 = target.Word1 ^ right.Word1;
        if (l1 != r1)
        {
            return l1.CompareTo(r1);
        }

        var l0 = target.Word0 ^ left.Word0;
        var r0 = target.Word0 ^ right.Word0;
        return l0.CompareTo(r0);
    }

    public bool AddOrUpdatePeer(DhtPeerRecord peer)
    {
        if (peer.NodeId == _localNodeId)
        {
            return false;
        }

        var idx = BucketIndex(_localNodeId, peer.NodeId);
        if (idx < 0)
        {
            return false;
        }

        lock (_gate)
        {
            var bucket = _buckets[idx];
            for (var i = 0; i < bucket.Count; i++)
            {
                if (bucket[i].NodeId == peer.NodeId)
                {
                    bucket.RemoveAt(i);
                    bucket.Add(peer);
                    return true;
                }
            }

            if (bucket.Count >= BucketSizeK)
            {
                // Evict least-recently-seen entry at head of bucket.
                bucket.RemoveAt(0);
            }

            bucket.Add(peer);
            return true;
        }
    }

    public IReadOnlyList<DhtPeerRecord> FindClosestNodes(ContentHash target, int count = BucketSizeK)
    {
        var max = Math.Clamp(count, 1, BucketSizeK);
        var all = new List<DhtPeerRecord>();
        lock (_gate)
        {
            for (var i = 0; i < BucketCount; i++)
            {
                var bucket = _buckets[i];
                if (bucket.Count > 0)
                {
                    all.AddRange(bucket);
                }
            }
        }

        all.Sort((a, b) => CompareXorDistance(target, a.NodeId.Value, b.NodeId.Value));
        if (all.Count > max)
        {
            all.RemoveRange(max, all.Count - max);
        }

        return all;
    }

    public void AnnounceProvider(ContentHash contentHash, ProviderRecord provider, ulong nowTicks)
    {
        if (provider.ExpiresAtTicks <= nowTicks)
        {
            return;
        }

        lock (_gate)
        {
            if (_providers.TryGetValue(contentHash, out var entry))
            {
                _providerLru.Remove(entry.LruNode);
                _providerLru.AddFirst(entry.LruNode);
                entry.Records.RemoveAll(p => p.ExpiresAtTicks <= nowTicks || p.PeerNodeId == provider.PeerNodeId);
                if (entry.Records.Count >= BucketSizeK)
                {
                    entry.Records.RemoveAt(0);
                }

                entry.Records.Add(provider);
                return;
            }

            if (_providers.Count >= _maxTrackedProviderKeys)
            {
                PruneExpiredProvidersLocked(nowTicks);
                while (_providers.Count >= _maxTrackedProviderKeys && _providerLru.Last is { } oldest)
                {
                    _providerLru.RemoveLast();
                    _providers.Remove(oldest.Value);
                }
            }

            var node = new LinkedListNode<ContentHash>(contentHash);
            _providerLru.AddFirst(node);
            _providers[contentHash] = (node, [provider]);
        }
    }

    public IReadOnlyList<ProviderRecord> FindProviders(ContentHash contentHash, ulong nowTicks, int maxResults = BucketSizeK)
    {
        lock (_gate)
        {
            if (!_providers.TryGetValue(contentHash, out var entry))
            {
                return [];
            }

            entry.Records.RemoveAll(p => p.ExpiresAtTicks <= nowTicks);
            if (entry.Records.Count == 0)
            {
                _providerLru.Remove(entry.LruNode);
                _providers.Remove(contentHash);
                return [];
            }

            _providerLru.Remove(entry.LruNode);
            _providerLru.AddFirst(entry.LruNode);

            var count = Math.Min(entry.Records.Count, Math.Max(1, maxResults));
            var result = new ProviderRecord[count];
            for (var i = 0; i < count; i++)
            {
                result[i] = entry.Records[i];
            }

            return result;
        }
    }

    private void PruneExpiredProvidersLocked(ulong nowTicks)
    {
        var current = _providerLru.Last;
        while (current is not null)
        {
            var prev = current.Previous;
            var hash = current.Value;
            if (_providers.TryGetValue(hash, out var entry))
            {
                entry.Records.RemoveAll(p => p.ExpiresAtTicks <= nowTicks);
                if (entry.Records.Count == 0)
                {
                    _providerLru.Remove(current);
                    _providers.Remove(hash);
                }
            }

            current = prev;
        }
    }
}
