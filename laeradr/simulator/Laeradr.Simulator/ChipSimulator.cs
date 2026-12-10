using System.Collections.Immutable;
using Laeradr.Isa.Model;
using Laeradr.Isa.Validator;
using Laeradr.Simulator.Interconnect;
using Laeradr.Simulator.Memory;
using Laeradr.Simulator.Observability;
using Laeradr.Simulator.Tile;

namespace Laeradr.Simulator;

/// <summary>
/// Configuration parameters for a Laeradr tiled chip simulation.
/// </summary>
public sealed record SimulatorConfig(
    int MeshWidth = MeshTopology.DefaultWidth,
    int MeshHeight = MeshTopology.DefaultHeight,
    int SlotsPerTile = 32768,
    int ActiveQueueCapacity = 4096,
    int ClusterSramCapacityBytes = 4 * 1024 * 1024,
    ulong MaxSteps = 1_000_000,
    bool EnableFullTrace = false,
    bool EnableSpilling = true,
    double SpillHighWaterRatio = 0.85,
    ulong MinResidencyBeforeMigrate = 32,
    ulong MergeTrafficThreshold = 8,
    bool ValidateContainer = true,
    bool AllowPrivilegedBootCaps = false,
    ReplayLog? ReplayInput = null,
    IFaultInjector? FaultInjector = null)
{
    public static SimulatorConfig Default { get; } = new();
}

/// <summary>
/// Result of running a <see cref="ChipSimulator"/> to normal form, breakpoint, or step budget.
/// </summary>
public sealed record SimulationResult(
    SimValue NormalForm,
    ulong TotalInteractions,
    ImmutableArray<TileCounters> PerTileCounters,
    ImmutableArray<RegionCounters> PerRegionCounters,
    ReplayLog ReplayLog,
    ImmutableArray<FullTraceEntry> FullTrace,
    bool ReachedNormalForm,
    bool StoppedByBreakpoint,
    BreakpointHit? BreakpointHit,
    bool StepBudgetExhausted);

/// <summary>
/// Public facade for the Laeradr tiled interaction-net chip simulator.
/// Coordinates 1x1..NxN tiles (4x4 default), 2D mesh interconnect, zero-fixup region spilling,
/// Cilk-style work stealing, intra-chip actor migration, deterministic replay, optional full-trace,
/// breakpoints, edge-tile I/O actors (including built-in Clock), and fault injection.
/// </summary>
public sealed class ChipSimulator
{
    private readonly TileEngine[] _tiles;
    private readonly ReplayRecorder _replayRecorder;
    private readonly ReplayPlayer? _replayPlayer;
    private readonly FullTraceRecorder? _fullTrace;
    private ulong _globalStep;
    private ushort _entryTileId;

    public ChipSimulator(LaeradrContainer container, SimulatorConfig? config = null)
    {
        ArgumentNullException.ThrowIfNull(container);
        Config = config ?? SimulatorConfig.Default;

        if (Config.ValidateContainer)
        {
            var validation = IsaValidator.Validate(
                container,
                new ValidationOptions(AllowPrivilegedCapConstruction: Config.AllowPrivilegedBootCaps));
            if (!validation.IsSuccess)
            {
                var summary = string.Join("; ", validation.Diagnostics.Select(static d => $"{d.Code}: {d.Message}"));
                throw new InvalidOperationException($"Invalid Laeradr container: {summary}");
            }
        }

        Container = container;
        Topology = new MeshTopology(Config.MeshWidth, Config.MeshHeight);
        Memory = new MemoryHierarchy(Config.ClusterSramCapacityBytes);
        Router = new MeshRouter(Topology, Config.FaultInjector);
        Actors = new ActorDirectory();
        Breakpoints = new BreakpointSet();
        _replayRecorder = new ReplayRecorder();
        _replayPlayer = Config.ReplayInput is not null ? new ReplayPlayer(Config.ReplayInput) : null;
        _fullTrace = Config.EnableFullTrace ? new FullTraceRecorder() : null;

        // Register built-in board-level monotonic Clock edge-tile actor on edge tile 0.
        ClockActor = new ClockEdgeActor(actorId: 1, edgeTileId: 0);
        Actors.RegisterEdgeActor(ClockActor, initialGeneration: 1);

        _tiles = new TileEngine[Topology.TileCount];
        for (ushort i = 0; i < _tiles.Length; i++)
        {
            _tiles[i] = new TileEngine(
                i,
                container,
                Memory,
                Router,
                Actors,
                _replayRecorder,
                _replayPlayer,
                _fullTrace,
                Breakpoints,
                Config.SlotsPerTile,
                Config.ActiveQueueCapacity,
                rootPortCount: 16,
                allowPrivilegedBootCaps: Config.AllowPrivilegedBootCaps);
        }
    }

