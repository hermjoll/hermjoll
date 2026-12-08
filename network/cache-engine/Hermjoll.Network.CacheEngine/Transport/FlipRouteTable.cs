using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using Hermjoll.Network.CacheEngine.Store;

namespace Hermjoll.Network.CacheEngine.Transport;

/// <summary>
/// Cryptographically verified HEREIS proof binding a migratory FlipAddr to a host NodeId and monotonic route_epoch.
/// </summary>
public sealed class HereIsProof
{
    private static ReadOnlySpan<byte> HereIsDomain => "HERMJOLL-FLIP-HEREIS-V1\0"u8;

    public HereIsProof(
        FlipAddr flipAddr,
        NodeId hostNodeId,
        UnderlayEndpoint hostEndpoint,
        ulong routeEpoch,
        ulong nonce,
        SigAlg sigAlg,
        byte[] endpointPublicKey,
        byte[] signature)
    {
        FlipAddr = flipAddr;
        HostNodeId = hostNodeId;
        HostEndpoint = hostEndpoint;
        RouteEpoch = routeEpoch;
        Nonce = nonce;
        SigAlg = sigAlg;
        EndpointPublicKey = endpointPublicKey;
        Signature = signature;
    }

    public FlipAddr FlipAddr { get; }

    public NodeId HostNodeId { get; }

    public UnderlayEndpoint HostEndpoint { get; }

    public ulong RouteEpoch { get; }

    public ulong Nonce { get; }

    public SigAlg SigAlg { get; }

    public ReadOnlyMemory<byte> EndpointPublicKey { get; }

    public ReadOnlyMemory<byte> Signature { get; }

    public static HereIsProof Create(
        SigningKeyPair endpointKey,
        NodeId hostNodeId,
        UnderlayEndpoint hostEndpoint,
        ulong routeEpoch,
        ulong nonce)
    {
        ArgumentNullException.ThrowIfNull(endpointKey);

        var pubKey = endpointKey.GetPublicKeyCopy();
        var flipAddr = FlipAddr.Derive(endpointKey.Algorithm, pubKey);
        var transcript = ComputeTranscript(flipAddr, hostNodeId, routeEpoch, nonce);
        var signature = endpointKey.Sign(transcript);
        return new HereIsProof(flipAddr, hostNodeId, hostEndpoint, routeEpoch, nonce, endpointKey.Algorithm, pubKey, signature);
    }

    public bool Verify(ulong? expectedNonce = null)
    {
        if (expectedNonce.HasValue && Nonce != expectedNonce.Value)
        {
            return false;
        }

        var derived = FlipAddr.Derive(SigAlg, EndpointPublicKey.Span);
        if (derived != FlipAddr)
        {
            return false;
        }

        var transcript = ComputeTranscript(FlipAddr, HostNodeId, RouteEpoch, Nonce);
        return SigningKeyPair.Verify(SigAlg, EndpointPublicKey.Span, transcript, Signature.Span);
    }

    public static byte[] ComputeTranscript(FlipAddr flipAddr, NodeId hostNodeId, ulong routeEpoch, ulong nonce)
    {
        Span<byte> buf = stackalloc byte[FlipAddr.ByteLength + NodeId.ByteLength + 16];
        flipAddr.WriteTo(buf[0..32]);
        hostNodeId.WriteTo(buf[32..64]);
        BinaryPrimitives.WriteUInt64LittleEndian(buf[64..72], routeEpoch);
        BinaryPrimitives.WriteUInt64LittleEndian(buf[72..80], nonce);

        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hasher.AppendData(HereIsDomain);
        hasher.AppendData(buf);
        return hasher.GetHashAndReset();
    }
}

public readonly record struct FlipRouteEntry(
    FlipAddr Addr,
    NodeId HostNodeId,
    UnderlayEndpoint Underlay,
    ulong RouteEpoch,
    byte HopCount,
    ulong ExpiresAtTicks);

/// <summary>
/// Bounded O(1) LRU routing table mapping FlipAddr -> (host_node_id, underlay_addr, route_epoch).
/// Rejects invalid HEREIS signatures and non-monotonic route_epoch updates.
/// </summary>
public sealed class FlipRouteTable
{
    public const int DefaultCapacity = 4096;

