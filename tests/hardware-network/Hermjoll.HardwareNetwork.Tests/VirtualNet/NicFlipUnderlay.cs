using System.Collections.Concurrent;
using System.Globalization;
using Hermjoll.Network.CacheEngine.Transport;
using Laeradr.Peripherals.Bus;
using Laeradr.Peripherals.Nic;

namespace Hermjoll.HardwareNetwork.Tests.VirtualNet;

/// <summary>
/// Bridges a real R3-03 <see cref="NicEdgeActor"/> (accessed strictly through <see cref="PeripheralBus"/>,
/// hardware-tagged <see cref="CapabilityToken"/>s, linear <see cref="BufferCap"/> TX/RX pools, and
/// credit-gated subscriptions) into R3-04's <see cref="IFlipUnderlay"/>.
/// Supports both <see cref="VirtualSwitchBackend"/> and <see cref="UdpEncapBackend"/>.
/// </summary>
internal sealed class NicFlipUnderlay : IFlipUnderlay
{
    private sealed class TxSlot
    {
        public TxSlot(BufferCap buffer)
        {
            Buffer = buffer;
            RequestBytes = new byte[TransmitBufferRequest.ByteSize];
        }

        public BufferCap Buffer { get; }

        public byte[] RequestBytes { get; }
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
    private long _txFramesFailed;
    private long _rxFramesDelivered;
    private long _rxNonFlipIgnored;
    private int _lastTxErrorCode;
    private volatile bool _linkUp;
    private int _disposed;

    public NicFlipUnderlay(
        PeripheralBus bus,
        CapabilityToken nicCap,
        uint sinkActorId,
        int rxPoolSize = 32,
        int initialTxPoolSize = 4,
        uint initialCredits = 256,
        uint creditRefillBatch = 32)
    {
        ArgumentNullException.ThrowIfNull(bus);
        ArgumentOutOfRangeException.ThrowIfLessThan(rxPoolSize, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(initialTxPoolSize, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(initialCredits, 1U);

        _bus = bus;
        _nicCap = nicCap;
        _sinkActorId = sinkActorId;

        var infoResp = _bus.Send(_nicCap, NicCommandIds.GetNicInfo);
        if (!infoResp.Succeeded)
        {
            throw new InvalidOperationException($"Failed to query NIC info: error 0x{infoResp.ErrorCode:X4}.");
        }

        var info = NicInfo.Decode(infoResp.PayloadBytes.Span);
        _hwAddr = info.HwAddr;
        _linkUp = info.LinkUp;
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
            throw new InvalidOperationException($"Failed to subscribe to NIC RX/Link streams: error 0x{subResp.ErrorCode:X4}.");
        }

        var effectiveRxCount = Math.Min(rxPoolSize, info.MaxRxPool);
        for (var i = 0; i < effectiveRxCount; i++)
        {
            var rxCap = AllocatePacketBufferOrThrow();
            var encodedCap = rxCap.ToBytes();
            _rxCapWireBytes[rxCap.BufferId] = encodedCap;
            _allocatedRxBuffers.Add(rxCap);

            var postResp = _bus.Send(_nicCap, NicCommandIds.PostRxBuffer, payload: encodedCap);
            if (!postResp.Succeeded)
            {
                throw new InvalidOperationException($"Failed to post initial RX BufferCap {rxCap.BufferId}: error 0x{postResp.ErrorCode:X4}.");
            }
        }

        var effectiveTxCount = Math.Min(initialTxPoolSize, info.MaxTxInFlight);
        for (var i = 0; i < effectiveTxCount; i++)
        {
            var txCap = AllocatePacketBufferOrThrow();
            _allocatedTxBuffers.Add(txCap);
            _txPool.Push(new TxSlot(txCap));
        }
    }

    public UnderlayEndpoint LocalEndpoint { get; }

    public int ActiveMtu { get; }

    public ulong HwAddr => _hwAddr;

    public bool IsLinkUp => _linkUp;

    public long TxFramesSent => Interlocked.Read(ref _txFramesSent);

    public long TxFramesFailed => Interlocked.Read(ref _txFramesFailed);

    public long RxFramesDelivered => Interlocked.Read(ref _rxFramesDelivered);

    public long RxNonFlipIgnored => Interlocked.Read(ref _rxNonFlipIgnored);

    public ushort LastTxErrorCode => (ushort)Volatile.Read(ref _lastTxErrorCode);

    public event EventHandler<DatagramReceivedEventArgs>? DatagramReceived;

    public static UnderlayEndpoint FormatL2Endpoint(ulong hwAddr) =>
        new(hwAddr.ToString("X16", CultureInfo.InvariantCulture), NicProtocolTags.Flip, IsL2: true);

    public static bool TryParseL2Endpoint(UnderlayEndpoint endpoint, out ulong hwAddr)
    {
        if (!endpoint.IsL2 || string.IsNullOrWhiteSpace(endpoint.Address))
        {
            hwAddr = 0;
            return false;
        }

        return ulong.TryParse(endpoint.Address, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out hwAddr);
    }

    public void Send(UnderlayEndpoint destination, ReadOnlySpan<byte> datagram)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (!TryParseL2Endpoint(destination, out var dstAddr))
        {
            throw new TransportException(TransportErrorCode.InvalidPacket, $"Invalid L2 destination endpoint '{destination}'.");
        }

        TransmitFrame(dstAddr, datagram);
    }

