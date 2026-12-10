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
    private readonly UdpClient _udp;
    private readonly ConcurrentDictionary<ulong, IPEndPoint> _peers = new();
    private readonly ConcurrentDictionary<IPEndPoint, byte> _bootstrapEndPoints = new();
    private readonly ConcurrentDictionary<ulong, Action<NicFrameHeader, ReadOnlyMemory<byte>>> _endpoints = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _receiveLoopTask;
    private int _disposed;

    public UdpEncapBackend(IPEndPoint localEndPoint, uint linkSpeedMbps = 1_000)
    {
        ArgumentNullException.ThrowIfNull(localEndPoint);
        _udp = new UdpClient(localEndPoint);
        LocalEndPoint = (IPEndPoint)_udp.Client.LocalEndPoint!;
        LinkSpeedMbps = linkSpeedMbps;
        IsLinkUp = true;
        _receiveLoopTask = Task.Run(() => ReceiveLoopAsync(_cts.Token));
    }

    public IPEndPoint LocalEndPoint { get; }

    public bool IsLinkUp { get; set; }

    public uint LinkSpeedMbps { get; set; }

    /// <summary>
    /// When enabled (default), incoming unicast source hardware addresses are automatically
    /// associated with the sender's UDP <see cref="IPEndPoint"/> (L2 MAC learning over UDP).
    /// </summary>
    public bool AutoLearnPeers { get; set; } = true;

    public void AddPeer(ulong peerHwAddr, IPEndPoint remoteEndPoint)
    {
        ArgumentNullException.ThrowIfNull(remoteEndPoint);
        _peers[peerHwAddr] = remoteEndPoint;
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
        ArgumentNullException.ThrowIfNull(remoteEndPoint);
        if (!remoteEndPoint.Equals(LocalEndPoint))
        {
            _bootstrapEndPoints[remoteEndPoint] = 0;
        }
    }

    public bool RemoveBootstrapEndPoint(IPEndPoint remoteEndPoint)
    {
        ArgumentNullException.ThrowIfNull(remoteEndPoint);
        return _bootstrapEndPoints.TryRemove(remoteEndPoint, out _);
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
                    if (pair.Key == header.SrcAddr)
                    {
                        continue;
                    }

                    sent ??= [];
                    if (sent.Add(pair.Value))
                    {
                        _udp.Send(datagram, datagram.Length, pair.Value);
                    }
                }

                foreach (var remoteBoot in _bootstrapEndPoints.Keys)
                {
                    if (remoteBoot.Equals(LocalEndPoint))
                    {
                        continue;
                    }

                    sent ??= [];
                    if (sent.Add(remoteBoot))
                    {
                        _udp.Send(datagram, datagram.Length, remoteBoot);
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

    private async Task ReceiveLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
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
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                continue;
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
                && (header.SrcAddr & NicConstants.MulticastBitMask) == 0)
            {
                _peers[header.SrcAddr] = result.RemoteEndPoint;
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