    public LaeradrContainer Container { get; private set; }

    public SimulatorConfig Config { get; }

    public MeshTopology Topology { get; }

    public MemoryHierarchy Memory { get; }

    public MeshRouter Router { get; }

    public ActorDirectory Actors { get; }

    public BreakpointSet Breakpoints { get; }

    public ClockEdgeActor ClockActor { get; }

    public ulong GlobalStep => _globalStep;

    public int TileCount => _tiles.Length;

    /// <summary>
    /// Returns true if any tile has queued active pairs or the mesh interconnect has pending messages.
    /// </summary>
    public bool HasPendingWork
    {
        get
        {
            if (Router.PendingMessageCount > 0)
            {
                return true;
            }

            for (var i = 0; i < _tiles.Length; i++)
            {
                if (_tiles[i].HasWork)
                {
                    return true;
                }
            }

            return false;
        }
    }

    public TileEngine GetTile(ushort tileId) => _tiles[tileId];

    public ActorEntry RegisterEdgeActor(IEdgeTileActor edgeActor, uint initialGeneration = 1) =>
        Actors.RegisterEdgeActor(edgeActor, initialGeneration);

    public ActorEntry RegisterActor(uint actorId, ushort hostTileId, uint initialGeneration = 1) =>
        Actors.RegisterActor(actorId, hostTileId, initialGeneration);

    public int CreateBootCapability(ushort tileId, uint targetActorId, CapPermissions permissions, byte regionId = 0)
    {
        if (!Actors.TryGetActor(targetActorId, out var actor) || actor is null)
        {
            throw new InvalidOperationException($"Actor {targetActorId} is not registered.");
        }

        return _tiles[tileId].CreateBootCapability(targetActorId, actor.Generation, permissions, regionId);
    }

    public bool RevokeActorCapabilities(uint actorId) => Actors.RevokeActorCapabilities(actorId);

    public bool TerminateActor(uint actorId) => Actors.TerminateActor(actorId);

