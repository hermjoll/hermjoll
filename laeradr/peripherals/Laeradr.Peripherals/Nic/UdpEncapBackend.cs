using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace Laeradr.Peripherals.Nic;

/// <summary>
/// Read-only hardware NIC underlay status snapshot for <see cref="UdpEncapBackend"/>.
/// Strictly reflects physical/UDP underlay link, NAT endpoint observation, and direct/relayed path counters
/// with zero OS or FLIP cryptographic state.
/// </summary>
public readonly record struct UdpUnderlayStatusSnapshot(
    int ActiveRelayCount,
    IPEndPoint? ObservedReflexiveEndPoint,
    long EndpointObserveResponses,
    long PunchCoordinatesSent,
    long PunchCoordinatesReceived,
    long DirectPromotions,
    long RelayedFramesSent,
    long RelayedFramesReceived,
    long DirectFramesSent,
    long DirectFramesReceived,
    int DirectPeerCount,
    int RelayedPeerCount);

/// <summary>
/// Cross-platform real host UDP/IP encapsulation backend (SPEC-HARDWARE-NIC Section 5.2,
/// SPEC-NETWORK-IP-PROTOCOL Section 7).
/// Encapsulates <c>[NicFrameHeader (24 B) || payload (0..MTU)]</c> inside UDP datagrams via
/// <see cref="UdpClient"/> while keeping IP/UDP, NAT reflexive endpoint observation, coordinated
/// UDP hole-punching, and zero-trust relay forwarding completely hidden below <see cref="NicEdgeActor"/>.
/// </summary>
public sealed class UdpEncapBackend : INicLinkBackend, IDisposable
{
    public const int DefaultMaxLearnedPeers = 1024;
    public static readonly TimeSpan DefaultRelayKeepaliveInterval = TimeSpan.FromSeconds(25);
    public static readonly TimeSpan DefaultPunchRequestCooldown = TimeSpan.FromMilliseconds(250);
    public static readonly TimeSpan DefaultDirectPeerLivenessWindow = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan DefaultPendingPunchTtl = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ObserveNonceTtl = TimeSpan.FromSeconds(30);
    private const int MaxPendingObserveNonces = 64;

    private readonly record struct PendingPunchState(
        ulong Nonce,
        ulong PreviousNonce,
        IPEndPoint CandidateEndPoint,
        long CreatedTicks,
        bool IsRoamChallenge)
    {
        public bool MatchesNonce(ulong candidate) =>
            candidate != 0 && (candidate == Nonce || candidate == PreviousNonce);
    }

    private readonly record struct PendingLivenessProbeState(
        ulong Nonce,
        IPEndPoint ExistingEndPoint,
        long CreatedTicks);

    private readonly UdpClient _udp;
    private readonly Lock _lifecycleLock = new();
    private readonly ConcurrentDictionary<ulong, IPEndPoint> _peers = new();
    private readonly ConcurrentDictionary<ulong, IPEndPoint> _relayedPeers = new();
    private readonly ConcurrentDictionary<IPEndPoint, byte> _bootstrapEndPoints = new();
    private readonly ConcurrentDictionary<IPEndPoint, byte> _relayEndPoints = new();
    private readonly ConcurrentDictionary<ulong, Action<NicFrameHeader, ReadOnlyMemory<byte>>> _endpoints = new();
    private readonly ConcurrentDictionary<ulong, PendingPunchState> _pendingPunches = new();
    private readonly ConcurrentDictionary<ulong, PendingLivenessProbeState> _pendingLivenessProbes = new();
    private readonly ConcurrentDictionary<ulong, long> _lastPunchRequestTicks = new();
    private readonly ConcurrentDictionary<ulong, long> _peerLastDirectRxTicks = new();
    private readonly ConcurrentDictionary<ulong, byte> _promotedPeers = new();
    private readonly ConcurrentDictionary<ulong, long> _pendingObserveNonces = new();
    private readonly CancellationTokenSource _cts;
    private readonly Task _receiveLoopTask;
    private Task? _keepaliveLoopTask;
    private int _maxLearnedPeers = DefaultMaxLearnedPeers;
    private int _relayHopLimit = UdpRelayProtocol.DefaultHopLimit;
    private long _keepaliveIntervalTicks = DefaultRelayKeepaliveInterval.Ticks;
    private long _punchCooldownTicks = DefaultPunchRequestCooldown.Ticks;
    private long _directPeerLivenessWindowTicks = DefaultDirectPeerLivenessWindow.Ticks;
    private long _pendingPunchTtlTicks = DefaultPendingPunchTtl.Ticks;
    private IPEndPoint? _observedReflexiveEndPoint;
    private readonly Lock _advisoryLock = new();
    private UdpRelayEpochMismatchAdvisory? _lastEpochMismatchAdvisory;
    private long _endpointObserveResponses;
    private long _punchCoordinatesSent;
    private long _punchCoordinatesReceived;
    private long _directPromotions;
    private long _relayedFramesSent;
    private long _relayedFramesReceived;
    private long _directFramesSent;
    private long _directFramesReceived;
    private long _epochMismatchAdvisoriesReceived;
    private long _crossEpochDatagramsDropped;
    private int _disposed;

    public UdpEncapBackend(
        IPEndPoint localEndPoint,
        uint linkSpeedMbps = 1_000,
        bool dualMode = false,
        uint networkId = UdpRelayProtocol.DefaultNetworkId,
        uint networkEpoch = UdpRelayProtocol.DefaultNetworkEpoch)
    {
        ArgumentNullException.ThrowIfNull(localEndPoint);
        if (networkId == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(networkId), "NetworkId must be non-zero.");
        }

