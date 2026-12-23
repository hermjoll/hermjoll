using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Laeradr.Peripherals.Nic;

namespace Hermjoll.FlipRelay;

/// <summary>
/// Event arguments emitted by <see cref="FlipRelayServer.FrameForwarded"/> whenever an opaque
/// <see cref="UdpRelayMessageKind.RelayForward"/> datagram is forwarded.
/// </summary>
public sealed class FlipRelayForwardedEventArgs(ulong srcHwAddr, ulong dstHwAddr, ReadOnlyMemory<byte> opaquePayload) : EventArgs
{
    public ulong SrcHwAddr { get; } = srcHwAddr;

    public ulong DstHwAddr { get; } = dstHwAddr;

    public ReadOnlyMemory<byte> OpaquePayload { get; } = opaquePayload;
}

/// <summary>
/// Minimal, stateless, zero-trust headless FLIP UDP Relay &amp; NAT-Traversal Rendezvous Server
/// (SPEC-NETWORK-IP-PROTOCOL Section 7, PLAN-HETZNER-FLIP-RELAYS).
/// <para>
/// Holds ZERO user keys, ZERO disk state, and NEVER decrypts, parses, or modifies inner
/// end-to-end PQ-encrypted FLIP payloads.
/// </para>
/// </summary>
public sealed class FlipRelayServer : IDisposable, IAsyncDisposable
{
    public const int MaxBroadcastFanout = 16;
    public const int MaxBroadcastOpaquePayloadBytes = 1200;
    public const double MaxInitialPeerBurstBytes = 32_768.0;
    public const int MaxConcurrentMetricsClients = 16;
    public const int MaxAdvisoryRateLimitEntries = 4096;
    public static readonly TimeSpan MetricsClientTimeout = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan DefaultEpochAdvisoryCooldown = TimeSpan.FromSeconds(1);

    private enum TouchResult
    {
        Ok = 0,
        EndpointMismatch = 1,
        Evicted = 2,
    }

    private readonly record struct PeerEndpointSnapshot(IPEndPoint EndPoint, int SocketSlot, long LastSeenTicks);

    private sealed class PeerEntry
    {
        private readonly Lock _lock = new();
        private IPEndPoint _endPoint;
        private int _socketSlot;
        private long _lastSeenTicks;
        private bool _evicted;
        private double _tokensBytes;
        private long _lastRefillTicks;

        public PeerEntry(ulong hwAddr, IPEndPoint endPoint, int socketSlot, long nowTicks, double initialBurstBytes)
        {
            HwAddr = hwAddr;
            _endPoint = endPoint;
            _socketSlot = socketSlot;
            _lastSeenTicks = nowTicks;
            _tokensBytes = initialBurstBytes;
            _lastRefillTicks = nowTicks;
        }

        public ulong HwAddr { get; }

        public bool TryGetFreshSnapshot(long nowTicks, long peerTtlTicks, out PeerEndpointSnapshot snapshot)
        {
            lock (_lock)
            {
                if (_evicted || nowTicks - _lastSeenTicks > peerTtlTicks)
                {
                    snapshot = default;
                    return false;
                }

                snapshot = new PeerEndpointSnapshot(_endPoint, _socketSlot, _lastSeenTicks);
                return true;
            }
        }

        public TouchResult TryTouchOrRebind(
            IPEndPoint remoteEndPoint,
            int socketSlot,
            long nowTicks,
            long peerTtlTicks,
            double initialBurstBytes,
            out PeerEndpointSnapshot snapshot)
        {
            lock (_lock)
            {
                if (_evicted)
                {
                    snapshot = default;
                    return TouchResult.Evicted;
                }

                if (nowTicks - _lastSeenTicks <= peerTtlTicks)
                {
                    if (!_endPoint.Equals(remoteEndPoint))
                    {
                        snapshot = default;
                        return TouchResult.EndpointMismatch;
                    }

                    _socketSlot = socketSlot;
                    if (nowTicks > _lastSeenTicks)
                    {
                        _lastSeenTicks = nowTicks;
                    }

                    snapshot = new PeerEndpointSnapshot(_endPoint, _socketSlot, _lastSeenTicks);
                    return TouchResult.Ok;
                }

                // Expired past PeerTtlSeconds: permit legitimate re-binding to the new endpoint and reset bucket.
                _endPoint = remoteEndPoint;
                _socketSlot = socketSlot;
                _lastSeenTicks = nowTicks;
                _tokensBytes = initialBurstBytes;
                _lastRefillTicks = nowTicks;
                snapshot = new PeerEndpointSnapshot(_endPoint, _socketSlot, _lastSeenTicks);
                return TouchResult.Ok;
            }
        }

