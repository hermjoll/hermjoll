using Laeradr.Simulator.Observability;

namespace Laeradr.Simulator.Interconnect;

/// <summary>
/// 2D mesh message router handling INTERACT, SEND_MSG, MIGRATE, STEAL_REQ, and MERGE_REQ messages,
/// deterministic fault injection (drop/reorder/delay), and hysteresis/work-stealing scheduling.
/// </summary>
public sealed class MeshRouter
{
    private readonly Queue<InterconnectMessage>[] _tileInboxes;
    private readonly List<InterconnectMessage> _delayed = [];
    private ulong _nextSequence = 1;

    public MeshRouter(MeshTopology topology, IFaultInjector? faultInjector = null)
    {
        Topology = topology;
        FaultInjector = faultInjector ?? NullFaultInjector.Instance;
        _tileInboxes = new Queue<InterconnectMessage>[topology.TileCount];
        for (var i = 0; i < _tileInboxes.Length; i++)
        {
            _tileInboxes[i] = new Queue<InterconnectMessage>();
        }
    }

    public MeshTopology Topology { get; }

    public IFaultInjector FaultInjector { get; }

    public ulong TotalMessagesSent { get; private set; }

    public ulong TotalMessagesDropped { get; private set; }

    public ulong TotalMessagesReordered { get; private set; }

    public ulong TotalHops { get; private set; }

    public int PendingMessageCount
    {
        get
        {
            var count = _delayed.Count;
            for (var i = 0; i < _tileInboxes.Length; i++)
            {
                count += _tileInboxes[i].Count;
            }

            return count;
        }
    }

    public ulong AllocateSequence() => _nextSequence++;

    internal void RecordDirectFrameMetrics(ushort sourceTileId, ushort targetTileId, bool dropped = false)
    {
        TotalMessagesSent++;
        TotalHops += (ulong)Topology.ManhattanDistance(sourceTileId, targetTileId);
        if (dropped)
        {
            TotalMessagesDropped++;
        }
    }

    public bool Enqueue(InterconnectMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);

        TotalMessagesSent++;
        TotalHops += (ulong)Topology.ManhattanDistance(message.SourceTileId, message.TargetTileId);

        if (FaultInjector.ShouldDropFrame(message.SourceTileId, message.TargetTileId, message.Sequence))
        {
            TotalMessagesDropped++;
            return false;
        }

        if (FaultInjector.ShouldReorderFrame(message.SourceTileId, message.TargetTileId, message.Sequence))
        {
            TotalMessagesReordered++;
            message.RemainingDelaySteps = Math.Max(message.RemainingDelaySteps, 2);
        }

        if (message.RemainingDelaySteps > 0)
        {
            _delayed.Add(message);
            return true;
        }

        _tileInboxes[message.TargetTileId].Enqueue(message);
        return true;
    }

    public void AdvanceDelayedMessages()
    {
        for (var i = _delayed.Count - 1; i >= 0; i--)
        {
            var msg = _delayed[i];
            msg.RemainingDelaySteps--;
            if (msg.RemainingDelaySteps <= 0)
            {
                _delayed.RemoveAt(i);
                _tileInboxes[msg.TargetTileId].Enqueue(msg);
            }
        }
    }

    public bool TryPeekForTile(ushort tileId, out InterconnectMessage? message)
    {
        var inbox = _tileInboxes[tileId];
        if (inbox.Count > 0)
        {
            message = inbox.Peek();
            return true;
        }

        message = null;
        return false;
    }

    public bool TryDequeueForTile(ushort tileId, out InterconnectMessage? message)
    {
        var inbox = _tileInboxes[tileId];
        if (inbox.Count > 0)
        {
            message = inbox.Dequeue();
            return true;
        }

        message = null;
        return false;
    }

    public int GetInboxDepth(ushort tileId) => _tileInboxes[tileId].Count;

    public bool HasPendingForTile(ushort tileId) => _tileInboxes[tileId].Count > 0;

    internal void Reset()
    {
        for (var i = 0; i < _tileInboxes.Length; i++)
        {
            _tileInboxes[i].Clear();
        }

        _delayed.Clear();
    }
}
