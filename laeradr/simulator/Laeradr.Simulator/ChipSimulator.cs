using System.Collections.Concurrent;
using System.Collections.Immutable;
using Laeradr.Isa.Model;
using Laeradr.Isa.Validator;
using Laeradr.Simulator.Interconnect;
using Laeradr.Simulator.Memory;
using Laeradr.Simulator.Observability;
using Laeradr.Simulator.Scaled;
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

    public static SimulatorConfig FromProfile(
        ChipProfileKind profile,
        ulong maxSteps = 1_000_000,
        bool enableFullTrace = false,
        bool enableSpilling = true,
        bool validateContainer = true,
        bool allowPrivilegedBootCaps = false,
        ReplayLog? replayInput = null,
        IFaultInjector? faultInjector = null) =>
        ChipProfile.CreateConfig(
            profile,
            maxSteps,
            enableFullTrace,
            enableSpilling,
            validateContainer,
            allowPrivilegedBootCaps,
            replayInput,
            faultInjector);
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
    private readonly ConcurrentQueue<InterconnectMessage> _externalPushQueue = new();
    private ParallelChipScheduler? _parallelScheduler;
    private ulong _globalStep;
    private ushort _entryTileId;
    private uint _nextSoftwareActorId = 65_536;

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
        Bundles = new CodeBundleRegistry(container, Config.AllowPrivilegedBootCaps);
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
                allowPrivilegedBootCaps: Config.AllowPrivilegedBootCaps,
                bundles: Bundles);
        }
    }

    public LaeradrContainer Container { get; private set; }

    public CodeBundleRegistry Bundles { get; }

    public SimulatorConfig Config { get; }

    public MeshTopology Topology { get; }

    public MemoryHierarchy Memory { get; }

    public IBufferCapMemoryBackend? BufferCapBackend { get; private set; }

    public MeshRouter Router { get; }

    public ActorDirectory Actors { get; }

    public BreakpointSet Breakpoints { get; }

    public ClockEdgeActor ClockActor { get; }

    public ulong GlobalStep => _globalStep;

    public int TileCount => _tiles.Length;

    /// <summary>
    /// Returns true if any tile has queued active pairs, the mesh interconnect has pending messages,
    /// or external pushed hardware events are queued for delivery.
    /// </summary>
    public bool HasPendingWork
    {
        get
        {
            if (Router.PendingMessageCount > 0 || !_externalPushQueue.IsEmpty)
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

    /// <summary>
    /// Attaches a capability-gated <see cref="IBufferCapMemoryBackend"/> (such as <c>BufferCapTable</c>)
    /// to every compute tile so <c>EXT_MEM</c> operates directly over DMA <c>BufferCap</c> spans.
    /// </summary>
    public void AttachBufferCapBackend(IBufferCapMemoryBackend? backend)
    {
        BufferCapBackend = backend;
        for (var i = 0; i < _tiles.Length; i++)
        {
            _tiles[i].AttachBufferCapBackend(backend);
        }
    }

    /// <summary>
    /// Allocates a hardware-tagged <c>CAP</c> slot referencing a DMA <c>BufferCap</c> <c>(bufferId, generation, permissions)</c>.
    /// </summary>
    public int CreateBufferCapability(
        ushort tileId,
        uint bufferId,
        uint generation,
        CapPermissions permissions,
        byte regionId = 0) =>
        _tiles[tileId].CreateBootCapability(bufferId, generation, permissions, regionId);

    /// <summary>
    /// Thread-safely enqueues an unsolicited hardware event <c>SEND_MSG</c> (from <c>PeripheralBus</c>)
    /// to be injected into the target actor's tile <c>MERGE</c> mailbox at the next deterministic barrier.
    /// </summary>
    /// <summary>
    /// Maximum number of queued external hardware push messages before backpressure rejects new pushes.
    /// </summary>
    public int MaxExternalPushQueueDepth { get; set; } = 65_536;

    public bool EnqueueExternalSendMessage(
        uint targetActorId,
        uint senderActorId,
        uint capabilityGeneration,
        CapPermissions permissions,
        ulong eventTag,
        ulong eventSequence,
        ReadOnlyMemory<byte> payload,
        ushort sourceEdgeTileId = 0)
    {
        if (!Actors.TryGetActor(targetActorId, out var entry) || entry is null || !entry.IsAlive || entry.Generation != capabilityGeneration)
        {
            return false;
        }

        if (_externalPushQueue.Count >= MaxExternalPushQueueDepth)
        {
            return false;
        }

        var targetTile = entry.HostTileId < _tiles.Length ? entry.HostTileId : (ushort)0;
        var msg = new InterconnectMessage(
            InterconnectMessageKind.SendMsg,
            sourceEdgeTileId < _tiles.Length ? sourceEdgeTileId : (ushort)0,
            targetTile,
            sequence: 0)
        {
            TargetActorId = targetActorId,
            SenderActorId = senderActorId,
            CapabilityGeneration = capabilityGeneration,
            CapabilityPermissions = permissions,
            CommandOrTag = eventTag,
            Argument = eventSequence,
            MessagePayloadBytes = payload,
            StructuredReply = !payload.IsEmpty,
        };
        _externalPushQueue.Enqueue(msg);
        return true;
    }

    /// <summary>
    /// Registers a validated <see cref="LaeradrContainer"/> in the chip's multi-bundle registry without
    /// resetting any running tiles, enabling dynamic compartment spawning and <c>ExternalImport</c> expansion.
    /// </summary>
    public ushort RegisterCodeBundle(
        ContentHash bundleHash,
        LaeradrContainer container,
        bool? allowPrivilegedCaps = null)
    {
        ArgumentNullException.ThrowIfNull(container);
        var privileged = allowPrivilegedCaps ?? Config.AllowPrivilegedBootCaps;
        if (Config.ValidateContainer)
        {
            var validation = IsaValidator.Validate(
                container,
                new ValidationOptions(AllowPrivilegedCapConstruction: privileged));
            if (!validation.IsSuccess)
            {
                var summary = string.Join("; ", validation.Diagnostics.Select(static d => $"{d.Code}: {d.Message}"));
                throw new InvalidOperationException($"Invalid Laeradr code bundle: {summary}");
            }
        }

        return Bundles.Register(bundleHash, container, privileged);
    }

    public ContentHash RegisterCodeBundle(LaeradrContainer container, bool? allowPrivilegedCaps = null)
    {
        ArgumentNullException.ThrowIfNull(container);
        var hash = CodeBundleRegistry.ComputeContainerHash(container);
        RegisterCodeBundle(hash, container, allowPrivilegedCaps);
        return hash;
    }

    /// <summary>
    /// Spawns a new software actor from a registered code bundle onto <paramref name="initialTile"/>
    /// without resetting running tiles, passing hardware-tagged <paramref name="rootCaps"/> to root ports <c>0..N-1</c>.
    /// </summary>
    public uint SpawnActorFromBundle(
        ContentHash bundleHash,
        uint entryTemplateIndex,
        ushort initialTile,
        byte regionId,
        ReadOnlySpan<(uint TargetActorId, CapPermissions Permissions)> rootCaps = default,
        uint? explicitActorId = null)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(initialTile, (ushort)_tiles.Length);
        if (!Bundles.TryGetByHash(bundleHash, out var bundleId, out var bundle) || bundle is null)
        {
            throw new InvalidOperationException($"Code bundle {bundleHash} is not registered.");
        }

        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(entryTemplateIndex, (uint)bundle.Templates.Length);

        var actorId = explicitActorId ?? AllocateSoftwareActorId();
        Actors.RegisterActor(actorId, initialTile, initialGeneration: 1);

        var tpl = bundle.Templates[(int)entryTemplateIndex];
        var rootCount = (int)tpl.RootPortCount;
        var roots = new PortValue[rootCount];
        for (var i = 0; i < rootCount; i++)
        {
            if (i < rootCaps.Length)
            {
                var (targetId, perms) = rootCaps[i];
                var capSlot = CreateBootCapability(initialTile, targetId, perms, regionId);
                roots[i] = PortValue.FromSlot(capSlot, PortSlot.Principal);
            }
            else
            {
                roots[i] = PortValue.FromRoot((uint)i);
            }
        }

        _tiles[initialTile].LoadBundleTemplate(bundleId, entryTemplateIndex, roots, regionId);
        return actorId;
    }

    /// <summary>
    /// Spawns a new software actor from a registered code bundle with explicit external root port wiring.
    /// </summary>
    public uint SpawnActorFromBundle(
        ContentHash bundleHash,
        uint entryTemplateIndex,
        ushort initialTile,
        byte regionId,
        ReadOnlySpan<PortValue> externalRoots,
        uint? explicitActorId = null)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(initialTile, (ushort)_tiles.Length);
        if (!Bundles.TryGetByHash(bundleHash, out var bundleId, out var bundle) || bundle is null)
        {
            throw new InvalidOperationException($"Code bundle {bundleHash} is not registered.");
        }

        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(entryTemplateIndex, (uint)bundle.Templates.Length);

        var actorId = explicitActorId ?? AllocateSoftwareActorId();
        Actors.RegisterActor(actorId, initialTile, initialGeneration: 1);
        _tiles[initialTile].LoadBundleTemplate(bundleId, entryTemplateIndex, externalRoots, regionId);
        return actorId;
    }

    /// <summary>
    /// Binds a <c>NodeKind.Merge</c> mailbox slot on the actor's host tile so incoming <c>SEND_MSG</c>
    /// frames (including pushed peripheral events) deliver directly into the interaction net.
    /// </summary>
    public bool AttachActorMailbox(uint actorId, int mailboxSlot)
    {
        if (!Actors.TryGetActor(actorId, out var entry) || entry is null)
        {
            return false;
        }

        entry.MailboxSlot = mailboxSlot;
        return true;
    }

    private uint AllocateSoftwareActorId()
    {
        while (Actors.TryGetActor(_nextSoftwareActorId, out _))
        {
            _nextSoftwareActorId++;
        }

        return _nextSoftwareActorId++;
    }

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
    public bool RestoreRegionFromMemory(ushort tileId, byte regionId) =>
        RestoreRegionFromMemory(tileId, regionId, out _);

    internal bool RestoreRegionFromMemory(ushort tileId, byte regionId, out Dictionary<int, int>? slotRemap)
    {
        if (!Memory.TryTakeSpilledRegion(tileId, regionId, out var image) || image is null)
        {
            slotRemap = null;
            return false;
        }

        _tiles[tileId].RestoreRegion(image, out slotRemap);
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
        Bundles.ReplacePrimary(container, Config.AllowPrivilegedBootCaps);
        Router.Reset();
        Memory.Reset();
        Actors.ResetForContainer();
        while (_externalPushQueue.TryDequeue(out _))
        {
        }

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

        DrainExternalPushedEvents();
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
                EnsureMessageTargetDemandRestored(tileId, msg);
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

        return anyProgress || Router.PendingMessageCount > 0 || !_externalPushQueue.IsEmpty;
    }

    /// <summary>
    /// Executes one deterministic Bulk Synchronous Parallel (BSP) epoch across host CPU cores.
    /// </summary>
    public bool StepParallelEpoch(int epochBatchSize = 64) =>
        StepParallelEpoch(out _, epochBatchSize);

    /// <summary>
    /// Executes one deterministic Bulk Synchronous Parallel (BSP) epoch across host CPU cores,
    /// reporting any breakpoint hit.
    /// </summary>
    public bool StepParallelEpoch(out BreakpointHit? breakpointHit, int epochBatchSize = 64, int? workerCount = null)
    {
        if (_parallelScheduler is null || (workerCount.HasValue && _parallelScheduler.WorkerCount != workerCount.Value))
        {
            _parallelScheduler = new ParallelChipScheduler(this, _tiles, workerCount);
        }

        return _parallelScheduler.StepEpoch(epochBatchSize, out breakpointHit);
    }

    /// <summary>
    /// Runs the chip simulator in deterministic BSP parallel mode until normal form (quiescent),
    /// a breakpoint hit, or the epoch/step budget is reached.
    /// </summary>
    public SimulationResult RunParallel(long maxSteps = 1_000_000, int epochBatchSize = 64, int? workerCount = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxSteps, 0);
        ArgumentOutOfRangeException.ThrowIfLessThan(epochBatchSize, 1);

        if (_parallelScheduler is null || (workerCount.HasValue && _parallelScheduler.WorkerCount != workerCount.Value))
        {
            _parallelScheduler = new ParallelChipScheduler(this, _tiles, workerCount);
        }
        var limit = (ulong)maxSteps;
        ulong epochs = 0;
        BreakpointHit? hit = null;
        var reachedNormalForm = false;

        while (epochs < limit)
        {
            if (!_parallelScheduler.StepEpoch(epochBatchSize, out hit))
            {
                if (hit is not null)
                {
                    break;
                }

                reachedNormalForm = true;
                break;
            }

            epochs++;
        }

        var stepBudgetExhausted = !reachedNormalForm && hit is null;
        return BuildResult(reachedNormalForm, hit, stepBudgetExhausted);
    }

    internal ulong IncrementGlobalStepForBsp() => ++_globalStep;

    internal void TrySpillColdestRegionForBsp(ushort tileId) => TrySpillColdestRegion(tileId);

    internal void DrainExternalPushedEvents()
    {
        while (_externalPushQueue.TryDequeue(out var msg))
        {
            var resolvedTile = Actors.ResolveActorTile(msg.TargetActorId, msg.TargetTileId, out _);
            var routed = new InterconnectMessage(
                InterconnectMessageKind.SendMsg,
                msg.SourceTileId,
                resolvedTile,
                Router.AllocateSequence())
            {
                TargetActorId = msg.TargetActorId,
                SenderActorId = msg.SenderActorId,
                CapabilityGeneration = msg.CapabilityGeneration,
                CapabilityPermissions = msg.CapabilityPermissions,
                CommandOrTag = msg.CommandOrTag,
                Argument = msg.Argument,
                MessagePayloadBytes = msg.MessagePayloadBytes,
                StructuredReply = msg.StructuredReply,
            };
            Router.Enqueue(routed);
        }
    }

    internal int EnsureSlotDemandRestored(ushort tileId, int slotIndex)
    {
        var tile = _tiles[tileId];
        if (slotIndex < 0 || slotIndex >= tile.SlotCapacity)
        {
            return slotIndex;
        }

        // Check spilled regions FIRST whenever the slot is free OR occupied by a different region
        // (another region may have reused the original slot index while the target region was spilled!).
        if (Memory.TryFindSpilledRegionContainingSlot(tileId, slotIndex, out var spilledRegionId))
        {
            return DemandRestoreRegion(tileId, spilledRegionId, slotIndex);
        }

        return slotIndex;
    }

    internal void EnsureMessageTargetDemandRestored(ushort tileId, InterconnectMessage msg)
    {
        if (msg.Kind == InterconnectMessageKind.Interact)
        {
            var originalSlot = (int)msg.TargetProxy.RemoteSlot;
            var remapped = EnsureSlotDemandRestored(tileId, originalSlot);
            if (remapped != originalSlot)
            {
                msg.TargetProxy = new ProxyAddress(msg.TargetProxy.TileId, (uint)remapped, msg.TargetProxy.RemotePort);
            }

            return;
        }

        if (msg.Kind == InterconnectMessageKind.SendMsg
            && Actors.TryGetActor(msg.TargetActorId, out var actor)
            && actor is not null
            && !actor.IsEdgeActor
            && actor.MailboxSlot >= 0)
        {
            var remapped = EnsureSlotDemandRestored(tileId, actor.MailboxSlot);
            if (remapped != actor.MailboxSlot)
            {
                actor.MailboxSlot = remapped;
            }
        }
    }

    private int DemandRestoreRegion(ushort tileId, byte regionId, int targetSlotIndex)
    {
        var tile = _tiles[tileId];
        if (Memory.TryPeekSpilledRegionSlotCount(tileId, regionId, out var neededSlots))
        {
            var evictions = 0;
            while (tile.LiveSlotCount + neededSlots > tile.SlotCapacity && evictions < 64)
            {
                if (!TrySpillColdestRegion(tileId, ignoreMinResidency: true))
                {
                    break;
                }

                evictions++;
            }
        }

        if (RestoreRegionFromMemory(tileId, regionId, out var slotRemap))
        {
            Memory.RecordDemandRestore();
            if (slotRemap is not null && slotRemap.TryGetValue(targetSlotIndex, out var newSlot))
            {
                return newSlot;
            }
        }

        return targetSlotIndex;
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

    private bool TrySpillColdestRegion(ushort tileId, bool ignoreMinResidency = false)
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

            if (!ignoreMinResidency && r.ResidencySteps < Config.MinResidencyBeforeMigrate)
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
            return SpillRegionToMemory(tileId, regionId) is not null;
        }

        return false;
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