        public bool TryMarkEvictedIfStale(long nowTicks, long peerTtlTicks)
        {
            lock (_lock)
            {
                if (_evicted || nowTicks - _lastSeenTicks <= peerTtlTicks)
                {
                    return false;
                }

                _evicted = true;
                return true;
            }
        }

        public bool TryConsumeBytes(int bytes, long nowTicks, double bytesPerSecond, double burstBytes)
        {
            lock (_lock)
            {
                if (_evicted)
                {
                    return false;
                }

                if (nowTicks > _lastRefillTicks)
                {
                    var elapsedSec = (double)(nowTicks - _lastRefillTicks) / Stopwatch.Frequency;
                    _tokensBytes = Math.Min(burstBytes, _tokensBytes + (elapsedSec * bytesPerSecond));
                    _lastRefillTicks = nowTicks;
                }

                if (_tokensBytes < bytes)
                {
                    return false;
                }

                _tokensBytes -= bytes;
                return true;
            }
        }
    }

    private readonly ConcurrentDictionary<ulong, PeerEntry> _peers = new();
    private readonly Lock _peerCapLock = new();
    private readonly Dictionary<IPEndPoint, long> _advisoryLastSentTicks = new();
    private readonly Lock _advisoryLock = new();
    private long _advisoryEarliestActiveTicks = long.MaxValue;
    private readonly SemaphoreSlim _metricsClientSlots = new(MaxConcurrentMetricsClients, MaxConcurrentMetricsClients);
    private int _activePeerCount;
    private readonly double _peerBytesPerSecond;
    private readonly double _peerBurstBytes;
    private readonly double _initialPeerBurstBytes;
    private readonly long _peerTtlStopwatchTicks;
    private long _epochAdvisoryCooldownTicks = (long)(DefaultEpochAdvisoryCooldown.TotalSeconds * Stopwatch.Frequency);
    private readonly CancellationTokenSource _cts = new();

    private UdpClient? _primaryUdp;
    private UdpClient? _altUdp;
    private TcpListener? _metricsListener;
    private Task? _primaryLoop;
    private Task? _altLoop;
    private Task? _metricsLoop;
    private int _started;
    private int _disposed;

    public FlipRelayServer(FlipRelayOptions? options = null)
    {
        Options = options ?? new FlipRelayOptions();
        Options.Validate();
        Metrics = new FlipRelayMetrics();

        _peerBytesPerSecond = Options.MaxPeerKbps * 1000.0 / 8.0;
        _peerBurstBytes = Math.Max(2048.0, _peerBytesPerSecond);
        _initialPeerBurstBytes = Math.Min(MaxInitialPeerBurstBytes, _peerBurstBytes);
        _peerTtlStopwatchTicks = (long)(Options.PeerTtlSeconds * (double)Stopwatch.Frequency);
    }

    public FlipRelayOptions Options { get; }

    public FlipRelayMetrics Metrics { get; }

