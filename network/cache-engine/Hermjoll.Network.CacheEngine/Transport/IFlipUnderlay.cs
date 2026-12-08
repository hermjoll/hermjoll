using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;

namespace Hermjoll.Network.CacheEngine.Transport;

/// <summary>
/// Event payload delivered when a datagram arrives on an IFlipUnderlay.
/// </summary>
public sealed class DatagramReceivedEventArgs : EventArgs
{
    public DatagramReceivedEventArgs(UnderlayEndpoint source, ReadOnlyMemory<byte> datagram)
    {
        Source = source;
        Datagram = datagram;
    }

    public UnderlayEndpoint Source { get; }

    public ReadOnlyMemory<byte> Datagram { get; }
}

/// <summary>
/// Underlay datagram transport shared between raw L2 virtual switch fabrics and real UDP/IP sockets.
/// </summary>
public interface IFlipUnderlay : IDisposable
{
    UnderlayEndpoint LocalEndpoint { get; }

    int ActiveMtu { get; }

    void Send(UnderlayEndpoint destination, ReadOnlySpan<byte> datagram);

    void Broadcast(ReadOnlySpan<byte> datagram);

    event EventHandler<DatagramReceivedEventArgs>? DatagramReceived;
}

/// <summary>
/// Deterministic fault-injection parameters for SimulatedFlipNetwork.
/// </summary>
public sealed record FaultProfile(
    double DropProbability = 0.0,
    double ReorderProbability = 0.0,
    long MinLatencyMs = 1,
    long MaxLatencyMs = 2,
    long ReorderExtraDelayMs = 12,
    Func<UnderlayEndpoint, UnderlayEndpoint, ReadOnlyMemory<byte>, byte[]?>? PayloadCorruptor = null)
{
    public static FaultProfile Clean { get; } = new();
}

/// <summary>
/// Deterministic multi-node virtual fabric supporting injectable VirtualNetworkClock,
/// scriptable packet drop/reorder/latency/corruption, and an explicit partition/heal matrix.
/// </summary>
public sealed class SimulatedFlipNetwork
{
    private sealed record ScheduledDatagram(
        long DeliverAtMs,
        long OrderSeq,
        UnderlayEndpoint Source,
        UnderlayEndpoint Destination,
        byte[] Data);

    private readonly Dictionary<UnderlayEndpoint, SimulatedFlipUnderlay> _nodes = [];
    private readonly HashSet<(UnderlayEndpoint A, UnderlayEndpoint B)> _partitions = [];
    private readonly PriorityQueue<ScheduledDatagram, (long DeliverAtMs, long OrderSeq)> _queue = new();
    private long _orderCounter;

    public SimulatedFlipNetwork(
        VirtualNetworkClock? clock = null,
        INetworkRng? rng = null,
        FaultProfile? faultProfile = null)
    {
        Clock = clock ?? new VirtualNetworkClock();
        Rng = rng ?? new DeterministicNetworkRng(0x51A7_CAFE_BABE_1234UL);
        Faults = faultProfile ?? FaultProfile.Clean;
    }

    public VirtualNetworkClock Clock { get; }

    public INetworkRng Rng { get; }

    public FaultProfile Faults { get; set; }

    public long TotalSentDatagrams { get; private set; }

    public long TotalDroppedDatagrams { get; private set; }

    public long TotalDeliveredDatagrams { get; private set; }

    public int PendingDatagramCount => _queue.Count;

    public SimulatedFlipUnderlay AttachNode(UnderlayEndpoint endpoint, int activeMtu = FlipWireHeader.DefaultWanMtu)
    {
        if (_nodes.ContainsKey(endpoint))
        {
            throw new InvalidOperationException($"Endpoint {endpoint} is already attached to this simulated network.");
        }

        var underlay = new SimulatedFlipUnderlay(this, endpoint, activeMtu);
        _nodes[endpoint] = underlay;
        return underlay;
    }

    public void Partition(UnderlayEndpoint a, UnderlayEndpoint b)
    {
        _partitions.Add((a, b));
        _partitions.Add((b, a));
    }

