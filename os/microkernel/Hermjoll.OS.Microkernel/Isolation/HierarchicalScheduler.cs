using System.Numerics;
using Hermjoll.OS.Microkernel.Boot;

namespace Hermjoll.OS.Microkernel.Isolation;

/// <summary>
/// Summary of a single deterministic scheduling epoch executed across all chip tiles.
/// </summary>
public sealed record EpochExecutionSummary(
    ulong EpochNumber,
    ulong TotalStepsExecuted,
    ulong RealtimeUiSteps,
    ulong InteractiveSteps,
    ulong BackgroundSteps,
    int PreemptedCount,
    int CompletedCount,
    int FaultedCount,
    int WorkSteals);

/// <summary>
/// O(1) per-tile hierarchical budget-based fair scheduler with 3 strict priority FIFO queues
/// (RealtimeUi -> Interactive -> Background), deterministic epoch preemption, tile_mask-respecting
/// work stealing, and hard quota/fault-injection enforcement (SPEC-HERMJOLLOS-MICROKERNEL-ABI Section 3.3).
/// </summary>
public sealed class HierarchicalScheduler
{
    public const ulong DefaultEpochStepLimit = 100_000;
    public const ulong DefaultDispatchQuantum = 64;

    private readonly Queue<Compartment>[][] _currentQueues;
    private readonly Queue<Compartment>[][] _nextEpochQueues;
    private readonly int _tileCount;
    private int _nextRoundRobinTile;

    public HierarchicalScheduler(
        int tileCount = 16,
        ulong epochStepLimit = DefaultEpochStepLimit,
        ulong dispatchQuantum = DefaultDispatchQuantum)
    {
        if (tileCount <= 0 || tileCount > 64)
        {
            throw new ArgumentOutOfRangeException(nameof(tileCount), tileCount, "Tile count must be in 1..64.");
        }

        _tileCount = tileCount;
        EpochStepLimit = epochStepLimit == 0 ? DefaultEpochStepLimit : epochStepLimit;
        DispatchQuantum = dispatchQuantum == 0 ? DefaultDispatchQuantum : dispatchQuantum;

        _currentQueues = new Queue<Compartment>[_tileCount][];
        _nextEpochQueues = new Queue<Compartment>[_tileCount][];
        for (var t = 0; t < _tileCount; t++)
        {
            _currentQueues[t] = [new Queue<Compartment>(), new Queue<Compartment>(), new Queue<Compartment>()];
            _nextEpochQueues[t] = [new Queue<Compartment>(), new Queue<Compartment>(), new Queue<Compartment>()];
        }
    }

    public int TileCount => _tileCount;

    public ulong CurrentEpoch { get; private set; }

    public ulong EpochStepLimit { get; }

    public ulong DispatchQuantum { get; }

    public ulong TotalWorkSteals { get; private set; }

    public ushort SelectHomeTile(in BudgetSlice budget)
    {
        var mask = budget.ResolveEffectiveTileMask(_tileCount);
        if (budget.TilePlacement == TilePlacement.PinTile)
        {
            return (ushort)BitOperations.TrailingZeroCount(mask);
        }

        for (var i = 0; i < _tileCount; i++)
        {
            var candidate = (_nextRoundRobinTile + i) % _tileCount;
            if ((mask & (1UL << candidate)) != 0)
            {
                _nextRoundRobinTile = (candidate + 1) % _tileCount;
                return (ushort)candidate;
            }
        }

        return 0;
    }

    /// <summary>
    /// Enqueues a runnable compartment onto its home tile (or an explicit allowed tile) priority FIFO queue in O(1).
    /// </summary>
    public bool EnqueueReady(Compartment compartment, ushort? tileOverride = null)
    {
        ArgumentNullException.ThrowIfNull(compartment);

        if (compartment.State != CompartmentState.Running || compartment.IsQueuedInCurrentEpoch)
        {
            return false;
        }

        var tile = tileOverride is ushort ov && ov < _tileCount && (compartment.EffectiveTileMask & (1UL << ov)) != 0
            ? ov
            : compartment.HomeTileId < _tileCount ? compartment.HomeTileId : (ushort)0;
        var prio = (int)compartment.Budget.Total.PriorityClass;
        compartment.IsQueuedInCurrentEpoch = true;
        _currentQueues[tile][prio].Enqueue(compartment);
        return true;
    }

