using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace Laeradr.Peripherals.Nic;

/// <summary>
/// Cross-platform real host UDP/IP encapsulation backend (SPEC-HARDWARE-NIC Section 5.2).
/// Encapsulates <c>[NicFrameHeader (24 B) || payload (0..MTU)]</c> inside UDP datagrams via
/// <see cref="UdpClient"/> while keeping IP/UDP completely hidden below <see cref="NicEdgeActor"/>.
/// </summary>
public sealed class UdpEncapBackend : INicLinkBackend, IDisposable
{
    public const int DefaultMaxLearnedPeers = 1024;

    private readonly UdpClient _udp;
    private readonly ConcurrentDictionary<ulong, IPEndPoint> _peers = new();
    private readonly ConcurrentDictionary<IPEndPoint, byte> _bootstrapEndPoints = new();
    private readonly ConcurrentDictionary<ulong, Action<NicFrameHeader, ReadOnlyMemory<byte>>> _endpoints = new();
    private readonly CancellationTokenSource _cts;
    private readonly Task _receiveLoopTask;
    private int _maxLearnedPeers = DefaultMaxLearnedPeers;
    private int _disposed;

    public UdpEncapBackend(IPEndPoint localEndPoint, uint linkSpeedMbps = 1_000, bool dualMode = false)
    {
        ArgumentNullException.ThrowIfNull(localEndPoint);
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
        IsLinkUp = true;
        _cts = new CancellationTokenSource();
        _receiveLoopTask = Task.Run(() => ReceiveLoopAsync(_cts.Token));
    }

    public IPEndPoint LocalEndPoint { get; }

    public bool IsDualMode { get; }

    public bool IsLinkUp { get; set; }

    public uint LinkSpeedMbps { get; set; }

    /// <summary>
    /// When enabled (default), incoming unicast source hardware addresses are automatically
    /// associated with the sender's UDP <see cref="IPEndPoint"/> (L2 MAC learning over UDP).
    /// </summary>
    public bool AutoLearnPeers { get; set; } = true;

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

    public void AddPeer(ulong peerHwAddr, IPEndPoint remoteEndPoint)
    {
        var normalized = NormalizeAndValidateRemoteEndPoint(remoteEndPoint, nameof(remoteEndPoint));
        _peers[peerHwAddr] = normalized;
    }

    public bool RemovePeer(ulong peerHwAddr) => _peers.TryRemove(peerHwAddr, out _);

    public bool TryGetPeerEndPoint(ulong peerHwAddr, out IPEndPoint? remoteEndPoint) =>
        _peers.TryGetValue(peerHwAddr, out remoteEndPoint);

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
        var key = IsDualMode && remoteEndPoint.AddressFamily == AddressFamily.InterNetwork
            ? new IPEndPoint(remoteEndPoint.Address.MapToIPv6(), remoteEndPoint.Port)
            : remoteEndPoint;
        return _bootstrapEndPoints.TryRemove(key, out _);
    }

    public IReadOnlyCollection<IPEndPoint> SnapshotBootstrapEndPoints() => [.. _bootstrapEndPoints.Keys];

    public void AttachEndpoint(
        ulong hwAddr,
        ushort edgeTileId,
        Action<NicFrameHeader, ReadOnlyMemory<byte>> onReceiveFrame)
    {
        ArgumentNullException.ThrowIfNull(onReceiveFrame);
        _endpoints[hwAddr] = onReceiveFrame;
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
                    if (sent.Add(pair.Value) && !TrySendDatagram(datagram, pair.Value))
                    {
                        return TxStatus.LinkDown;
                    }
                }

                foreach (var remoteBoot in _bootstrapEndPoints.Keys)
                {
                    if (IsSelfEndPoint(remoteBoot))
                    {
                        continue;
                    }

                    sent ??= [];
                    if (sent.Add(remoteBoot) && !TrySendDatagram(datagram, remoteBoot))
                    {
                        return TxStatus.LinkDown;
                    }
                }

                return TxStatus.Sent;
            }

            if (_peers.TryGetValue(header.DstAddr, out var remote))
            {
                _udp.Send(datagram, datagram.Length, remote);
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
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        IsLinkUp = false;
        _cts.Cancel();
        _udp.Dispose();
        try
        {
            _receiveLoopTask.Wait(TimeSpan.FromSeconds(1));
        }
        catch (AggregateException)
        {
            // Expected cancellation / socket closure during disposal.
        }

        _cts.Dispose();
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
            if (buffer.Length < NicFrameHeader.ByteSize)
            {
                continue;
            }

            var header = NicFrameHeader.ReadFrom(buffer);
            if (header.PayloadLength != buffer.Length - NicFrameHeader.ByteSize)
            {
                continue;
            }

            if (AutoLearnPeers
                && header.SrcAddr != 0
                && header.SrcAddr != NicConstants.BroadcastAddress
                && (header.SrcAddr & NicConstants.MulticastBitMask) == 0
                && !_endpoints.ContainsKey(header.SrcAddr))
            {
                var remoteEndPoint = result.RemoteEndPoint;
                if (IsDualMode && remoteEndPoint.AddressFamily == AddressFamily.InterNetwork)
                {
                    remoteEndPoint = new IPEndPoint(remoteEndPoint.Address.MapToIPv6(), remoteEndPoint.Port);
                }

                if (!IsSelfEndPoint(remoteEndPoint)
                    && (_peers.ContainsKey(header.SrcAddr) || _peers.Count < MaxLearnedPeers))
                {
                    _peers[header.SrcAddr] = remoteEndPoint;
                }
            }

            ReadOnlyMemory<byte> payload = header.PayloadLength == 0
                ? ReadOnlyMemory<byte>.Empty
                : buffer.AsMemory(NicFrameHeader.ByteSize, header.PayloadLength);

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
    }
}
