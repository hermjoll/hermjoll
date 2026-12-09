using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Numerics;
using System.Text;
using Hermjoll.Network.CacheEngine.Cache;
using Hermjoll.Network.CacheEngine.Store;
using Laeradr.Isa.Model;

namespace Hermjoll.Network.CacheEngine.Transport;

/// <summary>
/// Delivered remote Laeradr actor message with strict per-sender causal ordering.
/// </summary>
public sealed record ActorMessage(
    FlipAddr Destination,
    FlipAddr Source,
    ulong CausalSeq,
    ulong ReplyToken,
    ReadOnlyMemory<byte> Payload);

/// <summary>
/// Result of a PushBlock request to a remote peer.
/// </summary>
public sealed record PushBlockResult(
    QuotaDecisionKind Decision,
    StorageReceipt? Receipt);

/// <summary>
/// Configuration for a FLIP peer node.
/// </summary>
public sealed record FlipPeerConfig(
    SuiteId DefaultSuite = SuiteId.HybridX25519MlKem768ChaCha20,
    bool AllowClassicalSuite = false,
    bool RequireHandshakeCookie = false,
    int RouteTableCapacity = FlipRouteTable.DefaultCapacity,
    int MaxConcurrentTransfers = 32,
    ulong DefaultRouteTtlTicks = 60_000,
    ulong DefaultProviderTtlTicks = 300_000,
    uint DefaultActorCredits = 64);

/// <summary>
/// Full FLIP peer node integrating 1-RTT hybrid PQ X25519+ML-KEM-768 sessions,
/// stateless anti-amplification cookies, 256-packet anti-replay windows,
/// LAN LOCATE/HEREIS + WAN XOR-DHT discovery, single-u64 SACK block transfer,
/// quota-gated PushBlock with signed StorageReceipts, SignedRoot sync, and
/// causal ActorSend with transparent migration re-routing.
/// </summary>
public sealed class FlipPeerNode : IDisposable
{
    public const int MaxPaymentTokenBytes = 8192;

    private const ushort FlagResponse = 1 << 0;
    private const int HandshakeFragHeaderSize = 13; // msgId(8) + fragIdx(2) + fragCount(2) + fragCookieLen(1)
    private const int BlockFragHeaderSize = 16;     // transferId(8) + fragIdx(2) + fragCount(2) + totalBytes(4)
    private const long StaleFragmentTimeoutMs = 10_000;

    private sealed class LocalActorState
    {
        public required SigningKeyPair EndpointKey { get; init; }

        public required FlipAddr FlipAddr { get; init; }

        public required ulong RouteEpoch { get; set; }

        public required Action<ActorMessage> Handler { get; init; }

        public Dictionary<FlipAddr, CausalReceiveTracker> CausalReceivers { get; } = [];
    }

    private sealed class CausalReceiveTracker
    {
        public ulong NextExpectedSeq = 1;
        public SortedDictionary<ulong, ActorMessage> OutOfOrderBuffer { get; } = [];
    }

    private sealed record MigratedActorHint(NodeId? NewHostNodeId, ulong NewRouteEpoch);

    private sealed class PendingHandshakeFragments
    {
        public required ushort FragCount { get; init; }

        public required byte[]?[] Parts { get; init; }

        public required long CreatedAtMs { get; init; }

        public int ReceivedCount;
    }

    private sealed class OutboundBlockTransfer
    {
        public required ulong TransferId { get; init; }

        public required ContentHash Hash { get; init; }

        public required FlipSession Session { get; init; }

        public required BlockReassembler Reassembler { get; init; }

        public required int MaxFragPayload { get; init; }

        public required TaskCompletionSource<HermjollObject?> Completion { get; init; }

        public ReadOnlyMemory<byte> PaymentToken { get; init; }

        public long LastActivityMs;
        public int Retries;
    }

    private sealed class InboundPushTransfer
    {
        public required ulong TransferId { get; init; }

        public required ContentHash Hash { get; init; }

        public required NodeId PeerNodeId { get; init; }

        public required int DeclaredTotalBytes { get; init; }

        public required ulong RequestedLeaseTicks { get; init; }

        public required BlockReassembler Reassembler { get; init; }

        public ReadOnlyMemory<byte> PaymentToken { get; init; }

        public long LastActivityMs;
    }

    private sealed class EarlyPushFragmentBuffer
    {
        public required long CreatedAtMs { get; init; }

        public required List<BlockFragment> Fragments { get; init; }
    }

    private sealed class LocateActorWaiter
    {
        public required FlipAddr Target { get; init; }

        public required TaskCompletionSource<HereIsProof> Completion { get; init; }

        public required long CreatedAtMs { get; init; }
    }

    private sealed class OutboundActorMessage
    {
        public required FlipAddr Destination { get; init; }

        public required FlipAddr Source { get; init; }

        public required ulong CausalSeq { get; init; }

        public required ulong ReplyToken { get; init; }

        public required byte[] Payload { get; init; }

        public required TaskCompletionSource<bool> Completion { get; init; }

        public long LastSentMs;
        public int Retries;
    }

    private readonly IFlipUnderlay _underlay;
    private readonly SigningKeyPair _identity;
    private readonly IContentStore _store;
    private readonly INetworkClock _clock;
    private readonly INetworkRng _rng;
    private readonly FlipPeerConfig _config;
    private readonly HandshakeCookieService _cookieService;
    private readonly IStorageQuotaPolicy _quotaPolicy;
    private readonly SignedRootTable _signedRoots;
    private readonly Lock _quotaCommitGate = new();
    private readonly Lock _gate = new();

    private readonly Dictionary<ulong, FlipSession> _sessionsByLocalId = [];
    private readonly Dictionary<NodeId, FlipSession> _sessionsByNodeId = [];
    private readonly Dictionary<UnderlayEndpoint, FlipSession> _sessionsByEndpoint = [];
    private readonly Dictionary<ulong, PendingInitiatorHandshake> _pendingHandshakes = [];
    private readonly Dictionary<ulong, TaskCompletionSource<FlipSession>> _handshakeWaiters = [];
    private readonly Dictionary<(UnderlayEndpoint Source, ulong MsgId), PendingHandshakeFragments> _handshakeFrags = [];

    private readonly Dictionary<FlipAddr, LocalActorState> _localActors = [];
    private readonly Dictionary<FlipAddr, MigratedActorHint> _migratedActors = [];
    private readonly Dictionary<(FlipAddr Src, FlipAddr Dst), ulong> _outboundActorSeq = [];
    private readonly Dictionary<(FlipAddr Src, FlipAddr Dst, ulong CausalSeq), OutboundActorMessage> _inFlightActorMsgs = [];

    private readonly Dictionary<ulong, OutboundBlockTransfer> _outboundBlockTransfers = [];
    private readonly Dictionary<(ulong LocalSessionId, ulong TransferId), InboundPushTransfer> _inboundPushTransfers = [];
    private readonly Dictionary<NodeId, long> _inFlightPushBytesByPeer = [];
    private readonly Dictionary<(ulong LocalSessionId, ulong TransferId), (ContentHash Hash, long AdmittedAtMs)> _admittedFetchLeases = [];
    private readonly Dictionary<(ulong SessionId, ulong TransferId), EarlyPushFragmentBuffer> _earlyPushFragments = [];
    private readonly Dictionary<ulong, TaskCompletionSource<PushBlockResult>> _pushWaiters = [];
    private readonly Dictionary<ulong, TaskCompletionSource<uint>> _haveWaiters = [];
    private readonly Dictionary<ulong, TaskCompletionSource<IReadOnlyList<HermjollObject>>> _signedRootWaiters = [];
    private readonly Dictionary<ulong, TaskCompletionSource<IReadOnlyList<DhtPeerRecord>>> _findNodeWaiters = [];
    private readonly Dictionary<ulong, TaskCompletionSource<IReadOnlyList<ProviderRecord>>> _findProvidersWaiters = [];
    private readonly Dictionary<ulong, LocateActorWaiter> _locateActorWaiters = [];
    private readonly Dictionary<ulong, List<ProviderRecord>> _locateContentResults = [];
    private readonly Dictionary<ulong, TaskCompletionSource<long>> _pingWaiters = [];

    private long _droppedReplayPackets;
    private long _droppedAuthPackets;
    private long _rejectedHereIsCount;
    private long _handshakeCookiesSent;
    private long _hashMismatchSacksSent;
    private long _hashMismatchSacksReceived;
    private long _outboundGetBlockCount;
    private long _idCounter = 1;
    private bool _disposed;

    public FlipPeerNode(
        IFlipUnderlay underlay,
        SigningKeyPair identity,
        IContentStore store,
        INetworkClock? clock = null,
        INetworkRng? rng = null,
        FlipPeerConfig? config = null,
        IStorageQuotaPolicy? quotaPolicy = null,
        SignedRootTable? signedRoots = null)
    {
        ArgumentNullException.ThrowIfNull(underlay);
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(store);

        _underlay = underlay;
        _identity = identity;
        _store = store;
        _clock = clock ?? SystemNetworkClock.Instance;
        _rng = rng ?? CryptoNetworkRng.Instance;
        _config = config ?? new FlipPeerConfig();
        _cookieService = new HandshakeCookieService(_rng);
        _quotaPolicy = quotaPolicy ?? new DefaultStorageQuotaPolicy(clock: _clock);
        _signedRoots = signedRoots ?? new SignedRootTable();

        NodeId = NodeId.Derive(identity.Algorithm, identity.PublicKey.Span);
        RouteTable = new FlipRouteTable(_config.RouteTableCapacity);
        Dht = new XorDht(NodeId);

        _underlay.DatagramReceived += OnDatagramReceived;
    }

    public NodeId NodeId { get; }

    public UnderlayEndpoint LocalEndpoint => _underlay.LocalEndpoint;

    public IFlipUnderlay Underlay => _underlay;

    public IContentStore Store => _store;

    public FlipRouteTable RouteTable { get; }

    public XorDht Dht { get; }

    public SignedRootTable SignedRoots => _signedRoots;

    public IStorageQuotaPolicy QuotaPolicy => _quotaPolicy;

    public long DroppedReplayPackets => Interlocked.Read(ref _droppedReplayPackets);

    public long DroppedAuthPackets => Interlocked.Read(ref _droppedAuthPackets);

    public long RejectedHereIsCount => Interlocked.Read(ref _rejectedHereIsCount);

    public long HandshakeCookiesSent => Interlocked.Read(ref _handshakeCookiesSent);

    public long HashMismatchSacksSent => Interlocked.Read(ref _hashMismatchSacksSent);

    public long HashMismatchSacksReceived => Interlocked.Read(ref _hashMismatchSacksReceived);

    public long OutboundGetBlockCount => Interlocked.Read(ref _outboundGetBlockCount);

    public int PendingHandshakeFragmentCount
    {
        get
        {
            lock (_gate)
            {
                return _handshakeFrags.Count;
            }
        }
    }

    public int InboundPushTransferCount
    {
        get
        {
            lock (_gate)
            {
                return _inboundPushTransfers.Count;
            }
        }
    }

    public int ActiveSessionCount
    {
        get
        {
            lock (_gate)
            {
                return _sessionsByLocalId.Count;
            }
        }
    }

    public bool TryGetSession(NodeId peerNodeId, out FlipSession? session)
    {
        lock (_gate)
        {
            return _sessionsByNodeId.TryGetValue(peerNodeId, out session);
        }
    }

    public IReadOnlyList<FlipSession> SnapshotActiveSessions()
    {
        lock (_gate)
        {
            return [.. _sessionsByLocalId.Values];
        }
    }

    public FlipAddr RegisterActor(
        SigningKeyPair endpointKey,
        ulong routeEpoch,
        Action<ActorMessage> onDeliver,
        IReadOnlyDictionary<FlipAddr, ulong>? initialCausalNextSeqs = null)
    {
        ArgumentNullException.ThrowIfNull(endpointKey);
        ArgumentNullException.ThrowIfNull(onDeliver);

        var addr = FlipAddr.Derive(endpointKey.Algorithm, endpointKey.PublicKey.Span);
        var state = new LocalActorState
        {
            EndpointKey = endpointKey,
            FlipAddr = addr,
            RouteEpoch = routeEpoch,
            Handler = onDeliver,
        };
        if (initialCausalNextSeqs is not null)
        {
            foreach (var (senderAddr, nextSeq) in initialCausalNextSeqs)
            {
                state.CausalReceivers[senderAddr] = new CausalReceiveTracker { NextExpectedSeq = Math.Max(1UL, nextSeq) };
            }
        }

        lock (_gate)
        {
            _migratedActors.Remove(addr);
            _localActors[addr] = state;
        }

        return addr;
    }