    /// <summary>
    /// Executes one full deterministic scheduling epoch across all tiles in strict priority order
    /// (RealtimeUi -> Interactive -> Background), preempting any compartment whose steps_per_epoch
    /// reaches zero and parking it cleanly for the next epoch.
    /// </summary>
    public EpochExecutionSummary RunEpoch(CompartmentManager manager, ulong? maxTotalStepsOverride = null)
    {
        ArgumentNullException.ThrowIfNull(manager);

        CurrentEpoch++;
        var epochLimit = maxTotalStepsOverride ?? EpochStepLimit;
        ulong totalSteps = 0;
        ulong rtSteps = 0;
        ulong interactiveSteps = 0;
        ulong bgSteps = 0;
        var preempted = 0;
        var completed = 0;
        var faulted = 0;
        var steals = 0;

        // First move any compartments parked from the previous epoch into current queues with fresh step budgets.
        ReplenishNextEpochQueues();

        // Execute strictly in priority order across tiles so RealtimeUi never starves behind Background.
        var madeProgress = true;
        while (madeProgress && totalSteps < epochLimit)
        {
            madeProgress = false;

            for (var prio = 0; prio < 3 && totalSteps < epochLimit; prio++)
            {
                var ranAnyAtThisPriority = false;
                for (var tileId = 0; tileId < _tileCount && totalSteps < epochLimit; tileId++)
                {
                    if (!TryDequeueForTile(tileId, prio, out var comp, out var wasStolen))
                    {
                        continue;
                    }

                    if (wasStolen)
                    {
                        steals++;
                        TotalWorkSteals++;
                    }

                    if (comp is null || comp.State != CompartmentState.Running)
                    {
                        continue;
                    }

                    // Enforce live priority & tile_mask invariants if AdjustBudget changed them while queued.
                    var actualPrio = (int)comp.Budget.Total.PriorityClass;
                    var tileAllowed = (comp.EffectiveTileMask & (1UL << tileId)) != 0;
                    if (actualPrio != prio || !tileAllowed)
                    {
                        var targetTile = comp.HomeTileId < _tileCount ? comp.HomeTileId : (ushort)0;
                        comp.IsQueuedInCurrentEpoch = true;
                        _currentQueues[targetTile][actualPrio].Enqueue(comp);
                        madeProgress = true;
                        continue;
                    }

                    // Replenish strictly from Available.StepsPerEpoch (never Total) so parent+children
                    // cannot multiply StepsPerEpoch across hierarchy levels!
                    if (comp.LastReplenishedEpoch < CurrentEpoch)
                    {
                        comp.Budget.EpochStepsRemaining = comp.Budget.Available.StepsPerEpoch;
                        comp.LastReplenishedEpoch = CurrentEpoch;
                    }

                    var remainingGlobal = epochLimit - totalSteps;
                    var sliceSteps = Math.Min(DispatchQuantum, Math.Min(comp.Budget.EpochStepsRemaining, remainingGlobal));
                    if (sliceSteps == 0)
                    {
                        ParkForNextEpoch(comp, comp.HomeTileId < _tileCount ? comp.HomeTileId : tileId, actualPrio);
                        preempted++;
                        continue;
                    }

                    var outcome = manager.ExecuteCompartmentQuantum(comp, sliceSteps, (ushort)tileId);
                    totalSteps += outcome.StepsExecuted;
                    switch ((PriorityClass)actualPrio)
                    {
                        case PriorityClass.RealtimeUi:
                            rtSteps += outcome.StepsExecuted;
                            break;
                        case PriorityClass.Interactive:
                            interactiveSteps += outcome.StepsExecuted;
                            break;
                        default:
                            bgSteps += outcome.StepsExecuted;
                            break;
                    }

                    if (outcome.StepsExecuted > 0 || outcome.Faulted || outcome.Completed)
                    {
                        madeProgress = true;
                        ranAnyAtThisPriority = true;
                    }

                    if (outcome.Faulted)
                    {
                        faulted++;
                        // If OneForOne restarted it and it still has work, park for next epoch.
                        if (comp.State == CompartmentState.Running && comp.HasRunnableWork)
                        {
                            var postTile = comp.HomeTileId < _tileCount ? comp.HomeTileId : tileId;
                            var postPrio = (int)comp.Budget.Total.PriorityClass;
                            ParkForNextEpoch(comp, postTile, postPrio);
                        }
                    }
                    else if (outcome.Completed || !comp.HasRunnableWork)
                    {
                        completed++;
                    }
                    else if (comp.Budget.EpochStepsRemaining == 0)
                    {
                        // Deterministic normal slice exhaustion: park cleanly in next-epoch ready queue.
                        var postTile = comp.HomeTileId < _tileCount ? comp.HomeTileId : tileId;
                        var postPrio = (int)comp.Budget.Total.PriorityClass;
                        ParkForNextEpoch(comp, postTile, postPrio);
                        preempted++;
                    }
                    else if (comp.State == CompartmentState.Running)
                    {
                        // Still has epoch budget and work -> rotate to tail of current valid tile/priority FIFO.
                        var postTile = (comp.EffectiveTileMask & (1UL << tileId)) != 0 ? tileId : (comp.HomeTileId < _tileCount ? comp.HomeTileId : 0);
                        var postPrio = (int)comp.Budget.Total.PriorityClass;
                        comp.IsQueuedInCurrentEpoch = true;
                        _currentQueues[postTile][postPrio].Enqueue(comp);
                    }
                }

                // If any RealtimeUi or Interactive work ran, restart priority scan from RealtimeUi
                // so higher-priority work always preempts lower-priority queues.
                if (ranAnyAtThisPriority && prio < 2)
                {
                    break;
                }
            }
        }

        // Park any still-ready compartments left in current queues when global epoch step limit hits.
        for (var tileId = 0; tileId < _tileCount; tileId++)
        {
            for (var prio = 0; prio < 3; prio++)
            {
                var q = _currentQueues[tileId][prio];
                while (q.Count > 0)
                {
                    var leftover = q.Dequeue();
                    leftover.IsQueuedInCurrentEpoch = false;
                    if (leftover.State == CompartmentState.Running && leftover.HasRunnableWork)
                    {
                        ParkForNextEpoch(leftover, tileId, prio);
                    }
                }
            }
        }

        return new EpochExecutionSummary(
            CurrentEpoch,
            totalSteps,
            rtSteps,
            interactiveSteps,
            bgSteps,
            preempted,
            completed,
            faulted,
            steals);
    }

