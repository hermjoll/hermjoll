using System.Runtime.ExceptionServices;
using Laeradr.Simulator.Interconnect;
using Laeradr.Simulator.Observability;
using Laeradr.Simulator.Tile;

namespace Laeradr.Simulator.Scaled;

/// <summary>
/// Process-wide reusable zero-allocation background worker pool for BSP Phase A parallel tile stepping.
/// Uses per-worker-slot ticket publication (eliminating stale-generation/double-execution races) and
/// exception-safe barrier completion so workers never deadlock if a tile faults.
/// </summary>
internal sealed class BspWorkerPool
{
    public static BspWorkerPool Shared { get; } = new(Environment.ProcessorCount);

    private sealed class WorkerSlot
    {
        public readonly object WakeLock = new();
        public long AssignedGen;
        public int Parked;
    }

    private readonly Lock _dispatchLock = new();
    private readonly Thread[] _bgThreads;
    private readonly WorkerSlot[] _workerSlots;
    private readonly object _doneLock = new();

    // Shared read-only-during-epoch dispatch fields (published strictly before per-worker AssignedGen tickets).
    private TileEngine[]? _tiles;
    private ushort[]? _activeTileIds;
    private int _currentActiveCount;
    private int _currentBatchSize;
    private int _currentWorkersUsed;
    private long _epochGen;

    // Barrier & exception state.
    private int _workersRemaining;
    private int _coordinatorParked;
    private int _phaseASteps;
    private int _phaseABreakpointTile;
    private ExceptionDispatchInfo? _workerException;

    private BspWorkerPool(int totalWorkers)
    {
        MaxWorkers = Math.Clamp(totalWorkers, 1, 64);
        var bgCount = MaxWorkers - 1;
        _bgThreads = new Thread[bgCount];
        _workerSlots = new WorkerSlot[bgCount];

        for (var i = 0; i < bgCount; i++)
        {
            var workerIdx = i;
            _workerSlots[i] = new WorkerSlot();
            var thread = new Thread(() => WorkerLoop(workerIdx))
            {
                IsBackground = true,
                Name = $"Laeradr-BSP-Worker-{workerIdx}",
            };
            _bgThreads[i] = thread;
            thread.Start();
        }
    }

    public int MaxWorkers { get; }

    public int ExecutePhaseA(
        TileEngine[] tiles,
        ushort[] activeTileIds,
        int activeCount,
        int epochBatchSize,
        int maxWorkers,
        out int breakpointTile)
    {
        var desiredWorkers = Math.Clamp(maxWorkers, 1, Math.Min(MaxWorkers, activeCount));
        if (desiredWorkers <= 1 || activeCount <= 1)
        {
            var executed = 0;
            breakpointTile = -1;
            for (var i = 0; i < activeCount; i++)
            {
                var tileId = activeTileIds[i];
                var tile = tiles[tileId];
                tile.SetBspMode(true);
                try
                {
                    executed += tile.StepLocalBatch(epochBatchSize, out var hitBp);
                    if (hitBp && breakpointTile < 0)
                    {
                        breakpointTile = tileId;
                    }
                }
                finally
                {
                    tile.SetBspMode(false);
                }
            }

            return executed;
        }

        lock (_dispatchLock)
        {
            for (var i = 0; i < activeCount; i++)
            {
                tiles[activeTileIds[i]].SetBspMode(true);
            }

            var bgToUse = desiredWorkers - 1;
            _tiles = tiles;
            _activeTileIds = activeTileIds;
            _currentActiveCount = activeCount;
            _currentBatchSize = epochBatchSize;
            _currentWorkersUsed = desiredWorkers;
            _phaseASteps = 0;
            _phaseABreakpointTile = -1;
            _workerException = null;
            _workersRemaining = bgToUse;

            var nextGen = ++_epochGen;
            ExceptionDispatchInfo? coordinatorException = null;

            // Publish per-worker tickets ONLY to the active bgToUse workers (full fence per ticket).
            for (var w = 0; w < bgToUse; w++)
            {
                var slot = _workerSlots[w];
                Interlocked.Exchange(ref slot.AssignedGen, nextGen);
                if (Volatile.Read(ref slot.Parked) != 0)
                {
                    lock (slot.WakeLock)
                    {
                        Monitor.Pulse(slot.WakeLock);
                    }
                }
            }

            try
            {
                // Coordinator participates as worker 0!
                ExecuteWorkerSlice(0);
            }
#pragma warning disable CA1031 // Captured via ExceptionDispatchInfo and rethrown after background workers reach barrier.
            catch (Exception ex)
            {
                coordinatorException = ExceptionDispatchInfo.Capture(ex);
            }
#pragma warning restore CA1031
            finally
            {
                // Always wait for all dispatched background workers to reach the barrier before touching tiles or rethrowing.
                WaitForWorkersBarrier();

                for (var i = 0; i < activeCount; i++)
                {
                    tiles[activeTileIds[i]].SetBspMode(false);
                }

                _tiles = null;
                _activeTileIds = null;
            }

            if (coordinatorException is not null)
            {
                coordinatorException.Throw();
            }

            var capturedWorkerEx = _workerException;
            _workerException = null;
            if (capturedWorkerEx is not null)
            {
                capturedWorkerEx.Throw();
            }

            breakpointTile = _phaseABreakpointTile;
            return _phaseASteps;
        }
    }