    public IReadOnlyDictionary<FlipAddr, ulong> UnregisterActor(FlipAddr addr, NodeId? migratedToHost = null, ulong newRouteEpoch = 0)
    {
        var watermarks = new Dictionary<FlipAddr, ulong>();
        lock (_gate)
        {
            if (_localActors.Remove(addr, out var existing))
            {
                foreach (var (senderAddr, tracker) in existing.CausalReceivers)
                {
                    watermarks[senderAddr] = tracker.NextExpectedSeq;
                }
            }

            _migratedActors[addr] = new MigratedActorHint(migratedToHost, newRouteEpoch);
        }

        return watermarks;
    }

    public Task<FlipSession> ConnectAsync(
        UnderlayEndpoint remoteEndpoint,
        SuiteId? suiteOverride = null,
        NodeId? expectedResponderNodeId = null)
    {
        var nowTicks = _clock.NowTicks;
        lock (_gate)
        {
            if (_sessionsByEndpoint.TryGetValue(remoteEndpoint, out var existing))
            {
                if (!existing.NeedsRekey(nowTicks) &&
                    (!expectedResponderNodeId.HasValue || existing.RemoteNodeId == expectedResponderNodeId.Value))
                {
                    return Task.FromResult(existing);
                }

                if (existing.NeedsRekey(nowTicks))
                {
                    _sessionsByEndpoint.Remove(remoteEndpoint);
                }
            }
        }

        var suite = suiteOverride ?? _config.DefaultSuite;
        var initSessionId = NextSessionId();
        var (initPayload, state) = FlipHandshake.CreateInitiatorHello(
            _identity,
            NodeId,
            suite,
            initSessionId,
            remoteEndpoint,
            nowTicks,
            allowClassicalSuite: _config.AllowClassicalSuite,
            expectedResponderNodeId: expectedResponderNodeId);

        var tcs = new TaskCompletionSource<FlipSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            _pendingHandshakes[initSessionId] = state;
            _handshakeWaiters[initSessionId] = tcs;
        }

