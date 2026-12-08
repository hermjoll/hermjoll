using System.Buffers.Binary;
using Laeradr.Peripherals.Bus;
using Laeradr.Simulator.Observability;
using Laeradr.Simulator.Tile;

namespace Laeradr.Peripherals.Nic;

/// <summary>
/// Protocol-agnostic Network Interface (NIC) edge-tile actor (<c>DeviceKind = 0x0004</c>,
/// SPEC-HARDWARE-NIC). Supports linear <see cref="BufferCap"/> TX handoff with arbitrary
/// <c>payload_offset</c> headroom, pre-posted <see cref="BufferCap"/> RX rings, optional
/// <c>&lt;= 64 B</c> inline fast path, strict credit + RX-pool backpressure counters, and
/// dual-mode backends (<see cref="VirtualSwitchBackend"/> / <see cref="UdpEncapBackend"/>).
/// </summary>
public sealed class NicEdgeActor : IPeripheralEdgeActor
{
    public const ulong DefaultMaxBufferBytes = 16UL * 1024 * 1024;

    private readonly BufferCapTable _buffers;
    private readonly ClockEdgeActor _clock;
    private readonly INicLinkBackend _backend;
    private readonly CreditSubscriptionStream _subscription;
    private readonly Queue<BufferCap> _rxPool = new();
    private readonly Lock _rxLock = new();
    private Func<CapabilityToken, PushedHardwareEvent, ushort>? _deliverCallback;

    private ushort _activeMtu = NicConstants.DefaultMtu;
    private bool _promiscuous;
    private byte _inlineRxThreshold;
    private bool _linkUp;
    private uint _linkSpeedMbps;

    private ulong _txSeq;
    private ulong _rxSeq;
    private ulong _txFrames;
    private ulong _txBytes;
    private ulong _rxFrames;
    private ulong _rxBytes;
    private ulong _txDropped;
    private ulong _rxDroppedNoCredit;
    private ulong _rxDroppedNoBuffer;
    private ulong _rxCrcErrors;
    private uint _droppedSinceLast;
    private ushort _txInFlight;

    private bool _hasPendingLinkEvent;
    private LinkStateChangedEvent _pendingLinkEvent;