    private readonly Lock _gate = new();
    private readonly int _capacity;
    private readonly int _epochHistoryCapacity;
    private readonly Dictionary<FlipAddr, LinkedListNode<FlipRouteEntry>> _map;
    private readonly LinkedList<FlipRouteEntry> _lru = new();
    private readonly Dictionary<FlipAddr, LinkedListNode<(FlipAddr Addr, ulong HighestEpoch)>> _epochMap;
    private readonly LinkedList<(FlipAddr Addr, ulong HighestEpoch)> _epochLru = new();

    public FlipRouteTable(int capacity = DefaultCapacity)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        _capacity = capacity;
        _epochHistoryCapacity = Math.Max(capacity * 4, 256);
        _map = new Dictionary<FlipAddr, LinkedListNode<FlipRouteEntry>>(Math.Min(capacity, 256));
        _epochMap = new Dictionary<FlipAddr, LinkedListNode<(FlipAddr Addr, ulong HighestEpoch)>>(Math.Min(_epochHistoryCapacity, 256));
    }

    public int Capacity => _capacity;

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _map.Count;
            }
        }
    }

    public bool TryLookup(FlipAddr addr, ulong nowTicks, out FlipRouteEntry entry)
    {
        lock (_gate)
        {
            if (_map.TryGetValue(addr, out var node))
            {
                if (node.Value.ExpiresAtTicks > 0 && nowTicks > node.Value.ExpiresAtTicks)
                {
                    _lru.Remove(node);
                    _map.Remove(addr);
                    entry = default;
                    return false;
                }

                _lru.Remove(node);
                _lru.AddFirst(node);
                entry = node.Value;
                return true;
            }

            entry = default;
            return false;
        }
    }

    public bool TryApplyHereIs(
        HereIsProof proof,
        byte hopCount,
        ulong expiresAtTicks,
        ulong? expectedNonce = null)
    {
        ArgumentNullException.ThrowIfNull(proof);

        if (!proof.Verify(expectedNonce))
        {
            return false;
        }

        lock (_gate)
        {
            if (_epochMap.TryGetValue(proof.FlipAddr, out var epochNode) &&
                proof.RouteEpoch <= epochNode.Value.HighestEpoch)
            {
                return false;
            }

            if (_map.TryGetValue(proof.FlipAddr, out var existing))
            {
                if (proof.RouteEpoch <= existing.Value.RouteEpoch)
                {
                    return false;
                }

                var updated = new FlipRouteEntry(
                    proof.FlipAddr,
                    proof.HostNodeId,
                    proof.HostEndpoint,
                    proof.RouteEpoch,
                    hopCount,
                    expiresAtTicks);
                existing.Value = updated;
                _lru.Remove(existing);
                _lru.AddFirst(existing);
                RecordHighestEpochLocked(proof.FlipAddr, proof.RouteEpoch);
                return true;
            }

            var entry = new FlipRouteEntry(
                proof.FlipAddr,
                proof.HostNodeId,
                proof.HostEndpoint,
                proof.RouteEpoch,
                hopCount,
                expiresAtTicks);

            if (_map.Count >= _capacity && _lru.Last is { } oldest)
            {
                _lru.RemoveLast();
                _map.Remove(oldest.Value.Addr);
            }

            var newNode = new LinkedListNode<FlipRouteEntry>(entry);
            _lru.AddFirst(newNode);
            _map[proof.FlipAddr] = newNode;
            RecordHighestEpochLocked(proof.FlipAddr, proof.RouteEpoch);
            return true;
        }
    }

    public bool Invalidate(FlipAddr addr)
    {
        lock (_gate)
        {
            if (_map.TryGetValue(addr, out var node))
            {
                RecordHighestEpochLocked(addr, node.Value.RouteEpoch);
                _lru.Remove(node);
                _map.Remove(addr);
                return true;
            }

            return false;
        }
    }

    private void RecordHighestEpochLocked(FlipAddr addr, ulong epoch)
    {
        if (_epochMap.TryGetValue(addr, out var existing))
        {
            var highest = Math.Max(existing.Value.HighestEpoch, epoch);
            existing.Value = (addr, highest);
            _epochLru.Remove(existing);
            _epochLru.AddFirst(existing);
            return;
        }

        if (_epochMap.Count >= _epochHistoryCapacity && _epochLru.Last is { } oldest)
        {
            _epochLru.RemoveLast();
            _epochMap.Remove(oldest.Value.Addr);
        }

        var node = new LinkedListNode<(FlipAddr Addr, ulong HighestEpoch)>((addr, epoch));
        _epochLru.AddFirst(node);
        _epochMap[addr] = node;
    }
}