    public void Isolate(UnderlayEndpoint endpoint)
    {
        foreach (var peer in _nodes.Keys)
        {
            if (peer != endpoint)
            {
                Partition(endpoint, peer);
            }
        }
    }

    public void Heal(UnderlayEndpoint a, UnderlayEndpoint b)
    {
        _partitions.Remove((a, b));
        _partitions.Remove((b, a));
    }

    public void HealAll() => _partitions.Clear();

    public bool IsPartitioned(UnderlayEndpoint source, UnderlayEndpoint destination) =>
        _partitions.Contains((source, destination));

    public int Step(long advanceMs = 1)
    {
        if (advanceMs > 0)
        {
            Clock.AdvanceMilliseconds(advanceMs);
        }

        var delivered = 0;
        var now = Clock.NowMilliseconds;
        while (_queue.TryPeek(out var next, out _) && next.DeliverAtMs <= now)
        {
            _queue.Dequeue();
            if (IsPartitioned(next.Source, next.Destination))
            {
                TotalDroppedDatagrams++;
                continue;
            }

            if (_nodes.TryGetValue(next.Destination, out var target))
            {
                TotalDeliveredDatagrams++;
                delivered++;
                target.Deliver(next.Source, next.Data);
            }
        }

        return delivered;
    }

    public int DrainAll(int maxSteps = 10_000, long stepMs = 5)
    {
        var total = 0;
        for (var i = 0; i < maxSteps && _queue.Count > 0; i++)
        {
            if (_queue.TryPeek(out var next, out _) && next.DeliverAtMs > Clock.NowMilliseconds)
            {
                Clock.AdvanceMilliseconds(Math.Max(stepMs, next.DeliverAtMs - Clock.NowMilliseconds));
            }

            total += Step(0);
        }

        return total;
    }

    internal void EnqueueSend(UnderlayEndpoint source, UnderlayEndpoint destination, ReadOnlySpan<byte> datagram)
    {
        TotalSentDatagrams++;
        if (IsPartitioned(source, destination))
        {
            TotalDroppedDatagrams++;
            return;
        }

        var faults = Faults;
        if (faults.DropProbability > 0.0 && Rng.NextDouble() < faults.DropProbability)
        {
            TotalDroppedDatagrams++;
            return;
        }

        var copy = datagram.ToArray();
        if (faults.PayloadCorruptor is not null)
        {
            var mutated = faults.PayloadCorruptor(source, destination, copy);
            if (mutated is not null)
            {
                copy = mutated;
            }
        }

        var spanMs = Math.Max(0L, faults.MaxLatencyMs - faults.MinLatencyMs);
        var delay = faults.MinLatencyMs + (spanMs > 0 ? (long)(Rng.NextUInt64() % (ulong)(spanMs + 1)) : 0L);
        if (faults.ReorderProbability > 0.0 && Rng.NextDouble() < faults.ReorderProbability)
        {
            delay += faults.ReorderExtraDelayMs;
        }

        var deliverAt = Clock.NowMilliseconds + Math.Max(1L, delay);
        var seq = Interlocked.Increment(ref _orderCounter);
        _queue.Enqueue(new ScheduledDatagram(deliverAt, seq, source, destination, copy), (deliverAt, seq));
    }

    internal void EnqueueBroadcast(UnderlayEndpoint source, ReadOnlySpan<byte> datagram)
    {
        foreach (var peer in _nodes.Keys)
        {
            if (peer != source)
            {
                EnqueueSend(source, peer, datagram);
            }
        }
    }

    internal void Detach(UnderlayEndpoint endpoint) => _nodes.Remove(endpoint);
}

/// <summary>
/// Attached node endpoint on a SimulatedFlipNetwork.
/// </summary>
public sealed class SimulatedFlipUnderlay : IFlipUnderlay
{
    private readonly SimulatedFlipNetwork _network;
    private bool _disposed;

    internal SimulatedFlipUnderlay(SimulatedFlipNetwork network, UnderlayEndpoint endpoint, int activeMtu)
    {
        _network = network;
        LocalEndpoint = endpoint;
        ActiveMtu = activeMtu;
    }

    public UnderlayEndpoint LocalEndpoint { get; }

    public int ActiveMtu { get; }

