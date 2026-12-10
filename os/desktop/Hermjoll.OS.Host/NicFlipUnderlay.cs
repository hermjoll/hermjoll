using System.Collections.Concurrent;
using System.Globalization;
using Hermjoll.Network.CacheEngine.Transport;
using Laeradr.Peripherals.Bus;
using Laeradr.Peripherals.Nic;

namespace Hermjoll.OS.Host;

/// <summary>
/// Event payload delivered when a non-FLIP L2 discovery frame (<see cref="NicProtocolTags.LinkDiscovery"/>)
/// arrives on <see cref="NicFlipUnderlay"/>.
/// </summary>
public sealed class LinkDiscoveryFrameEventArgs : EventArgs
{
    public LinkDiscoveryFrameEventArgs(ulong sourceHwAddr, ReadOnlyMemory<byte> payload)
    {
        SourceHwAddr = sourceHwAddr;
        Payload = payload;
    }

    public ulong SourceHwAddr { get; }

    public ReadOnlyMemory<byte> Payload { get; }
}

/// <summary>
/// Production bridge wiring a real <see cref="NicEdgeActor"/> (via <see cref="PeripheralBus"/>,
/// linear <see cref="BufferCap"/> TX/RX pools, and credit-gated events) directly into
/// <see cref="IFlipUnderlay"/> for <see cref="FlipPeerNode"/> while also carrying
/// <see cref="NicProtocolTags.LinkDiscovery"/> frames for zero-config peer discovery.
/// </summary>
public sealed class NicFlipUnderlay : IFlipUnderlay
{
    private sealed class TxSlot(BufferCap buffer)
    {
        public BufferCap Buffer { get; } = buffer;

        public byte[] RequestBytes { get; } = new byte[TransmitBufferRequest.ByteSize];
    }

    private readonly PeripheralBus _bus;
    private readonly CapabilityToken _nicCap;
    private readonly uint _sinkActorId;
    private readonly ulong _hwAddr;
    private readonly ulong _packetBufferBytes;
    private readonly uint _creditRefillBatch;

    private readonly Lock _txLock = new();
    private readonly Lock _rxRefillLock = new();
    private readonly Stack<TxSlot> _txPool = new();
    private readonly List<BufferCap> _allocatedTxBuffers = [];
    private readonly List<BufferCap> _allocatedRxBuffers = [];
    private readonly ConcurrentDictionary<uint, byte[]> _rxCapWireBytes = new();

    private uint _consumedCredits;
    private long _txFramesSent;
    private long _rxFramesDelivered;
    private int _disposed;