        SendHandshakePayload(remoteEndpoint, PacketKind.HandshakeInit, initSessionId, initPayload);
        return tcs.Task;
    }

    public Task<long> PingAsync(FlipSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        var pingId = NextId();
        var tcs = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            _pingWaiters[pingId] = tcs;
        }

        var payload = new byte[16];
        BinaryPrimitives.WriteUInt64LittleEndian(payload.AsSpan(0, 8), pingId);
        BinaryPrimitives.WriteInt64LittleEndian(payload.AsSpan(8, 8), _clock.NowMilliseconds);
        SendSessionFrames(session, [new InnerFrame(InnerFrameType.PingPong, 0, payload)]);
        return tcs.Task;
    }

    public Task<uint> HaveQueryAsync(FlipSession session, ReadOnlySpan<ContentHash> hashes)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (hashes.Length == 0 || hashes.Length > 32)
        {
            throw new ArgumentOutOfRangeException(nameof(hashes), "HaveQuery supports 1..32 hashes.");
        }

        var queryId = NextId();
        var tcs = new TaskCompletionSource<uint>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            _haveWaiters[queryId] = tcs;
        }

        var payload = new byte[9 + (hashes.Length * ContentHash.ByteLength)];
        BinaryPrimitives.WriteUInt64LittleEndian(payload.AsSpan(0, 8), queryId);
        payload[8] = (byte)hashes.Length;
        for (var i = 0; i < hashes.Length; i++)
        {
            hashes[i].WriteTo(payload.AsSpan(9 + (i * ContentHash.ByteLength), ContentHash.ByteLength));
        }

        SendSessionFrames(session, [new InnerFrame(InnerFrameType.HaveQuery, 0, payload)]);
        return tcs.Task;
    }

    public Task<HermjollObject?> GetBlockAsync(
        FlipSession session,
        ContentHash hash,
        ulong initialFragMask = 0,
        ReadOnlyMemory<byte> paymentToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (paymentToken.Length > MaxPaymentTokenBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(paymentToken), $"Payment token exceeds maximum wire length ({MaxPaymentTokenBytes} bytes).");
        }

        var transferId = NextId();
        var maxFragPayload = ComputeMaxBlockFragmentPayload();
        var reassembler = new BlockReassembler(transferId, hash, maxFragPayload);
        var tcs = new TaskCompletionSource<HermjollObject?>(TaskCreationOptions.RunContinuationsAsynchronously);

        var transfer = new OutboundBlockTransfer
        {
            TransferId = transferId,
            Hash = hash,
            Session = session,
            Reassembler = reassembler,
            MaxFragPayload = maxFragPayload,
            Completion = tcs,
            PaymentToken = paymentToken.IsEmpty ? ReadOnlyMemory<byte>.Empty : paymentToken.ToArray(),
            LastActivityMs = _clock.NowMilliseconds,
        };

        lock (_gate)
        {
            if (_outboundBlockTransfers.Count >= _config.MaxConcurrentTransfers)
            {
                tcs.TrySetResult(null);
                return tcs.Task;
            }

            _outboundBlockTransfers[transferId] = transfer;
            Interlocked.Increment(ref _outboundGetBlockCount);
        }

        try
        {
            SendGetBlockFrame(session, transferId, hash, (ushort)maxFragPayload, initialFragMask, transfer.PaymentToken.Span);
        }
        catch
        {
            lock (_gate)
            {
                _outboundBlockTransfers.Remove(transferId);
            }

            throw;
        }

        return tcs.Task;
    }

    public Task<PushBlockResult> PushBlockAsync(
        FlipSession session,
        HermjollObject obj,
        ulong requestedLeaseTicks = 60_000,
        ReadOnlyMemory<byte> paymentToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(obj);
        if (paymentToken.Length > MaxPaymentTokenBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(paymentToken), $"Payment token exceeds maximum wire length ({MaxPaymentTokenBytes} bytes).");
        }

        var transferId = NextId();
        var maxFragPayload = ComputeMaxBlockFragmentPayload();
        var tcs = new TaskCompletionSource<PushBlockResult>(TaskCreationOptions.RunContinuationsAsynchronously);

        lock (_gate)
        {
            _pushWaiters[transferId] = tcs;
        }

        // Send PushBlock offer (+ optional trailing payment token) + immediately follow with fragments.
        var baseLen = 8 + ContentHash.ByteLength + 1 + 4 + 8 + 2;
        var offer = new byte[paymentToken.IsEmpty ? baseLen : baseLen + 2 + paymentToken.Length];
        BinaryPrimitives.WriteUInt64LittleEndian(offer.AsSpan(0, 8), transferId);
        obj.Hash.WriteTo(offer.AsSpan(8, ContentHash.ByteLength));
        offer[40] = (byte)obj.Header.Kind;
        BinaryPrimitives.WriteUInt32LittleEndian(offer.AsSpan(41, 4), (uint)obj.EnvelopeByteLength);
        BinaryPrimitives.WriteUInt64LittleEndian(offer.AsSpan(45, 8), requestedLeaseTicks);
        BinaryPrimitives.WriteUInt16LittleEndian(offer.AsSpan(53, 2), (ushort)maxFragPayload);
        if (!paymentToken.IsEmpty)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(offer.AsSpan(55, 2), (ushort)paymentToken.Length);
            paymentToken.Span.CopyTo(offer.AsSpan(57));
        }

        try
        {
            SendSessionFrames(session, [new InnerFrame(InnerFrameType.PushBlock, 0, offer)]);

            var frags = BlockFragmenter.Fragment(transferId, obj.RawEnvelope, maxFragPayload);
            for (var i = 0; i < frags.Length; i++)
            {
                SendSessionFrames(session, [BuildBlockFragFrame(frags[i])]);
            }
        }
        catch
        {
            lock (_gate)
            {
                _pushWaiters.Remove(transferId);
            }

            throw;
        }

        return tcs.Task;
    }

    public Task<IReadOnlyList<HermjollObject>> GetSignedRootsAsync(
        FlipSession session,
        ulong signerIdHint,
        uint namespaceTag,
        ulong minSeqEpoch = 0)
    {
        ArgumentNullException.ThrowIfNull(session);
        var reqId = NextId();
        var tcs = new TaskCompletionSource<IReadOnlyList<HermjollObject>>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            _signedRootWaiters[reqId] = tcs;
        }

        var payload = new byte[28];
        BinaryPrimitives.WriteUInt64LittleEndian(payload.AsSpan(0, 8), reqId);
        BinaryPrimitives.WriteUInt64LittleEndian(payload.AsSpan(8, 8), signerIdHint);
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(16, 4), namespaceTag);
        BinaryPrimitives.WriteUInt64LittleEndian(payload.AsSpan(20, 8), minSeqEpoch);

        SendSessionFrames(session, [new InnerFrame(InnerFrameType.SignedRootExchange, 0, payload)]);
        return tcs.Task;
    }

    public void AnnounceProvider(FlipSession dhtPeerSession, ContentHash contentHash, ulong ttlTicks = 300_000)
    {
        ArgumentNullException.ThrowIfNull(dhtPeerSession);
        var epBytes = Encoding.UTF8.GetBytes(LocalEndpoint.Address);
        var payload = new byte[1 + 8 + ContentHash.ByteLength + 8 + 4 + 1 + 2 + epBytes.Length];
        var offset = 0;
        payload[offset++] = (byte)DhtRpcKind.AnnounceProvider;
        BinaryPrimitives.WriteUInt64LittleEndian(payload.AsSpan(offset, 8), NextId());
        offset += 8;
        contentHash.WriteTo(payload.AsSpan(offset, ContentHash.ByteLength));
        offset += ContentHash.ByteLength;
        BinaryPrimitives.WriteUInt64LittleEndian(payload.AsSpan(offset, 8), ttlTicks);
        offset += 8;
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(offset, 4), LocalEndpoint.Port);
        offset += 4;
        payload[offset++] = LocalEndpoint.IsL2 ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(offset, 2), (ushort)epBytes.Length);
        offset += 2;
        epBytes.CopyTo(payload.AsSpan(offset));

        SendSessionFrames(dhtPeerSession, [new InnerFrame(InnerFrameType.DhtRpc, 0, payload)]);
    }

    public Task<IReadOnlyList<ProviderRecord>> FindProvidersAsync(FlipSession dhtPeerSession, ContentHash contentHash)
    {
        ArgumentNullException.ThrowIfNull(dhtPeerSession);
        var reqId = NextId();
        var tcs = new TaskCompletionSource<IReadOnlyList<ProviderRecord>>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            _findProvidersWaiters[reqId] = tcs;
        }

        var payload = new byte[1 + 8 + ContentHash.ByteLength];
        payload[0] = (byte)DhtRpcKind.FindProviders;
        BinaryPrimitives.WriteUInt64LittleEndian(payload.AsSpan(1, 8), reqId);
        contentHash.WriteTo(payload.AsSpan(9, ContentHash.ByteLength));
        SendSessionFrames(dhtPeerSession, [new InnerFrame(InnerFrameType.DhtRpc, 0, payload)]);
        return tcs.Task;
    }

    public Task<IReadOnlyList<DhtPeerRecord>> FindNodesAsync(FlipSession dhtPeerSession, ContentHash target)
    {
        ArgumentNullException.ThrowIfNull(dhtPeerSession);
        var reqId = NextId();
        var tcs = new TaskCompletionSource<IReadOnlyList<DhtPeerRecord>>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            _findNodeWaiters[reqId] = tcs;
        }

        var payload = new byte[1 + 8 + ContentHash.ByteLength];
        payload[0] = (byte)DhtRpcKind.FindNode;
        BinaryPrimitives.WriteUInt64LittleEndian(payload.AsSpan(1, 8), reqId);
        target.WriteTo(payload.AsSpan(9, ContentHash.ByteLength));
        SendSessionFrames(dhtPeerSession, [new InnerFrame(InnerFrameType.DhtRpc, 0, payload)]);
        return tcs.Task;
    }

    public Task<HereIsProof> LocateActorAsync(FlipAddr targetActor, UnderlayEndpoint? unicastHint = null)
    {
        var nonce = NextId();
        var tcs = new TaskCompletionSource<HereIsProof>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            _locateActorWaiters[nonce] = new LocateActorWaiter
            {
                Target = targetActor,
                Completion = tcs,
                CreatedAtMs = _clock.NowMilliseconds,
            };
        }

        var payload = BuildLocatePayload(LocateTargetKind.FlipAddr, targetActor.Value, nonce);
        var datagram = FlipWireCodec.EncodePlainPacket(
            PacketKind.Locate,
            LocalEndpoint.IsL2 ? FlipPacketFlags.UnderlayL2 : FlipPacketFlags.None,
            hopLimit: 1,
            sessionId: 0,
            packetSeq: 0,
            NodeId,
            payload);

        if (unicastHint.HasValue)
        {
            _underlay.Send(unicastHint.Value, datagram);
        }
        else
        {
            _underlay.Broadcast(datagram);
        }

        return tcs.Task;
    }

    public ulong BroadcastLocateContent(ContentHash hash)
    {
        var nonce = NextId();
        lock (_gate)
        {
            _locateContentResults[nonce] = [];
        }

        var payload = BuildLocatePayload(LocateTargetKind.ContentHash, hash, nonce);
        var datagram = FlipWireCodec.EncodePlainPacket(
            PacketKind.Locate,
            LocalEndpoint.IsL2 ? FlipPacketFlags.UnderlayL2 : FlipPacketFlags.None,
            hopLimit: 1,
            sessionId: 0,
            packetSeq: 0,
            NodeId,
            payload);
        _underlay.Broadcast(datagram);
        return nonce;
    }

    public IReadOnlyList<ProviderRecord> GetLocatedContentProviders(ulong locateNonce)
    {
        lock (_gate)
        {
            return _locateContentResults.TryGetValue(locateNonce, out var list) ? [.. list] : [];
        }
    }

    public Task<bool> SendActorMessageAsync(
        FlipAddr destination,
        FlipAddr source,
        ReadOnlyMemory<byte> payload,
        ulong replyToken = 0)
    {
        ulong causalSeq;
        OutboundActorMessage msg;
        lock (_gate)
        {
            var key = (source, destination);
            causalSeq = _outboundActorSeq.TryGetValue(key, out var last) ? last + 1 : 1;
            _outboundActorSeq[key] = causalSeq;

            msg = new OutboundActorMessage
            {
                Destination = destination,
                Source = source,
                CausalSeq = causalSeq,
                ReplyToken = replyToken,
                Payload = payload.ToArray(),
                Completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously),
                LastSentMs = _clock.NowMilliseconds,
            };
            _inFlightActorMsgs[(source, destination, causalSeq)] = msg;
        }

        DispatchActorMessage(msg);
        return msg.Completion.Task;
    }

    /// <summary>
    /// Drives deterministic RTO retransmissions for SACK block transfers and in-flight causal ActorSend messages,
    /// expires stale pre-auth/inbound fragment buffers, and triggers session rekeying when due.
    /// </summary>
    public void Tick()
    {
        var nowMs = _clock.NowMilliseconds;
        var nowTicks = _clock.NowTicks;
        List<OutboundBlockTransfer> retryBlocks = [];
        List<OutboundBlockTransfer> expiredBlocks = [];
        List<OutboundActorMessage> retryActors = [];
        List<OutboundActorMessage> expiredActors = [];
        List<FlipSession> sessionsNeedingRekey = [];

        lock (_gate)
        {
            ExpireStaleBuffersLocked(nowMs);

            foreach (var session in _sessionsByLocalId.Values)
            {
                if (session.NeedsRekey(nowTicks))
                {
                    sessionsNeedingRekey.Add(session);
                }
            }

            foreach (var transfer in _outboundBlockTransfers.Values)
            {
                var rto = (long)transfer.Session.Congestion.RtoMs;
                if (nowMs - transfer.LastActivityMs >= rto)
                {
                    transfer.Retries++;
                    transfer.LastActivityMs = nowMs;
                    if (transfer.Retries > 24)
                    {
                        expiredBlocks.Add(transfer);
                    }
                    else
                    {
                        retryBlocks.Add(transfer);
                    }
                }
            }

            for (var i = 0; i < expiredBlocks.Count; i++)
            {
                _outboundBlockTransfers.Remove(expiredBlocks[i].TransferId);
            }

            foreach (var msg in _inFlightActorMsgs.Values)
            {
                if (nowMs - msg.LastSentMs >= 50)
                {
                    msg.Retries++;
                    msg.LastSentMs = nowMs;
                    if (msg.Retries > 24)
                    {
                        expiredActors.Add(msg);
                    }
                    else
                    {
                        retryActors.Add(msg);
                    }
                }
            }

            for (var i = 0; i < expiredActors.Count; i++)
            {
                var m = expiredActors[i];
                _inFlightActorMsgs.Remove((m.Source, m.Destination, m.CausalSeq));
            }
        }

        for (var i = 0; i < sessionsNeedingRekey.Count; i++)
        {
            TryInitiateRekey(sessionsNeedingRekey[i]);
        }

        for (var i = 0; i < expiredBlocks.Count; i++)
        {
            expiredBlocks[i].Session.Congestion.OnLossOrTimeout();
            expiredBlocks[i].Completion.TrySetResult(null);
        }

        foreach (var transfer in retryBlocks)
        {
            transfer.Session.Congestion.OnLossOrTimeout();
            // Re-request only missing fragments via single-u64 initial_frag_mask!
            SendGetBlockFrame(
                transfer.Session,
                transfer.TransferId,
                transfer.Hash,
                (ushort)transfer.MaxFragPayload,
                transfer.Reassembler.ReceivedMask,
                transfer.PaymentToken.Span);
        }

        for (var i = 0; i < expiredActors.Count; i++)
        {
            expiredActors[i].Completion.TrySetResult(false);
        }

        foreach (var msg in retryActors)
        {
            DispatchActorMessage(msg);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _underlay.DatagramReceived -= OnDatagramReceived;
    }

    private void OnDatagramReceived(object? sender, DatagramReceivedEventArgs e)
    {
        var source = e.Source;
        var datagram = e.Datagram;
        if (_disposed)
        {
            return;
        }

        if (!FlipWireCodec.TryDecodeHeader(datagram.Span, out var header))
        {
            return;
        }

        if (header.HopLimit == 0)
        {
            return;
        }

        switch (header.Kind)
        {
            case PacketKind.HandshakeInit:
                HandleHandshakeDatagram(source, header, datagram.Slice(FlipWireHeader.ByteLength, header.PayloadLength), isInit: true);
                break;
            case PacketKind.HandshakeResp:
                HandleHandshakeDatagram(source, header, datagram.Slice(FlipWireHeader.ByteLength, header.PayloadLength), isInit: false);
                break;
            case PacketKind.HandshakeCookie:
                HandleHandshakeCookie(source, header, datagram.Slice(FlipWireHeader.ByteLength, header.PayloadLength));
                break;
            case PacketKind.SessionData:
                HandleSessionData(source, header, datagram);
                break;
            case PacketKind.Locate:
                HandleLocate(source, datagram.Slice(FlipWireHeader.ByteLength, header.PayloadLength));
                break;
            case PacketKind.HereIs:
                HandleHereIs(datagram.Slice(FlipWireHeader.ByteLength, header.PayloadLength));
                break;
            case PacketKind.SessionClose:
                HandleSessionClose(source, header, datagram);
                break;
        }
    }

    private void SendHandshakePayload(UnderlayEndpoint destination, PacketKind kind, ulong msgSessionId, byte[] fullPayload)
    {
        var maxPayload = Math.Max(256, _underlay.ActiveMtu - FlipWireHeader.ByteLength);
        var baseFlags = LocalEndpoint.IsL2 ? FlipPacketFlags.UnderlayL2 : FlipPacketFlags.None;

        if (fullPayload.Length <= maxPayload)
        {
            var pkt = FlipWireCodec.EncodePlainPacket(kind, baseFlags, hopLimit: 8, sessionId: msgSessionId, packetSeq: 0, NodeId, fullPayload);
            _underlay.Send(destination, pkt);
            return;
        }

        byte[] retryCookie = [];
        if (kind == PacketKind.HandshakeInit &&
            FlipHandshake.TryExtractInitHeaderFields(fullPayload, out _, out _, out var extractedCookie) &&
            extractedCookie.Length == HandshakeCookieService.CookieLength)
        {
            retryCookie = extractedCookie.ToArray();
        }

        var chunkCap = maxPayload - HandshakeFragHeaderSize - retryCookie.Length;
        var fragCount = (ushort)((fullPayload.Length + chunkCap - 1) / chunkCap);
        for (ushort idx = 0; idx < fragCount; idx++)
        {
            var offset = idx * chunkCap;
            var len = Math.Min(chunkCap, fullPayload.Length - offset);
            var carryCookieLen = idx > 0 ? retryCookie.Length : 0;
            var fragBuf = new byte[HandshakeFragHeaderSize + carryCookieLen + len];
            BinaryPrimitives.WriteUInt64LittleEndian(fragBuf.AsSpan(0, 8), msgSessionId);
            BinaryPrimitives.WriteUInt16LittleEndian(fragBuf.AsSpan(8, 2), idx);
            BinaryPrimitives.WriteUInt16LittleEndian(fragBuf.AsSpan(10, 2), fragCount);
            fragBuf[12] = (byte)carryCookieLen;
            if (carryCookieLen > 0)
            {
                retryCookie.CopyTo(fragBuf, HandshakeFragHeaderSize);
            }

            fullPayload.AsSpan(offset, len).CopyTo(fragBuf.AsSpan(HandshakeFragHeaderSize + carryCookieLen));

            var pkt = FlipWireCodec.EncodePlainPacket(
                kind,
                baseFlags | FlipPacketFlags.Fragmented,
                hopLimit: 8,
                sessionId: msgSessionId,
                packetSeq: idx,
                NodeId,
                fragBuf);
            _underlay.Send(destination, pkt);
        }
    }

    private void HandleHandshakeDatagram(UnderlayEndpoint source, FlipWireHeader header, ReadOnlyMemory<byte> payload, bool isInit)
    {
        byte[] assembled;
        if (!header.IsFragmented)
        {
            assembled = payload.ToArray();
        }
        else
        {
            var span = payload.Span;
            if (span.Length < HandshakeFragHeaderSize)
            {
                return;
            }

            var msgId = BinaryPrimitives.ReadUInt64LittleEndian(span[0..8]);
            var fragIdx = BinaryPrimitives.ReadUInt16LittleEndian(span[8..10]);
            var fragCount = BinaryPrimitives.ReadUInt16LittleEndian(span[10..12]);
            var fragCookieLen = span[12];
            if (fragCount == 0 || fragCount > 32 || fragIdx >= fragCount || HandshakeFragHeaderSize + fragCookieLen > span.Length)
            {
                return;
            }

            var fragCookie = span.Slice(HandshakeFragHeaderSize, fragCookieLen);
            var chunkSpan = span[(HandshakeFragHeaderSize + fragCookieLen)..];

            // Early stateless cookie check for UDP flood protection before allocating reassembly state!
            var hasValidCookieOnNonZeroFrag = false;
            if (isInit && _config.RequireHandshakeCookie)
            {
                if (fragIdx == 0)
                {
                    if (!FlipHandshake.TryExtractInitHeaderFields(chunkSpan, out _, out var initSid, out var cookie))
                    {
                        return;
                    }

                    if (!_cookieService.ValidateCookie(source, initSid, _clock.NowTicks, cookie))
                    {
                        // Issue tiny 48-byte cookie immediately with zero state allocation.
                        SendHandshakeCookie(source, initSid);
                        return;
                    }
                }
                else
                {
                    hasValidCookieOnNonZeroFrag = _cookieService.ValidateCookie(source, msgId, _clock.NowTicks, fragCookie);
                }
            }

            var key = (source, msgId);
            var nowMs = _clock.NowMilliseconds;
            var maxHandshakeFrags = Math.Max(8, _config.MaxConcurrentTransfers * 2);
            lock (_gate)
            {
                if (!_handshakeFrags.TryGetValue(key, out var acc) || acc.FragCount != fragCount)
                {
                    // When cookie protection is active, never allocate reassembly state from a non-zero fragment
                    // unless fragment 0 already passed cookie verification or this fragment carries a valid stateless cookie.
                    if (isInit && _config.RequireHandshakeCookie && fragIdx != 0 && !hasValidCookieOnNonZeroFrag)
                    {
                        return;
                    }

                    if (!_handshakeFrags.ContainsKey(key) && _handshakeFrags.Count >= maxHandshakeFrags)
                    {
                        ExpireStaleHandshakeFragmentsLocked(nowMs);
                        if (_handshakeFrags.Count >= maxHandshakeFrags)
                        {
                            return;
                        }
                    }

                    acc = new PendingHandshakeFragments
                    {
                        FragCount = fragCount,
                        Parts = new byte[]?[fragCount],
                        CreatedAtMs = nowMs,
                    };
                    _handshakeFrags[key] = acc;
                }

                if (acc.Parts[fragIdx] is null)
                {
                    acc.Parts[fragIdx] = chunkSpan.ToArray();
                    acc.ReceivedCount++;
                }

                if (acc.ReceivedCount < acc.FragCount)
                {
                    return;
                }

                _handshakeFrags.Remove(key);
                var totalLen = 0;
                for (var i = 0; i < acc.FragCount; i++)
                {
                    totalLen += acc.Parts[i]!.Length;
                }

                assembled = new byte[totalLen];
                var pos = 0;
                for (var i = 0; i < acc.FragCount; i++)
                {
                    acc.Parts[i]!.CopyTo(assembled, pos);
                    pos += acc.Parts[i]!.Length;
                }
            }
        }

        if (isInit)
        {
            ProcessFullHandshakeInit(source, assembled);
        }
        else
        {
            ProcessFullHandshakeResp(source, header.SessionId, assembled);
        }
    }

    private void ProcessFullHandshakeInit(UnderlayEndpoint source, byte[] initPayload)
    {
        if (!FlipHandshake.TryExtractInitHeaderFields(initPayload, out _, out var initSessionId, out var cookie))
        {
            return;
        }

        if (_config.RequireHandshakeCookie && !_cookieService.ValidateCookie(source, initSessionId, _clock.NowTicks, cookie))
        {
            SendHandshakeCookie(source, initSessionId);
            return;
        }

        try
        {
            var respSessionId = NextSessionId();
            var (respPayload, session) = FlipHandshake.ProcessInitiatorHello(
                initPayload,
                _identity,
                NodeId,
                respSessionId,
                source,
                _clock.NowTicks,
                _config.AllowClassicalSuite);

            RegisterSession(session);
            SendHandshakePayload(source, PacketKind.HandshakeResp, initSessionId, respPayload);
        }
        catch (TransportException)
        {
            Interlocked.Increment(ref _droppedAuthPackets);
        }
    }

    private void SendHandshakeCookie(UnderlayEndpoint source, ulong initSessionId)
    {
        var cookie = _cookieService.ComputeCookie(source, initSessionId, _clock.NowTicks);
        var pkt = FlipWireCodec.EncodePlainPacket(
            PacketKind.HandshakeCookie,
            LocalEndpoint.IsL2 ? FlipPacketFlags.UnderlayL2 : FlipPacketFlags.None,
            hopLimit: 8,
            sessionId: initSessionId,
            packetSeq: 0,
            NodeId,
            cookie);
        Interlocked.Increment(ref _handshakeCookiesSent);
        _underlay.Send(source, pkt);
    }

    private void HandleHandshakeCookie(UnderlayEndpoint source, FlipWireHeader header, ReadOnlyMemory<byte> payload)
    {
        if (payload.Length != HandshakeCookieService.CookieLength)
        {
            return;
        }

        PendingInitiatorHandshake? state;
        lock (_gate)
        {
            _pendingHandshakes.TryGetValue(header.SessionId, out state);
        }

        if (state is null || source != state.RemoteEndpoint)
        {
            return;
        }

        var retryPayload = FlipHandshake.RebuildInitiatorHelloWithCookie(_identity, NodeId, state, payload.Span);
        SendHandshakePayload(state.RemoteEndpoint, PacketKind.HandshakeInit, state.InitiatorSessionId, retryPayload);
    }

    private void ProcessFullHandshakeResp(UnderlayEndpoint source, ulong initSessionId, byte[] respPayload)
    {
        PendingInitiatorHandshake? state;
        lock (_gate)
        {
            _pendingHandshakes.TryGetValue(initSessionId, out state);
        }

        if (state is null)
        {
            return;
        }

        FlipSession session;
        try
        {
            session = FlipHandshake.CompleteInitiatorHandshake(
                state,
                respPayload,
                _clock.NowTicks,
                state.ExpectedResponderNodeId);
        }
        catch (TransportException)
        {
            // Drop unauthenticated/bogus HandshakeResp packets without removing the pending handshake or aborting the waiter!
            Interlocked.Increment(ref _droppedAuthPackets);
            return;
        }

        TaskCompletionSource<FlipSession>? waiter;
        lock (_gate)
        {
            if (!_pendingHandshakes.Remove(initSessionId, out var removedState) || !ReferenceEquals(removedState, state))
            {
                return;
            }

            _handshakeWaiters.Remove(initSessionId, out waiter);
        }

        session.RemoteEndpoint = source;
        RegisterSession(session);
        waiter?.TrySetResult(session);
    }

    private void RegisterSession(FlipSession session)
    {
        lock (_gate)
        {
            if (_sessionsByNodeId.TryGetValue(session.RemoteNodeId, out var previous) &&
                previous.LocalSessionId != session.LocalSessionId)
            {
                _sessionsByLocalId.Remove(previous.LocalSessionId);
                if (_sessionsByEndpoint.TryGetValue(previous.RemoteEndpoint, out var epSession) &&
                    ReferenceEquals(epSession, previous))
                {
                    _sessionsByEndpoint.Remove(previous.RemoteEndpoint);
                }
            }

            _sessionsByLocalId[session.LocalSessionId] = session;
            _sessionsByNodeId[session.RemoteNodeId] = session;
            _sessionsByEndpoint[session.RemoteEndpoint] = session;
            Dht.AddOrUpdatePeer(new DhtPeerRecord(session.RemoteNodeId, session.RemoteEndpoint, _clock.NowTicks));
        }
    }

    private void HandleSessionData(UnderlayEndpoint source, FlipWireHeader header, ReadOnlyMemory<byte> datagram)
    {
        FlipSession? session;
        lock (_gate)
        {
            _sessionsByLocalId.TryGetValue(header.SessionId, out session);
        }

        if (session is null)
        {
            Interlocked.Increment(ref _droppedAuthPackets);
            return;
        }

        if (!session.ReplayWindow.Check(header.PacketSeq))
        {
            Interlocked.Increment(ref _droppedReplayPackets);
            return;
        }

        if (!FlipWireCodec.TryDecryptPacket(datagram.Span, header, session.SuiteId, session.RecvKey, session.ReplayWindow, out var plaintext))
        {
            Interlocked.Increment(ref _droppedAuthPackets);
            return;
        }

        // Seamless underlay IP/port roaming: update remote endpoint after AEAD authentication succeeds.
        if (session.RemoteEndpoint != source)
        {
            lock (_gate)
            {
                _sessionsByEndpoint.Remove(session.RemoteEndpoint);
                session.RemoteEndpoint = source;
                _sessionsByEndpoint[source] = session;
            }
        }

        IReadOnlyList<InnerFrame> frames;
        try
        {
            frames = FlipWireCodec.DecodeInnerFrames(plaintext);
        }
        catch (TransportException)
        {
            return;
        }

        for (var i = 0; i < frames.Count; i++)
        {
            HandleInnerFrame(session, frames[i]);
        }
    }

    private void HandleSessionClose(UnderlayEndpoint source, FlipWireHeader header, ReadOnlyMemory<byte> datagram)
    {
        FlipSession? session;
        lock (_gate)
        {
            _sessionsByLocalId.TryGetValue(header.SessionId, out session);
        }

        if (session is null)
        {
            return;
        }

        if (!FlipWireCodec.TryDecryptPacket(datagram.Span, header, session.SuiteId, session.RecvKey, session.ReplayWindow, out _))
        {
            Interlocked.Increment(ref _droppedAuthPackets);
            return;
        }

        lock (_gate)
        {
            _sessionsByLocalId.Remove(session.LocalSessionId);
            _sessionsByNodeId.Remove(session.RemoteNodeId);
            _sessionsByEndpoint.Remove(source);
        }
    }

    private void HandleInnerFrame(FlipSession session, InnerFrame frame)
    {
        switch (frame.FrameType)
        {
            case InnerFrameType.PingPong:
                HandlePingPong(session, frame);
                break;
            case InnerFrameType.DhtRpc:
                HandleDhtRpc(session, frame.Payload.Span);
                break;
            case InnerFrameType.HaveQuery:
                HandleHaveQuery(session, frame.Payload.Span);
                break;
            case InnerFrameType.HaveResp:
                HandleHaveResp(frame.Payload.Span);
                break;
            case InnerFrameType.GetBlock:
                HandleGetBlock(session, frame.Payload.Span);
                break;
            case InnerFrameType.BlockFrag:
                HandleBlockFrag(session, frame.Payload);
                break;
            case InnerFrameType.BlockSack:
                HandleBlockSack(session, frame.Payload.Span);
                break;
            case InnerFrameType.PushBlock:
                HandlePushBlock(session, frame.Payload.Span);
                break;
            case InnerFrameType.PushBlockResp:
                HandlePushBlockResp(frame.Payload.Span);
                break;
            case InnerFrameType.SignedRootExchange:
                HandleSignedRootExchange(session, frame);
                break;
            case InnerFrameType.ActorSend:
                HandleActorSend(session, frame.Payload);
                break;
            case InnerFrameType.ActorAck:
                HandleActorAck(frame.Payload.Span);
                break;
            case InnerFrameType.ActorNotHere:
                HandleActorNotHere(session, frame.Payload.Span);
                break;
        }
    }

    private void HandlePingPong(FlipSession session, InnerFrame frame)
    {
        var span = frame.Payload.Span;
        if (span.Length < 16)
        {
            return;
        }

        var pingId = BinaryPrimitives.ReadUInt64LittleEndian(span[0..8]);
        var sentMs = BinaryPrimitives.ReadInt64LittleEndian(span[8..16]);

        if ((frame.Flags & FlagResponse) == 0)
        {
            SendSessionFrames(session, [new InnerFrame(InnerFrameType.PingPong, FlagResponse, frame.Payload)]);
            return;
        }

        var rtt = Math.Max(0L, _clock.NowMilliseconds - sentMs);
        session.Congestion.OnAck(rtt);
        TaskCompletionSource<long>? waiter;
        lock (_gate)
        {
            _pingWaiters.Remove(pingId, out waiter);
        }

        waiter?.TrySetResult(rtt);
    }

    private void HandleDhtRpc(FlipSession session, ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 9)
        {
            return;
        }

        var kind = (DhtRpcKind)payload[0];
        var reqId = BinaryPrimitives.ReadUInt64LittleEndian(payload[1..9]);
        var body = payload[9..];

        switch (kind)
        {
            case DhtRpcKind.AnnounceProvider:
                if (body.Length >= ContentHash.ByteLength + 15)
                {
                    var hash = ContentHash.FromBytes(body[..ContentHash.ByteLength]);
                    var ttl = BinaryPrimitives.ReadUInt64LittleEndian(body.Slice(32, 8));
                    var port = BinaryPrimitives.ReadInt32LittleEndian(body.Slice(40, 4));
                    var isL2 = body[44] != 0;
                    var addrLen = BinaryPrimitives.ReadUInt16LittleEndian(body.Slice(45, 2));
                    if (body.Length >= 47 + addrLen)
                    {
                        var addr = Encoding.UTF8.GetString(body.Slice(47, addrLen));
                        var ep = new UnderlayEndpoint(addr, port, isL2);
                        var nowTicks = _clock.NowTicks;
                        var clampedTtl = Math.Min(ttl, _config.DefaultProviderTtlTicks);
                        var expiresAt = ulong.MaxValue - nowTicks < clampedTtl ? ulong.MaxValue : nowTicks + clampedTtl;
                        lock (_gate)
                        {
                            Dht.AnnounceProvider(hash, new ProviderRecord(session.RemoteNodeId, ep, expiresAt, 1), nowTicks);
                        }
                    }
                }

                break;

            case DhtRpcKind.FindProviders:
                if (body.Length >= ContentHash.ByteLength)
                {
                    var hash = ContentHash.FromBytes(body[..ContentHash.ByteLength]);
                    IReadOnlyList<ProviderRecord> providers;
                    lock (_gate)
                    {
                        providers = Dht.FindProviders(hash, _clock.NowTicks);
                    }

                    SendSessionFrames(session, [new InnerFrame(InnerFrameType.DhtRpc, FlagResponse, EncodeProviderResp(reqId, providers))]);
                }

                break;

            case DhtRpcKind.FindProvidersResp:
                var parsedProviders = DecodeProviderResp(body);
                TaskCompletionSource<IReadOnlyList<ProviderRecord>>? pWaiter;
                lock (_gate)
                {
                    _findProvidersWaiters.Remove(reqId, out pWaiter);
                }

                pWaiter?.TrySetResult(parsedProviders);
                break;

            case DhtRpcKind.FindNode:
                if (body.Length >= ContentHash.ByteLength)
                {
                    var target = ContentHash.FromBytes(body[..ContentHash.ByteLength]);
                    IReadOnlyList<DhtPeerRecord> nodes;
                    lock (_gate)
                    {
                        nodes = Dht.FindClosestNodes(target);
                    }

                    SendSessionFrames(session, [new InnerFrame(InnerFrameType.DhtRpc, FlagResponse, EncodeNodeResp(reqId, nodes))]);
                }

                break;

            case DhtRpcKind.FindNodeResp:
                var parsedNodes = DecodeNodeResp(body, _clock.NowTicks);
                TaskCompletionSource<IReadOnlyList<DhtPeerRecord>>? nWaiter;
                lock (_gate)
                {
                    for (var i = 0; i < parsedNodes.Count; i++)
                    {
                        Dht.AddOrUpdatePeer(parsedNodes[i]);
                    }

                    _findNodeWaiters.Remove(reqId, out nWaiter);
                }

                nWaiter?.TrySetResult(parsedNodes);
                break;
        }
    }

    private void HandleHaveQuery(FlipSession session, ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 9)
        {
            return;
        }

        var queryId = BinaryPrimitives.ReadUInt64LittleEndian(payload[0..8]);
        var count = payload[8];
        if (count > 32 || payload.Length < 9 + (count * ContentHash.ByteLength))
        {
            return;
        }

        uint presentMask = 0;
        for (var i = 0; i < count; i++)
        {
            var hash = ContentHash.FromBytes(payload.Slice(9 + (i * ContentHash.ByteLength), ContentHash.ByteLength));
            if (_store.Contains(hash))
            {
                presentMask |= 1U << i;
            }
        }

        var resp = new byte[16];
        BinaryPrimitives.WriteUInt64LittleEndian(resp.AsSpan(0, 8), queryId);
        BinaryPrimitives.WriteUInt32LittleEndian(resp.AsSpan(8, 4), presentMask);
        BinaryPrimitives.WriteUInt32LittleEndian(resp.AsSpan(12, 4), 0);
        SendSessionFrames(session, [new InnerFrame(InnerFrameType.HaveResp, FlagResponse, resp)]);
    }

    private void HandleHaveResp(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 16)
        {
            return;
        }

        var queryId = BinaryPrimitives.ReadUInt64LittleEndian(payload[0..8]);
        var mask = BinaryPrimitives.ReadUInt32LittleEndian(payload[8..12]);
        TaskCompletionSource<uint>? waiter;
        lock (_gate)
        {
            _haveWaiters.Remove(queryId, out waiter);
        }

        waiter?.TrySetResult(mask);
    }

    private void HandleGetBlock(FlipSession session, ReadOnlySpan<byte> payload)
    {
        // transferId(8) + hash(32) + maxFragBytes(2) + initialFragMask(8) = 50 B
        if (payload.Length < 50)
        {
            return;
        }

        var transferId = BinaryPrimitives.ReadUInt64LittleEndian(payload[0..8]);
        var hash = ContentHash.FromBytes(payload.Slice(8, ContentHash.ByteLength));
        var maxFragBytes = Math.Clamp((int)BinaryPrimitives.ReadUInt16LittleEndian(payload[40..42]), 256, ComputeMaxBlockFragmentPayload());
        var receivedMask = BinaryPrimitives.ReadUInt64LittleEndian(payload[42..50]);

        ReadOnlySpan<byte> paymentToken = default;
        if (payload.Length > 50)
        {
            if (payload.Length < 52)
            {
                return;
            }

            var tokenLen = BinaryPrimitives.ReadUInt16LittleEndian(payload[50..52]);
            if (tokenLen > MaxPaymentTokenBytes || payload.Length != 52 + tokenLen)
            {
                SendBlockSack(session, transferId, 0, BlockSackStatus.Busy);
                return;
            }

            paymentToken = payload.Slice(52, tokenLen);
        }

        if (!_store.TryGet(hash, out var obj))
        {
            SendBlockSack(session, transferId, 0, BlockSackStatus.NotFound);
            return;
        }

        var fetchKey = (session.LocalSessionId, transferId);
        var nowMs = _clock.NowMilliseconds;
        var alreadyAdmitted = false;
        if (receivedMask != 0)
        {
            lock (_gate)
            {
                if (_admittedFetchLeases.TryGetValue(fetchKey, out var lease) &&
                    lease.Hash == hash &&
                    nowMs - lease.AdmittedAtMs < StaleFragmentTimeoutMs)
                {
                    _admittedFetchLeases[fetchKey] = (hash, nowMs);
                    alreadyAdmitted = true;
                }
            }
        }

        if (!alreadyAdmitted)
        {
            var quotaDecision = _quotaPolicy.AdmitFetch(session.RemoteNodeId, hash, obj.EnvelopeByteLength, paymentToken);
            if (!quotaDecision.IsAllowed)
            {
                SendBlockSack(session, transferId, 0, BlockSackStatus.Busy);
                return;
            }

            var maxLeases = Math.Max(8, _config.MaxConcurrentTransfers * 2);
            lock (_gate)
            {
                if (!_admittedFetchLeases.ContainsKey(fetchKey) && _admittedFetchLeases.Count >= maxLeases)
                {
                    ExpireStaleAdmittedFetchLeasesLocked(nowMs);
                    if (_admittedFetchLeases.Count >= maxLeases)
                    {
                        EvictOldestAdmittedFetchLeaseLocked();
                    }
                }

                _admittedFetchLeases[fetchKey] = (hash, nowMs);
            }
        }

        var fragments = BlockFragmenter.Fragment(transferId, obj.RawEnvelope, maxFragBytes);
        for (var i = 0; i < fragments.Length; i++)
        {
            if ((receivedMask & (1UL << i)) != 0)
            {
                continue;
            }

            SendSessionFrames(session, [BuildBlockFragFrame(fragments[i])]);
        }
    }

    private void HandleBlockFrag(FlipSession session, ReadOnlyMemory<byte> payload)
    {
        var span = payload.Span;
        if (span.Length < BlockFragHeaderSize)
        {
            return;
        }

        var transferId = BinaryPrimitives.ReadUInt64LittleEndian(span[0..8]);
        var fragIdx = BinaryPrimitives.ReadUInt16LittleEndian(span[8..10]);
        var fragCount = BinaryPrimitives.ReadUInt16LittleEndian(span[10..12]);
        var totalBytes = BinaryPrimitives.ReadUInt32LittleEndian(span[12..16]);
        var frag = new BlockFragment(transferId, fragIdx, fragCount, totalBytes, payload[BlockFragHeaderSize..]);

        OutboundBlockTransfer? outbound = null;
        InboundPushTransfer? inboundPush = null;
        var pushKey = (session.LocalSessionId, transferId);
        lock (_gate)
        {
            if (_outboundBlockTransfers.TryGetValue(transferId, out var candidateOutbound) &&
                candidateOutbound.Session.LocalSessionId == session.LocalSessionId)
            {
                outbound = candidateOutbound;
                outbound.LastActivityMs = _clock.NowMilliseconds;
            }
            else
            {
                _inboundPushTransfers.TryGetValue(pushKey, out inboundPush);
                if (inboundPush is not null)
                {
                    inboundPush.LastActivityMs = _clock.NowMilliseconds;
                }
            }
        }

        if (outbound is not null)
        {
            var status = outbound.Reassembler.AddFragment(frag);
            if (status == BlockSackStatus.CompleteVerified)
            {
                session.Congestion.OnAck();
                lock (_gate)
                {
                    _outboundBlockTransfers.Remove(transferId);
                }

                SendBlockSack(session, transferId, outbound.Reassembler.ReceivedMask, BlockSackStatus.CompleteVerified);
                outbound.Completion.TrySetResult(outbound.Reassembler.VerifiedObject);
            }
            else if (status == BlockSackStatus.HashMismatch)
            {
                Interlocked.Increment(ref _hashMismatchSacksSent);
                lock (_gate)
                {
                    _outboundBlockTransfers.Remove(transferId);
                }

                SendBlockSack(session, transferId, outbound.Reassembler.ReceivedMask, BlockSackStatus.HashMismatch);
                outbound.Completion.TrySetResult(null);
            }

            return;
        }

        if (inboundPush is not null)
        {
            ProcessInboundPushFragment(session, inboundPush, frag);
            return;
        }

        // Handle out-of-order UDP/simulated arrival where BlockFrag arrives before PushBlock offer.
        if (fragCount is > 0 and <= 64)
        {
            var earlyKey = (session.LocalSessionId, transferId);
            var nowMs = _clock.NowMilliseconds;
            lock (_gate)
            {
                if (!_earlyPushFragments.TryGetValue(earlyKey, out var earlyBuf))
                {
                    if (_earlyPushFragments.Count >= _config.MaxConcurrentTransfers)
                    {
                        ExpireStaleEarlyPushFragmentsLocked(nowMs);
                        if (_earlyPushFragments.Count >= _config.MaxConcurrentTransfers)
                        {
                            return;
                        }
                    }

                    earlyBuf = new EarlyPushFragmentBuffer
                    {
                        CreatedAtMs = nowMs,
                        Fragments = new List<BlockFragment>(Math.Min((int)fragCount, 8)),
                    };
                    _earlyPushFragments[earlyKey] = earlyBuf;
                }

                if (earlyBuf.Fragments.Count < 64)
                {
                    earlyBuf.Fragments.Add(frag);
                }
            }
        }
    }

    private bool ProcessInboundPushFragment(FlipSession session, InboundPushTransfer inboundPush, BlockFragment frag)
    {
        var pushKey = (session.LocalSessionId, inboundPush.TransferId);

        // Enforce declared total size BEFORE allocating reassembly buffer inside BlockReassembler!
        if (frag.TotalBytes != (uint)inboundPush.DeclaredTotalBytes)
        {
            bool released;
            lock (_gate)
            {
                released = ReleaseInboundPushLocked(pushKey, inboundPush);
            }

            if (released)
            {
                SendPushBlockResp(session, inboundPush.TransferId, QuotaDecisionKind.Unauthorized, receipt: null);
            }

            return true;
        }

        var status = inboundPush.Reassembler.AddFragment(frag);
        if (status == BlockSackStatus.CompleteVerified && inboundPush.Reassembler.VerifiedObject is { } verifiedObj)
        {
            if (verifiedObj.EnvelopeByteLength != inboundPush.DeclaredTotalBytes)
            {
                bool released;
                lock (_gate)
                {
                    released = ReleaseInboundPushLocked(pushKey, inboundPush);
                }

                if (released)
                {
                    SendPushBlockResp(session, inboundPush.TransferId, QuotaDecisionKind.Unauthorized, receipt: null);
                }

                return true;
            }

            QuotaDecision decision;
            lock (_quotaCommitGate)
            {
                lock (_gate)
                {
                    if (!ReleaseInboundPushLocked(pushKey, inboundPush))
                    {
                        return true;
                    }
                }

                decision = _quotaPolicy.AdmitPush(
                    inboundPush.PeerNodeId,
                    verifiedObj.Hash,
                    verifiedObj.EnvelopeByteLength,
                    inboundPush.RequestedLeaseTicks,
                    inboundPush.PaymentToken.Span);

                if (decision.IsAllowed)
                {
                    _store.Put(verifiedObj);
                    _quotaPolicy.RecordStored(inboundPush.PeerNodeId, verifiedObj.EnvelopeByteLength);
                }
            }

            if (!decision.IsAllowed)
            {
                SendPushBlockResp(session, inboundPush.TransferId, decision.Kind, receipt: null);
                return true;
            }

            var receipt = StorageReceipt.CreateSigned(
                verifiedObj.Hash,
                _identity,
                NodeId,
                _clock.NowTicks + decision.GrantedLeaseTicks,
                (uint)verifiedObj.EnvelopeByteLength);
            SendPushBlockResp(session, inboundPush.TransferId, QuotaDecisionKind.Allow, receipt);
            return true;
        }

        if (status == BlockSackStatus.HashMismatch)
        {
            bool released;
            lock (_gate)
            {
                released = ReleaseInboundPushLocked(pushKey, inboundPush);
            }

            if (released)
            {
                Interlocked.Increment(ref _hashMismatchSacksSent);
                SendBlockSack(session, inboundPush.TransferId, inboundPush.Reassembler.ReceivedMask, BlockSackStatus.HashMismatch);
                SendPushBlockResp(session, inboundPush.TransferId, QuotaDecisionKind.Unauthorized, receipt: null);
            }

            return true;
        }

        return false;
    }

    private void HandleBlockSack(FlipSession session, ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 18)
        {
            return;
        }

        var transferId = BinaryPrimitives.ReadUInt64LittleEndian(payload[0..8]);
        var status = (BlockSackStatus)BinaryPrimitives.ReadUInt16LittleEndian(payload[16..18]);

        if (status == BlockSackStatus.HashMismatch)
        {
            lock (_gate)
            {
                _admittedFetchLeases.Remove((session.LocalSessionId, transferId));
            }

            Interlocked.Increment(ref _hashMismatchSacksReceived);
            session.Congestion.OnLossOrTimeout();
        }
        else if (status == BlockSackStatus.CompleteVerified)
        {
            lock (_gate)
            {
                _admittedFetchLeases.Remove((session.LocalSessionId, transferId));
            }

            session.Congestion.OnAck();
        }
        else if (status is BlockSackStatus.NotFound or BlockSackStatus.Busy)
        {
            OutboundBlockTransfer? outbound = null;
            lock (_gate)
            {
                if (_outboundBlockTransfers.TryGetValue(transferId, out var candidate) &&
                    candidate.Session.LocalSessionId == session.LocalSessionId)
                {
                    _outboundBlockTransfers.Remove(transferId);
                    outbound = candidate;
                }
            }

            outbound?.Completion.TrySetResult(null);
        }
    }

    private void HandlePushBlock(FlipSession session, ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 55)
        {
            return;
        }

        var transferId = BinaryPrimitives.ReadUInt64LittleEndian(payload[0..8]);
        var hash = ContentHash.FromBytes(payload.Slice(8, ContentHash.ByteLength));
        var rawTotalBytes = BinaryPrimitives.ReadUInt32LittleEndian(payload[41..45]);
        var leaseTicks = BinaryPrimitives.ReadUInt64LittleEndian(payload[45..53]);
        var maxFragPayload = Math.Clamp((int)BinaryPrimitives.ReadUInt16LittleEndian(payload[53..55]), 256, 8800);

        var earlyKey = (session.LocalSessionId, transferId);
        if (rawTotalBytes < HermjollObjectCodec.HeaderSize || rawTotalBytes > HermjollObjectCodec.MaxEnvelopeSize)
        {
            lock (_gate)
            {
                _earlyPushFragments.Remove(earlyKey);
            }

            SendPushBlockResp(session, transferId, QuotaDecisionKind.Unauthorized, receipt: null);
            return;
        }

        var totalBytes = (int)rawTotalBytes;
        ReadOnlySpan<byte> paymentToken = default;
        if (payload.Length > 55)
        {
            if (payload.Length < 57)
            {
                lock (_gate)
                {
                    _earlyPushFragments.Remove(earlyKey);
                }

                SendPushBlockResp(session, transferId, QuotaDecisionKind.Unauthorized, receipt: null);
                return;
            }

            var tokenLen = BinaryPrimitives.ReadUInt16LittleEndian(payload[55..57]);
            if (tokenLen > MaxPaymentTokenBytes || payload.Length != 57 + tokenLen)
            {
                lock (_gate)
                {
                    _earlyPushFragments.Remove(earlyKey);
                }

                SendPushBlockResp(session, transferId, QuotaDecisionKind.Unauthorized, receipt: null);
                return;
            }

            paymentToken = payload.Slice(57, tokenLen);
        }

        var nowMs = _clock.NowMilliseconds;
        var pushKey = (session.LocalSessionId, transferId);
        InboundPushTransfer? inboundPush = null;
        EarlyPushFragmentBuffer? earlyBuf = null;
        QuotaDecisionKind? immediateReject = null;

        lock (_quotaCommitGate)
        {
            long inFlightPeerBytes;
            lock (_gate)
            {
                if (_inboundPushTransfers.ContainsKey(pushKey))
                {
                    return;
                }

                ExpireStaleInboundPushTransfersLocked(nowMs);
                inFlightPeerBytes = _inFlightPushBytesByPeer.GetValueOrDefault(session.RemoteNodeId);
            }

            // Non-mutating pre-admission check runs for EVERY offer (empty or paid) BEFORE allocating reassembly state!
            var precheck = _quotaPolicy.PrecheckPush(
                session.RemoteNodeId,
                hash,
                totalBytes,
                leaseTicks,
                paymentToken,
                inFlightPeerBytes);

            if (!precheck.IsAllowed)
            {
                lock (_gate)
                {
                    _earlyPushFragments.Remove(earlyKey);
                }

                immediateReject = precheck.Kind;
            }
            else
            {
                lock (_gate)
                {
                    if (_inboundPushTransfers.Count >= _config.MaxConcurrentTransfers)
                    {
                        _earlyPushFragments.Remove(earlyKey);
                        immediateReject = QuotaDecisionKind.RateLimited;
                    }
                    else
                    {
                        inboundPush = new InboundPushTransfer
                        {
                            TransferId = transferId,
                            Hash = hash,
                            PeerNodeId = session.RemoteNodeId,
                            DeclaredTotalBytes = totalBytes,
                            RequestedLeaseTicks = leaseTicks,
                            Reassembler = new BlockReassembler(transferId, hash, maxFragPayload),
                            PaymentToken = paymentToken.IsEmpty ? ReadOnlyMemory<byte>.Empty : paymentToken.ToArray(),
                            LastActivityMs = nowMs,
                        };
                        _inboundPushTransfers[pushKey] = inboundPush;
                        _inFlightPushBytesByPeer[session.RemoteNodeId] = checked(_inFlightPushBytesByPeer.GetValueOrDefault(session.RemoteNodeId) + totalBytes);
                        _earlyPushFragments.Remove(earlyKey, out earlyBuf);
                    }
                }
            }
        }

        if (immediateReject.HasValue)
        {
            SendPushBlockResp(session, transferId, immediateReject.Value, receipt: null);
            return;
        }

        if (inboundPush is not null && earlyBuf is not null)
        {
            for (var i = 0; i < earlyBuf.Fragments.Count; i++)
            {
                if (ProcessInboundPushFragment(session, inboundPush, earlyBuf.Fragments[i]))
                {
                    break;
                }
            }
        }
    }

    private void HandlePushBlockResp(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 11)
        {
            return;
        }

        var transferId = BinaryPrimitives.ReadUInt64LittleEndian(payload[0..8]);
        var decision = (QuotaDecisionKind)payload[8];
        var receiptLen = BinaryPrimitives.ReadUInt16LittleEndian(payload[9..11]);
        StorageReceipt? receipt = null;
        if (receiptLen > 0 && payload.Length >= 11 + receiptLen)
        {
            StorageReceipt.TryDeserialize(payload.Slice(11, receiptLen), out receipt);
        }

        TaskCompletionSource<PushBlockResult>? waiter;
        lock (_gate)
        {
            _pushWaiters.Remove(transferId, out waiter);
        }

        waiter?.TrySetResult(new PushBlockResult(decision, receipt));
    }

    private void HandleSignedRootExchange(FlipSession session, InnerFrame frame)
    {
        var span = frame.Payload.Span;
        if ((frame.Flags & FlagResponse) == 0)
        {
            if (span.Length < 28)
            {
                return;
            }

            var reqId = BinaryPrimitives.ReadUInt64LittleEndian(span[0..8]);
            var signerHint = BinaryPrimitives.ReadUInt64LittleEndian(span[8..16]);
            var nsTag = BinaryPrimitives.ReadUInt32LittleEndian(span[16..20]);
            var minEpoch = BinaryPrimitives.ReadUInt64LittleEndian(span[20..28]);

            var heads = _signedRoots.FindHeadsByHint(signerHint, nsTag, minEpoch);
            var totalLen = 10;
            for (var i = 0; i < heads.Count; i++)
            {
                totalLen += 4 + heads[i].EnvelopeByteLength;
            }

            var resp = new byte[totalLen];
            BinaryPrimitives.WriteUInt64LittleEndian(resp.AsSpan(0, 8), reqId);
            BinaryPrimitives.WriteUInt16LittleEndian(resp.AsSpan(8, 2), (ushort)heads.Count);
            var pos = 10;
            for (var i = 0; i < heads.Count; i++)
            {
                var env = heads[i].RawEnvelope.Span;
                BinaryPrimitives.WriteInt32LittleEndian(resp.AsSpan(pos, 4), env.Length);
                pos += 4;
                env.CopyTo(resp.AsSpan(pos));
                pos += env.Length;
            }

            SendSessionFrames(session, [new InnerFrame(InnerFrameType.SignedRootExchange, FlagResponse, resp)]);
            return;
        }

        if (span.Length < 10)
        {
            return;
        }

        var responseReqId = BinaryPrimitives.ReadUInt64LittleEndian(span[0..8]);
        var count = BinaryPrimitives.ReadUInt16LittleEndian(span[8..10]);
        var list = new List<HermjollObject>(count);
        var offset = 10;
        for (var i = 0; i < count && offset + 4 <= span.Length; i++)
        {
            var len = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(offset, 4));
            offset += 4;
            if (len <= 0 || offset + len > span.Length)
            {
                break;
            }

            try
            {
                var obj = HermjollObjectCodec.Decode(span.Slice(offset, len));
                if (obj.Header.Kind == ObjectKind.SignedRoot && HermjollObjectCodec.VerifySignedRootSignature(obj))
                {
                    _signedRoots.TryIngest(obj, _store);
                    list.Add(obj);
                }
            }
            catch (StoreException)
            {
                // Ignore invalid SignedRoot objects from peers.
            }

            offset += len;
        }

        TaskCompletionSource<IReadOnlyList<HermjollObject>>? waiter;
        lock (_gate)
        {
            _signedRootWaiters.Remove(responseReqId, out waiter);
        }

        waiter?.TrySetResult(list);
    }

    private void HandleActorSend(FlipSession session, ReadOnlyMemory<byte> payload)
    {
        var span = payload.Span;
        // dst(32) + src(32) + causalSeq(8) + replyToken(8) + flags(1) + body
        if (span.Length < 81)
        {
            return;
        }

        var dst = FlipAddr.FromBytes(span[0..32]);
        var src = FlipAddr.FromBytes(span[32..64]);
        var causalSeq = BinaryPrimitives.ReadUInt64LittleEndian(span[64..72]);
        var replyToken = BinaryPrimitives.ReadUInt64LittleEndian(span[72..80]);
        var body = payload[81..];

        LocalActorState? actor;
        MigratedActorHint? migratedHint = null;
        lock (_gate)
        {
            if (!_localActors.TryGetValue(dst, out actor))
            {
                _migratedActors.TryGetValue(dst, out migratedHint);
            }
        }

        if (actor is null)
        {
            SendActorNotHere(session, dst, migratedHint);
            return;
        }

        var toDeliver = new List<ActorMessage>();
        ulong ackedSeq;
        lock (_gate)
        {
            if (!actor.CausalReceivers.TryGetValue(src, out var tracker))
            {
                tracker = new CausalReceiveTracker();
                actor.CausalReceivers[src] = tracker;
            }

            if (causalSeq == tracker.NextExpectedSeq)
            {
                toDeliver.Add(new ActorMessage(dst, src, causalSeq, replyToken, body.ToArray()));
                tracker.NextExpectedSeq++;
                while (tracker.OutOfOrderBuffer.Remove(tracker.NextExpectedSeq, out var buffered))
                {
                    toDeliver.Add(buffered);
                    tracker.NextExpectedSeq++;
                }
            }
            else if (causalSeq > tracker.NextExpectedSeq)
            {
                var maxBuffered = (int)Math.Min(int.MaxValue, Math.Max(1u, _config.DefaultActorCredits));
                if (tracker.OutOfOrderBuffer.Count < maxBuffered)
                {
                    tracker.OutOfOrderBuffer.TryAdd(causalSeq, new ActorMessage(dst, src, causalSeq, replyToken, body.ToArray()));
                }
            }

            ackedSeq = tracker.NextExpectedSeq - 1;
        }

        for (var i = 0; i < toDeliver.Count; i++)
        {
            actor.Handler(toDeliver[i]);
        }

        if (ackedSeq > 0)
        {
            SendActorAck(session, dst, src, ackedSeq, _config.DefaultActorCredits);
        }
    }

    private void HandleActorAck(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 76)
        {
            return;
        }

        var dst = FlipAddr.FromBytes(payload[0..32]);
        var src = FlipAddr.FromBytes(payload[32..64]);
        var ackedSeq = BinaryPrimitives.ReadUInt64LittleEndian(payload[64..72]);

        List<OutboundActorMessage> completed = [];
        lock (_gate)
        {
            var keysToRemove = new List<(FlipAddr, FlipAddr, ulong)>();
            foreach (var (key, msg) in _inFlightActorMsgs)
            {
                if (key.Src == src && key.Dst == dst && key.CausalSeq <= ackedSeq)
                {
                    keysToRemove.Add(key);
                    completed.Add(msg);
                }
            }

            for (var i = 0; i < keysToRemove.Count; i++)
            {
                _inFlightActorMsgs.Remove(keysToRemove[i]);
            }
        }

        for (var i = 0; i < completed.Count; i++)
        {
            completed[i].Completion.TrySetResult(true);
        }
    }

    private void HandleActorNotHere(FlipSession fromSession, ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 41)
        {
            return;
        }

        var dst = FlipAddr.FromBytes(payload[0..32]);
        var hasHint = payload[32] != 0;
        NodeId? hintNode = hasHint && payload.Length >= 73 ? NodeId.FromBytes(payload[33..65]) : null;
        var newRouteEpoch = hasHint && payload.Length >= 73
            ? BinaryPrimitives.ReadUInt64LittleEndian(payload[65..73])
            : BinaryPrimitives.ReadUInt64LittleEndian(payload[33..41]);

        // Ignore stale ActorNotHere from old host once we already learned a newer route to another host.
        if (RouteTable.TryLookup(dst, _clock.NowTicks, out var currentRoute) &&
            currentRoute.HostNodeId != fromSession.RemoteNodeId &&
            (newRouteEpoch == 0 || currentRoute.RouteEpoch >= newRouteEpoch))
        {
            return;
        }

        RouteTable.Invalidate(dst);

        UnderlayEndpoint? hintEndpoint = null;
        if (hintNode.HasValue)
        {
            lock (_gate)
            {
                if (_sessionsByNodeId.TryGetValue(hintNode.Value, out var hintSession))
                {
                    hintEndpoint = hintSession.RemoteEndpoint;
                }
            }
        }

        // Try hinted node first if known, and broadcast LOCATE to discover new host transparently.
        _ = LocateActorAsync(dst, hintEndpoint);
        if (hintEndpoint.HasValue)
        {
            _ = LocateActorAsync(dst, unicastHint: null);
        }
    }

    private void HandleLocate(UnderlayEndpoint source, ReadOnlyMemory<byte> payload)
    {
        var span = payload.Span;
        if (span.Length < 41)
        {
            return;
        }

        var targetKind = (LocateTargetKind)span[0];
        var targetHash = ContentHash.FromBytes(span[1..33]);
        var nonce = BinaryPrimitives.ReadUInt64LittleEndian(span[33..41]);

        if (targetKind == LocateTargetKind.FlipAddr)
        {
            var addr = new FlipAddr(targetHash);
            LocalActorState? actor;
            lock (_gate)
            {
                _localActors.TryGetValue(addr, out actor);
            }

            if (actor is null)
            {
                return;
            }

            var proof = HereIsProof.Create(actor.EndpointKey, NodeId, LocalEndpoint, actor.RouteEpoch, nonce);
            var encoded = EncodeHereIsActor(proof);
            var pkt = FlipWireCodec.EncodePlainPacket(
                PacketKind.HereIs,
                LocalEndpoint.IsL2 ? FlipPacketFlags.UnderlayL2 : FlipPacketFlags.None,
                hopLimit: 4,
                sessionId: 0,
                packetSeq: 0,
                NodeId,
                encoded);
            _underlay.Send(source, pkt);
        }
        else if (targetKind == LocateTargetKind.ContentHash)
        {
            if (!_store.Contains(targetHash))
            {
                return;
            }

            var encoded = EncodeHereIsProvider(targetHash, nonce, NodeId, LocalEndpoint);
            var pkt = FlipWireCodec.EncodePlainPacket(
                PacketKind.HereIs,
                LocalEndpoint.IsL2 ? FlipPacketFlags.UnderlayL2 : FlipPacketFlags.None,
                hopLimit: 4,
                sessionId: 0,
                packetSeq: 0,
                NodeId,
                encoded);
            _underlay.Send(source, pkt);
        }
    }

    private void HandleHereIs(ReadOnlyMemory<byte> payload)
    {
        var span = payload.Span;
        if (span.Length < 1)
        {
            return;
        }

        var kind = (LocateTargetKind)span[0];
        if (kind == LocateTargetKind.FlipAddr)
        {
            if (!TryDecodeHereIsActor(span[1..], out var proof) || proof is null)
            {
                Interlocked.Increment(ref _rejectedHereIsCount);
                return;
            }

            bool hasActiveWaiter;
            lock (_gate)
            {
                hasActiveWaiter = _locateActorWaiters.TryGetValue(proof.Nonce, out var expectedWaiter) &&
                                  expectedWaiter.Target == proof.FlipAddr;
            }

            if (!hasActiveWaiter)
            {
                Interlocked.Increment(ref _rejectedHereIsCount);
                return;
            }

            var applied = RouteTable.TryApplyHereIs(
                proof,
                hopCount: 1,
                _clock.NowTicks + _config.DefaultRouteTtlTicks,
                expectedNonce: proof.Nonce);
            if (!applied)
            {
                Interlocked.Increment(ref _rejectedHereIsCount);
                return;
            }

            LocateActorWaiter? waiter;
            List<OutboundActorMessage> pendingForActor = [];
            lock (_gate)
            {
                _locateActorWaiters.Remove(proof.Nonce, out waiter);
                foreach (var msg in _inFlightActorMsgs.Values)
                {
                    if (msg.Destination == proof.FlipAddr)
                    {
                        pendingForActor.Add(msg);
                    }
                }
            }

            waiter?.Completion.TrySetResult(proof);

            // Re-dispatch any in-flight actor messages queued for this newly located/migrated actor!
            foreach (var msg in pendingForActor)
            {
                DispatchActorMessage(msg);
            }
        }
        else if (kind == LocateTargetKind.ContentHash)
        {
            if (TryDecodeHereIsProvider(span[1..], _clock.NowTicks + _config.DefaultProviderTtlTicks, out var nonce, out var provider))
            {
                lock (_gate)
                {
                    if (_locateContentResults.TryGetValue(nonce, out var list))
                    {
                        list.Add(provider);
                    }
                }
            }
        }
    }

    private void DispatchActorMessage(OutboundActorMessage msg)
    {
        var nowTicks = _clock.NowTicks;
        if (!RouteTable.TryLookup(msg.Destination, nowTicks, out var route))
        {
            _ = LocateActorAsync(msg.Destination);
            return;
        }

        FlipSession? session;
        lock (_gate)
        {
            if (_sessionsByNodeId.TryGetValue(route.HostNodeId, out var byNode) && !byNode.NeedsRekey(nowTicks))
            {
                session = byNode;
            }
            else if (_sessionsByEndpoint.TryGetValue(route.Underlay, out var byEp) &&
                     !byEp.NeedsRekey(nowTicks) &&
                     byEp.RemoteNodeId == route.HostNodeId)
            {
                session = byEp;
            }
            else
            {
                session = null;
            }
        }

        if (session is null)
        {
            _ = ConnectAsync(route.Underlay, expectedResponderNodeId: route.HostNodeId).ContinueWith(
                t =>
                {
                    if (t.IsCompletedSuccessfully && t.Result.RemoteNodeId == route.HostNodeId)
                    {
                        SendActorSendFrame(t.Result, msg);
                    }
                },
                TaskScheduler.Default);
            return;
        }

        if (session.RemoteNodeId != route.HostNodeId)
        {
            return;
        }

        SendActorSendFrame(session, msg);
    }

    private void SendActorSendFrame(FlipSession session, OutboundActorMessage msg)
    {
        var buf = new byte[81 + msg.Payload.Length];
        msg.Destination.WriteTo(buf.AsSpan(0, 32));
        msg.Source.WriteTo(buf.AsSpan(32, 32));
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(64, 8), msg.CausalSeq);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(72, 8), msg.ReplyToken);
        buf[80] = 0; // inline payload
        msg.Payload.CopyTo(buf.AsSpan(81));

        SendSessionFrames(session, [new InnerFrame(InnerFrameType.ActorSend, 0, buf)]);
    }

    private void SendActorAck(FlipSession session, FlipAddr dst, FlipAddr src, ulong ackedSeq, uint credits)
    {
        var buf = new byte[76];
        dst.WriteTo(buf.AsSpan(0, 32));
        src.WriteTo(buf.AsSpan(32, 32));
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(64, 8), ackedSeq);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(72, 4), credits);
        SendSessionFrames(session, [new InnerFrame(InnerFrameType.ActorAck, FlagResponse, buf)]);
    }

    private void SendActorNotHere(FlipSession session, FlipAddr dst, MigratedActorHint? hint)
    {
        var hasHint = hint?.NewHostNodeId.HasValue == true;
        var buf = new byte[hasHint ? 73 : 41];
        dst.WriteTo(buf.AsSpan(0, 32));
        buf[32] = hasHint ? (byte)1 : (byte)0;
        if (hasHint)
        {
            hint!.NewHostNodeId!.Value.WriteTo(buf.AsSpan(33, 32));
            BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(65, 8), hint.NewRouteEpoch);
        }
        else
        {
            BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(33, 8), hint?.NewRouteEpoch ?? 0);
        }

        SendSessionFrames(session, [new InnerFrame(InnerFrameType.ActorNotHere, 0, buf)]);
    }

    private void SendGetBlockFrame(
        FlipSession session,
        ulong transferId,
        ContentHash hash,
        ushort maxFragBytes,
        ulong initialMask,
        ReadOnlySpan<byte> paymentToken = default)
    {
        var buf = new byte[paymentToken.IsEmpty ? 50 : 52 + paymentToken.Length];
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(0, 8), transferId);
        hash.WriteTo(buf.AsSpan(8, ContentHash.ByteLength));
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(40, 2), maxFragBytes);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(42, 8), initialMask);
        if (!paymentToken.IsEmpty)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(50, 2), (ushort)paymentToken.Length);
            paymentToken.CopyTo(buf.AsSpan(52));
        }

        SendSessionFrames(session, [new InnerFrame(InnerFrameType.GetBlock, 0, buf)]);
    }

    private void SendBlockSack(FlipSession session, ulong transferId, ulong receivedMask, BlockSackStatus status)
    {
        var buf = new byte[18];
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(0, 8), transferId);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(8, 8), receivedMask);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(16, 2), (ushort)status);
        SendSessionFrames(session, [new InnerFrame(InnerFrameType.BlockSack, FlagResponse, buf)], extraFlags: FlipPacketFlags.HasSack);
    }

    private void SendPushBlockResp(FlipSession session, ulong transferId, QuotaDecisionKind decision, StorageReceipt? receipt)
    {
        var receiptBytes = receipt?.Serialize() ?? [];
        var buf = new byte[11 + receiptBytes.Length];
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(0, 8), transferId);
        buf[8] = (byte)decision;
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(9, 2), (ushort)receiptBytes.Length);
        receiptBytes.CopyTo(buf.AsSpan(11));
        SendSessionFrames(session, [new InnerFrame(InnerFrameType.PushBlockResp, FlagResponse, buf)]);
    }

    private static InnerFrame BuildBlockFragFrame(BlockFragment frag)
    {
        var buf = new byte[BlockFragHeaderSize + frag.Data.Length];
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(0, 8), frag.TransferId);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(8, 2), frag.FragIndex);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(10, 2), frag.FragCount);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(12, 4), frag.TotalBytes);
        frag.Data.Span.CopyTo(buf.AsSpan(BlockFragHeaderSize));
        return new InnerFrame(InnerFrameType.BlockFrag, 0, buf);
    }

    private void SendSessionFrames(FlipSession session, ReadOnlySpan<InnerFrame> frames, FlipPacketFlags extraFlags = FlipPacketFlags.None)
    {
        if (session.NeedsRekey(_clock.NowTicks))
        {
            TryInitiateRekey(session);
        }

        var innerBytes = FlipWireCodec.EncodeInnerFrames(frames);
        var flags = extraFlags | (LocalEndpoint.IsL2 ? FlipPacketFlags.UnderlayL2 : FlipPacketFlags.None);
        var seq = session.NextSendSeq();
        var pkt = FlipWireCodec.EncodeEncryptedPacket(
            PacketKind.SessionData,
            flags,
            hopLimit: 8,
            session.RemoteSessionId,
            seq,
            NodeId,
            session.SuiteId,
            session.SendKey,
            innerBytes);
        _underlay.Send(session.RemoteEndpoint, pkt);
    }

    private void TryInitiateRekey(FlipSession session)
    {
        if (_disposed)
        {
            return;
        }

        var remoteEndpoint = session.RemoteEndpoint;
        lock (_gate)
        {
            foreach (var pending in _pendingHandshakes.Values)
            {
                if (pending.RemoteEndpoint == remoteEndpoint)
                {
                    return;
                }
            }
        }

        try
        {
            var initSessionId = NextSessionId();
            var (initPayload, state) = FlipHandshake.CreateInitiatorHello(
                _identity,
                NodeId,
                session.SuiteId,
                initSessionId,
                remoteEndpoint,
                _clock.NowTicks,
                allowClassicalSuite: _config.AllowClassicalSuite,
                expectedResponderNodeId: session.RemoteNodeId);

            lock (_gate)
            {
                _pendingHandshakes[initSessionId] = state;
            }

            SendHandshakePayload(remoteEndpoint, PacketKind.HandshakeInit, initSessionId, initPayload);
        }
        catch (TransportException)
        {
            // Suite policy or transient underlay error during proactive rekey.
        }
    }

    private void ExpireStaleBuffersLocked(long nowMs)
    {
        ExpireStaleHandshakeFragmentsLocked(nowMs);
        ExpireStaleInboundPushTransfersLocked(nowMs);
        ExpireStaleEarlyPushFragmentsLocked(nowMs);
        ExpireStaleAdmittedFetchLeasesLocked(nowMs);
    }

    private bool ReleaseInboundPushLocked((ulong LocalSessionId, ulong TransferId) pushKey, InboundPushTransfer expected)
    {
        if (!_inboundPushTransfers.TryGetValue(pushKey, out var current) || !ReferenceEquals(current, expected))
        {
            return false;
        }

        _inboundPushTransfers.Remove(pushKey);
        if (_inFlightPushBytesByPeer.TryGetValue(expected.PeerNodeId, out var reserved))
        {
            var next = reserved - expected.DeclaredTotalBytes;
            if (next <= 0)
            {
                _inFlightPushBytesByPeer.Remove(expected.PeerNodeId);
            }
            else
            {
                _inFlightPushBytesByPeer[expected.PeerNodeId] = next;
            }
        }

        return true;
    }

    private void ExpireStaleAdmittedFetchLeasesLocked(long nowMs)
    {
        if (_admittedFetchLeases.Count == 0)
        {
            return;
        }

        List<(ulong, ulong)>? expired = null;
        foreach (var (key, value) in _admittedFetchLeases)
        {
            if (nowMs - value.AdmittedAtMs >= StaleFragmentTimeoutMs)
            {
                (expired ??= []).Add(key);
            }
        }

        if (expired is not null)
        {
            for (var i = 0; i < expired.Count; i++)
            {
                _admittedFetchLeases.Remove(expired[i]);
            }
        }
    }

    private void EvictOldestAdmittedFetchLeaseLocked()
    {
        var hasOldest = false;
        (ulong, ulong) oldestKey = default;
        var oldestMs = long.MaxValue;
        foreach (var (key, value) in _admittedFetchLeases)
        {
            if (!hasOldest || value.AdmittedAtMs < oldestMs)
            {
                hasOldest = true;
                oldestKey = key;
                oldestMs = value.AdmittedAtMs;
            }
        }

        if (hasOldest)
        {
            _admittedFetchLeases.Remove(oldestKey);
        }
    }

    private void ExpireStaleHandshakeFragmentsLocked(long nowMs)
    {
        if (_handshakeFrags.Count == 0)
        {
            return;
        }

        List<(UnderlayEndpoint, ulong)>? expired = null;
        foreach (var (key, value) in _handshakeFrags)
        {
            if (nowMs - value.CreatedAtMs >= StaleFragmentTimeoutMs)
            {
                (expired ??= []).Add(key);
            }
        }

        if (expired is not null)
        {
            for (var i = 0; i < expired.Count; i++)
            {
                _handshakeFrags.Remove(expired[i]);
            }
        }
    }

    private void ExpireStaleInboundPushTransfersLocked(long nowMs)
    {
        if (_inboundPushTransfers.Count == 0)
        {
            return;
        }

        List<((ulong, ulong) Key, InboundPushTransfer Transfer)>? expired = null;
        foreach (var (key, value) in _inboundPushTransfers)
        {
            if (nowMs - value.LastActivityMs >= StaleFragmentTimeoutMs)
            {
                (expired ??= []).Add((key, value));
            }
        }

        if (expired is not null)
        {
            for (var i = 0; i < expired.Count; i++)
            {
                ReleaseInboundPushLocked(expired[i].Key, expired[i].Transfer);
            }
        }
    }

    private void ExpireStaleEarlyPushFragmentsLocked(long nowMs)
    {
        if (_earlyPushFragments.Count == 0)
        {
            return;
        }

        List<(ulong, ulong)>? expired = null;
        foreach (var (key, value) in _earlyPushFragments)
        {
            if (nowMs - value.CreatedAtMs >= StaleFragmentTimeoutMs)
            {
                (expired ??= []).Add(key);
            }
        }

        if (expired is not null)
        {
            for (var i = 0; i < expired.Count; i++)
            {
                _earlyPushFragments.Remove(expired[i]);
            }
        }
    }

    private int ComputeMaxBlockFragmentPayload()
    {
        // Leave room for 32 B outer header + 16 B AEAD tag + 8 B InnerFrameHeader + 16 B BlockFragHeader = 72 B.
        var max = _underlay.ActiveMtu - (FlipWireHeader.ByteLength + FlipWireHeader.AeadTagLength + InnerFrame.HeaderLength + BlockFragHeaderSize);
        return Math.Clamp(max, 1024, 8800);
    }

    private ulong NextId() => (ulong)Interlocked.Increment(ref _idCounter);

    private ulong NextSessionId()
    {
        ulong id;
        do
        {
            id = _rng.NextUInt64();
        }
        while (id == 0);

        return id;
    }

    private static byte[] BuildLocatePayload(LocateTargetKind kind, ContentHash target, ulong nonce)
    {
        var buf = new byte[41];
        buf[0] = (byte)kind;
        target.WriteTo(buf.AsSpan(1, ContentHash.ByteLength));
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(33, 8), nonce);
        return buf;
    }

    private static byte[] EncodeHereIsActor(HereIsProof proof)
    {
        var addrBytes = Encoding.UTF8.GetBytes(proof.HostEndpoint.Address);
        var pub = proof.EndpointPublicKey.Span;
        var sig = proof.Signature.Span;
        var len = 1 + 32 + 32 + 8 + 8 + 2 + 2 + 2 + 4 + 1 + 2 + addrBytes.Length + pub.Length + sig.Length;
        var buf = new byte[len];
        var offset = 0;
        buf[offset++] = (byte)LocateTargetKind.FlipAddr;
        proof.FlipAddr.WriteTo(buf.AsSpan(offset, 32));
        offset += 32;
        proof.HostNodeId.WriteTo(buf.AsSpan(offset, 32));
        offset += 32;
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(offset, 8), proof.RouteEpoch);
        offset += 8;
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(offset, 8), proof.Nonce);
        offset += 8;
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(offset, 2), (ushort)proof.SigAlg);
        offset += 2;
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(offset, 2), (ushort)pub.Length);
        offset += 2;
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(offset, 2), (ushort)sig.Length);
        offset += 2;
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(offset, 4), proof.HostEndpoint.Port);
        offset += 4;
        buf[offset++] = proof.HostEndpoint.IsL2 ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(offset, 2), (ushort)addrBytes.Length);
        offset += 2;
        addrBytes.CopyTo(buf.AsSpan(offset));
        offset += addrBytes.Length;
        pub.CopyTo(buf.AsSpan(offset));
        offset += pub.Length;
        sig.CopyTo(buf.AsSpan(offset));
        return buf;
    }

    private static bool TryDecodeHereIsActor(ReadOnlySpan<byte> data, out HereIsProof? proof)
    {
        proof = null;
        if (data.Length < 93)
        {
            return false;
        }

        var offset = 0;
        var flipAddr = FlipAddr.FromBytes(data.Slice(offset, 32));
        offset += 32;
        var hostNodeId = NodeId.FromBytes(data.Slice(offset, 32));
        offset += 32;
        var routeEpoch = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(offset, 8));
        offset += 8;
        var nonce = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(offset, 8));
        offset += 8;
        var sigAlg = (SigAlg)BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(offset, 2));
        offset += 2;
        var pubLen = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(offset, 2));
        offset += 2;
        var sigLen = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(offset, 2));
        offset += 2;
        var port = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(offset, 4));
        offset += 4;
        var isL2 = data[offset++] != 0;
        var addrLen = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(offset, 2));
        offset += 2;

        if (data.Length != offset + addrLen + pubLen + sigLen)
        {
            return false;
        }

        var addr = Encoding.UTF8.GetString(data.Slice(offset, addrLen));
        offset += addrLen;
        var pub = data.Slice(offset, pubLen).ToArray();
        offset += pubLen;
        var sig = data.Slice(offset, sigLen).ToArray();

        proof = new HereIsProof(flipAddr, hostNodeId, new UnderlayEndpoint(addr, port, isL2), routeEpoch, nonce, sigAlg, pub, sig);
        return true;
    }

    private static byte[] EncodeHereIsProvider(ContentHash hash, ulong nonce, NodeId providerId, UnderlayEndpoint ep)
    {
        var addrBytes = Encoding.UTF8.GetBytes(ep.Address);
        var buf = new byte[1 + 32 + 8 + 32 + 4 + 1 + 2 + addrBytes.Length];
        var offset = 0;
        buf[offset++] = (byte)LocateTargetKind.ContentHash;
        hash.WriteTo(buf.AsSpan(offset, 32));
        offset += 32;
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(offset, 8), nonce);
        offset += 8;
        providerId.WriteTo(buf.AsSpan(offset, 32));
        offset += 32;
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(offset, 4), ep.Port);
        offset += 4;
        buf[offset++] = ep.IsL2 ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(offset, 2), (ushort)addrBytes.Length);
        offset += 2;
        addrBytes.CopyTo(buf.AsSpan(offset));
        return buf;
    }

    private static bool TryDecodeHereIsProvider(
        ReadOnlySpan<byte> data,
        ulong expiresAtTicks,
        out ulong nonce,
        out ProviderRecord provider)
    {
        nonce = 0;
        provider = default;
        if (data.Length < 79)
        {
            return false;
        }

        nonce = BinaryPrimitives.ReadUInt64LittleEndian(data[32..40]);
        var nodeId = NodeId.FromBytes(data[40..72]);
        var port = BinaryPrimitives.ReadInt32LittleEndian(data[72..76]);
        var isL2 = data[76] != 0;
        var addrLen = BinaryPrimitives.ReadUInt16LittleEndian(data[77..79]);
        if (data.Length < 79 + addrLen)
        {
            return false;
        }

        var addr = Encoding.UTF8.GetString(data.Slice(79, addrLen));
        provider = new ProviderRecord(nodeId, new UnderlayEndpoint(addr, port, isL2), expiresAtTicks, 1);
        return true;
    }

    private static byte[] EncodeProviderResp(ulong reqId, IReadOnlyList<ProviderRecord> providers)
    {
        using var ms = new MemoryStream();
        Span<byte> header = stackalloc byte[11];
        header[0] = (byte)DhtRpcKind.FindProvidersResp;
        BinaryPrimitives.WriteUInt64LittleEndian(header[1..9], reqId);
        BinaryPrimitives.WriteUInt16LittleEndian(header[9..11], (ushort)providers.Count);
        ms.Write(header);

        Span<byte> entry = stackalloc byte[47];
        for (var i = 0; i < providers.Count; i++)
        {
            var p = providers[i];
            var addrBytes = Encoding.UTF8.GetBytes(p.Endpoint.Address);
            p.PeerNodeId.WriteTo(entry[0..32]);
            BinaryPrimitives.WriteUInt64LittleEndian(entry[32..40], p.ExpiresAtTicks);
            BinaryPrimitives.WriteInt32LittleEndian(entry[40..44], p.Endpoint.Port);
            entry[44] = p.Endpoint.IsL2 ? (byte)1 : (byte)0;
            BinaryPrimitives.WriteUInt16LittleEndian(entry[45..47], (ushort)addrBytes.Length);
            ms.Write(entry);
            ms.Write(addrBytes);
        }

        return ms.ToArray();
    }

    private static List<ProviderRecord> DecodeProviderResp(ReadOnlySpan<byte> body)
    {
        var list = new List<ProviderRecord>();
        if (body.Length < 2)
        {
            return list;
        }

        var count = BinaryPrimitives.ReadUInt16LittleEndian(body[0..2]);
        var offset = 2;
        for (var i = 0; i < count && offset + 47 <= body.Length; i++)
        {
            var nodeId = NodeId.FromBytes(body.Slice(offset, 32));
            var expiry = BinaryPrimitives.ReadUInt64LittleEndian(body.Slice(offset + 32, 8));
            var port = BinaryPrimitives.ReadInt32LittleEndian(body.Slice(offset + 40, 4));
            var isL2 = body[offset + 44] != 0;
            var addrLen = BinaryPrimitives.ReadUInt16LittleEndian(body.Slice(offset + 45, 2));
            offset += 47;
            if (offset + addrLen > body.Length)
            {
                break;
            }

            var addr = Encoding.UTF8.GetString(body.Slice(offset, addrLen));
            offset += addrLen;
            list.Add(new ProviderRecord(nodeId, new UnderlayEndpoint(addr, port, isL2), expiry, 1));
        }

        return list;
    }

    private static byte[] EncodeNodeResp(ulong reqId, IReadOnlyList<DhtPeerRecord> nodes)
    {
        using var ms = new MemoryStream();
        Span<byte> header = stackalloc byte[11];
        header[0] = (byte)DhtRpcKind.FindNodeResp;
        BinaryPrimitives.WriteUInt64LittleEndian(header[1..9], reqId);
        BinaryPrimitives.WriteUInt16LittleEndian(header[9..11], (ushort)nodes.Count);
        ms.Write(header);

        Span<byte> entry = stackalloc byte[39];
        for (var i = 0; i < nodes.Count; i++)
        {
            var n = nodes[i];
            var addrBytes = Encoding.UTF8.GetBytes(n.Endpoint.Address);
            n.NodeId.WriteTo(entry[0..32]);
            BinaryPrimitives.WriteInt32LittleEndian(entry[32..36], n.Endpoint.Port);
            entry[36] = n.Endpoint.IsL2 ? (byte)1 : (byte)0;
            BinaryPrimitives.WriteUInt16LittleEndian(entry[37..39], (ushort)addrBytes.Length);
            ms.Write(entry);
            ms.Write(addrBytes);
        }

        return ms.ToArray();
    }

    private static List<DhtPeerRecord> DecodeNodeResp(ReadOnlySpan<byte> body, ulong nowTicks)
    {
        var list = new List<DhtPeerRecord>();
        if (body.Length < 2)
        {
            return list;
        }

        var count = BinaryPrimitives.ReadUInt16LittleEndian(body[0..2]);
        var offset = 2;
        for (var i = 0; i < count && offset + 39 <= body.Length; i++)
        {
            var nodeId = NodeId.FromBytes(body.Slice(offset, 32));
            var port = BinaryPrimitives.ReadInt32LittleEndian(body.Slice(offset + 32, 4));
            var isL2 = body[offset + 36] != 0;
            var addrLen = BinaryPrimitives.ReadUInt16LittleEndian(body.Slice(offset + 37, 2));
            offset += 39;
            if (offset + addrLen > body.Length)
            {
                break;
            }

            var addr = Encoding.UTF8.GetString(body.Slice(offset, addrLen));
            offset += addrLen;
            list.Add(new DhtPeerRecord(nodeId, new UnderlayEndpoint(addr, port, isL2), nowTicks));
        }

        return list;
    }
}