    private void WaitForWorkersBarrier()
    {
        var spin = 0;
        while (Volatile.Read(ref _workersRemaining) > 0)
        {
            if (spin < 200)
            {
                Thread.SpinWait(8);
                spin++;
            }
            else
            {
                lock (_doneLock)
                {
                    Interlocked.Exchange(ref _coordinatorParked, 1);
                    if (Volatile.Read(ref _workersRemaining) > 0)
                    {
                        Monitor.Wait(_doneLock);
                    }

                    Interlocked.Exchange(ref _coordinatorParked, 0);
                }

                spin = 0;
            }
        }
    }

    private void WorkerLoop(int workerIdx)
    {
        var slot = _workerSlots[workerIdx];
        long seenGen = 0;
        while (true)
        {
            var spin = 0;
            long assignedGen;
            while ((assignedGen = Volatile.Read(ref slot.AssignedGen)) == seenGen)
            {
                if (spin < 200)
                {
                    Thread.SpinWait(8);
                    spin++;
                }
                else
                {
                    lock (slot.WakeLock)
                    {
                        Interlocked.Exchange(ref slot.Parked, 1);
                        if (Volatile.Read(ref slot.AssignedGen) == seenGen)
                        {
                            Monitor.Wait(slot.WakeLock);
                        }

                        Interlocked.Exchange(ref slot.Parked, 0);
                    }

                    spin = 0;
                }
            }

            seenGen = assignedGen;
            try
            {
                ExecuteWorkerSlice(workerIdx + 1);
            }
#pragma warning disable CA1031 // Captured via ExceptionDispatchInfo and rethrown on the coordinator thread after barrier.
            catch (Exception ex)
            {
                Interlocked.CompareExchange(ref _workerException, ExceptionDispatchInfo.Capture(ex), null);
            }
#pragma warning restore CA1031
            finally
            {
                if (Interlocked.Decrement(ref _workersRemaining) == 0)
                {
                    if (Volatile.Read(ref _coordinatorParked) != 0)
                    {
                        lock (_doneLock)
                        {
                            Monitor.Pulse(_doneLock);
                        }
                    }
                }
            }
        }
    }