        if (networkEpoch == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(networkEpoch), "NetworkEpoch must be >= 1.");
        }

        if (dualMode && localEndPoint.AddressFamily != AddressFamily.InterNetworkV6)
        {
            throw new ArgumentException("Dual-mode UDP sockets require an IPv6 local endpoint (e.g. IPAddress.IPv6Any).", nameof(localEndPoint));
        }

        UdpClient? udp = null;
        try
        {
            if (dualMode)
            {
                udp = new UdpClient(AddressFamily.InterNetworkV6);
                udp.Client.DualMode = true;
                udp.Client.Bind(localEndPoint);
            }
            else
            {
                udp = new UdpClient(localEndPoint);
            }

            if (OperatingSystem.IsWindows())
            {
                const int sioUdpConnReset = -1744830452; // IOC_IN | IOC_VENDOR | 12
                udp.Client.IOControl(sioUdpConnReset, [0], null);
            }
        }
        catch
        {
            udp?.Dispose();
            throw;
        }

        _udp = udp;
        LocalEndPoint = (IPEndPoint)_udp.Client.LocalEndPoint!;
        IsDualMode = _udp.Client.AddressFamily == AddressFamily.InterNetworkV6 && _udp.Client.DualMode;
        LinkSpeedMbps = linkSpeedMbps;
        NetworkId = networkId;
        NetworkEpoch = networkEpoch;
        IsLinkUp = true;
        _cts = new CancellationTokenSource();
        var receiveToken = _cts.Token;
        _receiveLoopTask = Task.Run(() => ReceiveLoopAsync(receiveToken));
    }

    public IPEndPoint LocalEndPoint { get; }

    public bool IsDualMode { get; }

    public uint NetworkId { get; }

    public uint NetworkEpoch { get; }

    public bool IsLinkUp { get; set; }

    public uint LinkSpeedMbps { get; set; }

    /// <summary>
    /// When enabled (default), incoming unicast source hardware addresses are automatically
    /// associated with the sender's UDP <see cref="IPEndPoint"/> (L2 MAC learning over UDP).
    /// </summary>
    public bool AutoLearnPeers { get; set; } = true;

    /// <summary>
    /// When enabled (default), peers discovered via a configured WAN relay automatically coordinate
    /// simultaneous UDP hole-punch probes to promote seamlessly from relayed to direct UDP.
    /// </summary>
    public bool EnableHolePunching { get; set; } = true;

    /// <summary>
    /// When enabled (default), an already-direct peer whose outer UDP <see cref="IPEndPoint"/> changes
    /// must pass a direct <see cref="UdpRelayMessageKind.HolePunchProbe"/> return-routability check
    /// before outbound traffic switches to the new endpoint (SPEC-NETWORK-IP-PROTOCOL Section 7.1).
    /// </summary>
    public bool EnforceReturnRoutabilityOnRoam { get; set; } = true;

    /// <summary>
    /// Maximum number of learned entries allowed in the peer table before new auto-learned source
    /// addresses are ignored (updates to existing peers remain permitted).
    /// </summary>
    public int MaxLearnedPeers
    {
        get => Volatile.Read(ref _maxLearnedPeers);
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            Volatile.Write(ref _maxLearnedPeers, value);
        }
    }

    /// <summary>
    /// Outbound <c>hop_limit</c> stamped on client-originated <see cref="UdpRelayMessageKind.RelayForward"/>
    /// envelopes (default <c>1</c>).
    /// </summary>
    public byte RelayHopLimit
    {
        get => (byte)Volatile.Read(ref _relayHopLimit);
        set => Volatile.Write(ref _relayHopLimit, value);
    }

    /// <summary>
    /// Periodic NAT keepalive &amp; reflexive endpoint observation interval (default 25 seconds).
    /// </summary>
    public TimeSpan RelayKeepaliveInterval
    {
        get => TimeSpan.FromTicks(Volatile.Read(ref _keepaliveIntervalTicks));
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(value, TimeSpan.Zero);
            Volatile.Write(ref _keepaliveIntervalTicks, value.Ticks);
        }
    }

    /// <summary>
    /// Minimum per-peer cooldown between outbound <see cref="UdpRelayMessageKind.PunchCoordinate"/> requests.
    /// </summary>
    public TimeSpan PunchRequestCooldown
    {
        get => TimeSpan.FromTicks(Volatile.Read(ref _punchCooldownTicks));
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, TimeSpan.Zero);
            Volatile.Write(ref _punchCooldownTicks, value.Ticks);
        }
    }

    /// <summary>
    /// Direct-peer liveness window during which an active direct endpoint is protected against
    /// unauthenticated roam challenges from alternative source endpoints (default 5 seconds).
    /// </summary>
    public TimeSpan DirectPeerLivenessWindow
    {
        get => TimeSpan.FromTicks(Volatile.Read(ref _directPeerLivenessWindowTicks));
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, TimeSpan.Zero);
            Volatile.Write(ref _directPeerLivenessWindowTicks, value.Ticks);
        }
    }

    /// <summary>
    /// Expiration lifetime for pending hole-punch and roam challenge nonces (default 10 seconds).
    /// </summary>
    public TimeSpan PendingPunchTtl
    {
        get => TimeSpan.FromTicks(Volatile.Read(ref _pendingPunchTtlTicks));
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(value, TimeSpan.Zero);
            Volatile.Write(ref _pendingPunchTtlTicks, value.Ticks);
        }
    }

    public IPEndPoint? ObservedReflexiveEndPoint => Volatile.Read(ref _observedReflexiveEndPoint);

    public int ActiveRelayCount => _relayEndPoints.Count;

    public long EndpointObserveResponses => Volatile.Read(ref _endpointObserveResponses);

    public long PunchCoordinatesSent => Volatile.Read(ref _punchCoordinatesSent);

    public long PunchCoordinatesReceived => Volatile.Read(ref _punchCoordinatesReceived);

    public long DirectPromotions => Volatile.Read(ref _directPromotions);

    public long RelayedFramesSent => Volatile.Read(ref _relayedFramesSent);

    public long RelayedFramesReceived => Volatile.Read(ref _relayedFramesReceived);

    public long DirectFramesSent => Volatile.Read(ref _directFramesSent);

    public long DirectFramesReceived => Volatile.Read(ref _directFramesReceived);

    public long EpochMismatchAdvisoriesReceived => Volatile.Read(ref _epochMismatchAdvisoriesReceived);

    public long CrossEpochDatagramsDropped => Volatile.Read(ref _crossEpochDatagramsDropped);

    public UdpRelayEpochMismatchAdvisory? LastEpochMismatchAdvisory
    {
        get
        {
            lock (_advisoryLock)
            {
                return _lastEpochMismatchAdvisory;
            }
        }
    }

    public UdpUnderlayStatusSnapshot GetUnderlayStatusSnapshot() =>
        new(
            ActiveRelayCount: _relayEndPoints.Count,
            ObservedReflexiveEndPoint: Volatile.Read(ref _observedReflexiveEndPoint),
            EndpointObserveResponses: Volatile.Read(ref _endpointObserveResponses),
            PunchCoordinatesSent: Volatile.Read(ref _punchCoordinatesSent),
            PunchCoordinatesReceived: Volatile.Read(ref _punchCoordinatesReceived),
            DirectPromotions: Volatile.Read(ref _directPromotions),
            RelayedFramesSent: Volatile.Read(ref _relayedFramesSent),
            RelayedFramesReceived: Volatile.Read(ref _relayedFramesReceived),
            DirectFramesSent: Volatile.Read(ref _directFramesSent),
            DirectFramesReceived: Volatile.Read(ref _directFramesReceived),
            DirectPeerCount: _peers.Count,
            RelayedPeerCount: _relayedPeers.Count);

    public void AddPeer(ulong peerHwAddr, IPEndPoint remoteEndPoint)
    {
        var normalized = NormalizeAndValidateRemoteEndPoint(remoteEndPoint, nameof(remoteEndPoint));
        _peers[peerHwAddr] = normalized;
        _peerLastDirectRxTicks[peerHwAddr] = Stopwatch.GetTimestamp();
        _relayedPeers.TryRemove(peerHwAddr, out _);
        _pendingLivenessProbes.TryRemove(peerHwAddr, out _);
    }

    public bool RemovePeer(ulong peerHwAddr)
    {
        var r1 = _peers.TryRemove(peerHwAddr, out _);
        var r2 = _relayedPeers.TryRemove(peerHwAddr, out _);
        _pendingPunches.TryRemove(peerHwAddr, out _);
        _pendingLivenessProbes.TryRemove(peerHwAddr, out _);
        _promotedPeers.TryRemove(peerHwAddr, out _);
        _lastPunchRequestTicks.TryRemove(peerHwAddr, out _);
        _peerLastDirectRxTicks.TryRemove(peerHwAddr, out _);
        return r1 || r2;
    }

    public bool TryGetPeerEndPoint(ulong peerHwAddr, out IPEndPoint? remoteEndPoint) =>
        _peers.TryGetValue(peerHwAddr, out remoteEndPoint);

    public UdpPeerPathKind GetPeerPathKind(ulong peerHwAddr)
    {
        if (_peers.ContainsKey(peerHwAddr))
        {
            return UdpPeerPathKind.Direct;
        }

        if (_relayedPeers.ContainsKey(peerHwAddr))
        {
            return UdpPeerPathKind.Relayed;
        }

        return UdpPeerPathKind.Unknown;
    }

    /// <summary>
    /// Registers a remote UDP endpoint to receive L2 broadcast/multicast discovery frames even before
    /// its 64-bit NIC hardware address is known.
    /// </summary>
    public void AddBootstrapEndPoint(IPEndPoint remoteEndPoint)
    {
        var normalized = NormalizeAndValidateRemoteEndPoint(remoteEndPoint, nameof(remoteEndPoint));
        if (!IsSelfEndPoint(normalized))
        {
            _bootstrapEndPoints[normalized] = 0;
        }
    }

    public bool RemoveBootstrapEndPoint(IPEndPoint remoteEndPoint)
    {
        ArgumentNullException.ThrowIfNull(remoteEndPoint);
        var key = NormalizeKey(remoteEndPoint);
        return _bootstrapEndPoints.TryRemove(key, out _);
    }

    public IReadOnlyCollection<IPEndPoint> SnapshotBootstrapEndPoints() => [.. _bootstrapEndPoints.Keys];

    /// <summary>
    /// Registers a zero-trust headless FLIP UDP relay endpoint (<c>--relay &lt;host:port&gt;</c>),
    /// starts periodic NAT keepalives, and immediately issues an <see cref="UdpRelayMessageKind.EndpointObserve"/>
    /// probe for all attached local NIC hardware addresses.
    /// </summary>
    public void AddRelayEndPoint(IPEndPoint relayEndPoint)
    {
        var normalized = NormalizeAndValidateRemoteEndPoint(relayEndPoint, nameof(relayEndPoint));
        if (IsSelfEndPoint(normalized))
        {
            throw new ArgumentException("Relay UDP endpoint cannot point to the local backend socket.", nameof(relayEndPoint));
        }

        _relayEndPoints[normalized] = 0;
        EnsureKeepaliveLoopStarted();
        SendEndpointObserveToRelay(normalized);
    }

    public bool RemoveRelayEndPoint(IPEndPoint relayEndPoint)
    {
        ArgumentNullException.ThrowIfNull(relayEndPoint);
        var key = NormalizeKey(relayEndPoint);
        return _relayEndPoints.TryRemove(key, out _);
    }

    public IReadOnlyCollection<IPEndPoint> SnapshotRelayEndPoints() => [.. _relayEndPoints.Keys];

    /// <summary>
    /// Immediately emits <see cref="UdpRelayMessageKind.EndpointObserve"/> probes to all configured
    /// relays for every attached local NIC hardware address.
    /// </summary>
    public void TriggerRelayObserveAndKeepalive()
    {
        if (!IsLinkUp || Volatile.Read(ref _disposed) != 0 || _relayEndPoints.IsEmpty)
        {
            return;
        }

        foreach (var relayEp in _relayEndPoints.Keys)
        {
            SendEndpointObserveToRelay(relayEp);
        }
    }

    /// <summary>
    /// Requests coordinated simultaneous UDP hole-punching toward <paramref name="targetHwAddr"/>
    /// through its active relay (or all configured relays if not yet bound).
    /// </summary>
    public void RequestHolePunch(ulong targetHwAddr)
    {
        if (!IsLinkUp || Volatile.Read(ref _disposed) != 0 || !UdpRelayProtocol.IsValidUnicastHwAddr(targetHwAddr))
        {
            return;
        }

        if (_relayedPeers.TryGetValue(targetHwAddr, out var relayEp))
        {
            foreach (var localHw in _endpoints.Keys)
            {
                if (localHw != targetHwAddr)
                {
                    SendPunchCoordinateRequest(localHw, targetHwAddr, relayEp);
                }
            }

            return;
        }

        foreach (var configuredRelay in _relayEndPoints.Keys)
        {
            foreach (var localHw in _endpoints.Keys)
            {
                if (localHw != targetHwAddr)
                {
                    SendPunchCoordinateRequest(localHw, targetHwAddr, configuredRelay);
                }
            }
        }
    }

    public void AttachEndpoint(
        ulong hwAddr,
        ushort edgeTileId,
        Action<NicFrameHeader, ReadOnlyMemory<byte>> onReceiveFrame)
    {
        ArgumentNullException.ThrowIfNull(onReceiveFrame);
        _endpoints[hwAddr] = onReceiveFrame;

        if (!_relayEndPoints.IsEmpty && UdpRelayProtocol.IsValidUnicastHwAddr(hwAddr))
        {
            foreach (var relayEp in _relayEndPoints.Keys)
            {
                SendEndpointObserve(hwAddr, relayEp);
            }
        }
    }

    public void DetachEndpoint(ulong hwAddr) => _endpoints.TryRemove(hwAddr, out _);

    public TxStatus Transmit(NicFrameHeader header, ReadOnlySpan<byte> payload, ulong txSequence)
    {
        if (!IsLinkUp || Volatile.Read(ref _disposed) != 0)
        {
            return TxStatus.LinkDown;
        }

        var datagram = new byte[NicFrameHeader.ByteSize + payload.Length];
        header.WriteTo(datagram.AsSpan(0, NicFrameHeader.ByteSize));
        if (!payload.IsEmpty)
        {
            payload.CopyTo(datagram.AsSpan(NicFrameHeader.ByteSize));
        }

        try
        {
            if (header.IsBroadcast || header.IsMulticast)
            {
                HashSet<IPEndPoint>? sent = null;
                foreach (var pair in _peers)
                {
                    if (pair.Key == header.SrcAddr || IsSelfEndPoint(pair.Value))
                    {
                        continue;
                    }

                    sent ??= [];
                    if (sent.Add(pair.Value))
                    {
                        if (!TrySendDatagram(datagram, pair.Value))
                        {
                            return TxStatus.LinkDown;
                        }

                        Interlocked.Increment(ref _directFramesSent);
                    }
                }

                foreach (var remoteBoot in _bootstrapEndPoints.Keys)
                {
                    if (IsSelfEndPoint(remoteBoot))
                    {
                        continue;
                    }

                    sent ??= [];
                    if (sent.Add(remoteBoot))
                    {
                        if (!TrySendDatagram(datagram, remoteBoot))
                        {
                            return TxStatus.LinkDown;
                        }

                        Interlocked.Increment(ref _directFramesSent);
                    }
                }

                if (!_relayEndPoints.IsEmpty && UdpRelayProtocol.IsValidUnicastHwAddr(header.SrcAddr))
                {
                    var relayEnvelope = UdpRelayProtocol.EncodeRelayForward(
                        RelayHopLimit,
                        header.SrcAddr,
                        header.DstAddr,
                        datagram,
                        NetworkId,
                        NetworkEpoch);
                    foreach (var relayEp in _relayEndPoints.Keys)
                    {
                        if (!TrySendDatagram(relayEnvelope, relayEp))
                        {
                            return TxStatus.LinkDown;
                        }

                        Interlocked.Increment(ref _relayedFramesSent);
                    }
                }

                return TxStatus.Sent;
            }

            if (_peers.TryGetValue(header.DstAddr, out var remote))
            {
                _udp.Send(datagram, datagram.Length, remote);
                Interlocked.Increment(ref _directFramesSent);
                return TxStatus.Sent;
            }

            if (_relayedPeers.TryGetValue(header.DstAddr, out var peerRelayEp)
                && UdpRelayProtocol.IsValidUnicastHwAddr(header.SrcAddr))
            {
                var relayEnvelope = UdpRelayProtocol.EncodeRelayForward(
                    RelayHopLimit,
                    header.SrcAddr,
                    header.DstAddr,
                    datagram,
                    NetworkId,
                    NetworkEpoch);
                if (!TrySendDatagram(relayEnvelope, peerRelayEp))
                {
                    return TxStatus.LinkDown;
                }

                Interlocked.Increment(ref _relayedFramesSent);
                if (EnableHolePunching)
                {
                    MaybeRequestPunchCoordinate(header.SrcAddr, header.DstAddr, peerRelayEp);
                }

                return TxStatus.Sent;
            }

            if (!_relayEndPoints.IsEmpty && UdpRelayProtocol.IsValidUnicastHwAddr(header.SrcAddr))
            {
                var relayEnvelope = UdpRelayProtocol.EncodeRelayForward(
                    RelayHopLimit,
                    header.SrcAddr,
                    header.DstAddr,
                    datagram,
                    NetworkId,
                    NetworkEpoch);
                foreach (var relayEp in _relayEndPoints.Keys)
                {
                    if (!TrySendDatagram(relayEnvelope, relayEp))
                    {
                        return TxStatus.LinkDown;
                    }

                    Interlocked.Increment(ref _relayedFramesSent);
                }
            }

            return TxStatus.Sent;
        }
        catch (ObjectDisposedException)
        {
            return TxStatus.LinkDown;
        }
        catch (SocketException)
        {
            return Volatile.Read(ref _disposed) != 0 ? TxStatus.LinkDown : TxStatus.Dropped;
        }
    }

    public void Dispose()
    {
        Task? keepaliveTask;
        lock (_lifecycleLock)
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            IsLinkUp = false;
            _cts.Cancel();
            keepaliveTask = _keepaliveLoopTask;
        }

        _udp.Dispose();
        try
        {
            _receiveLoopTask.Wait(TimeSpan.FromSeconds(1));
        }
        catch (AggregateException)
        {
            // Expected cancellation / socket closure during disposal.
        }

        if (keepaliveTask is not null)
        {
            try
            {
                keepaliveTask.Wait(TimeSpan.FromSeconds(1));
            }
            catch (AggregateException)
            {
                // Expected cancellation during disposal.
            }
        }

        _cts.Dispose();
    }

    private void EnsureKeepaliveLoopStarted()
    {
        lock (_lifecycleLock)
        {
            if (Volatile.Read(ref _disposed) != 0 || _keepaliveLoopTask is not null)
            {
                return;
            }

            var token = _cts.Token;
            _keepaliveLoopTask = Task.Run(() => KeepaliveLoopAsync(token));
        }
    }

    private bool TryGetLifecycleToken(out CancellationToken token)
    {
        lock (_lifecycleLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                token = default;
                return false;
            }

            try
            {
                token = _cts.Token;
                return true;
            }
            catch (ObjectDisposedException)
            {
                token = default;
                return false;
            }
        }
    }

    private async Task KeepaliveLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
        {
            try
            {
                await Task.Delay(RelayKeepaliveInterval, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (Volatile.Read(ref _disposed) != 0)
            {
                break;
            }

            TriggerRelayObserveAndKeepalive();
        }
    }

    private void SendEndpointObserveToRelay(IPEndPoint relayEndPoint)
    {
        if (!IsLinkUp || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        foreach (var localHw in _endpoints.Keys)
        {
            if (UdpRelayProtocol.IsValidUnicastHwAddr(localHw))
            {
                SendEndpointObserve(localHw, relayEndPoint);
            }
        }
    }

    private void SendEndpointObserve(ulong localHwAddr, IPEndPoint relayEndPoint)
    {
        var nowTicks = Stopwatch.GetTimestamp();
        if (_pendingObserveNonces.Count >= MaxPendingObserveNonces)
        {
            var ttlTicks = (long)(ObserveNonceTtl.TotalSeconds * Stopwatch.Frequency);
            foreach (var pair in _pendingObserveNonces)
            {
                if (nowTicks - pair.Value > ttlTicks)
                {
                    _pendingObserveNonces.TryRemove(new KeyValuePair<ulong, long>(pair.Key, pair.Value));
                }
            }

            if (_pendingObserveNonces.Count >= MaxPendingObserveNonces)
            {
                EvictOldestTimestampEntry(_pendingObserveNonces);
            }
        }

        var nonce = GenerateNonZeroNonce();
        _pendingObserveNonces[nonce] = nowTicks;
        var pkt = UdpRelayProtocol.EncodeEndpointObserve(localHwAddr, nonce, NetworkId, NetworkEpoch);
        _ = TrySendDatagram(pkt, relayEndPoint);
    }

    private void MaybeRequestPunchCoordinate(ulong localHwAddr, ulong targetHwAddr, IPEndPoint relayEndPoint)
    {
        if (_peers.ContainsKey(targetHwAddr))
        {
            return;
        }

        var nowTicks = Stopwatch.GetTimestamp();
        var cooldownStopwatchTicks = (long)(PunchRequestCooldown.TotalSeconds * Stopwatch.Frequency);
        if (_lastPunchRequestTicks.TryGetValue(targetHwAddr, out var prevTicks)
            && nowTicks - prevTicks < cooldownStopwatchTicks)
        {
            return;
        }

        var maxCap = Math.Max(16, MaxLearnedPeers);
        if (_lastPunchRequestTicks.Count >= maxCap && !_lastPunchRequestTicks.ContainsKey(targetHwAddr))
        {
            PruneExpiredPunchCooldowns(nowTicks, cooldownStopwatchTicks);
            if (_lastPunchRequestTicks.Count >= maxCap)
            {
                EvictOldestTimestampEntry(_lastPunchRequestTicks);
            }
        }

        _lastPunchRequestTicks[targetHwAddr] = nowTicks;
        SendPunchCoordinateRequest(localHwAddr, targetHwAddr, relayEndPoint);
    }

    private void SendPunchCoordinateRequest(ulong localHwAddr, ulong targetHwAddr, IPEndPoint relayEndPoint)
    {
        var nonce = GenerateNonZeroNonce();
        var pkt = UdpRelayProtocol.EncodePunchRequest(localHwAddr, targetHwAddr, nonce, NetworkId, NetworkEpoch);
        if (TrySendDatagram(pkt, relayEndPoint))
        {
            Interlocked.Increment(ref _punchCoordinatesSent);
        }
    }

    private async Task SendPunchBurstAsync(
        ulong localHwAddr,
        ulong peerHwAddr,
        ulong punchNonce,
        IPEndPoint candidateEndPoint,
        CancellationToken cancellationToken)
    {
        int[] retryDelaysMs = [25, 65];
        var probe = UdpRelayProtocol.EncodeHolePunchProbe(localHwAddr, peerHwAddr, punchNonce, isAck: false, NetworkId, NetworkEpoch);
        foreach (var delayMs in retryDelaysMs)
        {
            try
            {
                await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (Volatile.Read(ref _disposed) != 0 || _peers.ContainsKey(peerHwAddr))
            {
                return;
            }

            if (!_pendingPunches.TryGetValue(peerHwAddr, out var current) || !current.MatchesNonce(punchNonce))
            {
                return;
            }

            _ = TrySendDatagram(probe, candidateEndPoint);
        }
    }

    private IPEndPoint NormalizeKey(IPEndPoint remoteEndPoint) =>
        IsDualMode && remoteEndPoint.AddressFamily == AddressFamily.InterNetwork
            ? new IPEndPoint(remoteEndPoint.Address.MapToIPv6(), remoteEndPoint.Port)
            : remoteEndPoint;

    private bool TryNormalizeCompatibleEndPoint(IPEndPoint remoteEndPoint, out IPEndPoint normalized)
    {
        normalized = null!;
        if (remoteEndPoint.Port is < 1 or > 65535)
        {
            return false;
        }

        var addr = remoteEndPoint.Address;
        if (IsDualMode)
        {
            if (addr.AddressFamily == AddressFamily.InterNetwork)
            {
                normalized = new IPEndPoint(addr.MapToIPv6(), remoteEndPoint.Port);
                return true;
            }

            if (addr.AddressFamily == AddressFamily.InterNetworkV6)
            {
                normalized = remoteEndPoint;
                return true;
            }

            return false;
        }

        if (addr.IsIPv4MappedToIPv6 && _udp.Client.AddressFamily == AddressFamily.InterNetwork)
        {
            normalized = new IPEndPoint(addr.MapToIPv4(), remoteEndPoint.Port);
            return true;
        }

        if (addr.AddressFamily != _udp.Client.AddressFamily)
        {
            return false;
        }

        normalized = remoteEndPoint;
        return true;
    }

    private IPEndPoint NormalizeAndValidateRemoteEndPoint(IPEndPoint remoteEndPoint, string paramName)
    {
        ArgumentNullException.ThrowIfNull(remoteEndPoint, paramName);
        if (remoteEndPoint.Port is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(paramName, remoteEndPoint.Port, "Remote UDP endpoint port must be in 1..65535.");
        }

        var addr = remoteEndPoint.Address;
        if (addr.Equals(IPAddress.Any) || addr.Equals(IPAddress.IPv6Any) || addr.Equals(IPAddress.None))
        {
            throw new ArgumentException($"Remote UDP endpoint address '{addr}' cannot be a wildcard or none address.", paramName);
        }

        if (addr.IsIPv4MappedToIPv6)
        {
            var mappedV4 = addr.MapToIPv4();
            if (mappedV4.Equals(IPAddress.Any) || mappedV4.Equals(IPAddress.None))
            {
                throw new ArgumentException($"Remote UDP endpoint address '{addr}' cannot be a wildcard or none address.", paramName);
            }
        }

        if (IsDualMode)
        {
            return addr.AddressFamily switch
            {
                AddressFamily.InterNetwork => new IPEndPoint(addr.MapToIPv6(), remoteEndPoint.Port),
                AddressFamily.InterNetworkV6 => remoteEndPoint,
                _ => throw new ArgumentException($"Unsupported remote UDP address family {addr.AddressFamily}.", paramName),
            };
        }

        if (addr.AddressFamily != _udp.Client.AddressFamily)
        {
            throw new ArgumentException(
                $"Remote UDP endpoint address family {addr.AddressFamily} is incompatible with local socket family {_udp.Client.AddressFamily}.",
                paramName);
        }

        return remoteEndPoint;
    }

    private bool IsSelfEndPoint(IPEndPoint remoteEndPoint)
    {
        if (remoteEndPoint.Port != LocalEndPoint.Port)
        {
            return false;
        }

        if (remoteEndPoint.Equals(LocalEndPoint))
        {
            return true;
        }

        var remoteAddr = remoteEndPoint.Address.IsIPv4MappedToIPv6
            ? remoteEndPoint.Address.MapToIPv4()
            : remoteEndPoint.Address;
        var localAddr = LocalEndPoint.Address.IsIPv4MappedToIPv6
            ? LocalEndPoint.Address.MapToIPv4()
            : LocalEndPoint.Address;

        if (remoteAddr.Equals(localAddr))
        {
            return true;
        }

        if (LocalEndPoint.Address.Equals(IPAddress.Any) || LocalEndPoint.Address.Equals(IPAddress.IPv6Any))
        {
            return IPAddress.IsLoopback(remoteAddr);
        }

        return false;
    }

    private bool TrySendDatagram(byte[] datagram, IPEndPoint remoteEndPoint)
    {
        try
        {
            _udp.Send(datagram, datagram.Length, remoteEndPoint);
            return true;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
        catch (SocketException)
        {
            // Ignore per-endpoint transient/unreachable socket errors (e.g. ICMP Port Unreachable
            // on an unbound localhost discovery port) so remaining peers/bootstrap targets still receive it.
            return Volatile.Read(ref _disposed) == 0;
        }
    }

    private async Task ReceiveLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
        {
            UdpReceiveResult result;
            try
            {
                result = await _udp.ReceiveAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                if (cancellationToken.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
                {
                    break;
                }

                continue;
            }

            if (Volatile.Read(ref _disposed) != 0)
            {
                break;
            }

            var buffer = result.Buffer;
            var remoteEndPoint = NormalizeKey(result.RemoteEndPoint);

            if (UdpRelayProtocol.IsRelayEnvelope(buffer))
            {
                HandleRelayUnderlayDatagram(buffer, remoteEndPoint);
                continue;
            }

            if (buffer.Length < NicFrameHeader.ByteSize)
            {
                continue;
            }

            var header = NicFrameHeader.ReadFrom(buffer);
            if (header.PayloadLength != buffer.Length - NicFrameHeader.ByteSize)
            {
                continue;
            }

            Interlocked.Increment(ref _directFramesReceived);

            if (AutoLearnPeers
                && UdpRelayProtocol.IsValidUnicastHwAddr(header.SrcAddr)
                && !_endpoints.ContainsKey(header.SrcAddr)
                && !IsSelfEndPoint(remoteEndPoint))
            {
                var nowTicks = Stopwatch.GetTimestamp();
                if (_peers.TryGetValue(header.SrcAddr, out var existingEp))
                {
                    if (existingEp.Equals(remoteEndPoint))
                    {
                        _peerLastDirectRxTicks[header.SrcAddr] = nowTicks;
                    }
                    else if (EnforceReturnRoutabilityOnRoam)
                    {
                        HandleDirectPeerEndpointChange(header.SrcAddr, existingEp, remoteEndPoint, nowTicks);
                    }
                    else
                    {
                        _peers[header.SrcAddr] = remoteEndPoint;
                        _peerLastDirectRxTicks[header.SrcAddr] = nowTicks;
                    }
                }
                else if (!_relayedPeers.ContainsKey(header.SrcAddr) && _peers.Count < MaxLearnedPeers)
                {
                    _peers[header.SrcAddr] = remoteEndPoint;
                    _peerLastDirectRxTicks[header.SrcAddr] = nowTicks;
                }
            }

            DeliverL2Frame(header, buffer.AsMemory(NicFrameHeader.ByteSize, header.PayloadLength));
        }
    }

    private void HandleRelayUnderlayDatagram(byte[] buffer, IPEndPoint remoteEndPoint)
    {
        if (!UdpRelayProtocol.TryPeekKind(buffer, out var kind, out _))
        {
            return;
        }

        switch (kind)
        {
            case UdpRelayMessageKind.EndpointReport:
                HandleEndpointReport(buffer, remoteEndPoint);
                break;

            case UdpRelayMessageKind.PunchCoordinate:
                HandlePunchInstruction(buffer, remoteEndPoint);
                break;

            case UdpRelayMessageKind.HolePunchProbe:
                HandleHolePunchProbe(buffer, remoteEndPoint);
                break;

            case UdpRelayMessageKind.RelayForward:
                HandleRelayForward(buffer, remoteEndPoint);
                break;

            case UdpRelayMessageKind.EpochMismatchAdvisory:
                HandleEpochMismatchAdvisory(buffer, remoteEndPoint);
                break;

            default:
                break;
        }
    }

    private void HandleEpochMismatchAdvisory(byte[] buffer, IPEndPoint remoteEndPoint)
    {
        if (!_relayEndPoints.ContainsKey(remoteEndPoint)
            || !UdpRelayProtocol.TryDecodeEpochMismatchAdvisory(buffer, out var advisory))
        {
            return;
        }

        // Reject self-contradictory advisories where the relay claims the exact same (NetworkId, NetworkEpoch)
        // or where ReasonCode contradicts the matching domain coordinate!
        if (advisory.RelayNetworkId == NetworkId && advisory.RelayNetworkEpoch == NetworkEpoch)
        {
            return;
        }

        if (advisory.ReasonCode == UdpRelayProtocol.ReasonNetworkIdMismatch
            && advisory.RelayNetworkId == NetworkId)
        {
            return;
        }

        if (advisory.ReasonCode == UdpRelayProtocol.ReasonNetworkEpochMismatch
            && advisory.RelayNetworkEpoch == NetworkEpoch)
        {
            return;
        }

        lock (_advisoryLock)
        {
            _lastEpochMismatchAdvisory = advisory;
        }

        Interlocked.Increment(ref _epochMismatchAdvisoriesReceived);
    }

    private void HandleEndpointReport(byte[] buffer, IPEndPoint remoteEndPoint)
    {
        if (!_relayEndPoints.ContainsKey(remoteEndPoint)
            || !UdpRelayProtocol.TryDecodeEndpointReport(buffer, out var report))
        {
            return;
        }

        if (report.NetworkId != NetworkId || report.NetworkEpoch != NetworkEpoch)
        {
            Interlocked.Increment(ref _crossEpochDatagramsDropped);
            return;
        }

        if (report.EchoNonce == 0 || !_pendingObserveNonces.TryRemove(report.EchoNonce, out var sentTicks))
        {
            return;
        }

        var ttlTicks = (long)(ObserveNonceTtl.TotalSeconds * Stopwatch.Frequency);
        if (Stopwatch.GetTimestamp() - sentTicks > ttlTicks)
        {
            return;
        }

        Interlocked.Increment(ref _endpointObserveResponses);
        Volatile.Write(ref _observedReflexiveEndPoint, report.ObservedEndPoint);
    }

    private void HandlePunchInstruction(byte[] buffer, IPEndPoint remoteEndPoint)
    {
        if (!EnableHolePunching
            || !_relayEndPoints.ContainsKey(remoteEndPoint)
            || !UdpRelayProtocol.TryDecodePunchInstruction(buffer, out var inst)
            || !_endpoints.ContainsKey(inst.RecipientHwAddr))
        {
            return;
        }

        if (inst.NetworkId != NetworkId || inst.NetworkEpoch != NetworkEpoch)
        {
            Interlocked.Increment(ref _crossEpochDatagramsDropped);
            return;
        }

        if (!TryNormalizeCompatibleEndPoint(inst.PeerEndPoint, out var candidateEp) || IsSelfEndPoint(candidateEp))
        {
            return;
        }

        Interlocked.Increment(ref _punchCoordinatesReceived);
        var nowTicks = Stopwatch.GetTimestamp();
        var maxPending = Math.Max(16, MaxLearnedPeers);
        if (_pendingPunches.Count >= maxPending && !_pendingPunches.ContainsKey(inst.PeerHwAddr))
        {
            PruneExpiredPendingPunches(nowTicks);
            if (_pendingPunches.Count >= maxPending)
            {
                return;
            }
        }

        var punchTtlTicks = GetPendingPunchTtlStopwatchTicks();
        var prevNonce = _pendingPunches.TryGetValue(inst.PeerHwAddr, out var existingPunch)
            && !existingPunch.IsRoamChallenge
            && nowTicks - existingPunch.CreatedTicks <= punchTtlTicks
            ? existingPunch.Nonce
            : 0UL;
        _pendingPunches[inst.PeerHwAddr] = new PendingPunchState(
            inst.PunchNonce,
            prevNonce,
            candidateEp,
            nowTicks,
            IsRoamChallenge: false);

        var probe = UdpRelayProtocol.EncodeHolePunchProbe(
            inst.RecipientHwAddr,
            inst.PeerHwAddr,
            inst.PunchNonce,
            isAck: false,
            NetworkId,
            NetworkEpoch);
        _ = TrySendDatagram(probe, candidateEp);
        if (TryGetLifecycleToken(out var token))
        {
            _ = Task.Run(() => SendPunchBurstAsync(inst.RecipientHwAddr, inst.PeerHwAddr, inst.PunchNonce, candidateEp, token));
        }
    }

    private void HandleHolePunchProbe(byte[] buffer, IPEndPoint remoteEndPoint)
    {
        if (!UdpRelayProtocol.TryDecodeHolePunchProbe(buffer, out var probe)
            || !_endpoints.ContainsKey(probe.DstHwAddr)
            || IsSelfEndPoint(remoteEndPoint))
        {
            return;
        }

        if (probe.NetworkId != NetworkId || probe.NetworkEpoch != NetworkEpoch)
        {
            Interlocked.Increment(ref _crossEpochDatagramsDropped);
            return;
        }

        var nowTicks = Stopwatch.GetTimestamp();
        var punchTtlTicks = GetPendingPunchTtlStopwatchTicks();

        var hasPending = _pendingPunches.TryGetValue(probe.SrcHwAddr, out var pending);
        if (hasPending && nowTicks - pending.CreatedTicks > punchTtlTicks)
        {
            _pendingPunches.TryRemove(new KeyValuePair<ulong, PendingPunchState>(probe.SrcHwAddr, pending));
            hasPending = false;
            pending = default;
        }

        if (!probe.IsAck)
        {
            var nonceMatchesPending = hasPending && pending.MatchesNonce(probe.PunchNonce);
            var isKnownPeer = _peers.ContainsKey(probe.SrcHwAddr) || _relayedPeers.ContainsKey(probe.SrcHwAddr);
            if (!nonceMatchesPending && !isKnownPeer)
            {
                return;
            }

            // Echo direct ACK proving reachability from remoteEndPoint!
            var ack = UdpRelayProtocol.EncodeHolePunchProbe(probe.DstHwAddr, probe.SrcHwAddr, probe.PunchNonce, isAck: true, NetworkId, NetworkEpoch);
            _ = TrySendDatagram(ack, remoteEndPoint);

            // During simultaneous punch, if our own direct path to peer isn't confirmed yet, also send a direct probe back
            // to the exact observed remoteEndPoint so peer echoes ACK to confirm bidirectional reachability!
            if (nonceMatchesPending && !pending.IsRoamChallenge && !_peers.ContainsKey(probe.SrcHwAddr))
            {
                var reciprocal = UdpRelayProtocol.EncodeHolePunchProbe(probe.DstHwAddr, probe.SrcHwAddr, probe.PunchNonce, isAck: false, NetworkId, NetworkEpoch);
                _ = TrySendDatagram(reciprocal, remoteEndPoint);
            }

            return;
        }

        // First check if this ACK confirms liveness of the existing direct endpoint (defeating roam hijack)!
        if (_pendingLivenessProbes.TryGetValue(probe.SrcHwAddr, out var livenessProbe))
        {
            if (nowTicks - livenessProbe.CreatedTicks > punchTtlTicks)
            {
                _pendingLivenessProbes.TryRemove(new KeyValuePair<ulong, PendingLivenessProbeState>(probe.SrcHwAddr, livenessProbe));
            }
            else if (probe.PunchNonce == livenessProbe.Nonce
                && livenessProbe.ExistingEndPoint.Equals(remoteEndPoint))
            {
                _pendingLivenessProbes.TryRemove(new KeyValuePair<ulong, PendingLivenessProbeState>(probe.SrcHwAddr, livenessProbe));
                _peerLastDirectRxTicks[probe.SrcHwAddr] = nowTicks;
                if (hasPending && pending.IsRoamChallenge)
                {
                    _pendingPunches.TryRemove(new KeyValuePair<ulong, PendingPunchState>(probe.SrcHwAddr, pending));
                }

                return;
            }
        }

        // Direct ACK: strictly verify matching non-expired pending nonce BEFORE promoting/updating outbound direct endpoint!
        if (!hasPending || !pending.MatchesNonce(probe.PunchNonce))
        {
            return;
        }

        if (pending.IsRoamChallenge)
        {
            if (!pending.CandidateEndPoint.Equals(remoteEndPoint) || IsDirectPeerFresh(probe.SrcHwAddr, nowTicks))
            {
                return;
            }
        }

        if (!_peers.ContainsKey(probe.SrcHwAddr) && _peers.Count >= MaxLearnedPeers)
        {
            return;
        }

        _pendingPunches.TryRemove(new KeyValuePair<ulong, PendingPunchState>(probe.SrcHwAddr, pending));
        _pendingLivenessProbes.TryRemove(probe.SrcHwAddr, out _);
        _peerLastDirectRxTicks[probe.SrcHwAddr] = nowTicks;
        if (!pending.IsRoamChallenge && _promotedPeers.TryAdd(probe.SrcHwAddr, 0))
        {
            Interlocked.Increment(ref _directPromotions);
        }

        // Publish Direct peer route after _directPromotions and _peerLastDirectRxTicks so any observer
        // seeing GetPeerPathKind(...) == Direct immediately observes DirectPromotions >= 1.
        _peers[probe.SrcHwAddr] = remoteEndPoint;
        _relayedPeers.TryRemove(probe.SrcHwAddr, out _);
    }

    private void HandleRelayForward(byte[] buffer, IPEndPoint remoteEndPoint)
    {
        if (!_relayEndPoints.ContainsKey(remoteEndPoint)
            || !UdpRelayProtocol.TryDecodeRelayForward(buffer, out var env))
        {
            return;
        }

        if (env.NetworkId != NetworkId || env.NetworkEpoch != NetworkEpoch)
        {
            Interlocked.Increment(ref _crossEpochDatagramsDropped);
            return;
        }

        var opaque = env.OpaquePayload;
        if (opaque.Length < NicFrameHeader.ByteSize)
        {
            return;
        }

        var innerHeader = NicFrameHeader.ReadFrom(opaque.Span);
        if (innerHeader.PayloadLength != opaque.Length - NicFrameHeader.ByteSize
            || innerHeader.SrcAddr != env.SrcHwAddr)
        {
            return;
        }

        Interlocked.Increment(ref _relayedFramesReceived);

        if (!_peers.ContainsKey(env.SrcHwAddr)
            && !_endpoints.ContainsKey(env.SrcHwAddr)
            && (_relayedPeers.ContainsKey(env.SrcHwAddr) || _relayedPeers.Count < MaxLearnedPeers))
        {
            _relayedPeers[env.SrcHwAddr] = remoteEndPoint;
            if (EnableHolePunching)
            {
                foreach (var localHw in _endpoints.Keys)
                {
                    if (localHw != env.SrcHwAddr)
                    {
                        MaybeRequestPunchCoordinate(localHw, env.SrcHwAddr, remoteEndPoint);
                    }
                }
            }
        }

        var innerPayload = innerHeader.PayloadLength == 0
            ? ReadOnlyMemory<byte>.Empty
            : opaque.Slice(NicFrameHeader.ByteSize, innerHeader.PayloadLength);
        DeliverL2Frame(innerHeader, innerPayload);
    }

    private void HandleDirectPeerEndpointChange(
        ulong peerHwAddr,
        IPEndPoint existingEndPoint,
        IPEndPoint candidateEndPoint,
        long nowTicks)
    {
        if (IsDirectPeerFresh(peerHwAddr, nowTicks))
        {
            // Existing direct endpoint is fresh: verify liveness of existingEndPoint and REFUSE to let an unverified
            // new source endpoint hijack the direct route merely by echoing a challenge sent to itself!
            SendLivenessProbeIfNeeded(peerHwAddr, existingEndPoint, nowTicks);
            return;
        }

        // Existing endpoint has been quiet longer than DirectPeerLivenessWindow: first probe existingEndPoint and
        // allow a short grace window for it to confirm liveness before issuing a roam challenge to candidateEndPoint.
        var graceTicks = Math.Min((long)(0.25 * Stopwatch.Frequency), GetDirectPeerLivenessWindowStopwatchTicks());
        if (!_pendingLivenessProbes.TryGetValue(peerHwAddr, out var probe)
            || !probe.ExistingEndPoint.Equals(existingEndPoint)
            || nowTicks - probe.CreatedTicks > GetPendingPunchTtlStopwatchTicks())
        {
            SendLivenessProbeIfNeeded(peerHwAddr, existingEndPoint, nowTicks);
            if (graceTicks > 0)
            {
                return;
            }
        }
        else if (nowTicks - probe.CreatedTicks < graceTicks)
        {
            return;
        }

        IssueRoamChallenge(peerHwAddr, candidateEndPoint, nowTicks);
    }

    private void SendLivenessProbeIfNeeded(ulong peerHwAddr, IPEndPoint existingEndPoint, long nowTicks)
    {
        if (_pendingLivenessProbes.TryGetValue(peerHwAddr, out var existing)
            && existing.ExistingEndPoint.Equals(existingEndPoint)
            && nowTicks - existing.CreatedTicks < Stopwatch.Frequency)
        {
            return;
        }

        var localHw = TryGetAnyLocalUnicastHwAddr(peerHwAddr);
        if (localHw == 0)
        {
            return;
        }

        var maxProbes = Math.Max(16, MaxLearnedPeers);
        if (_pendingLivenessProbes.Count >= maxProbes && !_pendingLivenessProbes.ContainsKey(peerHwAddr))
        {
            PruneExpiredLivenessProbes(nowTicks);
            if (_pendingLivenessProbes.Count >= maxProbes)
            {
                return;
            }
        }

        var nonce = GenerateNonZeroNonce();
        _pendingLivenessProbes[peerHwAddr] = new PendingLivenessProbeState(nonce, existingEndPoint, nowTicks);
        var probePkt = UdpRelayProtocol.EncodeHolePunchProbe(localHw, peerHwAddr, nonce, isAck: false, NetworkId, NetworkEpoch);
        _ = TrySendDatagram(probePkt, existingEndPoint);
    }

    private void IssueRoamChallenge(ulong peerHwAddr, IPEndPoint candidateEndPoint, long nowTicks)
    {
        if (_pendingPunches.TryGetValue(peerHwAddr, out var existing)
            && existing.IsRoamChallenge
            && existing.CandidateEndPoint.Equals(candidateEndPoint)
            && nowTicks - existing.CreatedTicks < Stopwatch.Frequency)
        {
            return;
        }

        var localHw = TryGetAnyLocalUnicastHwAddr(peerHwAddr);
        if (localHw == 0)
        {
            return;
        }

        var maxPending = Math.Max(16, MaxLearnedPeers);
        if (_pendingPunches.Count >= maxPending && !_pendingPunches.ContainsKey(peerHwAddr))
        {
            PruneExpiredPendingPunches(nowTicks);
            if (_pendingPunches.Count >= maxPending)
            {
                return;
            }
        }

        var nonce = GenerateNonZeroNonce();
        _pendingPunches[peerHwAddr] = new PendingPunchState(nonce, 0UL, candidateEndPoint, nowTicks, IsRoamChallenge: true);
        var challenge = UdpRelayProtocol.EncodeHolePunchProbe(localHw, peerHwAddr, nonce, isAck: false, NetworkId, NetworkEpoch);
        _ = TrySendDatagram(challenge, candidateEndPoint);
    }

    private bool IsDirectPeerFresh(ulong peerHwAddr, long nowTicks)
    {
        var windowTicks = GetDirectPeerLivenessWindowStopwatchTicks();
        return windowTicks > 0
            && _peerLastDirectRxTicks.TryGetValue(peerHwAddr, out var lastRxTicks)
            && nowTicks - lastRxTicks <= windowTicks;
    }

    private long GetDirectPeerLivenessWindowStopwatchTicks() =>
        (long)(DirectPeerLivenessWindow.TotalSeconds * Stopwatch.Frequency);

    private long GetPendingPunchTtlStopwatchTicks() =>
        (long)(PendingPunchTtl.TotalSeconds * Stopwatch.Frequency);

    private ulong TryGetAnyLocalUnicastHwAddr(ulong excludeHwAddr)
    {
        foreach (var hw in _endpoints.Keys)
        {
            if (hw != excludeHwAddr && UdpRelayProtocol.IsValidUnicastHwAddr(hw))
            {
                return hw;
            }
        }

        return 0;
    }

    private void PruneExpiredPendingPunches(long nowTicks)
    {
        var ttlTicks = GetPendingPunchTtlStopwatchTicks();
        foreach (var pair in _pendingPunches)
        {
            if (nowTicks - pair.Value.CreatedTicks > ttlTicks)
            {
                _pendingPunches.TryRemove(new KeyValuePair<ulong, PendingPunchState>(pair.Key, pair.Value));
            }
        }
    }

    private void PruneExpiredLivenessProbes(long nowTicks)
    {
        var ttlTicks = GetPendingPunchTtlStopwatchTicks();
        foreach (var pair in _pendingLivenessProbes)
        {
            if (nowTicks - pair.Value.CreatedTicks > ttlTicks)
            {
                _pendingLivenessProbes.TryRemove(new KeyValuePair<ulong, PendingLivenessProbeState>(pair.Key, pair.Value));
            }
        }
    }

    private void PruneExpiredPunchCooldowns(long nowTicks, long cooldownStopwatchTicks)
    {
        foreach (var pair in _lastPunchRequestTicks)
        {
            if (nowTicks - pair.Value >= cooldownStopwatchTicks)
            {
                _lastPunchRequestTicks.TryRemove(new KeyValuePair<ulong, long>(pair.Key, pair.Value));
            }
        }
    }

    private static void EvictOldestTimestampEntry(ConcurrentDictionary<ulong, long> table)
    {
        var found = false;
        ulong oldestKey = 0;
        var oldestTicks = long.MaxValue;
        foreach (var pair in table)
        {
            if (!found || pair.Value < oldestTicks)
            {
                found = true;
                oldestKey = pair.Key;
                oldestTicks = pair.Value;
            }
        }

        if (found)
        {
            table.TryRemove(new KeyValuePair<ulong, long>(oldestKey, oldestTicks));
        }
    }

    private void DeliverL2Frame(NicFrameHeader header, ReadOnlyMemory<byte> payload)
    {
        if (header.IsBroadcast || header.IsMulticast)
        {
            foreach (var pair in _endpoints)
            {
                if (pair.Key == header.SrcAddr)
                {
                    continue;
                }

                pair.Value(header, payload);
            }
        }
        else if (_endpoints.TryGetValue(header.DstAddr, out var callback))
        {
            callback(header, payload);
        }
    }

    private static ulong GenerateNonZeroNonce()
    {
        Span<byte> bytes = stackalloc byte[8];
        while (true)
        {
            RandomNumberGenerator.Fill(bytes);
            var val = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(bytes);
            if (val != 0)
            {
                return val;
            }
        }
    }
}