    public bool MigrateActor(uint actorId, ushort targetTileId)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(targetTileId, (ushort)_tiles.Length);
        return Actors.MigrateActor(actorId, targetTileId);
    }

    /// <summary>
    /// Explicitly spills a tile's region to Cluster SRAM or Off-Chip memory with zero pointer fixup.
    /// </summary>
    public MemoryTier? SpillRegionToMemory(ushort tileId, byte regionId)
    {
        var image = _tiles[tileId].SpillRegion(regionId);
        if (image is null)
        {
            return null;
        }

        return Memory.StoreSpilledRegion(image);
    }

    /// <summary>
    /// Restores a previously spilled region back onto its target tile with zero pointer fixup.
    /// </summary>
    public bool RestoreRegionFromMemory(ushort tileId, byte regionId)
    {
        if (!Memory.TryTakeSpilledRegion(tileId, regionId, out var image) || image is null)
        {
            return false;
        }

        _tiles[tileId].RestoreRegion(image);
        return true;
    }

    /// <summary>
    /// Validates and binds a new <see cref="LaeradrContainer"/> onto the existing chip mesh, preserving
    /// registered edge actors, topology, and (by default) cumulative tile telemetry counters.
    /// </summary>
    public void LoadContainer(LaeradrContainer container, bool preserveCounters = true)
    {
        ArgumentNullException.ThrowIfNull(container);
        if (Config.ValidateContainer)
        {
            var validation = IsaValidator.Validate(
                container,
                new ValidationOptions(AllowPrivilegedCapConstruction: Config.AllowPrivilegedBootCaps));
            if (!validation.IsSuccess)
            {
                var summary = string.Join("; ", validation.Diagnostics.Select(static d => $"{d.Code}: {d.Message}"));
                throw new InvalidOperationException($"Invalid Laeradr container: {summary}");
            }
        }

        Container = container;
        Router.Reset();
        Memory.Reset();
        Actors.ResetForContainer();
        _entryTileId = 0;
        for (var i = 0; i < _tiles.Length; i++)
        {
            _tiles[i].ResetForContainer(container, preserveCounters);
        }

        if (!preserveCounters)
        {
            _globalStep = 0;
        }
    }

    /// <summary>
    /// Loads the container's entry template onto <paramref name="tileId"/>.
    /// </summary>
    public void LoadEntry(ushort tileId = 0, byte regionId = 0)
    {
        if (Container.EntryTemplateIndex is not uint entryIdx)
        {
            throw new InvalidOperationException("Container does not specify an EntryTemplateIndex.");
        }

        _entryTileId = tileId;
        _tiles[tileId].LoadEntryTemplate(entryIdx, regionId);
    }

    /// <summary>
    /// Loads a specific template onto <paramref name="tileId"/> as the root entry.
    /// </summary>
    public void LoadTemplate(uint templateIndex, ushort tileId = 0, byte regionId = 0)
    {
        _entryTileId = tileId;
        _tiles[tileId].LoadEntryTemplate(templateIndex, regionId);
    }

    /// <summary>
    /// Executes one chip cycle across all powered-on tiles, draining interconnect messages,
    /// running one interaction per active tile, and running scheduler hooks (steal/spill).
    /// Returns true if any work occurred, false if quiescent or halted by a breakpoint.
    /// </summary>
    public bool StepCycle(out BreakpointHit? breakpointHit)
    {
        breakpointHit = null;
        _globalStep++;

        Router.AdvanceDelayedMessages();
        var anyProgress = false;
        Span<ushort> neighbors = stackalloc ushort[4];

        for (ushort tileId = 0; tileId < _tiles.Length; tileId++)
        {
            if (Router.FaultInjector.IsTilePoweredOff(tileId, _globalStep))
            {
                continue;
            }

            var tile = _tiles[tileId];

            // 1. Peek and process one incoming interconnect message for this tile if present.
            // Only dequeue if not halted by an ActorMessage breakpoint so resuming never drops messages.
            if (Router.TryPeekForTile(tileId, out var msg) && msg is not null)
            {
                var processed = tile.ProcessIncomingMessage(msg);
                if (!processed && tile.LastBreakpointHit is not null)
                {
                    breakpointHit = tile.LastBreakpointHit;
                    return false;
                }

                Router.TryDequeueForTile(tileId, out _);
                anyProgress = true;
            }

            // 2. Execute one local interaction from the tile's FIFO active-pair ring.
            if (tile.HasWork)
            {
                var stepped = tile.StepOnce();
                if (!stepped && tile.LastBreakpointHit is not null)
                {
                    breakpointHit = tile.LastBreakpointHit;
                    return false;
                }

                if (stepped)
                {
                    anyProgress = true;
                }
            }
            else if (_tiles.Length > 1 && (_globalStep & 7) == 0)
            {
                // 3. Cilk-style work stealing: idle tile requests a stealable seam from a busy neighbor.
                var nCount = Topology.GetNeighbors(tileId, neighbors);
                for (var n = 0; n < nCount; n++)
                {
                    var neighborId = neighbors[n];
                    if (!Router.FaultInjector.IsTilePoweredOff(neighborId, _globalStep)
                        && _tiles[neighborId].ActivePairCount >= 4)
                    {
                        Router.Enqueue(new InterconnectMessage(
                            InterconnectMessageKind.StealReq,
                            tileId,
                            neighborId,
                            Router.AllocateSequence())
                        {
                            RequesterTileId = tileId,
                        });
                        break;
                    }
                }
            }

            // 4. Automatic memory-pressure spilling check (when enabled).
            if (Config.EnableSpilling && tile.LiveSlotCount > (int)(tile.SlotCapacity * Config.SpillHighWaterRatio))
            {
                TrySpillColdestRegion(tileId);
            }
        }

        return anyProgress || Router.PendingMessageCount > 0;
    }

    /// <summary>
    /// Runs the chip simulator until normal form (quiescent), a breakpoint hit, or the step budget is reached.
    /// </summary>
    public SimulationResult Run(ulong? maxSteps = null)
    {
        var limit = maxSteps ?? Config.MaxSteps;
        ulong cycles = 0;
        BreakpointHit? hit = null;
        var reachedNormalForm = false;

        while (cycles < limit)
        {
            if (!StepCycle(out hit))
            {
                if (hit is not null)
                {
                    break;
                }

                reachedNormalForm = true;
                break;
            }

            cycles++;
        }

        var stepBudgetExhausted = !reachedNormalForm && hit is null;
        return BuildResult(reachedNormalForm, hit, stepBudgetExhausted);
    }

    public SimValue ReadRootValue(uint rootIndex = 0, ushort? tileId = null)
    {
        var targetTile = tileId ?? _entryTileId;
        return _tiles[targetTile].ReadRootValue(rootIndex, id => _tiles[id]);
    }

    /// <summary>
    /// Convenience one-shot helper: loads and runs a container's entry template to normal form.
    /// </summary>
    public static SimulationResult RunContainer(LaeradrContainer container, SimulatorConfig? config = null)
    {
        var sim = new ChipSimulator(container, config);
        sim.LoadEntry();
        return sim.Run();
    }

    private void TrySpillColdestRegion(ushort tileId)
    {
        var tile = _tiles[tileId];
        var regions = tile.GetRegionCounters();
        byte? candidate = null;
        var minInteractions = ulong.MaxValue;

        for (var i = 0; i < regions.Count; i++)
        {
            var r = regions[i];
            if (r.RegionId == 0 || r.LiveSlots == 0)
            {
                continue;
            }

            if (r.ResidencySteps < Config.MinResidencyBeforeMigrate)
            {
                continue;
            }

            if (r.Interactions < minInteractions)
            {
                minInteractions = r.Interactions;
                candidate = r.RegionId;
            }
        }

        if (candidate is byte regionId)
        {
            SpillRegionToMemory(tileId, regionId);
        }
    }

    private SimulationResult BuildResult(bool reachedNormalForm, BreakpointHit? hit, bool budgetExhausted)
    {
        var tileCounters = ImmutableArray.CreateBuilder<TileCounters>(_tiles.Length);
        var regionCounters = ImmutableArray.CreateBuilder<RegionCounters>();
        ulong totalInteractions = 0;

        for (var i = 0; i < _tiles.Length; i++)
        {
            var tc = _tiles[i].GetCounters();
            tileCounters.Add(tc);
            totalInteractions += tc.TotalInteractions;

            foreach (var rc in _tiles[i].GetRegionCounters())
            {
                regionCounters.Add(rc);
            }
        }

        var normalForm = ReadRootValue(0, _entryTileId);
        var trace = _fullTrace is not null ? _fullTrace.ToImmutableArray() : [];

        return new SimulationResult(
            NormalForm: normalForm,
            TotalInteractions: totalInteractions,
            PerTileCounters: tileCounters.MoveToImmutable(),
            PerRegionCounters: regionCounters.ToImmutable(),
            ReplayLog: _replayRecorder.ToReplayLog(),
            FullTrace: trace,
            ReachedNormalForm: reachedNormalForm,
            StoppedByBreakpoint: hit is not null,
            BreakpointHit: hit,
            StepBudgetExhausted: budgetExhausted);
    }
}