    private void ReplenishNextEpochQueues()
    {
        for (var tileId = 0; tileId < _tileCount; tileId++)
        {
            for (var prio = 0; prio < 3; prio++)
            {
                var nextQ = _nextEpochQueues[tileId][prio];
                while (nextQ.Count > 0)
                {
                    var comp = nextQ.Dequeue();
                    comp.IsQueuedForNextEpoch = false;
                    if (comp.State != CompartmentState.Running || !comp.HasRunnableWork)
                    {
                        continue;
                    }

                    // Replenish strictly from Available.StepsPerEpoch and honor updated tile/priority!
                    comp.Budget.EpochStepsRemaining = comp.Budget.Available.StepsPerEpoch;
                    comp.LastReplenishedEpoch = CurrentEpoch;
                    if (!comp.IsQueuedInCurrentEpoch)
                    {
                        var targetTile = comp.HomeTileId < _tileCount ? comp.HomeTileId : (ushort)0;
                        var targetPrio = (int)comp.Budget.Total.PriorityClass;
                        comp.IsQueuedInCurrentEpoch = true;
                        _currentQueues[targetTile][targetPrio].Enqueue(comp);
                    }
                }
            }
        }
    }

    private void ParkForNextEpoch(Compartment comp, int tileId, int prio)
    {
        if (comp.State != CompartmentState.Running || comp.IsQueuedForNextEpoch)
        {
            return;
        }

        comp.IsQueuedForNextEpoch = true;
        _nextEpochQueues[tileId][prio].Enqueue(comp);
    }

    private bool TryDequeueForTile(int tileId, int prio, out Compartment? compartment, out bool wasStolen)
    {
        wasStolen = false;
        var localQ = _currentQueues[tileId][prio];
        while (localQ.Count > 0)
        {
            var candidate = localQ.Dequeue();
            candidate.IsQueuedInCurrentEpoch = false;
            if (candidate.State == CompartmentState.Running)
            {
                compartment = candidate;
                return true;
            }
        }

        // Tile-mask-respecting work stealing from a busy peer tile when this tile is idle.
        var tileBit = 1UL << tileId;
        for (var offset = 1; offset < _tileCount; offset++)
        {
            var victimTile = (tileId + offset) % _tileCount;
            var victimQ = _currentQueues[victimTile][prio];
            if (victimQ.Count < 2)
            {
                continue;
            }

            var peeked = victimQ.Peek();
            if (peeked.State == CompartmentState.Running
                && (int)peeked.Budget.Total.PriorityClass == prio
                && peeked.Budget.EpochStepsRemaining > 0
                && (peeked.EffectiveTileMask & tileBit) != 0)
            {
                var stolen = victimQ.Dequeue();
                stolen.IsQueuedInCurrentEpoch = false;
                compartment = stolen;
                wasStolen = true;
                return true;
            }
        }

        compartment = null;
        return false;
    }
}