    private void ExecuteWorkerSlice(int workerOrdinal)
    {
        var tiles = _tiles!;
        var activeIds = _activeTileIds!;
        var activeCount = _currentActiveCount;
        var workers = _currentWorkersUsed;
        var batchSize = _currentBatchSize;

        var start = (activeCount * workerOrdinal) / workers;
        var end = (activeCount * (workerOrdinal + 1)) / workers;
        var localExecuted = 0;

        for (var idx = start; idx < end; idx++)
        {
            var tileId = activeIds[idx];
            var tile = tiles[tileId];
            localExecuted += tile.StepLocalBatch(batchSize, out var hitBp);
            if (hitBp)
            {
                while (true)
                {
                    var cur = Volatile.Read(ref _phaseABreakpointTile);
                    if (cur >= 0 && cur <= tileId)
                    {
                        break;
                    }

                    if (Interlocked.CompareExchange(ref _phaseABreakpointTile, tileId, cur) == cur)
                    {
                        break;
                    }
                }
            }
        }

        if (localExecuted > 0)
        {
            Interlocked.Add(ref _phaseASteps, localExecuted);
        }
    }
}

/// <summary>
/// Deterministic Bulk Synchronous Parallel (BSP) multi-core scheduler for <see cref="ChipSimulator"/>.
/// <para>
/// Phase A executes up to <c>epochBatchSize</c> tile-local interactions per active tile in parallel across
/// host CPU cores via <see cref="BspWorkerPool"/> (zero per-epoch heap allocations). Outbound cross-tile
/// frames go into each tile's private <see cref="TileOutbox"/>.
/// </para>
/// <para>
/// Phase B runs on the coordinator thread, merging tile outboxes in canonical ascending
/// <c>(SourceTileId, LocalSeq)</c> order, injecting pushed peripheral events, performing automatic
/// demand-restore of spilled regions, and running periodic work-stealing and spilling checks.
/// </para>
/// </summary>
public sealed class ParallelChipScheduler
{
    private readonly ChipSimulator _simulator;
    private readonly TileEngine[] _tiles;
    private readonly ushort[] _activeTileIds;
    private readonly int _workerCount;

    public ParallelChipScheduler(ChipSimulator simulator, TileEngine[] tiles, int? workerCount = null)
    {
        ArgumentNullException.ThrowIfNull(simulator);
        ArgumentNullException.ThrowIfNull(tiles);

        _simulator = simulator;
        _tiles = tiles;
        _activeTileIds = new ushort[tiles.Length];

        var requested = workerCount ?? BspWorkerPool.Shared.MaxWorkers;
        _workerCount = Math.Clamp(requested, 1, Math.Max(1, Math.Min(BspWorkerPool.Shared.MaxWorkers, tiles.Length)));
    }

    public int WorkerCount => _workerCount;

    public ulong TotalEpochs { get; private set; }

    public ulong TotalPhaseAInteractions { get; private set; }

    /// <summary>
    /// Executes one deterministic BSP epoch (Phase A parallel local stepping + Phase B canonical barrier).
    /// Returns <see langword="true"/> if any progress occurred or messages remain pending; <see langword="false"/>
    /// if quiescent or halted on a breakpoint.
    /// </summary>
    public bool StepEpoch(int epochBatchSize, out BreakpointHit? breakpointHit)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(epochBatchSize, 1);

        breakpointHit = null;
        TotalEpochs++;
        var globalStep = _simulator.IncrementGlobalStepForBsp();

        // Drain any external pushed hardware events into Router before Phase B / checking work.
        _simulator.DrainExternalPushedEvents();

        // Phase A: collect powered-on tiles with pending local active pairs.
        var faultInjector = _simulator.Router.FaultInjector;
        var activeCount = 0;
        for (ushort tileId = 0; tileId < _tiles.Length; tileId++)
        {
            if (_tiles[tileId].HasWork && !faultInjector.IsTilePoweredOff(tileId, globalStep))
            {
                _activeTileIds[activeCount++] = tileId;
            }
        }