    public TimeSpan EpochAdvisoryCooldown
    {
        get => TimeSpan.FromSeconds((double)Volatile.Read(ref _epochAdvisoryCooldownTicks) / Stopwatch.Frequency);
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(value, TimeSpan.Zero);
            Volatile.Write(ref _epochAdvisoryCooldownTicks, Math.Max(1L, (long)(value.TotalSeconds * Stopwatch.Frequency)));
        }
    }

    public int ActivePeerCount => Volatile.Read(ref _activePeerCount);

    public IPEndPoint? LocalPrimaryEndPoint => _primaryUdp?.Client.LocalEndPoint as IPEndPoint;

    public IPEndPoint? LocalAltEndPoint => _altUdp?.Client.LocalEndPoint as IPEndPoint;

    public IPEndPoint? LocalMetricsEndPoint => _metricsListener?.LocalEndpoint as IPEndPoint;

    /// <summary>
    /// Optional observability/audit event raised whenever <see cref="UdpRelayMessageKind.RelayForward"/>
    /// forwards an opaque payload.
    /// </summary>
    public event EventHandler<FlipRelayForwardedEventArgs>? FrameForwarded;

    /// <summary>
    /// Optional fault-injection hook for tests (e.g., simulating a corrupted/malicious relay that flips a byte
    /// in transit to verify end-to-end AEAD authentication fails closed at the destination OS).
    /// </summary>
    public Func<ulong, ulong, ReadOnlyMemory<byte>, ReadOnlyMemory<byte>>? OpaquePayloadTransform { get; set; }

    public void Start()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (Interlocked.Exchange(ref _started, 1) != 0)
        {
            return;
        }

        try
        {
            _primaryUdp = BindUdpSocket(Options.BindAddress, Options.ListenUdpPort);
            _primaryLoop = Task.Run(() => UdpReceiveLoopAsync(_primaryUdp, socketSlot: 0, _cts.Token));

            if (Options.AltUdpPort > 0)
            {
                _altUdp = BindUdpSocket(Options.BindAddress, Options.AltUdpPort);
                _altLoop = Task.Run(() => UdpReceiveLoopAsync(_altUdp, socketSlot: 1, _cts.Token));
            }

            if (Options.MetricsEndPoint is IPEndPoint metricsEp)
            {
                _metricsListener = new TcpListener(metricsEp);
                _metricsListener.Start(backlog: 16);
                _metricsLoop = Task.Run(() => MetricsAcceptLoopAsync(_metricsListener, _cts.Token));
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>
    /// Evicts any peer registrations older than <see cref="FlipRelayOptions.PeerTtlSeconds"/>.
    /// </summary>
    public int EvictStalePeers(long? nowStopwatchTicks = null)
    {
        var now = nowStopwatchTicks ?? Stopwatch.GetTimestamp();
        var evicted = 0;
        foreach (var pair in _peers)
        {
            if (pair.Value.TryMarkEvictedIfStale(now, _peerTtlStopwatchTicks)
                && _peers.TryRemove(new KeyValuePair<ulong, PeerEntry>(pair.Key, pair.Value)))
            {
                Interlocked.Decrement(ref _activePeerCount);
                evicted++;
            }
        }

        return evicted;
    }

    /// <summary>
    /// Processes a single incoming UDP datagram through the zero-trust relay state machine and emits any
    /// outbound datagrams via <paramref name="sendCallback"/>. Thread-safe and directly callable without sockets
    /// for deterministic unit tests and <c>1x -&gt; 8x</c> scaling benchmarks.
    /// </summary>
    public void ProcessDatagram(
        ReadOnlyMemory<byte> datagram,
        IPEndPoint remoteEndPoint,
        int socketSlot,
        Action<byte[], IPEndPoint, int> sendCallback,
        long? nowStopwatchTicks = null)
    {
        ArgumentNullException.ThrowIfNull(remoteEndPoint);
        ArgumentNullException.ThrowIfNull(sendCallback);

        Metrics.RecordDatagramReceived();
        var span = datagram.Span;
        if (span.Length > FlipRelayProtocol.MaxDatagramBytes)
        {
            Metrics.RecordOversizedDrop();
            return;
        }

        if (!FlipRelayProtocol.TryPeekKind(span, out var kind, out _))
        {
            Metrics.RecordMalformedDrop();
            return;
        }

        var now = nowStopwatchTicks ?? Stopwatch.GetTimestamp();
        var normalizedRemote = NormalizeReportedEndPoint(remoteEndPoint);

        switch (kind)
        {
            case UdpRelayMessageKind.Keepalive:
                HandleKeepalive(span, normalizedRemote, socketSlot, sendCallback, now);
                break;

            case UdpRelayMessageKind.EndpointObserve:
                HandleEndpointObserve(span, normalizedRemote, socketSlot, sendCallback, now);
                break;

            case UdpRelayMessageKind.PunchCoordinate:
                HandlePunchCoordinate(span, normalizedRemote, socketSlot, sendCallback, now);
                break;

            case UdpRelayMessageKind.RelayForward:
                HandleRelayForward(datagram, normalizedRemote, socketSlot, sendCallback, now);
                break;

            default:
                Metrics.RecordMalformedDrop();
                break;
        }
    }

    public FlipRelayMetricsSnapshot GetMetricsSnapshot() => Metrics.Snapshot(ActivePeerCount);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _cts.Cancel();
        _primaryUdp?.Dispose();
        _altUdp?.Dispose();
        try
        {
            _metricsListener?.Stop();
            _metricsListener?.Dispose();
        }
        catch (SocketException)
        {
            // Ignore shutdown socket errors.
        }

        WaitQuietly(_primaryLoop);
        WaitQuietly(_altLoop);
        WaitQuietly(_metricsLoop);
        SpinWait.SpinUntil(() => _metricsClientSlots.CurrentCount == MaxConcurrentMetricsClients, TimeSpan.FromSeconds(1));
        _metricsClientSlots.Dispose();
        _cts.Dispose();
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    private bool CheckNetworkDomainOrAdvise(
        uint packetNetworkId,
        uint packetNetworkEpoch,
        IPEndPoint remoteEndPoint,
        int socketSlot,
        Action<byte[], IPEndPoint, int> sendCallback,
        long nowTicks)
    {
        if (packetNetworkId == Options.NetworkId && packetNetworkEpoch == Options.NetworkEpoch)
        {
            return true;
        }

        Metrics.RecordEpochMismatchDrop();

        var reason = packetNetworkId != Options.NetworkId
            ? UdpRelayProtocol.ReasonNetworkIdMismatch
            : UdpRelayProtocol.ReasonNetworkEpochMismatch;
        var flags = Options.HasSunsetNotice
            ? UdpRelayProtocol.AdvisoryFlagHasSunsetNotice
            : (ushort)0;

        var shouldAdvise = false;
        var cooldownTicks = Volatile.Read(ref _epochAdvisoryCooldownTicks);
        lock (_advisoryLock)
        {
            if (_advisoryLastSentTicks.TryGetValue(remoteEndPoint, out var lastTicks))
            {
                if (nowTicks >= lastTicks && nowTicks - lastTicks >= cooldownTicks)
                {
                    _advisoryLastSentTicks[remoteEndPoint] = nowTicks;
                    if (_advisoryLastSentTicks.Count == 1)
                    {
                        _advisoryEarliestActiveTicks = nowTicks;
                    }

                    shouldAdvise = true;
                }
            }
            else
            {
                if (_advisoryLastSentTicks.Count >= MaxAdvisoryRateLimitEntries)
                {
                    // O(1) fail-closed fast-path under spoofed-source saturation when no entry has expired yet!
                    // NEVER evicts unexpired entries; only prunes expired ones once cooldownTicks has elapsed.
                    if (nowTicks < _advisoryEarliestActiveTicks
                        || nowTicks - _advisoryEarliestActiveTicks < cooldownTicks)
                    {
                        shouldAdvise = false;
                    }
                    else
                    {
                        PruneExpiredAdvisoryTrackersLocked(nowTicks, cooldownTicks);
                        if (_advisoryLastSentTicks.Count < MaxAdvisoryRateLimitEntries)
                        {
                            _advisoryLastSentTicks[remoteEndPoint] = nowTicks;
                            if (nowTicks < _advisoryEarliestActiveTicks)
                            {
                                _advisoryEarliestActiveTicks = nowTicks;
                            }

                            shouldAdvise = true;
                        }
                    }
                }
                else
                {
                    _advisoryLastSentTicks[remoteEndPoint] = nowTicks;
                    if (nowTicks < _advisoryEarliestActiveTicks)
                    {
                        _advisoryEarliestActiveTicks = nowTicks;
                    }

                    shouldAdvise = true;
                }
            }
        }

        if (shouldAdvise)
        {
            var advisory = FlipRelayProtocol.EncodeEpochMismatchAdvisory(Options.NetworkId, Options.NetworkEpoch, reason, flags);
            Metrics.RecordEpochAdvisorySent();
            sendCallback(advisory, remoteEndPoint, socketSlot);
        }

        return false;
    }

    private void PruneExpiredAdvisoryTrackersLocked(long nowTicks, long cooldownTicks)
    {
        List<IPEndPoint>? expired = null;
        var minRemainingTicks = long.MaxValue;
        foreach (var pair in _advisoryLastSentTicks)
        {
            if (nowTicks >= pair.Value && nowTicks - pair.Value >= cooldownTicks)
            {
                expired ??= [];
                expired.Add(pair.Key);
            }
            else if (pair.Value < minRemainingTicks)
            {
                minRemainingTicks = pair.Value;
            }
        }

        if (expired is not null)
        {
            foreach (var ep in expired)
            {
                _advisoryLastSentTicks.Remove(ep);
            }
        }

        _advisoryEarliestActiveTicks = minRemainingTicks;
    }

    private void HandleKeepalive(
        ReadOnlySpan<byte> span,
        IPEndPoint remoteEndPoint,
        int socketSlot,
        Action<byte[], IPEndPoint, int> sendCallback,
        long nowTicks)
    {
        if (!FlipRelayProtocol.TryDecodeKeepalive(span, out var ka))
        {
            Metrics.RecordMalformedDrop();
            return;
        }

        if (!CheckNetworkDomainOrAdvise(ka.NetworkId, ka.NetworkEpoch, remoteEndPoint, socketSlot, sendCallback, nowTicks))
        {
            return;
        }

        var srcPeer = TryRegisterOrTouchPeer(ka.SrcHwAddr, remoteEndPoint, socketSlot, nowTicks, out _);
        if (srcPeer is null)
        {
            return;
        }

        if (!srcPeer.TryConsumeBytes(UdpRelayProtocol.KeepaliveSize, nowTicks, _peerBytesPerSecond, _peerBurstBytes))
        {
            Metrics.RecordRateLimitedDrop();
            return;
        }

        Metrics.RecordKeepalive();
    }

    private void HandleEndpointObserve(
        ReadOnlySpan<byte> span,
        IPEndPoint remoteEndPoint,
        int socketSlot,
        Action<byte[], IPEndPoint, int> sendCallback,
        long nowTicks)
    {
        if (!FlipRelayProtocol.TryDecodeEndpointObserve(span, out var obs))
        {
            Metrics.RecordMalformedDrop();
            return;
        }

        if (!CheckNetworkDomainOrAdvise(obs.NetworkId, obs.NetworkEpoch, remoteEndPoint, socketSlot, sendCallback, nowTicks))
        {
            return;
        }

        var srcPeer = TryRegisterOrTouchPeer(obs.SrcHwAddr, remoteEndPoint, socketSlot, nowTicks, out var srcSnap);
        if (srcPeer is null)
        {
            return;
        }

        if (!srcPeer.TryConsumeBytes(UdpRelayProtocol.EndpointReportSize, nowTicks, _peerBytesPerSecond, _peerBurstBytes))
        {
            Metrics.RecordRateLimitedDrop();
            return;
        }

        Metrics.RecordEndpointObserve();
        var reply = FlipRelayProtocol.EncodeEndpointReport(
            obs.Nonce,
            srcSnap.EndPoint,
            (uint)Math.Max(0, ActivePeerCount),
            Options.NetworkId,
            Options.NetworkEpoch);
        sendCallback(reply, srcSnap.EndPoint, srcSnap.SocketSlot);
    }

    private void HandlePunchCoordinate(
        ReadOnlySpan<byte> span,
        IPEndPoint remoteEndPoint,
        int socketSlot,
        Action<byte[], IPEndPoint, int> sendCallback,
        long nowTicks)
    {
        if (!FlipRelayProtocol.TryDecodePunchRequest(span, out var req))
        {
            Metrics.RecordMalformedDrop();
            return;
        }

        if (!CheckNetworkDomainOrAdvise(req.NetworkId, req.NetworkEpoch, remoteEndPoint, socketSlot, sendCallback, nowTicks))
        {
            return;
        }

        if (req.SrcHwAddr == req.TargetHwAddr)
        {
            Metrics.RecordSelfLoopDrop();
            return;
        }

        var srcPeer = TryRegisterOrTouchPeer(req.SrcHwAddr, remoteEndPoint, socketSlot, nowTicks, out var srcSnap);
        if (srcPeer is null)
        {
            return;
        }

        if (!_peers.TryGetValue(req.TargetHwAddr, out var dstPeer)
            || !dstPeer.TryGetFreshSnapshot(nowTicks, _peerTtlStopwatchTicks, out var dstSnap))
        {
            Metrics.RecordUnknownTargetDrop();
            return;
        }

        if (!srcPeer.TryConsumeBytes(UdpRelayProtocol.PunchInstructionSize * 2, nowTicks, _peerBytesPerSecond, _peerBurstBytes))
        {
            Metrics.RecordRateLimitedDrop();
            return;
        }

        var punchNonce = req.PunchNonce != 0 ? req.PunchNonce : GenerateNonZeroNonce();
        var instToSrc = FlipRelayProtocol.EncodePunchInstruction(dstPeer.HwAddr, srcPeer.HwAddr, punchNonce, dstSnap.EndPoint, Options.NetworkId, Options.NetworkEpoch);
        var instToDst = FlipRelayProtocol.EncodePunchInstruction(srcPeer.HwAddr, dstPeer.HwAddr, punchNonce, srcSnap.EndPoint, Options.NetworkId, Options.NetworkEpoch);

        Metrics.RecordPunchCoordinate();
        sendCallback(instToSrc, srcSnap.EndPoint, srcSnap.SocketSlot);
        sendCallback(instToDst, dstSnap.EndPoint, dstSnap.SocketSlot);
    }

    private void HandleRelayForward(
        ReadOnlyMemory<byte> datagram,
        IPEndPoint remoteEndPoint,
        int socketSlot,
        Action<byte[], IPEndPoint, int> sendCallback,
        long nowTicks)
    {
        if (!FlipRelayProtocol.TryDecodeRelayForward(datagram, out var env))
        {
            Metrics.RecordMalformedDrop();
            return;
        }

        if (!CheckNetworkDomainOrAdvise(env.NetworkId, env.NetworkEpoch, remoteEndPoint, socketSlot, sendCallback, nowTicks))
        {
            return;
        }

        // Strict loop-prevention invariant (SPEC-NETWORK-IP-PROTOCOL Section 7.3):
        // hop_limit == 0 MUST be dropped immediately without forwarding!
        if (env.HopLimit == 0)
        {
            Metrics.RecordHopLimitZeroDrop();
            return;
        }

        if (env.DstHwAddr == env.SrcHwAddr)
        {
            Metrics.RecordSelfLoopDrop();
            return;
        }

        var isBroadcast = env.DstHwAddr == NicConstants.BroadcastAddress;
        if (!isBroadcast && !FlipRelayProtocol.IsValidUnicastHwAddr(env.DstHwAddr))
        {
            // Reject non-broadcast multicast or invalid DstHwAddr BEFORE peer registration.
            Metrics.RecordMalformedDrop();
            return;
        }

        if (env.OpaquePayload.Length < NicFrameHeader.ByteSize)
        {
            Metrics.RecordMalformedDrop();
            return;
        }

        if (isBroadcast && env.OpaquePayload.Length > MaxBroadcastOpaquePayloadBytes)
        {
            // Cap broadcast RelayForward payloads strictly to WAN discovery MTU (<= 1200 B).
            Metrics.RecordMalformedDrop();
            return;
        }

        var srcPeer = TryRegisterOrTouchPeer(env.SrcHwAddr, remoteEndPoint, socketSlot, nowTicks, out _);
        if (srcPeer is null)
        {
            return;
        }

        // Enforce server max hop limit and decrement by 1.
        var clampedHop = Math.Min(env.HopLimit, (byte)Options.HopLimit);
        var nextHop = (byte)(clampedHop - 1);
        var estimatedWireLen = UdpRelayProtocol.RelayForwardHeaderSize + env.OpaquePayload.Length;

        if (isBroadcast)
        {
            List<PeerEndpointSnapshot>? targets = null;
            foreach (var pair in _peers)
            {
                if (pair.Key == env.SrcHwAddr)
                {
                    continue;
                }

                if (!pair.Value.TryGetFreshSnapshot(nowTicks, _peerTtlStopwatchTicks, out var candidateSnap))
                {
                    continue;
                }

                targets ??= new List<PeerEndpointSnapshot>(Math.Min(MaxBroadcastFanout, Math.Max(1, ActivePeerCount)));
                targets.Add(candidateSnap);
                if (targets.Count >= MaxBroadcastFanout)
                {
                    break;
                }
            }

            if (targets is null || targets.Count == 0)
            {
                Metrics.RecordUnknownTargetDrop();
                return;
            }

            var totalCostBytes = checked(estimatedWireLen * targets.Count);
            if (!srcPeer.TryConsumeBytes(totalCostBytes, nowTicks, _peerBytesPerSecond, _peerBurstBytes))
            {
                Metrics.RecordRateLimitedDrop();
                return;
            }

            // Opaque payload is NEVER decrypted or parsed by the relay; optional transform is strictly for test fault injection.
            var broadcastOpaque = OpaquePayloadTransform is { } bTransform
                ? bTransform(env.SrcHwAddr, env.DstHwAddr, env.OpaquePayload)
                : env.OpaquePayload;
            var broadcastDatagram = FlipRelayProtocol.EncodeRelayForward(nextHop, env.SrcHwAddr, env.DstHwAddr, broadcastOpaque.Span, Options.NetworkId, Options.NetworkEpoch);

            foreach (var target in targets)
            {
                sendCallback(broadcastDatagram, target.EndPoint, target.SocketSlot);
            }

            FrameForwarded?.Invoke(this, new FlipRelayForwardedEventArgs(env.SrcHwAddr, env.DstHwAddr, broadcastOpaque));
            Metrics.RecordRelayBroadcast(broadcastDatagram.Length * targets.Count);
            return;
        }

        if (!_peers.TryGetValue(env.DstHwAddr, out var dstPeer)
            || !dstPeer.TryGetFreshSnapshot(nowTicks, _peerTtlStopwatchTicks, out var dstSnap))
        {
            Metrics.RecordUnknownTargetDrop();
            return;
        }

        if (!srcPeer.TryConsumeBytes(estimatedWireLen, nowTicks, _peerBytesPerSecond, _peerBurstBytes))
        {
            Metrics.RecordRateLimitedDrop();
            return;
        }

        // Opaque payload is NEVER decrypted or parsed by the relay; optional transform is strictly for test fault injection.
        var forwardedOpaque = OpaquePayloadTransform is { } transform
            ? transform(env.SrcHwAddr, env.DstHwAddr, env.OpaquePayload)
            : env.OpaquePayload;
        var outDatagram = FlipRelayProtocol.EncodeRelayForward(nextHop, env.SrcHwAddr, env.DstHwAddr, forwardedOpaque.Span, Options.NetworkId, Options.NetworkEpoch);

        sendCallback(outDatagram, dstSnap.EndPoint, dstSnap.SocketSlot);
        FrameForwarded?.Invoke(this, new FlipRelayForwardedEventArgs(env.SrcHwAddr, env.DstHwAddr, forwardedOpaque));
        Metrics.RecordRelayForward(outDatagram.Length);
    }

    private PeerEntry? TryRegisterOrTouchPeer(
        ulong hwAddr,
        IPEndPoint remoteEndPoint,
        int socketSlot,
        long nowTicks,
        out PeerEndpointSnapshot snapshot)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (_peers.TryGetValue(hwAddr, out var existing))
            {
                var touch = existing.TryTouchOrRebind(
                    remoteEndPoint,
                    socketSlot,
                    nowTicks,
                    _peerTtlStopwatchTicks,
                    _initialPeerBurstBytes,
                    out snapshot);
                if (touch == TouchResult.Ok)
                {
                    return existing;
                }

                if (touch == TouchResult.EndpointMismatch)
                {
                    Metrics.RecordEndpointMismatchDrop();
                    return null;
                }

                if (_peers.TryRemove(new KeyValuePair<ulong, PeerEntry>(hwAddr, existing)))
                {
                    Interlocked.Decrement(ref _activePeerCount);
                }
            }

            lock (_peerCapLock)
            {
                if (_peers.TryGetValue(hwAddr, out existing))
                {
                    var touch = existing.TryTouchOrRebind(
                        remoteEndPoint,
                        socketSlot,
                        nowTicks,
                        _peerTtlStopwatchTicks,
                        _initialPeerBurstBytes,
                        out snapshot);
                    if (touch == TouchResult.Ok)
                    {
                        return existing;
                    }

                    if (touch == TouchResult.EndpointMismatch)
                    {
                        Metrics.RecordEndpointMismatchDrop();
                        return null;
                    }

                    if (_peers.TryRemove(new KeyValuePair<ulong, PeerEntry>(hwAddr, existing)))
                    {
                        Interlocked.Decrement(ref _activePeerCount);
                    }
                }

                if (Volatile.Read(ref _activePeerCount) >= Options.MaxPeers)
                {
                    _ = EvictStalePeers(nowTicks);
                    if (Volatile.Read(ref _activePeerCount) >= Options.MaxPeers)
                    {
                        Metrics.RecordPeerCapDrop();
                        snapshot = default;
                        return null;
                    }
                }

                var created = new PeerEntry(hwAddr, remoteEndPoint, socketSlot, nowTicks, _initialPeerBurstBytes);
                if (_peers.TryAdd(hwAddr, created))
                {
                    Interlocked.Increment(ref _activePeerCount);
                    snapshot = new PeerEndpointSnapshot(remoteEndPoint, socketSlot, nowTicks);
                    return created;
                }
            }
        }

        snapshot = default;
        return null;
    }

    private void SendOnUdpSocket(byte[] datagram, IPEndPoint targetEndPoint, int socketSlot)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var sock = socketSlot == 1 ? _altUdp : _primaryUdp;
        if (sock is null)
        {
            return;
        }

        var sendEp = NormalizeForSocket(sock, targetEndPoint);
        try
        {
            sock.Send(datagram, datagram.Length, sendEp);
        }
        catch (ObjectDisposedException)
        {
            // Expected during shutdown.
        }
        catch (SocketException)
        {
            // Ignore transient peer ICMP port-unreachable errors.
        }
    }

    private async Task UdpReceiveLoopAsync(UdpClient udp, int socketSlot, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
        {
            UdpReceiveResult rx;
            try
            {
                rx = await udp.ReceiveAsync(cancellationToken).ConfigureAwait(false);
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

            ProcessDatagram(rx.Buffer, rx.RemoteEndPoint, socketSlot, SendOnUdpSocket);
        }
    }

    private async Task MetricsAcceptLoopAsync(TcpListener listener, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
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
                client.Dispose();
                break;
            }

            if (!_metricsClientSlots.Wait(0, CancellationToken.None))
            {
                client.Dispose();
                continue;
            }

            StartServeMetricsClient(client, cancellationToken);
        }
    }

    private void StartServeMetricsClient(TcpClient client, CancellationToken cancellationToken) =>
        // Never pass cancellationToken to Task.Run so ServeMetricsClientAsync ALWAYS disposes client and releases the slot.
        _ = Task.Run(() => ServeMetricsClientAsync(client, cancellationToken), CancellationToken.None);

    private async Task ServeMetricsClientAsync(TcpClient client, CancellationToken cancellationToken)
    {
        try
        {
            using (client)
            {
                try
                {
                    using var clientCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    clientCts.CancelAfter(MetricsClientTimeout);
                    using var stream = client.GetStream();
                    var reqBuf = new byte[1024];
                    var totalRead = 0;
                    var newlineIndex = -1;
                    while (totalRead < reqBuf.Length)
                    {
                        var read = await stream.ReadAsync(reqBuf.AsMemory(totalRead, reqBuf.Length - totalRead), clientCts.Token).ConfigureAwait(false);
                        if (read <= 0)
                        {
                            break;
                        }

                        var found = Array.IndexOf(reqBuf, (byte)'\n', totalRead, read);
                        totalRead += read;
                        if (found >= 0)
                        {
                            newlineIndex = found;
                            break;
                        }
                    }

                    if (totalRead <= 0 || newlineIndex < 0)
                    {
                        return;
                    }

                    var firstLine = Encoding.ASCII.GetString(reqBuf, 0, newlineIndex).TrimEnd('\r');

                    string statusLine;
                    string body;
                    if (IsExactHttp1GetTarget(firstLine, "/healthz"))
                    {
                        statusLine = "HTTP/1.1 200 OK";
                        body = "ok\n";
                    }
                    else if (IsExactHttp1GetTarget(firstLine, "/metrics")
                        || IsExactHttp1GetTarget(firstLine, "/"))
                    {
                        statusLine = "HTTP/1.1 200 OK";
                        body = Metrics.FormatPrometheusText(ActivePeerCount);
                    }
                    else
                    {
                        statusLine = "HTTP/1.1 404 Not Found";
                        body = "not found\n";
                    }

                    var bodyBytes = Encoding.UTF8.GetBytes(body);
                    var header = $"{statusLine}\r\nContent-Type: text/plain; version=0.0.4; charset=utf-8\r\n" +
                        $"Content-Length: {bodyBytes.Length.ToString(CultureInfo.InvariantCulture)}\r\nConnection: close\r\n\r\n";
                    var headerBytes = Encoding.ASCII.GetBytes(header);
                    await stream.WriteAsync(headerBytes, clientCts.Token).ConfigureAwait(false);
                    await stream.WriteAsync(bodyBytes, clientCts.Token).ConfigureAwait(false);
                    await stream.FlushAsync(clientCts.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
                {
                    // Cleanly close on Slowloris timeout, client disconnect, or server shutdown.
                }
            }
        }
        finally
        {
            try
            {
                _metricsClientSlots.Release();
            }
            catch (ObjectDisposedException)
            {
                // Expected if disposal completed while a slow handler was unwinding.
            }
        }
    }

    private static bool IsExactHttp1GetTarget(string requestLine, string path)
    {
        var expectedPrefix = $"GET {path} HTTP/1.";
        return requestLine.Length == expectedPrefix.Length + 1
            && requestLine.StartsWith(expectedPrefix, StringComparison.Ordinal)
            && char.IsAsciiDigit(requestLine[^1]);
    }

    private static UdpClient BindUdpSocket(IPAddress bindAddress, int port)
    {
        UdpClient? udp = null;
        try
        {
            if (bindAddress.AddressFamily == AddressFamily.InterNetworkV6 && bindAddress.Equals(IPAddress.IPv6Any))
            {
                udp = new UdpClient(AddressFamily.InterNetworkV6);
                udp.Client.DualMode = true;
                udp.Client.Bind(new IPEndPoint(bindAddress, port));
            }
            else
            {
                udp = new UdpClient(new IPEndPoint(bindAddress, port));
            }

            if (OperatingSystem.IsWindows())
            {
                const int sioUdpConnReset = -1744830452;
                udp.Client.IOControl(sioUdpConnReset, [0], null);
            }

            return udp;
        }
        catch
        {
            udp?.Dispose();
            throw;
        }
    }

    private static IPEndPoint NormalizeReportedEndPoint(IPEndPoint ep) =>
        ep.Address.IsIPv4MappedToIPv6
            ? new IPEndPoint(ep.Address.MapToIPv4(), ep.Port)
            : ep;

    private static IPEndPoint NormalizeForSocket(UdpClient sock, IPEndPoint ep)
    {
        if (sock.Client.AddressFamily == AddressFamily.InterNetworkV6
            && sock.Client.DualMode
            && ep.AddressFamily == AddressFamily.InterNetwork)
        {
            return new IPEndPoint(ep.Address.MapToIPv6(), ep.Port);
        }

        if (sock.Client.AddressFamily == AddressFamily.InterNetwork && ep.Address.IsIPv4MappedToIPv6)
        {
            return new IPEndPoint(ep.Address.MapToIPv4(), ep.Port);
        }

        return ep;
    }

    private static ulong GenerateNonZeroNonce()
    {
        Span<byte> buf = stackalloc byte[8];
        while (true)
        {
            RandomNumberGenerator.Fill(buf);
            var val = BinaryPrimitives.ReadUInt64LittleEndian(buf);
            if (val != 0)
            {
                return val;
            }
        }
    }

    private static void WaitQuietly(Task? task)
    {
        if (task is null)
        {
            return;
        }

        try
        {
            task.Wait(TimeSpan.FromSeconds(1));
        }
        catch (AggregateException)
        {
            // Expected cancellation during disposal.
        }
    }
}