    public void Broadcast(ReadOnlySpan<byte> datagram)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        TransmitFrame(NicConstants.BroadcastAddress, datagram);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        // Unsubscribe all NIC streams and terminate the sink BEFORE draining/freeing buffers
        // so no new RX events are delivered concurrently with reclamation.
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

    private void TransmitFrame(ulong dstAddr, ReadOnlySpan<byte> datagram)
    {
        if (datagram.Length > ActiveMtu)
        {
            throw new TransportException(
                TransportErrorCode.InvalidPacket,
                $"Datagram length {datagram.Length} exceeds active NIC MTU {ActiveMtu}.");
        }

        if (!TryAcquireTxSlot(out var slot))
        {
            Interlocked.Increment(ref _txFramesFailed);
            return;
        }

        var returnToPool = false;
        try
        {
            if (!_bus.Buffers.TryWriteComputeBytes(slot.Buffer, offset: 0, datagram, out var writeErr))
            {
                if (writeErr == HardwareErrorCodes.Revoked && TryAllocateFreshTxSlot(out var freshSlot))
                {
                    slot = freshSlot;
                    if (!_bus.Buffers.TryWriteComputeBytes(slot.Buffer, offset: 0, datagram, out writeErr))
                    {
                        Volatile.Write(ref _lastTxErrorCode, writeErr);
                        Interlocked.Increment(ref _txFramesFailed);
                        return;
                    }
                }
                else
                {
                    if (writeErr != HardwareErrorCodes.Revoked)
                    {
                        Volatile.Write(ref _lastTxErrorCode, writeErr);
                    }

                    Interlocked.Increment(ref _txFramesFailed);
                    return;
                }
            }

            var meta = new TxMeta(
                dstAddr,
                NicProtocolTags.Flip,
                PayloadOffset: 0,
                PayloadLength: (ushort)datagram.Length);
            slot.Buffer.WriteTo(slot.RequestBytes.AsSpan(0, BufferCap.ByteSize));
            meta.WriteTo(slot.RequestBytes.AsSpan(BufferCap.ByteSize, TxMeta.ByteSize));

            var resp = _bus.Send(_nicCap, NicCommandIds.TransmitBuffer, payload: slot.RequestBytes);
            if (!resp.Succeeded)
            {
                Volatile.Write(ref _lastTxErrorCode, resp.ErrorCode);
                Interlocked.Increment(ref _txFramesFailed);
                returnToPool = _bus.Buffers.TryGetOwnership(slot.Buffer, out var own) && own == BufferOwnership.ComputeOwned;
                return;
            }

            returnToPool = true;
            var txResult = TxResult.Decode(resp.PayloadBytes.Span);
            if (txResult.Status == TxStatus.Sent)
            {
                Interlocked.Increment(ref _txFramesSent);
            }
            else
            {
                Interlocked.Increment(ref _txFramesFailed);
            }
        }
        finally
        {
            lock (_txLock)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    // Ensure an in-flight TX slot released after Dispose() never leaks.
                    _bus.Send(_nicCap, NicCommandIds.FreePacketBuffer, payload: slot.Buffer.ToBytes());
                }
                else if (returnToPool)
                {
                    _txPool.Push(slot);
                }
            }
        }
    }

    private bool TryAcquireTxSlot(out TxSlot slot)
    {
        lock (_txLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                slot = null!;
                return false;
            }

            if (_txPool.Count > 0)
            {
                slot = _txPool.Pop();
                return true;
            }
        }

        return TryAllocateFreshTxSlot(out slot);
    }

    private bool TryAllocateFreshTxSlot(out TxSlot slot)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            slot = null!;
            return false;
        }

        var allocResp = _bus.Send(_nicCap, NicCommandIds.AllocPacketBuffer, argument: _packetBufferBytes);
        if (!allocResp.Succeeded || !BufferCap.TryReadFrom(allocResp.PayloadBytes.Span, out var cap))
        {
            Volatile.Write(ref _lastTxErrorCode, allocResp.ErrorCode);
            slot = null!;
            return false;
        }

        var created = new TxSlot(cap);
        lock (_txLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                _bus.Send(_nicCap, NicCommandIds.FreePacketBuffer, payload: cap.ToBytes());
                slot = null!;
                return false;
            }

            _allocatedTxBuffers.Add(cap);
        }

        slot = created;
        return true;
    }

    private BufferCap AllocatePacketBufferOrThrow()
    {
        var allocResp = _bus.Send(_nicCap, NicCommandIds.AllocPacketBuffer, argument: _packetBufferBytes);
        if (!allocResp.Succeeded || !BufferCap.TryReadFrom(allocResp.PayloadBytes.Span, out var cap))
        {
            throw new InvalidOperationException($"Failed to allocate NIC packet buffer: error 0x{allocResp.ErrorCode:X4}.");
        }

        return cap;
    }

    private void OnHardwareEvent(PushedHardwareEvent evt)
    {
        // Keep the PeripheralBus sink mailbox O(1) bounded during sustained transfers.
        _bus.TryDequeueSinkEvent(_sinkActorId, out _);

        switch (evt.EventTag)
        {
            case NicEventTag.RxBufferFrame:
                HandleRxBufferFrame(evt.Payload.Span);
                break;

            case NicEventTag.RxInlineFrame:
                if (Volatile.Read(ref _disposed) == 0)
                {
                    ReplenishCreditsIfNeeded();
                    HandleRxInlineFrame(evt.Payload.Span);
                }

                break;

            case NicEventTag.LinkStateChanged:
                if (Volatile.Read(ref _disposed) == 0)
                {
                    ReplenishCreditsIfNeeded();
                    var linkEvt = LinkStateChangedEvent.Decode(evt.Payload.Span);
                    _linkUp = linkEvt.LinkUp;
                }

                break;
        }
    }

    private void HandleRxBufferFrame(ReadOnlySpan<byte> payload)
    {
        var rxEvt = RxBufferFrameEvent.Decode(payload);
        var payloadLen = rxEvt.Header.PayloadLength;
        var frameCopy = payloadLen == 0 ? [] : new byte[payloadLen];
        var readOk = payloadLen == 0 || _bus.Buffers.TryReadComputeBytes(rxEvt.Buffer, 0, frameCopy, out _);

        var capBytes = _rxCapWireBytes.GetOrAdd(rxEvt.Buffer.BufferId, static (_, c) => c.ToBytes(), rxEvt.Buffer);
        uint toGrant = 0;

        lock (_rxRefillLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                // Disposed concurrently while RX event was in flight: free instead of re-posting.
                _bus.Send(_nicCap, NicCommandIds.FreePacketBuffer, payload: capBytes);
                return;
            }

            // Immediately re-post the consumed RX BufferCap BEFORE invoking higher-layer callbacks
            // so sustained multi-frame FLIP SACK bursts never starve the NIC RX ring.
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

        if (rxEvt.Header.ProtocolTag != NicProtocolTags.Flip)
        {
            Interlocked.Increment(ref _rxNonFlipIgnored);
            return;
        }

        Interlocked.Increment(ref _rxFramesDelivered);
        var srcEndpoint = FormatL2Endpoint(rxEvt.Header.SrcAddr);
        DatagramReceived?.Invoke(this, new DatagramReceivedEventArgs(srcEndpoint, frameCopy));
    }

    private void HandleRxInlineFrame(ReadOnlySpan<byte> payload)
    {
        var rxEvt = RxInlineFrameEvent.Decode(payload);
        if (rxEvt.Header.ProtocolTag != NicProtocolTags.Flip)
        {
            Interlocked.Increment(ref _rxNonFlipIgnored);
            return;
        }

        Interlocked.Increment(ref _rxFramesDelivered);
        var srcEndpoint = FormatL2Endpoint(rxEvt.Header.SrcAddr);
        DatagramReceived?.Invoke(this, new DatagramReceivedEventArgs(srcEndpoint, rxEvt.Payload));
    }

    private void ReplenishCreditsIfNeeded()
    {
        uint toGrant = 0;
        lock (_rxRefillLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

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
    }
}