        var phaseAExecuted = 0;
        if (activeCount > 0)
        {
            phaseAExecuted = BspWorkerPool.Shared.ExecutePhaseA(
                _tiles,
                _activeTileIds,
                activeCount,
                epochBatchSize,
                _workerCount,
                out var bpTile);

            if (bpTile >= 0)
            {
                for (var i = 0; i < activeCount; i++)
                {
                    _tiles[_activeTileIds[i]].FlushLocalTrace();
                }

                breakpointHit = _tiles[bpTile].LastBreakpointHit;
                return false;
            }

            TotalPhaseAInteractions += (ulong)phaseAExecuted;
        }

        // Phase B: deterministic barrier on coordinator thread!
        var phaseBProgress = RunPhaseBBarrier(activeCount, globalStep, out breakpointHit);
        if (breakpointHit is not null)
        {
            return false;
        }

        return phaseAExecuted > 0 || phaseBProgress || _simulator.HasPendingWork;
    }

    private bool RunPhaseBBarrier(int activeCount, ulong globalStep, out BreakpointHit? breakpointHit)
    {
        breakpointHit = null;
        var anyProgress = false;
        var router = _simulator.Router;
        var faultInjector = router.FaultInjector;

        // 1. Flush full-trace buffers in canonical ascending tile order (when enabled).
        if (_simulator.Config.EnableFullTrace && activeCount > 0)
        {
            for (var i = 0; i < activeCount; i++)
            {
                _tiles[_activeTileIds[i]].FlushLocalTrace();
            }
        }

        // 2. Drain tile-private outboxes in strict canonical ascending (SourceTileId, LocalSeq) order.
        for (ushort srcTileId = 0; srcTileId < _tiles.Length; srcTileId++)
        {
            var outbox = _tiles[srcTileId].Outbox;
            var frameCount = outbox.Count;
            if (frameCount == 0)
            {
                continue;
            }

            anyProgress = true;
            var frames = outbox.Frames;
            for (var f = 0; f < frameCount; f++)
            {
                var frame = frames[f];
                var seq = router.AllocateSequence();

                if (frame.Kind == InterconnectMessageKind.Interact)
                {
                    if (faultInjector.ShouldDropFrame(frame.SourceTileId, frame.TargetTileId, seq))
                    {
                        router.RecordDirectFrameMetrics(frame.SourceTileId, frame.TargetTileId, dropped: true);
                        continue;
                    }

                    var targetTileId = frame.TargetTileId;
                    if (!faultInjector.ShouldReorderFrame(frame.SourceTileId, targetTileId, seq)
                        && !faultInjector.IsTilePoweredOff(targetTileId, globalStep))
                    {
                        // Zero-allocation direct Phase B delivery with automatic demand-restore + relocation remap!
                        router.RecordDirectFrameMetrics(frame.SourceTileId, targetTileId, dropped: false);
                        var remappedSlot = _simulator.EnsureSlotDemandRestored(targetTileId, (int)frame.TargetProxy.RemoteSlot);
                        if (remappedSlot != (int)frame.TargetProxy.RemoteSlot)
                        {
                            frame.TargetProxy = new Memory.ProxyAddress(
                                frame.TargetProxy.TileId,
                                (uint)remappedSlot,
                                frame.TargetProxy.RemotePort);
                        }

                        _tiles[targetTileId].ProcessIncomingInteractFrame(in frame, outbox);
                        continue;
                    }

                    var interactMsg = MaterializeInteractMessage(in frame, outbox, seq);
                    router.Enqueue(interactMsg);
                }
                else if (frame.Kind == InterconnectMessageKind.SendMsg)
                {
                    var sendMsg = new InterconnectMessage(
                        InterconnectMessageKind.SendMsg,
                        frame.SourceTileId,
                        frame.TargetTileId,
                        seq)
                    {
                        TargetActorId = frame.TargetActorId,
                        SenderActorId = frame.SenderActorId,
                        CapabilityGeneration = frame.CapabilityGeneration,
                        CapabilityPermissions = frame.CapabilityPermissions,
                        CommandOrTag = frame.CommandOrTag,
                        Argument = frame.Argument,
                        MessagePayloadBytes = frame.MessagePayloadBytes,
                        ReplyTarget = frame.ReplyTarget,
                        HasReplyTarget = frame.HasReplyTarget,
                        StructuredReply = frame.StructuredReply,
                    };
                    router.Enqueue(sendMsg);
                }
            }

            outbox.Clear();
        }

        // 3. Advance delayed messages and drain pushed external hardware events.
        router.AdvanceDelayedMessages();
        _simulator.DrainExternalPushedEvents();

        // 4. Deliver queued MeshRouter messages in canonical tile order with automatic demand-restore!
        Span<ushort> neighbors = stackalloc ushort[4];
        for (ushort tileId = 0; tileId < _tiles.Length; tileId++)
        {
            if (faultInjector.IsTilePoweredOff(tileId, globalStep))
            {
                continue;
            }

            var tile = _tiles[tileId];
            while (router.TryPeekForTile(tileId, out var msg) && msg is not null)
            {
                _simulator.EnsureMessageTargetDemandRestored(tileId, msg);
                var processed = tile.ProcessIncomingMessage(msg);
                if (!processed && tile.LastBreakpointHit is not null)
                {
                    breakpointHit = tile.LastBreakpointHit;
                    return false;
                }

                router.TryDequeueForTile(tileId, out _);
                anyProgress = true;
            }

            // 5. Periodic work-stealing (every 8 epochs) for idle tiles.
            if (!tile.HasWork && _tiles.Length > 1 && (TotalEpochs & 7) == 0)
            {
                var nCount = _simulator.Topology.GetNeighbors(tileId, neighbors);
                for (var n = 0; n < nCount; n++)
                {
                    var neighborId = neighbors[n];
                    if (!faultInjector.IsTilePoweredOff(neighborId, globalStep)
                        && _tiles[neighborId].ActivePairCount >= 4)
                    {
                        router.Enqueue(new InterconnectMessage(
                            InterconnectMessageKind.StealReq,
                            tileId,
                            neighborId,
                            router.AllocateSequence())
                        {
                            RequesterTileId = tileId,
                        });
                        anyProgress = true;
                        break;
                    }
                }
            }

            // 6. Automatic memory-pressure spilling check.
            if (_simulator.Config.EnableSpilling && tile.LiveSlotCount > (int)(tile.SlotCapacity * _simulator.Config.SpillHighWaterRatio))
            {
                _simulator.TrySpillColdestRegionForBsp(tileId);
            }
        }

        return anyProgress;
    }

    private static InterconnectMessage MaterializeInteractMessage(in OutboxFrame frame, TileOutbox sourceOutbox, ulong seq)
    {
        ReadOnlyMemory<byte> chunkData = frame.ChunkPayloadSlot >= 0
            ? sourceOutbox.GetStagedChunk(frame.ChunkPayloadSlot, frame.ChunkPayloadLength).ToArray()
            : default;
        ReadOnlyMemory<byte> curriedChunkData = frame.CurriedChunkPayloadSlot >= 0
            ? sourceOutbox.GetStagedChunk(frame.CurriedChunkPayloadSlot, frame.CurriedChunkPayloadLength).ToArray()
            : default;

        return new InterconnectMessage(
            InterconnectMessageKind.Interact,
            frame.SourceTileId,
            frame.TargetTileId,
            seq)
        {
            TargetProxy = frame.TargetProxy,
            ShippedSlot = frame.ShippedSlot,
            ShippedChunkData = chunkData,
            ShippedAux0Proxy = frame.HasAux0Proxy ? frame.ShippedAux0Proxy : null,
            ShippedAux1Proxy = frame.HasAux1Proxy ? frame.ShippedAux1Proxy : null,
            ShippedRefTarget = frame.ShippedRefTarget,
            ShippedRefBundleId = frame.ShippedRefBundleId,
            ShippedCurriedOperand = frame.HasCurriedOperand ? frame.ShippedCurriedOperand : null,
            ShippedCurriedChunkData = curriedChunkData,
        };
    }
}