    public event EventHandler<DatagramReceivedEventArgs>? DatagramReceived;

    public void Send(UnderlayEndpoint destination, ReadOnlySpan<byte> datagram)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _network.EnqueueSend(LocalEndpoint, destination, datagram);
    }

    public void Broadcast(ReadOnlySpan<byte> datagram)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _network.EnqueueBroadcast(LocalEndpoint, datagram);
    }

    internal void Deliver(UnderlayEndpoint source, byte[] data)
    {
        if (!_disposed)
        {
            DatagramReceived?.Invoke(this, new DatagramReceivedEventArgs(source, data));
        }
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            _disposed = true;
            _network.Detach(LocalEndpoint);
        }
    }
}

/// <summary>
/// Real cross-platform UDP/IPv4/IPv6 underlay backed by System.Net.Sockets.UdpClient.
/// </summary>
public sealed class UdpFlipUnderlay : IFlipUnderlay
{
    private readonly UdpClient _client;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<UnderlayEndpoint, byte> _broadcastPeers = new();
    private readonly Task _receiveLoopTask;
    private bool _disposed;

    public UdpFlipUnderlay(
        IPAddress bindAddress,
        int port = 0,
        int activeMtu = FlipWireHeader.DefaultWanMtu)
    {
        ArgumentNullException.ThrowIfNull(bindAddress);
        _client = new UdpClient(new IPEndPoint(bindAddress, port));
        var bound = (IPEndPoint)_client.Client.LocalEndPoint!;
        LocalEndpoint = new UnderlayEndpoint(bound.Address.ToString(), bound.Port, IsL2: false);
        ActiveMtu = activeMtu;
        _receiveLoopTask = Task.Run(ReceiveLoopAsync);
    }

    public UnderlayEndpoint LocalEndpoint { get; }

    public int ActiveMtu { get; }

    public event EventHandler<DatagramReceivedEventArgs>? DatagramReceived;

    /// <summary>
    /// Registers a peer endpoint for local LAN/loopback broadcast emulation when OS multicast is unavailable.
    /// </summary>
    public void AddBroadcastPeer(UnderlayEndpoint peer) => _broadcastPeers.TryAdd(peer, 0);

    public void Send(UnderlayEndpoint destination, ReadOnlySpan<byte> datagram)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(destination.Address) ||
            !IPAddress.TryParse(destination.Address, out var ip) ||
            destination.Port is < 1 or > 65535)
        {
            throw new TransportException(TransportErrorCode.InvalidPacket, $"Invalid UDP destination endpoint '{destination}'.");
        }

        var endPoint = new IPEndPoint(ip, destination.Port);
        _client.Send(datagram, endPoint);
    }

    public void Broadcast(ReadOnlySpan<byte> datagram)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        foreach (var peer in _broadcastPeers.Keys)
        {
            if (peer != LocalEndpoint)
            {
                Send(peer, datagram);
            }
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Isolates untrusted packet handler exceptions so one malformed datagram never kills the UDP receive loop.")]
    private async Task ReceiveLoopAsync()
    {
        var token = _cts.Token;
        while (!token.IsCancellationRequested)
        {
            try
            {
                var result = await _client.ReceiveAsync(token).ConfigureAwait(false);
                var src = new UnderlayEndpoint(result.RemoteEndPoint.Address.ToString(), result.RemoteEndPoint.Port, IsL2: false);
                try
                {
                    DatagramReceived?.Invoke(this, new DatagramReceivedEventArgs(src, result.Buffer));
                }
                catch (Exception) when (!token.IsCancellationRequested)
                {
                    // Isolate datagram handler exceptions so one malformed packet never kills the receive loop.
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException) when (token.IsCancellationRequested)
            {
                break;
            }
            catch (SocketException)
            {
                // Ignore transient UDP socket errors (e.g., ICMP port unreachable) and keep receiving.
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _cts.Cancel();
        _client.Dispose();
        try
        {
            _receiveLoopTask.Wait(TimeSpan.FromSeconds(1));
        }
        catch (AggregateException)
        {
            // Expected during cancellation/disposal.
        }

        _cts.Dispose();
    }
}
