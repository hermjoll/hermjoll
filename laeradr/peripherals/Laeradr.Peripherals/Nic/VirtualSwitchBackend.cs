using Laeradr.Simulator.Observability;

namespace Laeradr.Peripherals.Nic;

/// <summary>
/// Deterministic multi-instance in-process L2 learning switch keyed by 64-bit <c>hw_addr</c>
/// (SPEC-HARDWARE-NIC Section 5.1). Integrates <see cref="IFaultInjector"/> for deterministic
/// drops, reordering, and latency steps, plus a scriptable network partition/heal matrix.
/// </summary>
public sealed class VirtualSwitchBackend : INicLinkBackend
{
    private sealed class SwitchPort
    {
        public SwitchPort(ulong hwAddr, ushort edgeTileId, Action<NicFrameHeader, ReadOnlyMemory<byte>> callback)
        {
            HwAddr = hwAddr;
            EdgeTileId = edgeTileId;
            Callback = callback;
        }

        public ulong HwAddr { get; }

        public ushort EdgeTileId { get; }

        public Action<NicFrameHeader, ReadOnlyMemory<byte>> Callback { get; }
    }

    private sealed class PendingDelivery
    {
        public PendingDelivery(
            SwitchPort targetPort,
            NicFrameHeader header,
            byte[] payload,
            int remainingSteps)
        {
            TargetPort = targetPort;
            Header = header;
            Payload = payload;
            RemainingSteps = remainingSteps;
        }

        public SwitchPort TargetPort { get; }

        public NicFrameHeader Header { get; }

        public byte[] Payload { get; }

        public int RemainingSteps { get; set; }
    }

    private readonly SortedDictionary<ulong, SwitchPort> _ports = [];
    private readonly HashSet<(ulong Src, ulong Dst)> _blockedPairs = [];
    private readonly List<PendingDelivery> _delayedDeliveries = [];
    private PendingDelivery? _reorderedHoldback;

    public VirtualSwitchBackend(IFaultInjector? faultInjector = null, uint linkSpeedMbps = 10_000)
    {
        FaultInjector = faultInjector ?? NullFaultInjector.Instance;
        LinkSpeedMbps = linkSpeedMbps;
        IsLinkUp = true;
    }

    public IFaultInjector FaultInjector { get; }

    public bool IsLinkUp { get; set; }

    public uint LinkSpeedMbps { get; set; }

    public int AttachedPortCount => _ports.Count;

    public int PendingDelayedCount => _delayedDeliveries.Count + (_reorderedHoldback is not null ? 1 : 0);

    public ulong TotalForwardedFrames { get; private set; }

    public ulong TotalFaultDroppedFrames { get; private set; }

    public ulong TotalPartitionDroppedFrames { get; private set; }

    public void AttachEndpoint(
        ulong hwAddr,
        ushort edgeTileId,
        Action<NicFrameHeader, ReadOnlyMemory<byte>> onReceiveFrame)
    {
        ArgumentNullException.ThrowIfNull(onReceiveFrame);
        _ports[hwAddr] = new SwitchPort(hwAddr, edgeTileId, onReceiveFrame);
    }

    public void DetachEndpoint(ulong hwAddr) => _ports.Remove(hwAddr);

    /// <summary>
    /// Installs a bidirectional network partition blocking all frames between <paramref name="groupA"/>
    /// and <paramref name="groupB"/>.
    /// </summary>
    public void Partition(IEnumerable<ulong> groupA, IEnumerable<ulong> groupB)
    {
        ArgumentNullException.ThrowIfNull(groupA);
        ArgumentNullException.ThrowIfNull(groupB);

        var aList = groupA as IList<ulong> ?? [.. groupA];
        var bList = groupB as IList<ulong> ?? [.. groupB];

        for (var i = 0; i < aList.Count; i++)
        {
            for (var j = 0; j < bList.Count; j++)
            {
                _blockedPairs.Add((aList[i], bList[j]));
                _blockedPairs.Add((bList[j], aList[i]));
            }
        }
    }

    /// <summary>
    /// Clears all active network partitions.
    /// </summary>
    public void Heal() => _blockedPairs.Clear();

    public bool IsPartitioned(ulong srcAddr, ulong dstAddr) => _blockedPairs.Contains((srcAddr, dstAddr));