    public NicFlipUnderlay(
        PeripheralBus bus,
        CapabilityToken nicCap,
        uint sinkActorId = 79_500,
        int rxPoolSize = 32,
        int initialTxPoolSize = 4,
        uint initialCredits = 256,
        uint creditRefillBatch = 32)
    {
        ArgumentNullException.ThrowIfNull(bus);
        _bus = bus;
        _nicCap = nicCap;
        _sinkActorId = sinkActorId;

        var infoResp = _bus.Send(_nicCap, NicCommandIds.GetNicInfo);
        if (!infoResp.Succeeded)
        {
            throw new InvalidOperationException($"NIC GetNicInfo failed: 0x{infoResp.ErrorCode:X4}.");
        }

        var info = NicInfo.Decode(infoResp.PayloadBytes.Span);
        _hwAddr = info.HwAddr;
        ActiveMtu = info.ActiveMtu;
        LocalEndpoint = FormatL2Endpoint(_hwAddr);
        _packetBufferBytes = BufferCapTable.AlignUp64(info.ActiveMtu);
        _creditRefillBatch = Math.Max(1U, Math.Min(creditRefillBatch, initialCredits / 2U > 0U ? initialCredits / 2U : 1U));

        var sinkCap = _bus.RegisterSink(_sinkActorId, onEvent: OnHardwareEvent);
        var subResp = _bus.Send(
            _nicCap,
            PeripheralCommandIds.Subscribe,
            PeripheralBus.PackSubscribeArg(NicStreamMask.All, initialCredits),
            sinkCap.ToBytes());
        if (!subResp.Succeeded)
        {
            _bus.TerminateSink(_sinkActorId);
            throw new InvalidOperationException($"NIC Subscribe failed: 0x{subResp.ErrorCode:X4}.");
        }

        try
        {
            var effectiveRx = Math.Min(rxPoolSize, info.MaxRxPool);
            for (var i = 0; i < effectiveRx; i++)
            {
                var rxCap = AllocatePacketBuffer();
                var encodedCap = rxCap.ToBytes();
                _rxCapWireBytes[rxCap.BufferId] = encodedCap;
                _allocatedRxBuffers.Add(rxCap);
                _bus.Send(_nicCap, NicCommandIds.PostRxBuffer, payload: encodedCap);
            }

            var effectiveTx = Math.Min(initialTxPoolSize, info.MaxTxInFlight);
            for (var i = 0; i < effectiveTx; i++)
            {
                var txCap = AllocatePacketBuffer();
                _allocatedTxBuffers.Add(txCap);
                _txPool.Push(new TxSlot(txCap));
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public UnderlayEndpoint LocalEndpoint { get; }

    public ulong HwAddr => _hwAddr;

    public int ActiveMtu { get; }

    public long TxFramesSent => Interlocked.Read(ref _txFramesSent);

    public long RxFramesDelivered => Interlocked.Read(ref _rxFramesDelivered);

    public event EventHandler<DatagramReceivedEventArgs>? DatagramReceived;

    public event EventHandler<LinkDiscoveryFrameEventArgs>? LinkDiscoveryFrameReceived;

    public static UnderlayEndpoint FormatL2Endpoint(ulong hwAddr) =>
        new(hwAddr.ToString("X16", CultureInfo.InvariantCulture), NicProtocolTags.Flip, IsL2: true);

    public void Send(UnderlayEndpoint destination, ReadOnlySpan<byte> datagram)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var dstAddr = ulong.Parse(destination.Address, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        TransmitFrame(dstAddr, NicProtocolTags.Flip, datagram);
    }

    public void Broadcast(ReadOnlySpan<byte> datagram)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        TransmitFrame(NicConstants.BroadcastAddress, NicProtocolTags.Flip, datagram);
    }

    /// <summary>
    /// Transmits a custom L2 protocol frame (such as <see cref="NicProtocolTags.LinkDiscovery"/>)
    /// through the real <see cref="NicEdgeActor"/> <see cref="BufferCap"/> TX pool.
    /// </summary>
    public void SendProtocolFrame(ulong dstAddr, ushort protocolTag, ReadOnlySpan<byte> payload)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        TransmitFrame(dstAddr, protocolTag, payload);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _bus.Send(_nicCap, PeripheralCommandIds.Unsubscribe, NicStreamMask.All);
        _bus.TerminateSink(_sinkActorId);

        lock (_rxRefillLock)
        {
            _bus.Send(_nicCap, NicCommandIds.DrainRxBuffers, argument: 0);
            for (var i = 0; i < _allocatedRxBuffers.Count; i++)
            {
                _bus.Send(_nicCap, NicCommandIds.FreePacketBuffer, payload: _allocatedRxBuffers[i].ToBytes());
            }

            _allocatedRxBuffers.Clear();
        }

        lock (_txLock)
        {
            for (var i = 0; i < _allocatedTxBuffers.Count; i++)
            {
                _bus.Send(_nicCap, NicCommandIds.FreePacketBuffer, payload: _allocatedTxBuffers[i].ToBytes());
            }

            _allocatedTxBuffers.Clear();
            _txPool.Clear();
        }
    }

    private void TransmitFrame(ulong dstAddr, ushort protocolTag, ReadOnlySpan<byte> datagram)
    {
        if (datagram.Length > ActiveMtu)
        {
            return;
        }

        TxSlot slot;
        lock (_txLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            slot = _txPool.Count > 0 ? _txPool.Pop() : AllocateFreshTxSlot();
        }

        var returnToPool = false;
        try
        {
            if (!_bus.Buffers.TryWriteComputeBytes(slot.Buffer, 0, datagram, out _))
            {
                return;
            }

            var meta = new TxMeta(dstAddr, protocolTag, 0, (ushort)datagram.Length);
            slot.Buffer.WriteTo(slot.RequestBytes.AsSpan(0, BufferCap.ByteSize));
            meta.WriteTo(slot.RequestBytes.AsSpan(BufferCap.ByteSize, TxMeta.ByteSize));

            var resp = _bus.Send(_nicCap, NicCommandIds.TransmitBuffer, payload: slot.RequestBytes);
            if (resp.Succeeded)
            {
                returnToPool = true;
                var txResult = TxResult.Decode(resp.PayloadBytes.Span);
                if (txResult.Status == TxStatus.Sent)
                {
                    Interlocked.Increment(ref _txFramesSent);
                }
            }
        }
        finally
        {
            lock (_txLock)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    _bus.Send(_nicCap, NicCommandIds.FreePacketBuffer, payload: slot.Buffer.ToBytes());
                }
                else if (returnToPool)
                {
                    _txPool.Push(slot);
                }
            }
        }
    }

    private TxSlot AllocateFreshTxSlot()
    {
        var cap = AllocatePacketBuffer();
        _allocatedTxBuffers.Add(cap);
        return new TxSlot(cap);
    }

    private BufferCap AllocatePacketBuffer()
    {
        var resp = _bus.Send(_nicCap, NicCommandIds.AllocPacketBuffer, argument: _packetBufferBytes);
        if (!resp.Succeeded || !BufferCap.TryReadFrom(resp.PayloadBytes.Span, out var cap))
        {
            throw new InvalidOperationException($"AllocPacketBuffer failed: 0x{resp.ErrorCode:X4}.");
        }

        return cap;
    }

    private void OnHardwareEvent(PushedHardwareEvent evt)
    {
        _bus.TryDequeueSinkEvent(_sinkActorId, out _);
        if (evt.EventTag != NicEventTag.RxBufferFrame)
        {
            return;
        }

        var rxEvt = RxBufferFrameEvent.Decode(evt.Payload.Span);
        var payloadLen = rxEvt.Header.PayloadLength;
        var frameCopy = payloadLen == 0 ? [] : new byte[payloadLen];
        var readOk = payloadLen == 0 || _bus.Buffers.TryReadComputeBytes(rxEvt.Buffer, 0, frameCopy, out _);

        var capBytes = _rxCapWireBytes.GetOrAdd(rxEvt.Buffer.BufferId, static (_, c) => c.ToBytes(), rxEvt.Buffer);
        uint toGrant = 0;
        lock (_rxRefillLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                _bus.Send(_nicCap, NicCommandIds.FreePacketBuffer, payload: capBytes);
                return;
            }

            _bus.Send(_nicCap, NicCommandIds.PostRxBuffer, payload: capBytes);
            _consumedCredits++;
            if (_consumedCredits >= _creditRefillBatch)
            {
                toGrant = _consumedCredits;
                _consumedCredits = 0;
            }
        }

        if (toGrant > 0 && Volatile.Read(ref _disposed) == 0)
        {
            _bus.Send(_nicCap, PeripheralCommandIds.GrantCredits, PeripheralBus.PackSubscribeArg(NicStreamMask.All, toGrant));
        }

        if (!readOk || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        Interlocked.Increment(ref _rxFramesDelivered);
        if (rxEvt.Header.ProtocolTag == NicProtocolTags.Flip)
        {
            DatagramReceived?.Invoke(this, new DatagramReceivedEventArgs(FormatL2Endpoint(rxEvt.Header.SrcAddr), frameCopy));
        }
        else if (rxEvt.Header.ProtocolTag == NicProtocolTags.LinkDiscovery)
        {
            LinkDiscoveryFrameReceived?.Invoke(this, new LinkDiscoveryFrameEventArgs(rxEvt.Header.SrcAddr, frameCopy));
        }
    }
}