    public NicEdgeActor(
        uint actorId,
        ulong hwAddr,
        BufferCapTable buffers,
        ClockEdgeActor clock,
        INicLinkBackend backend,
        ushort edgeTileId = 0,
        string name = "VirtualNic0",
        NicFeatures features = NicFeatures.SupportsJumbo
            | NicFeatures.SupportsInlineFastPath
            | NicFeatures.SupportsPromiscuous
            | NicFeatures.SupportsMulticastFilter
            | NicFeatures.HardwareCrc
            | NicFeatures.VirtualBackend,
        ushort maxMtu = NicConstants.MaxJumboMtu,
        ushort maxTxInFlight = 64,
        ushort maxRxPool = 64,
        ulong maxBufferBytes = DefaultMaxBufferBytes,
        bool isHotPluggable = true,
        uint maxCredits = 512)
    {
        ArgumentNullException.ThrowIfNull(buffers);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(backend);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxMtu, NicConstants.MinMtu);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxMtu, NicConstants.MaxJumboMtu);

        ActorId = actorId;
        HwAddr = hwAddr;
        EdgeTileId = edgeTileId;
        Name = name;
        _buffers = buffers;
        _clock = clock;
        _backend = backend;
        Features = features;
        MaxMtu = features.HasFlag(NicFeatures.SupportsJumbo)
            ? maxMtu
            : Math.Min(maxMtu, NicConstants.DefaultMtu);
        _activeMtu = Math.Min(NicConstants.DefaultMtu, MaxMtu);
        MaxTxInFlight = maxTxInFlight;
        MaxRxPool = maxRxPool;
        MaxBufferBytes = maxBufferBytes;
        IsHotPluggable = isHotPluggable;
        _linkUp = backend.IsLinkUp;
        _linkSpeedMbps = backend.LinkSpeedMbps;

        _subscription = new CreditSubscriptionStream(
            NicStreamMask.All,
            maxCredits,
            isExclusive: false,
            ZeroCreditPolicy.DropWithCounter);

        _backend.AttachEndpoint(HwAddr, EdgeTileId, OnBackendFrameReceived);
    }

    public uint ActorId { get; }

    public ulong HwAddr { get; }

    public ushort EdgeTileId { get; }

    public string Name { get; }

    public DeviceKind DeviceKind => DeviceKind.NetworkInterface;

    public NicFeatures Features { get; }

    public uint DescriptorFlags => (uint)Features;

    public bool IsHotPluggable { get; }

    public uint Revision => 1;

    public ulong MaxBufferBytes { get; }

    public uint DeviceId { get; set; }

    public uint Generation { get; set; } = 1;

    public DeviceState State { get; set; } = DeviceState.Unclaimed;

    public ushort ActiveMtu => _activeMtu;

    public ushort MaxMtu { get; }

    public ushort MaxTxInFlight { get; }

    public ushort MaxRxPool { get; }

    public bool LinkUp => _linkUp;

    public bool Promiscuous => _promiscuous;

    public byte InlineRxThreshold => _inlineRxThreshold;

    public int RxPoolDepth
    {
        get
        {
            lock (_rxLock)
            {
                return _rxPool.Count;
            }
        }
    }

    public ushort TxInFlight
    {
        get
        {
            lock (_rxLock)
            {
                return _txInFlight;
            }
        }
    }

    public CreditSubscriptionStream Subscription => _subscription;

    public NicStats StatsSnapshot
    {
        get
        {
            lock (_rxLock)
            {
                return new NicStats(
                    _txFrames,
                    _txBytes,
                    _rxFrames,
                    _rxBytes,
                    _txDropped,
                    _rxDroppedNoCredit,
                    _rxDroppedNoBuffer,
                    _rxCrcErrors);
            }
        }
    }

    public void AttachEventDelivery(Func<CapabilityToken, PushedHardwareEvent, ushort>? deliverCallback) =>
        _deliverCallback = deliverCallback;

    public CapPermissions? GetRequiredPermissions(ulong commandOrTag) => commandOrTag switch
    {
        NicCommandIds.GetNicInfo => CapPermissions.Send | CapPermissions.Read,
        NicCommandIds.GetNicStats => CapPermissions.Send | CapPermissions.Read,
        NicCommandIds.ConfigureNic => CapPermissions.Send | CapPermissions.Admin,
        NicCommandIds.AllocPacketBuffer => CapPermissions.Send | CapPermissions.Write,
        NicCommandIds.FreePacketBuffer => CapPermissions.Send | CapPermissions.Write,
        NicCommandIds.TransmitBuffer => CapPermissions.Send | CapPermissions.Write,
        NicCommandIds.TransmitInline => CapPermissions.Send | CapPermissions.Write,
        NicCommandIds.PostRxBuffer => CapPermissions.Send | CapPermissions.Receive,
        NicCommandIds.DrainRxBuffers => CapPermissions.Send | CapPermissions.Receive,
        PeripheralCommandIds.Subscribe => CapPermissions.Send | CapPermissions.Receive,
        PeripheralCommandIds.GrantCredits => CapPermissions.Send | CapPermissions.Receive,
        PeripheralCommandIds.Unsubscribe => CapPermissions.Send | CapPermissions.Receive,
        _ => null,
    };

    public EdgeIoResponse HandleMessage(EdgeIoRequest request)
    {
        switch (request.CommandOrTag)
        {
            case NicCommandIds.GetNicInfo:
                return HandleGetNicInfo();

            case NicCommandIds.GetNicStats:
                {
                    var stats = StatsSnapshot;
                    return EdgeIoResponse.OkScalar(stats.RxFrames, stats.Encode());
                }

            case NicCommandIds.ConfigureNic:
                return HandleConfigureNic(request.Payload.Span);

            case NicCommandIds.AllocPacketBuffer:
                return HandleAllocPacketBuffer(request.Argument);

            case NicCommandIds.FreePacketBuffer:
                return HandleFreePacketBuffer(request.Payload.Span);

            case NicCommandIds.TransmitBuffer:
                return HandleTransmitBuffer(request.Payload.Span);

            case NicCommandIds.TransmitInline:
                return HandleTransmitInline(request.Payload.Span);

            case NicCommandIds.PostRxBuffer:
                return HandlePostRxBuffer(request.Payload.Span);

            case NicCommandIds.DrainRxBuffers:
                return HandleDrainRxBuffers(request.Argument);

            case PeripheralCommandIds.Subscribe:
                {
                    lock (_rxLock)
                    {
                        if (!_subscription.TrySubscribe(request.Argument, request.Payload.Span, out var subId, out var err))
                        {
                            return EdgeIoResponse.Fail(err);
                        }

                        var bytes = new byte[8];
                        BinaryPrimitives.WriteUInt64LittleEndian(bytes, subId);
                        return EdgeIoResponse.OkScalar(subId, bytes);
                    }
                }

            case PeripheralCommandIds.GrantCredits:
                {
                    CreditSubscriptionStream.ReservedPush? reservedLink = null;
                    uint credits;
                    lock (_rxLock)
                    {
                        if (!_subscription.TryGrantCredits(request.Argument, out _, out var err))
                        {
                            return EdgeIoResponse.Fail(err);
                        }

                        if (_hasPendingLinkEvent
                            && _subscription.TryReservePush(
                                NicStreamMask.LinkState,
                                NicEventTag.LinkStateChanged,
                                _pendingLinkEvent.Encode(),
                                ActorId,
                                EdgeTileId,
                                _deliverCallback,
                                out var reserved))
                        {
                            _hasPendingLinkEvent = false;
                            reservedLink = reserved;
                        }

                        credits = _subscription.Credits;
                    }

                    if (reservedLink is CreditSubscriptionStream.ReservedPush linkPush)
                    {
                        var deliveryResult = linkPush.Deliver();
                        lock (_rxLock)
                        {
                            if (!_subscription.CompletePush(linkPush, deliveryResult, out var revoked) && !revoked)
                            {
                                _hasPendingLinkEvent = true;
                            }

                            credits = _subscription.Credits;
                        }
                    }

                    var bytes = new byte[4];
                    BinaryPrimitives.WriteUInt32LittleEndian(bytes, credits);
                    return EdgeIoResponse.OkScalar(credits, bytes);
                }

            case PeripheralCommandIds.Unsubscribe:
                {
                    lock (_rxLock)
                    {
                        if (!_subscription.TryUnsubscribe(request.Argument, out var err))
                        {
                            return EdgeIoResponse.Fail(err);
                        }

                        if (!_subscription.IsStreamActive(NicStreamMask.LinkState))
                        {
                            _hasPendingLinkEvent = false;
                        }

                        return EdgeIoResponse.OkScalar(0);
                    }
                }

            default:
                return EdgeIoResponse.Fail(HardwareErrorCodes.ContractViolation);
        }
    }

    public void SetLinkState(bool linkUp, uint? linkSpeedMbps = null)
    {
        CreditSubscriptionStream.ReservedPush? reservedPush = null;
        LinkStateChangedEvent evt;
        lock (_rxLock)
        {
            var nextSpeed = linkSpeedMbps ?? _linkSpeedMbps;
            if (_linkUp == linkUp && _linkSpeedMbps == nextSpeed)
            {
                return;
            }

            _linkUp = linkUp;
            _linkSpeedMbps = nextSpeed;

            evt = new LinkStateChangedEvent(_clock.CurrentTicks, _linkUp, _linkSpeedMbps, _activeMtu);
            if (!_subscription.IsStreamActive(NicStreamMask.LinkState))
            {
                return;
            }

            if (_subscription.Credits == 0 || _hasPendingLinkEvent)
            {
                _pendingLinkEvent = evt;
                _hasPendingLinkEvent = true;
                return;
            }

            if (_subscription.TryReservePush(
                NicStreamMask.LinkState,
                NicEventTag.LinkStateChanged,
                evt.Encode(),
                ActorId,
                EdgeTileId,
                _deliverCallback,
                out var reserved))
            {
                reservedPush = reserved;
            }
        }

        if (reservedPush is CreditSubscriptionStream.ReservedPush push)
        {
            var result = push.Deliver();
            lock (_rxLock)
            {
                if (!_subscription.CompletePush(push, result, out var revoked) && !revoked)
                {
                    _pendingLinkEvent = evt;
                    _hasPendingLinkEvent = true;
                }
            }
        }
    }

    public void InjectCorruptedCrcFrame()
    {
        lock (_rxLock)
        {
            _rxCrcErrors++;
        }
    }

    public void ResetDevice(ushort abortErrorCode)
    {
        lock (_rxLock)
        {
            _subscription.Cancel();
            _rxPool.Clear();
            _hasPendingLinkEvent = false;
            _droppedSinceLast = 0;
            _txInFlight = 0;
            _buffers.ReclaimAllForDevice(ActorId);
            if (abortErrorCode == HardwareErrorCodes.DeviceDisconnected)
            {
                _backend.DetachEndpoint(HwAddr);
            }
        }
    }

    private EdgeIoResponse HandleGetNicInfo()
    {
        var info = new NicInfo(
            HwAddr,
            Features,
            _activeMtu,
            MaxMtu,
            MaxTxInFlight,
            MaxRxPool,
            _linkUp,
            _promiscuous,
            _linkSpeedMbps);
        return EdgeIoResponse.OkScalar(HwAddr, info.Encode());
    }

    private EdgeIoResponse HandleConfigureNic(ReadOnlySpan<byte> payload)
    {
        if (!NicConfig.TryDecode(payload, out var req))
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.ContractViolation);
        }

        lock (_rxLock)
        {
            var nextMtu = _activeMtu;
            if (req.Mtu != 0)
            {
                if (req.Mtu < NicConstants.MinMtu || req.Mtu > MaxMtu)
                {
                    return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
                }

                if (req.Mtu > _activeMtu)
                {
                    foreach (var pooled in _rxPool)
                    {
                        if (pooled.ByteLength < req.Mtu)
                        {
                            return EdgeIoResponse.Fail(HardwareErrorCodes.BufferFault);
                        }
                    }
                }

                nextMtu = req.Mtu;
            }

            var nextPromisc = _promiscuous;
            if (req.Promiscuous != NicConfig.KeepPromiscuous)
            {
                if (req.Promiscuous > 1)
                {
                    return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
                }

                if (req.Promiscuous == 1 && !Features.HasFlag(NicFeatures.SupportsPromiscuous))
                {
                    return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
                }

                nextPromisc = req.Promiscuous == 1;
            }

            if (req.InlineRxThreshold > NicConstants.MaxInlinePayloadBytes)
            {
                return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
            }

            if (req.InlineRxThreshold > 0 && !Features.HasFlag(NicFeatures.SupportsInlineFastPath))
            {
                return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
            }

            _activeMtu = nextMtu;
            _promiscuous = nextPromisc;
            _inlineRxThreshold = req.InlineRxThreshold;

            var confirmed = new NicConfig(_activeMtu, _promiscuous ? (byte)1 : (byte)0, _inlineRxThreshold);
            return EdgeIoResponse.OkScalar(_activeMtu, confirmed.Encode());
        }
    }

    private EdgeIoResponse HandleAllocPacketBuffer(ulong requestedBytes)
    {
        if (requestedBytes == 0 || requestedBytes > (ulong)int.MaxValue - 64UL)
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
        }

        var aligned = BufferCapTable.AlignUp64(requestedBytes);
        if (aligned < _activeMtu)
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
        }

        if (!_buffers.TryAllocate(
                ActorId,
                aligned,
                CapPermissions.Read | CapPermissions.Write,
                MaxBufferBytes,
                out var cap,
                out var err))
        {
            return EdgeIoResponse.Fail(err);
        }

        return EdgeIoResponse.OkScalar(cap.BufferId, cap.ToBytes());
    }

    private EdgeIoResponse HandleFreePacketBuffer(ReadOnlySpan<byte> payload)
    {
        if (!BufferCap.TryReadFrom(payload, out var cap))
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.ContractViolation);
        }

        if (!_buffers.TryFree(cap, ActorId, out var err))
        {
            return EdgeIoResponse.Fail(err);
        }

        return EdgeIoResponse.OkScalar(0);
    }

    private EdgeIoResponse HandleTransmitBuffer(ReadOnlySpan<byte> payload)
    {
        if (!TransmitBufferRequest.TryDecode(payload, out var req))
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.ContractViolation);
        }

        byte[] backingArray;
        ulong txSeq;
        ulong clockTicks;
        bool linkUp;

        lock (_rxLock)
        {
            if (req.Meta.PayloadLength > _activeMtu)
            {
                return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
            }

            if (_txInFlight >= MaxTxInFlight)
            {
                return EdgeIoResponse.Fail(HardwareErrorCodes.QueueFull);
            }

            if ((ulong)req.Meta.PayloadOffset + req.Meta.PayloadLength > req.Buffer.ByteLength)
            {
                return EdgeIoResponse.Fail(HardwareErrorCodes.BufferFault);
            }

            if (!_buffers.TryTransferToDevice(req.Buffer, ActorId, out backingArray, out var transferErr))
            {
                return EdgeIoResponse.Fail(transferErr);
            }

            _txInFlight++;
            txSeq = ++_txSeq;
            clockTicks = _clock.CurrentTicks;
            linkUp = _linkUp;
        }

        TxStatus status;
        try
        {
            var header = BuildTxHeader(req.Meta.DstAddr, req.Meta.ProtocolTag, req.Meta.PayloadLength, req.Meta.Flags);

            if (!linkUp)
            {
                status = TxStatus.LinkDown;
            }
            else
            {
                var slice = backingArray.AsSpan(req.Meta.PayloadOffset, req.Meta.PayloadLength);
                status = _backend.Transmit(header, slice, txSeq);
            }

            lock (_rxLock)
            {
                if (status == TxStatus.Sent)
                {
                    _txFrames++;
                    _txBytes += req.Meta.PayloadLength;
                }
                else
                {
                    _txDropped++;
                }
            }
        }
        finally
        {
            lock (_rxLock)
            {
                if (_txInFlight > 0)
                {
                    _txInFlight--;
                }
            }

            _buffers.TryReturnToCompute(req.Buffer, out _);
        }

        var result = new TxResult(req.Buffer, txSeq, clockTicks, status);
        return EdgeIoResponse.OkScalar(txSeq, result.Encode());
    }

    private EdgeIoResponse HandleTransmitInline(ReadOnlySpan<byte> payload)
    {
        if (!Features.HasFlag(NicFeatures.SupportsInlineFastPath))
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.ContractViolation);
        }

        if (!TxMeta.TryReadFrom(payload, out var meta))
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.ContractViolation);
        }

        ulong txSeq;
        ulong clockTicks;
        bool linkUp;

        lock (_rxLock)
        {
            if (meta.PayloadLength > NicConstants.MaxInlinePayloadBytes
                || meta.PayloadLength > _activeMtu
                || payload.Length < TxMeta.ByteSize + meta.PayloadLength)
            {
                return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
            }

            if (_txInFlight >= MaxTxInFlight)
            {
                return EdgeIoResponse.Fail(HardwareErrorCodes.QueueFull);
            }

            _txInFlight++;
            txSeq = ++_txSeq;
            clockTicks = _clock.CurrentTicks;
            linkUp = _linkUp;
        }

        TxStatus status;
        try
        {
            var header = BuildTxHeader(
                meta.DstAddr,
                meta.ProtocolTag,
                meta.PayloadLength,
                meta.Flags | NicFrameAttributes.Inline);

            if (!linkUp)
            {
                status = TxStatus.LinkDown;
            }
            else
            {
                var inlineBytes = payload.Slice(TxMeta.ByteSize, meta.PayloadLength);
                status = _backend.Transmit(header, inlineBytes, txSeq);
            }

            lock (_rxLock)
            {
                if (status == TxStatus.Sent)
                {
                    _txFrames++;
                    _txBytes += meta.PayloadLength;
                }
                else
                {
                    _txDropped++;
                }
            }
        }
        finally
        {
            lock (_rxLock)
            {
                if (_txInFlight > 0)
                {
                    _txInFlight--;
                }
            }
        }

        var result = new TxInlineResult(txSeq, clockTicks, status);
        return EdgeIoResponse.OkScalar(txSeq, result.Encode());
    }

    private EdgeIoResponse HandlePostRxBuffer(ReadOnlySpan<byte> payload)
    {
        if (!BufferCap.TryReadFrom(payload, out var cap))
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.ContractViolation);
        }

        lock (_rxLock)
        {
            if (cap.ByteLength < _activeMtu)
            {
                return EdgeIoResponse.Fail(HardwareErrorCodes.BufferFault);
            }

            if (_rxPool.Count >= MaxRxPool)
            {
                return EdgeIoResponse.Fail(HardwareErrorCodes.QueueFull);
            }

            if (!_buffers.TryTransferToDevice(cap, ActorId, out _, out var err))
            {
                return EdgeIoResponse.Fail(err);
            }

            _rxPool.Enqueue(cap);
            var depth = (ushort)_rxPool.Count;
            var bytes = new byte[2];
            BinaryPrimitives.WriteUInt16LittleEndian(bytes, depth);
            return EdgeIoResponse.OkScalar(depth, bytes);
        }
    }

    private EdgeIoResponse HandleDrainRxBuffers(ulong maxCount)
    {
        lock (_rxLock)
        {
            var toDrain = maxCount == 0
                ? _rxPool.Count
                : (int)Math.Min(maxCount, (ulong)_rxPool.Count);
            var bytes = new byte[4 + (toDrain * BufferCap.ByteSize)];
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0, 4), (uint)toDrain);

            for (var i = 0; i < toDrain; i++)
            {
                var cap = _rxPool.Dequeue();
                _buffers.TryReturnToCompute(cap, out _);
                cap.WriteTo(bytes.AsSpan(4 + (i * BufferCap.ByteSize), BufferCap.ByteSize));
            }

            return EdgeIoResponse.OkScalar((ulong)toDrain, bytes);
        }
    }

    private void OnBackendFrameReceived(NicFrameHeader header, ReadOnlyMemory<byte> payload)
    {
        CreditSubscriptionStream.ReservedPush reservedPush;
        BufferCap? rxCapToReclaimOnFail = null;
        var payloadLen = (ulong)payload.Length;
        uint droppedBeforePush;

        lock (_rxLock)
        {
            if (State == DeviceState.Detached || !_linkUp)
            {
                return;
            }

            if (!_promiscuous
                && header.DstAddr != HwAddr
                && !header.IsBroadcast
                && !header.IsMulticast)
            {
                return;
            }

            if (payload.Length != header.PayloadLength || header.PayloadLength > _activeMtu)
            {
                _rxCrcErrors++;
                return;
            }

            var useInline = Features.HasFlag(NicFeatures.SupportsInlineFastPath)
                && _inlineRxThreshold > 0
                && payload.Length <= _inlineRxThreshold;

            if (!_subscription.IsStreamActive(NicStreamMask.RxFrames) || _subscription.Credits == 0)
            {
                _rxDroppedNoCredit++;
                _droppedSinceLast++;
                return;
            }

            droppedBeforePush = _droppedSinceLast;
            if (useInline)
            {
                var rxSeq = ++_rxSeq;
                var clockTicks = _clock.CurrentTicks;
                var inlineHeader = header with { Flags = header.Flags | NicFrameAttributes.Inline };
                var evt = new RxInlineFrameEvent(rxSeq, clockTicks, inlineHeader, droppedBeforePush, payload);
                if (!_subscription.TryReservePush(
                    NicStreamMask.RxFrames,
                    NicEventTag.RxInlineFrame,
                    evt.Encode(),
                    ActorId,
                    EdgeTileId,
                    _deliverCallback,
                    out reservedPush))
                {
                    _rxDroppedNoCredit++;
                    _droppedSinceLast++;
                    return;
                }

                _droppedSinceLast = 0;
            }
            else
            {
                if (_rxPool.Count == 0)
                {
                    _rxDroppedNoBuffer++;
                    _droppedSinceLast++;
                    return;
                }

                var rxCap = _rxPool.Peek();
                if (rxCap.ByteLength < (ulong)payload.Length
                    || !_buffers.TryGetDeviceBackingArray(rxCap, ActorId, out var backingArray, out _))
                {
                    _rxDroppedNoBuffer++;
                    _droppedSinceLast++;
                    return;
                }

                _rxPool.Dequeue();
                if (!payload.IsEmpty)
                {
                    payload.Span.CopyTo(backingArray);
                }

                _buffers.TryReturnToCompute(rxCap, out _);

                var seq = ++_rxSeq;
                var ticks = _clock.CurrentTicks;
                var bufEvt = new RxBufferFrameEvent(rxCap, seq, ticks, header, droppedBeforePush);
                if (!_subscription.TryReservePush(
                    NicStreamMask.RxFrames,
                    NicEventTag.RxBufferFrame,
                    bufEvt.Encode(),
                    ActorId,
                    EdgeTileId,
                    _deliverCallback,
                    out reservedPush))
                {
                    if (_buffers.TryTransferToDevice(rxCap, ActorId, out _, out _))
                    {
                        _rxPool.Enqueue(rxCap);
                    }

                    _rxDroppedNoCredit++;
                    _droppedSinceLast++;
                    return;
                }

                rxCapToReclaimOnFail = rxCap;
                _droppedSinceLast = 0;
            }
        }

        // Deliver outside _rxLock so sink callbacks / PeripheralBus calls can never deadlock!
        var deliveryResult = reservedPush.Deliver();

        lock (_rxLock)
        {
            if (_subscription.CompletePush(reservedPush, deliveryResult, out _))
            {
                _rxFrames++;
                _rxBytes += payloadLen;
            }
            else
            {
                if (rxCapToReclaimOnFail is BufferCap reclaimCap
                    && _buffers.TryTransferToDevice(reclaimCap, ActorId, out _, out _))
                {
                    _rxPool.Enqueue(reclaimCap);
                }

                _rxDroppedNoCredit++;
                _droppedSinceLast += droppedBeforePush + 1;
            }
        }
    }

    private NicFrameHeader BuildTxHeader(ulong dstAddr, ushort protocolTag, ushort payloadLength, NicFrameAttributes flags)
    {
        var effectiveFlags = flags;
        if (dstAddr == NicConstants.BroadcastAddress)
        {
            effectiveFlags |= NicFrameAttributes.Broadcast;
        }
        else if ((dstAddr & NicConstants.MulticastBitMask) != 0)
        {
            effectiveFlags |= NicFrameAttributes.Multicast;
        }

        return new NicFrameHeader(dstAddr, HwAddr, protocolTag, payloadLength, effectiveFlags);
    }
}