    public TxStatus Transmit(NicFrameHeader header, ReadOnlySpan<byte> payload, ulong txSequence)
    {
        if (!IsLinkUp)
        {
            return TxStatus.LinkDown;
        }

        var srcEdgeTileId = _ports.TryGetValue(header.SrcAddr, out var srcPort) ? srcPort.EdgeTileId : (ushort)0;

        if (header.IsBroadcast || header.IsMulticast)
        {
            var payloadCopy = payload.IsEmpty ? [] : payload.ToArray();
            var anyDroppedByFault = false;
            foreach (var (_, port) in _ports)
            {
                if (port.HwAddr == header.SrcAddr)
                {
                    continue;
                }

                if (DeliverToPort(srcEdgeTileId, port, header, payloadCopy, txSequence) == TxStatus.Dropped)
                {
                    anyDroppedByFault = true;
                }
            }

            return anyDroppedByFault ? TxStatus.Dropped : TxStatus.Sent;
        }

        if (!_ports.TryGetValue(header.DstAddr, out var dstPort))
        {
            return TxStatus.Sent;
        }

        var copy = payload.IsEmpty ? [] : payload.ToArray();
        return DeliverToPort(srcEdgeTileId, dstPort, header, copy, txSequence);
    }

    /// <summary>
    /// Advances delayed frames by one step and delivers any whose remaining delay reaches zero.
    /// </summary>
    public int StepSwitch()
    {
        var delivered = 0;
        for (var i = 0; i < _delayedDeliveries.Count; i++)
        {
            _delayedDeliveries[i].RemainingSteps--;
        }

        var idx = 0;
        while (idx < _delayedDeliveries.Count)
        {
            var item = _delayedDeliveries[idx];
            if (item.RemainingSteps > 0)
            {
                idx++;
                continue;
            }

            _delayedDeliveries.RemoveAt(idx);
            if (_ports.ContainsKey(item.TargetPort.HwAddr))
            {
                item.TargetPort.Callback(item.Header, item.Payload);
                TotalForwardedFrames++;
                delivered++;
            }
        }

        return delivered;
    }

    /// <summary>
    /// Flushes any held reordered or delayed frames immediately in deterministic order.
    /// </summary>
    public int FlushPending()
    {
        var delivered = 0;
        if (_reorderedHoldback is not null)
        {
            var held = _reorderedHoldback;
            _reorderedHoldback = null;
            if (_ports.ContainsKey(held.TargetPort.HwAddr))
            {
                held.TargetPort.Callback(held.Header, held.Payload);
                TotalForwardedFrames++;
                delivered++;
            }
        }

        while (_delayedDeliveries.Count > 0)
        {
            var item = _delayedDeliveries[0];
            _delayedDeliveries.RemoveAt(0);
            if (_ports.ContainsKey(item.TargetPort.HwAddr))
            {
                item.TargetPort.Callback(item.Header, item.Payload);
                TotalForwardedFrames++;
                delivered++;
            }
        }

        return delivered;
    }

    private TxStatus DeliverToPort(
        ushort srcEdgeTileId,
        SwitchPort dstPort,
        NicFrameHeader header,
        byte[] payloadCopy,
        ulong txSequence)
    {
        if (IsPartitioned(header.SrcAddr, dstPort.HwAddr))
        {
            TotalPartitionDroppedFrames++;
            return TxStatus.Dropped;
        }

        if (FaultInjector.ShouldDropFrame(srcEdgeTileId, dstPort.EdgeTileId, txSequence))
        {
            TotalFaultDroppedFrames++;
            return TxStatus.Dropped;
        }

        if (FaultInjector.ShouldReorderFrame(srcEdgeTileId, dstPort.EdgeTileId, txSequence))
        {
            if (_reorderedHoldback is not null)
            {
                var prior = _reorderedHoldback;
                _reorderedHoldback = new PendingDelivery(dstPort, header, payloadCopy, remainingSteps: 0);
                prior.TargetPort.Callback(prior.Header, prior.Payload);
                TotalForwardedFrames++;
            }
            else
            {
                _reorderedHoldback = new PendingDelivery(dstPort, header, payloadCopy, remainingSteps: 0);
            }

            return TxStatus.Sent;
        }

        var delaySteps = FaultInjector.GetIoDelaySteps(srcEdgeTileId, txSequence);
        if (delaySteps > 0)
        {
            _delayedDeliveries.Add(new PendingDelivery(dstPort, header, payloadCopy, delaySteps));
            return TxStatus.Sent;
        }

        dstPort.Callback(header, payloadCopy);
        TotalForwardedFrames++;

        // Release any held reordered frame strictly AFTER this subsequent frame!
        if (_reorderedHoldback is not null)
        {
            var held = _reorderedHoldback;
            _reorderedHoldback = null;
            if (_ports.ContainsKey(held.TargetPort.HwAddr))
            {
                held.TargetPort.Callback(held.Header, held.Payload);
                TotalForwardedFrames++;
            }
        }

        return TxStatus.Sent;
    }
}
