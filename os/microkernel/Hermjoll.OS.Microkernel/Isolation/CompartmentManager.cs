using System.Diagnostics.CodeAnalysis;
using Hermjoll.Network.CacheEngine.Store;
using Hermjoll.OS.Microkernel.Boot;
using Hermjoll.OS.Microkernel.Capabilities;
using Laeradr.Isa.Model;
using Laeradr.Peripherals.Bus;
using Laeradr.Simulator;
using Laeradr.Simulator.Interconnect;
using Laeradr.Simulator.Observability;
using Laeradr.Simulator.Tile;

namespace Hermjoll.OS.Microkernel.Isolation;

/// <summary>
/// Standardized CompartmentManager SEND command opcodes (SPEC-HERMJOLLOS-MICROKERNEL-ABI Section 2.2).
/// </summary>
public static class CompartmentManagerCommandIds
{
    public const ulong SpawnCompartment = 0x0100;
    public const ulong TerminateCompartment = 0x0101;
    public const ulong QueryCompartmentStats = 0x0102;
    public const ulong AdjustBudget = 0x0103;
    public const ulong BindSupervisor = 0x0104;
    public const ulong FreezeCompartment = 0x0105;
    public const ulong ResumeCompartment = 0x0106;
    public const ulong UpgradeCode = 0x0107;
}

/// <summary>
/// Lifecycle state of an isolated HermjollOS compartment.
/// </summary>
public enum CompartmentState
{
    Running = 0,
    Frozen = 1,
    FrozenFault = 2,
    Terminated = 3,
}

/// <summary>
/// Inbound actor message queued in a compartment's bounded mailbox.
/// </summary>
public readonly record struct CompartmentMessage(
    ulong SenderCompartmentId,
    ulong Opcode,
    ReadOnlyMemory<byte> Payload,
    ulong EnqueuedAtTicks);

/// <summary>
/// Live telemetry snapshot returned by QueryCompartmentStats (0x0102).
/// </summary>
public sealed record CompartmentStats(
    ulong CompartmentId,
    ulong ParentId,
    uint Generation,
    CompartmentState State,
    ContentHash CodeBundleHash,
    uint EntryTemplateIndex,
    uint Revision,
    ulong TotalStepsExecuted,
    ulong EpochStepsRemaining,
    uint UsedNodeSlots,
    ulong UsedBufferBytes,
    int ActiveActorCount,
    int QueuedMailboxMessages,
    ulong CreatedAtTicks,
    ulong UptimeTicks,
    BudgetSlice EffectiveBudget,
    BudgetSlice AvailableBudget,
    PriorityClass PriorityClass,
    ulong EffectiveTileMask,
    ushort RestartCount,
    string Label);

/// <summary>
/// Request payload for SpawnCompartment (0x0100).
/// Non-root parents MUST transfer capabilities strictly via <see cref="InitialCapHandles"/> held in
/// their own CapabilityTable (enforcing POLA confinement and preserving Membrane/Caveat chains).
/// </summary>
public sealed record SpawnRequest(
    ulong ParentCompartmentId,
    ContentHash CodeBundleHash,
    uint EntryTemplateIndex,
    BudgetSlice Budget,
    RestartPolicy Policy,
    IReadOnlyList<OsCap> InitialCaps,
    string Label,
    ulong MaxStepBurst = 0,
    SupervisorConfig? SupervisorConfig = null,
    bool LoadIntoSimulator = true,
    int? LogRingCapacityBytes = null,
    IReadOnlyList<uint>? InitialCapHandles = null);

/// <summary>
/// Reply payload from SpawnCompartment (0x0100) containing the separately delegatable control,
/// log, inspect, and code-upgrade hardware capabilities.
/// </summary>
public sealed record SpawnResult(
    ulong CompartmentId,
    uint Generation,
    CapabilityToken ControlCap,
    CapabilityToken LogCap,
    CapabilityToken InspectCap,
    CapabilityToken UpgradeCap);

/// <summary>
/// Execution quantum outcome reported by CompartmentManager back to HierarchicalScheduler.
/// </summary>
public readonly record struct QuantumExecutionOutcome(
    ulong StepsExecuted,
    bool Completed,
    bool Faulted,
    ushort FaultCode);

/// <summary>
/// Isolated unit of memory confinement, capability sealing, resource accounting, and fault supervision.
/// </summary>
public sealed class Compartment
{
    private readonly Queue<CompartmentMessage> _mailbox = new();
    private readonly List<uint> _actorIds = [];
    private readonly List<BufferCap> _ownedBuffers = [];
    private readonly HashSet<ulong> _children = [];

    internal Compartment(
        ulong id,
        ulong parentId,
        uint primaryActorId,
        uint controlActorId,
        uint logActorId,
        uint inspectActorId,
        uint upgradeActorId,
        ContentHash codeBundleHash,
        uint entryTemplateIndex,
        LaeradrContainer container,
        BudgetSlice totalBudget,
        ulong effectiveTileMask,
        ushort homeTileId,
        RestartPolicy restartPolicy,
        SupervisorConfig supervisorConfig,
        ulong createdAtTicks,
        ulong maxStepBurst,
        string label,
        ActorDirectory actorDirectory,
        IContentStore contentStore,
        int logRingCapacityBytes)
    {
        Id = id;
        ParentId = parentId;
        PrimaryActorId = primaryActorId;
        ControlActorId = controlActorId;
        LogActorId = logActorId;
        InspectActorId = inspectActorId;
        UpgradeActorId = upgradeActorId;
        CodeBundleHash = codeBundleHash;
        EntryTemplateIndex = entryTemplateIndex;
        Container = container;
        Budget = new BudgetAccounting(totalBudget);
        Budget.EpochStepsRemaining = Budget.Available.StepsPerEpoch;
        EffectiveTileMask = effectiveTileMask;
        HomeTileId = homeTileId;
        RestartPolicy = restartPolicy;
        SupervisorConfig = supervisorConfig;
        CreatedAtTicks = createdAtTicks;
        MaxStepBurst = maxStepBurst;
        Label = OsCap.NormalizeLabel(label);
        Capabilities = new CapabilityTable(actorDirectory);
        LogStream = new LogStream(logRingCapacityBytes);
        InspectPort = new InspectPort(this);
        CodeUpgradePort = new CodeUpgradePort(this, contentStore);
        Supervisor = new SupervisorMailbox();

        _actorIds.Add(primaryActorId);
        Budget.LocalUsedActors = 1;
    }

    public ulong Id { get; }

    public ulong ParentId { get; }

    public uint Generation { get; internal set; } = 1;

    public uint PrimaryActorId { get; }

    public uint ControlActorId { get; }

    public uint LogActorId { get; }

    public uint InspectActorId { get; }

    public uint UpgradeActorId { get; }

    public CompartmentState State { get; internal set; } = CompartmentState.Running;

    public ContentHash CodeBundleHash { get; private set; }

    public uint EntryTemplateIndex { get; private set; }

    public LaeradrContainer Container { get; private set; }

    public uint Revision { get; private set; } = 1;

    public BudgetAccounting Budget { get; }

    public ulong EffectiveTileMask { get; internal set; }

    public ushort HomeTileId { get; internal set; }

    public RestartPolicy RestartPolicy { get; internal set; }

    public SupervisorConfig SupervisorConfig { get; internal set; }

    public CapabilityToken? BoundSupervisorCap { get; internal set; }

    public SupervisorMailbox Supervisor { get; }

    public CapabilityTable Capabilities { get; }

    public LogStream LogStream { get; }

    public InspectPort InspectPort { get; }

    public CodeUpgradePort CodeUpgradePort { get; }

    public ChipSimulator? Simulator { get; internal set; }

    public SimValue? LastNormalForm { get; internal set; }

    public ulong CreatedAtTicks { get; }

    public ulong MaxStepBurst { get; }

    public ulong TotalStepsExecuted { get; internal set; }

    public ulong ContinuousBurstSteps { get; internal set; }

    public ushort RestartCount { get; internal set; }

    public string Label { get; }

    public IReadOnlyList<uint> ActorIds => _actorIds;

    public IReadOnlyCollection<ulong> Children => _children;

    public int MailboxCount => _mailbox.Count;

    public bool IsQueuedInCurrentEpoch { get; internal set; }

    public bool IsQueuedForNextEpoch { get; internal set; }

    internal ulong LastReplenishedEpoch { get; set; }

    /// <summary>
    /// Synthetic pending steps for deterministic scheduler benchmarks and non-starvation testing
    /// when a compartment simulates continuous or bounded CPU load alongside ChipSimulator execution.
    /// </summary>
    public ulong SyntheticPendingSteps { get; set; }

    /// <summary>
    /// When true, the compartment simulates an unbounded infinite reduction loop to verify
    /// deterministic epoch preemption without starving RealtimeUi siblings.
    /// </summary>
    public bool SimulateInfiniteLoop { get; set; }

    /// <summary>
    /// Optional per-step execution hook invoked during scheduler dispatch.
    /// </summary>
    public Action<Compartment, ushort, ulong>? OnScheduledStep { get; set; }

    public bool HasRunnableWork =>
        State == CompartmentState.Running
        && (SimulateInfiniteLoop
            || SyntheticPendingSteps > 0
            || (Simulator is not null && !SimulatorReachedNormalForm));

    internal bool SimulatorReachedNormalForm { get; set; }

    internal List<uint> MutableActorIds => _actorIds;

    internal List<BufferCap> OwnedBuffers => _ownedBuffers;

    internal HashSet<ulong> MutableChildren => _children;

    internal Queue<CompartmentMessage> Mailbox => _mailbox;

    internal ushort TryApplyCodeSwap(
        ContentHash newCodeBundleHash,
        uint newEntryTemplateIndex,
        LaeradrContainer newContainer,
        bool preserveStateCheckpoint)
    {
        if (Simulator is not null)
        {
            var (candidateSim, reachedNormalForm, liveSlots) = CreateSimulatorInstance(newContainer, newEntryTemplateIndex);
            if (liveSlots > Budget.Available.MaxNodeSlots)
            {
                return KernelErrorCodes.QuotaExceeded;
            }

            Simulator = candidateSim;
            SimulatorReachedNormalForm = reachedNormalForm;
            LastNormalForm = null;
            Budget.LocalUsedNodeSlots = liveSlots;
        }

        CodeBundleHash = newCodeBundleHash;
        EntryTemplateIndex = newEntryTemplateIndex;
        Container = newContainer;
        Revision++;

        if (!preserveStateCheckpoint)
        {
            ContinuousBurstSteps = 0;
        }

        return KernelErrorCodes.None;
    }

    internal void InitializeSimulator(LaeradrContainer container, uint entryTemplateIndex)
    {
        var (sim, reachedNormalForm, liveSlots) = CreateSimulatorInstance(container, entryTemplateIndex);
        Simulator = sim;
        SimulatorReachedNormalForm = reachedNormalForm;
        LastNormalForm = null;
        Budget.LocalUsedNodeSlots = liveSlots;
    }

    private (ChipSimulator Sim, bool ReachedNormalForm, uint LiveSlots) CreateSimulatorInstance(
        LaeradrContainer container,
        uint entryTemplateIndex)
    {
        var simConfig = new SimulatorConfig(
            MeshWidth: 1,
            MeshHeight: 1,
            SlotsPerTile: (int)Math.Clamp(Budget.Total.MaxNodeSlots, 256u, 32768u),
            ValidateContainer: false,
            EnableSpilling: false);

        var sim = new ChipSimulator(container, simConfig);
        bool reachedNormalForm;
        if (container.Templates.Length > 0 && entryTemplateIndex < (uint)container.Templates.Length)
        {
            sim.LoadTemplate(entryTemplateIndex, tileId: 0);
            reachedNormalForm = false;
        }
        else
        {
            reachedNormalForm = true;
        }

        var liveSlots = (uint)sim.GetTile(0).LiveSlotCount;
        return (sim, reachedNormalForm, liveSlots);
    }
}

/// <summary>
/// Thread-safe hardware-resident RootCompartmentManager owning the rooted compartment tree, O(1) capability
/// and actor lifecycle management, strict hierarchical BudgetSlice conservation, Erlang/OTP supervision,
/// and live diagnostic ports (SPEC-HERMJOLLOS-MICROKERNEL-ABI Sections 2..4).
/// </summary>
public sealed class CompartmentManager
{
    public const ulong RootCompartmentId = 0;
    private const uint PreferredRootActorId = 2;

    private readonly Lock _gate = new();
    private readonly Dictionary<ulong, Compartment> _compartments = [];
    private readonly ActorDirectory _actors;
    private readonly ClockEdgeActor _clock;
    private readonly PeripheralBus? _peripheralBus;
    private readonly IContentStore _contentStore;
    private readonly IKernelFaultInjector _faultInjector;
    private readonly HierarchicalScheduler _scheduler;
    private readonly int _chipTileCount;

    private ulong _nextCompartmentId = 1;
    private uint _nextActorId = 70_000;

    public CompartmentManager(
        BudgetSlice rootBudget,
        IContentStore contentStore,
        ActorDirectory? actorDirectory = null,
        ClockEdgeActor? clockActor = null,
        PeripheralBus? peripheralBus = null,
        IKernelFaultInjector? faultInjector = null,
        int chipTileCount = 16,
        ulong epochStepLimit = HierarchicalScheduler.DefaultEpochStepLimit)
    {
        ArgumentNullException.ThrowIfNull(contentStore);

        _contentStore = contentStore;
        _peripheralBus = peripheralBus;
        _clock = clockActor ?? peripheralBus?.Clock ?? new ClockEdgeActor(actorId: 1, edgeTileId: 0);
        _actors = actorDirectory ?? peripheralBus?.Simulator?.Actors ?? new ActorDirectory();
        _faultInjector = faultInjector ?? NullKernelFaultInjector.Instance;
        _chipTileCount = Math.Clamp(chipTileCount, 1, 64);
        _scheduler = new HierarchicalScheduler(_chipTileCount, epochStepLimit);

        if (!_actors.TryGetActor(_clock.ActorId, out _))
        {
            _actors.RegisterEdgeActor(_clock, initialGeneration: 1);
        }

        // Register RootCompartmentManager at well-known actorId = 2 ONLY if no edge peripheral
        // already occupies actorId = 2 (avoids colliding with DeviceDirectoryEdgeActor.FirstPeripheralActorId).
        uint rootPrimaryActorId;
        if (_actors.TryGetActor(PreferredRootActorId, out var existing) && existing is not null && existing.IsEdgeActor)
        {
            rootPrimaryActorId = AllocateAndRegisterActorLocked(0);
        }
        else
        {
            rootPrimaryActorId = _actors.RegisterActor(actorId: PreferredRootActorId, hostTileId: 0, initialGeneration: 1).ActorId;
        }

        var rootControlActor = AllocateAndRegisterActorLocked(0);
        var rootLogActor = AllocateAndRegisterActorLocked(0);
        var rootInspectActor = AllocateAndRegisterActorLocked(0);
        var rootUpgradeActor = AllocateAndRegisterActorLocked(0);

        var emptyContainer = new LaeradrContainer(1, 0, [], [], [], null);
        var rootMask = rootBudget.ResolveEffectiveTileMask(_chipTileCount);

        var root = new Compartment(
            RootCompartmentId,
            RootCompartmentId,
            rootPrimaryActorId,
            rootControlActor,
            rootLogActor,
            rootInspectActor,
            rootUpgradeActor,
            ContentHash.Zero,
            0,
            emptyContainer,
            rootBudget,
            rootMask,
            homeTileId: 0,
            RestartPolicy.Escalate,
            new SupervisorConfig(),
            _clock.CurrentTicks,
            maxStepBurst: 0,
            label: "RootCompartmentManager",
            _actors,
            _contentStore,
            LogStream.DefaultRingCapacityBytes);

        RootControlCap = new CapabilityToken(rootControlActor, 1, CapPermissions.All, IsCapabilityTagged: true);
        _compartments[RootCompartmentId] = root;
    }

    public Compartment RootCompartment
    {
        get
        {
            lock (_gate)
            {
                return _compartments[RootCompartmentId];
            }
        }
    }

    public CapabilityToken RootControlCap { get; }

    public ActorDirectory Actors => _actors;

    public ClockEdgeActor Clock => _clock;

    public PeripheralBus? PeripheralBus => _peripheralBus;

    public IContentStore ContentStore => _contentStore;

    public HierarchicalScheduler Scheduler => _scheduler;

    public int LiveCompartmentCount
    {
        get
        {
            lock (_gate)
            {
                return _compartments.Count;
            }
        }
    }

    public bool TryGetCompartment(ulong compartmentId, [NotNullWhen(true)] out Compartment? compartment)
    {
        lock (_gate)
        {
            return _compartments.TryGetValue(compartmentId, out compartment);
        }
    }

    /// <summary>
    /// Cleans up root compartment actors when a Stage-2 verified boot rolls back.
    /// </summary>
    internal void ShutdownRootOnFailedBoot()
    {
        lock (_gate)
        {
            if (_compartments.TryGetValue(RootCompartmentId, out var root))
            {
                TerminateSingleNodeCleanupLocked(root);
                _compartments.Remove(RootCompartmentId);
            }
        }
    }

    /// <summary>
    /// Spawns an isolated child compartment (opcode 0x0100 SpawnCompartment) with strict POLA
    /// confinement and strict hierarchical BudgetSlice carve-out against parent's uncommitted headroom.
    /// </summary>
    public KernelResult<SpawnResult> SpawnCompartment(SpawnRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.Policy is < RestartPolicy.OneForOne or > RestartPolicy.TerminateSilent)
        {
            return KernelResult.Fail<SpawnResult>(ErrCodes.ContractViolation);
        }

        // Validate CodeBundle via ContentHash + LbcCodec + IsaValidator before locking/carving resources.
        var codeResult = CodeUpgradePort.LoadAndValidateCodeBundle(
            _contentStore,
            request.CodeBundleHash,
            request.EntryTemplateIndex);
        if (!codeResult.Succeeded)
        {
            return KernelResult.Fail<SpawnResult>(codeResult.ErrorCode);
        }

        lock (_gate)
        {
            if (!_compartments.TryGetValue(request.ParentCompartmentId, out var parent) || parent.State == CompartmentState.Terminated)
            {
                return KernelResult.Fail<SpawnResult>(KernelErrorCodes.CompartmentNotFound);
            }

            if (parent.State is CompartmentState.Frozen or CompartmentState.FrozenFault)
            {
                return KernelResult.Fail<SpawnResult>(KernelErrorCodes.CompartmentFrozen);
            }

            // Strict POLA confinement: non-root parents CANNOT conjure arbitrary raw OsCaps out of thin air;
            // they MUST transfer live capabilities from their own CapabilityTable via InitialCapHandles!
            if (request.ParentCompartmentId != RootCompartmentId && request.InitialCaps is { Count: > 0 })
            {
                return KernelResult.Fail<SpawnResult>(CapErrorCodes.PermissionDenied);
            }

            List<TransferredCapability>? transferredCaps = null;
            if (request.InitialCapHandles is { Count: > 0 } handles)
            {
                transferredCaps = new List<TransferredCapability>(handles.Count);
                for (var i = 0; i < handles.Count; i++)
                {
                    if (!parent.Capabilities.TryExportForTransfer(handles[i], out var transferred, out var xferErr) || transferred is null)
                    {
                        return KernelResult.Fail<SpawnResult>(xferErr);
                    }

                    transferredCaps.Add(transferred);
                }
            }

            // Validate budget monotonicity (priority & tile_mask) and strict parent uncommitted headroom
            // (Available - LocalUsed) so depth-D trees can never multiply memory, actors, or epoch steps!
            var budgetErr = BudgetSlice.ValidateCarveOut(
                parent.Budget.Total,
                parent.Budget.UncommittedAvailable,
                request.Budget,
                _chipTileCount,
                out var normalizedBudget);
            if (budgetErr != KernelErrorCodes.None)
            {
                return KernelResult.Fail<SpawnResult>(budgetErr);
            }

            if (normalizedBudget.MaxActors == 0)
            {
                return KernelResult.Fail<SpawnResult>(KernelErrorCodes.InvalidBudget);
            }

            // Enforce LogRingCapacityBytes <= normalizedBudget.MaxBufferBytes.
            int logCapBytes;
            if (request.LogRingCapacityBytes is int requestedLogBytes)
            {
                if (requestedLogBytes <= 0)
                {
                    return KernelResult.Fail<SpawnResult>(KernelErrorCodes.InvalidBudget);
                }

                if ((ulong)requestedLogBytes > normalizedBudget.MaxBufferBytes)
                {
                    return KernelResult.Fail<SpawnResult>(KernelErrorCodes.QuotaExceeded);
                }

                logCapBytes = requestedLogBytes;
            }
            else
            {
                logCapBytes = (int)Math.Min((ulong)LogStream.DefaultRingCapacityBytes, normalizedBudget.MaxBufferBytes);
            }

            // Carve child's budget strictly out of parent's available headroom (and clamp parent's epoch steps).
            parent.Budget.CarveOut(normalizedBudget);

            var id = _nextCompartmentId++;
            var homeTile = _scheduler.SelectHomeTile(normalizedBudget);
            var effectiveMask = normalizedBudget.ResolveEffectiveTileMask(_chipTileCount);

            var primaryActor = AllocateAndRegisterActorLocked(homeTile);
            var controlActor = AllocateAndRegisterActorLocked(homeTile);
            var logActor = AllocateAndRegisterActorLocked(homeTile);
            var inspectActor = AllocateAndRegisterActorLocked(homeTile);
            var upgradeActor = AllocateAndRegisterActorLocked(homeTile);

            var child = new Compartment(
                id,
                parent.Id,
                primaryActor,
                controlActor,
                logActor,
                inspectActor,
                upgradeActor,
                request.CodeBundleHash,
                request.EntryTemplateIndex,
                codeResult.Value!,
                normalizedBudget,
                effectiveMask,
                homeTile,
                request.Policy,
                request.SupervisorConfig ?? new SupervisorConfig(),
                _clock.CurrentTicks,
                request.MaxStepBurst,
                request.Label,
                _actors,
                _contentStore,
                logCapBytes);

            // Install transferred capabilities (preserving parent Membrane + CaveatSegment chains!).
            if (transferredCaps is not null)
            {
                for (var i = 0; i < transferredCaps.Count; i++)
                {
                    child.Capabilities.ImportTransferred(transferredCaps[i]);
                }
            }

            // Root-level bootstrap / system service initial capabilities (strictly forbidden for non-root parents above).
            if (request.ParentCompartmentId == RootCompartmentId && request.InitialCaps is not null)
            {
                for (var i = 0; i < request.InitialCaps.Count; i++)
                {
                    child.Capabilities.Insert(request.InitialCaps[i]);
                }
            }

            if (request.LoadIntoSimulator)
            {
                child.InitializeSimulator(codeResult.Value!, request.EntryTemplateIndex);
                if (child.Budget.LocalUsedNodeSlots > child.Budget.Available.MaxNodeSlots)
                {
                    TerminateSingleNodeCleanupLocked(child);
                    parent.Budget.Reclaim(normalizedBudget);
                    return KernelResult.Fail<SpawnResult>(KernelErrorCodes.QuotaExceeded);
                }
            }

            parent.MutableChildren.Add(id);
            _compartments[id] = child;

            if (child.HasRunnableWork)
            {
                _scheduler.EnqueueReady(child);
            }

            var controlCap = new CapabilityToken(controlActor, 1, CapPermissions.All, IsCapabilityTagged: true);
            var logCap = new CapabilityToken(logActor, 1, CapPermissions.Send | CapPermissions.Receive | CapPermissions.Read | CapPermissions.Attenuate, IsCapabilityTagged: true);
            var inspectCap = new CapabilityToken(inspectActor, 1, CapPermissions.Send | CapPermissions.Read | CapPermissions.Attenuate, IsCapabilityTagged: true);
            var upgradeCap = new CapabilityToken(upgradeActor, 1, CapPermissions.Send | CapPermissions.Admin | CapPermissions.Attenuate, IsCapabilityTagged: true);

            return KernelResult.Ok(new SpawnResult(
                id,
                child.Generation,
                controlCap,
                logCap,
                inspectCap,
                upgradeCap));
        }
    }

    /// <summary>
    /// Terminates a compartment and its entire subtree in O(subtree_size) (opcode 0x0101),
    /// bumping actor generations, revoking capabilities, reclaiming BufferCaps, and returning
    /// 100% of carved BudgetSlice back to the parent compartment.
    /// </summary>
    public KernelResult TerminateCompartment(CapabilityToken controlCap, ulong compartmentId, ushort reasonCode = 0)
    {
        if (compartmentId == RootCompartmentId)
        {
            return KernelResult.Fail(CapErrorCodes.PermissionDenied);
        }

        lock (_gate)
        {
            if (!_compartments.TryGetValue(compartmentId, out var target))
            {
                return KernelResult.Fail(KernelErrorCodes.CompartmentNotFound);
            }

            var authErr = ValidatePortCapabilityLocked(controlCap, target.ControlActorId, CapPermissions.Send | CapPermissions.Admin);
            if (authErr != CapErrorCodes.None)
            {
                return KernelResult.Fail(authErr);
            }

            TerminateSubtreeLocked(target, reasonCode);
            return KernelResult.Ok();
        }
    }

    /// <summary>
    /// Queries live telemetry for a compartment (opcode 0x0102 QueryCompartmentStats).
    /// </summary>
    public KernelResult<CompartmentStats> QueryCompartmentStats(CapabilityToken controlCap, ulong compartmentId)
    {
        lock (_gate)
        {
            if (!_compartments.TryGetValue(compartmentId, out var target))
            {
                return KernelResult.Fail<CompartmentStats>(KernelErrorCodes.CompartmentNotFound);
            }

            var authErr = ValidatePortCapabilityLocked(controlCap, target.ControlActorId, CapPermissions.Send | CapPermissions.Read);
            if (authErr != CapErrorCodes.None)
            {
                return KernelResult.Fail<CompartmentStats>(authErr);
            }

            var uptime = _clock.CurrentTicks >= target.CreatedAtTicks
                ? _clock.CurrentTicks - target.CreatedAtTicks
                : 0UL;

            return KernelResult.Ok(new CompartmentStats(
                target.Id,
                target.ParentId,
                target.Generation,
                target.State,
                target.CodeBundleHash,
                target.EntryTemplateIndex,
                target.Revision,
                target.TotalStepsExecuted,
                target.Budget.EpochStepsRemaining,
                target.Budget.LocalUsedNodeSlots,
                target.Budget.LocalUsedBufferBytes,
                target.ActorIds.Count,
                target.MailboxCount,
                target.CreatedAtTicks,
                uptime,
                target.Budget.Total,
                target.Budget.Available,
                target.Budget.Total.PriorityClass,
                target.EffectiveTileMask,
                target.RestartCount,
                target.Label));
        }
    }

    /// <summary>
    /// Adjusts a compartment's BudgetSlice within its parent's uncommitted headroom (opcode 0x0103),
    /// maintaining exact hierarchical conservation and monotonic priority/tile-mask invariants.
    /// </summary>
    public KernelResult AdjustBudget(CapabilityToken controlCap, ulong compartmentId, BudgetSlice newBudget)
    {
        if (compartmentId == RootCompartmentId)
        {
            return KernelResult.Fail(CapErrorCodes.PermissionDenied);
        }

        lock (_gate)
        {
            if (!_compartments.TryGetValue(compartmentId, out var target))
            {
                return KernelResult.Fail(KernelErrorCodes.CompartmentNotFound);
            }

            var authErr = ValidatePortCapabilityLocked(controlCap, target.ControlActorId, CapPermissions.Send | CapPermissions.Admin);
            if (authErr != CapErrorCodes.None)
            {
                return KernelResult.Fail(authErr);
            }

            if (target.State is CompartmentState.Frozen or CompartmentState.FrozenFault)
            {
                return KernelResult.Fail(KernelErrorCodes.CompartmentFrozen);
            }

            if (!_compartments.TryGetValue(target.ParentId, out var parent))
            {
                return KernelResult.Fail(KernelErrorCodes.CompartmentNotFound);
            }

            var validateErr = BudgetSlice.ValidateCarveOut(
                parent.Budget.Total,
                parent.Budget.Total,
                newBudget,
                _chipTileCount,
                out var normalized);
            if (validateErr != KernelErrorCodes.None)
            {
                return KernelResult.Fail(validateErr);
            }

            // Ensure existing children don't violate narrowed priority or tile mask.
            var newEffectiveMask = normalized.ResolveEffectiveTileMask(_chipTileCount);
            foreach (var childId in target.Children)
            {
                if (_compartments.TryGetValue(childId, out var child))
                {
                    if (child.Budget.Total.PriorityClass < normalized.PriorityClass
                        || (child.EffectiveTileMask & ~newEffectiveMask) != 0)
                    {
                        return KernelResult.Fail(KernelErrorCodes.InvalidBudget);
                    }
                }
            }

            var resizeErr = target.Budget.TryResize(normalized, parent.Budget);
            if (resizeErr != KernelErrorCodes.None)
            {
                return KernelResult.Fail(resizeErr);
            }

            target.EffectiveTileMask = newEffectiveMask;
            target.HomeTileId = _scheduler.SelectHomeTile(normalized);
            return KernelResult.Ok();
        }
    }

    /// <summary>
    /// Binds a supervisor capability and restart policy to a compartment (opcode 0x0104).
    /// </summary>
    public KernelResult BindSupervisor(
        CapabilityToken controlCap,
        ulong compartmentId,
        CapabilityToken supervisorCap,
        RestartPolicy policy,
        SupervisorConfig? config = null)
    {
        if (policy is < RestartPolicy.OneForOne or > RestartPolicy.TerminateSilent)
        {
            return KernelResult.Fail(ErrCodes.ContractViolation);
        }

        lock (_gate)
        {
            if (!_compartments.TryGetValue(compartmentId, out var target))
            {
                return KernelResult.Fail(KernelErrorCodes.CompartmentNotFound);
            }

            var authErr = ValidatePortCapabilityLocked(controlCap, target.ControlActorId, CapPermissions.Send | CapPermissions.Admin);
            if (authErr != CapErrorCodes.None)
            {
                return KernelResult.Fail(authErr);
            }

            if (!supervisorCap.IsCapabilityTagged || (supervisorCap.Permissions & CapPermissions.Send) == 0)
            {
                return KernelResult.Fail(CapErrorCodes.PermissionDenied);
            }

            target.BoundSupervisorCap = supervisorCap;
            target.RestartPolicy = policy;
            if (config is not null)
            {
                target.SupervisorConfig = config;
            }

            return KernelResult.Ok();
        }
    }

    /// <summary>
    /// Deterministically quiesces a running compartment (opcode 0x0105 FreezeCompartment).
    /// </summary>
    public KernelResult FreezeCompartment(CapabilityToken controlCap, ulong compartmentId)
    {
        lock (_gate)
        {
            if (!_compartments.TryGetValue(compartmentId, out var target))
            {
                return KernelResult.Fail(KernelErrorCodes.CompartmentNotFound);
            }

            var authErr = ValidatePortCapabilityLocked(controlCap, target.ControlActorId, CapPermissions.Send | CapPermissions.Admin);
            if (authErr != CapErrorCodes.None)
            {
                return KernelResult.Fail(authErr);
            }

            if (target.State == CompartmentState.Running)
            {
                target.State = CompartmentState.Frozen;
            }

            return KernelResult.Ok();
        }
    }

    /// <summary>
    /// Resumes a frozen or fault-frozen compartment (opcode 0x0106 ResumeCompartment).
    /// </summary>
    public KernelResult ResumeCompartment(CapabilityToken controlCap, ulong compartmentId)
    {
        lock (_gate)
        {
            if (!_compartments.TryGetValue(compartmentId, out var target))
            {
                return KernelResult.Fail(KernelErrorCodes.CompartmentNotFound);
            }

            var authErr = ValidatePortCapabilityLocked(controlCap, target.ControlActorId, CapPermissions.Send | CapPermissions.Admin);
            if (authErr != CapErrorCodes.None)
            {
                return KernelResult.Fail(authErr);
            }

            if (target.State is CompartmentState.Frozen or CompartmentState.FrozenFault)
            {
                target.State = CompartmentState.Running;
                target.ContinuousBurstSteps = 0;
                if (target.HasRunnableWork)
                {
                    _scheduler.EnqueueReady(target);
                }
            }

            return KernelResult.Ok();
        }
    }

    /// <summary>
    /// Performs a validated atomic live code upgrade (opcode 0x0107 UpgradeCode).
    /// </summary>
    public KernelResult<CodeUpgradeResult> UpgradeCode(
        CapabilityToken upgradeCap,
        ulong compartmentId,
        ContentHash newCodeBundleHash,
        uint entryTemplateIndex,
        bool preserveStateCheckpoint = true)
    {
        lock (_gate)
        {
            if (!_compartments.TryGetValue(compartmentId, out var target))
            {
                return KernelResult.Fail<CodeUpgradeResult>(KernelErrorCodes.CompartmentNotFound);
            }

            var authErr = ValidatePortCapabilityLocked(upgradeCap, target.UpgradeActorId, CapPermissions.Send | CapPermissions.Admin);
            if (authErr != CapErrorCodes.None)
            {
                return KernelResult.Fail<CodeUpgradeResult>(authErr);
            }

            var result = target.CodeUpgradePort.UpgradeCode(newCodeBundleHash, entryTemplateIndex, preserveStateCheckpoint);
            if (result.Succeeded && target.State == CompartmentState.Running && target.HasRunnableWork)
            {
                _scheduler.EnqueueReady(target);
            }

            return result;
        }
    }

    /// <summary>
    /// Rolls a compartment back 1 step in its content-addressed CodeBundle version history.
    /// </summary>
    public KernelResult<CodeUpgradeResult> RollbackCode(CapabilityToken upgradeCap, ulong compartmentId)
    {
        lock (_gate)
        {
            if (!_compartments.TryGetValue(compartmentId, out var target))
            {
                return KernelResult.Fail<CodeUpgradeResult>(KernelErrorCodes.CompartmentNotFound);
            }

            var authErr = ValidatePortCapabilityLocked(upgradeCap, target.UpgradeActorId, CapPermissions.Send | CapPermissions.Admin);
            if (authErr != CapErrorCodes.None)
            {
                return KernelResult.Fail<CodeUpgradeResult>(authErr);
            }

            var result = target.CodeUpgradePort.RollbackCode();
            if (result.Succeeded && target.State == CompartmentState.Running && target.HasRunnableWork)
            {
                _scheduler.EnqueueReady(target);
            }

            return result;
        }
    }

    /// <summary>
    /// Capability-checked access to a compartment's read-only InspectPort (zero secrets).
    /// </summary>
    public KernelResult<InspectPort> OpenInspectPort(CapabilityToken inspectCap, ulong compartmentId)
    {
        lock (_gate)
        {
            if (!_compartments.TryGetValue(compartmentId, out var target))
            {
                return KernelResult.Fail<InspectPort>(KernelErrorCodes.CompartmentNotFound);
            }

            var authErr = ValidatePortCapabilityLocked(inspectCap, target.InspectActorId, CapPermissions.Send | CapPermissions.Read);
            if (authErr != CapErrorCodes.None)
            {
                return KernelResult.Fail<InspectPort>(authErr);
            }

            return KernelResult.Ok(target.InspectPort);
        }
    }

    /// <summary>
    /// Capability-checked access to a compartment's credit-gated LogStream.
    /// </summary>
    public KernelResult<LogStream> OpenLogStream(CapabilityToken logCap, ulong compartmentId)
    {
        lock (_gate)
        {
            if (!_compartments.TryGetValue(compartmentId, out var target))
            {
                return KernelResult.Fail<LogStream>(KernelErrorCodes.CompartmentNotFound);
            }

            var authErr = ValidatePortCapabilityLocked(logCap, target.LogActorId, CapPermissions.Send | CapPermissions.Read);
            if (authErr != CapErrorCodes.None)
            {
                return KernelResult.Fail<LogStream>(authErr);
            }

            return KernelResult.Ok(target.LogStream);
        }
    }

    /// <summary>
    /// Enqueues a message into a compartment's bounded mailbox, failing with ERR(MailboxFull)
    /// when the compartment's max_mailbox_msgs quota would be exceeded.
    /// </summary>
    public KernelResult SendMessage(
        ulong targetCompartmentId,
        ulong senderCompartmentId,
        ulong opcode,
        ReadOnlyMemory<byte> payload)
    {
        lock (_gate)
        {
            if (!_compartments.TryGetValue(targetCompartmentId, out var target) || target.State == CompartmentState.Terminated)
            {
                return KernelResult.Fail(KernelErrorCodes.CompartmentNotFound);
            }

            if ((uint)target.Mailbox.Count >= target.Budget.Total.MaxMailboxMsgs)
            {
                return KernelResult.Fail(KernelErrorCodes.MailboxFull);
            }

            target.Mailbox.Enqueue(new CompartmentMessage(senderCompartmentId, opcode, payload, _clock.CurrentTicks));
            return KernelResult.Ok();
        }
    }

    public bool TryDequeueMessage(ulong compartmentId, out CompartmentMessage message)
    {
        lock (_gate)
        {
            if (_compartments.TryGetValue(compartmentId, out var comp) && comp.Mailbox.Count > 0)
            {
                message = comp.Mailbox.Dequeue();
                return true;
            }

            message = default;
            return false;
        }
    }

    /// <summary>
    /// Spawns an additional actor inside an existing compartment, enforcing its max_actors quota
    /// and strict chip tile bounds (eliminating shift-wrap for tile >= 64).
    /// </summary>
    public KernelResult<uint> SpawnActorInCompartment(ulong compartmentId, ushort? preferredTileId = null)
    {
        List<(SupervisorMailbox Mailbox, FaultReport Report)>? notifications = null;
        KernelResult<uint> result;

        lock (_gate)
        {
            if (!_compartments.TryGetValue(compartmentId, out var comp) || comp.State == CompartmentState.Terminated)
            {
                return KernelResult.Fail<uint>(KernelErrorCodes.CompartmentNotFound);
            }

            if (comp.State is CompartmentState.Frozen or CompartmentState.FrozenFault)
            {
                return KernelResult.Fail<uint>(KernelErrorCodes.CompartmentFrozen);
            }

            if (comp.Budget.LocalUsedActors >= comp.Budget.Available.MaxActors)
            {
                HandleCompartmentFaultLocked(comp, KernelErrorCodes.QuotaExceeded, "Exceeded compartment max_actors quota.", 0, out notifications);
                result = KernelResult.Fail<uint>(KernelErrorCodes.QuotaExceeded);
            }
            else
            {
                var tile = preferredTileId ?? comp.HomeTileId;
                if (tile >= _chipTileCount || (comp.EffectiveTileMask & (1UL << tile)) == 0)
                {
                    return KernelResult.Fail<uint>(KernelErrorCodes.InvalidBudget);
                }

                var actorId = AllocateAndRegisterActorLocked(tile);
                comp.MutableActorIds.Add(actorId);
                comp.Budget.LocalUsedActors++;
                result = KernelResult.Ok(actorId);
            }
        }

        DeliverFaultNotificationsOutsideLock(notifications);
        return result;
    }

    /// <summary>
    /// Allocates a 64-byte-aligned DMA BufferCap inside a compartment's max_buffer_bytes quota
    /// (backed by PeripheralBus.Buffers when attached).
    /// </summary>
    public KernelResult<BufferCap> AllocateBuffer(ulong compartmentId, ulong requestedBytes, CapPermissions permissions)
    {
        List<(SupervisorMailbox Mailbox, FaultReport Report)>? notifications = null;
        KernelResult<BufferCap> result;

        lock (_gate)
        {
            if (!_compartments.TryGetValue(compartmentId, out var comp) || comp.State == CompartmentState.Terminated)
            {
                return KernelResult.Fail<BufferCap>(KernelErrorCodes.CompartmentNotFound);
            }

            if (comp.State is CompartmentState.Frozen or CompartmentState.FrozenFault)
            {
                return KernelResult.Fail<BufferCap>(KernelErrorCodes.CompartmentFrozen);
            }

            var aligned = BufferCapTable.AlignUp64(requestedBytes);
            if (aligned == 0)
            {
                return KernelResult.Fail<BufferCap>(KernelErrorCodes.InvalidBudget);
            }

            if (_faultInjector.InjectQuotaExhaustion(compartmentId, comp.TotalStepsExecuted)
                || aligned > comp.Budget.Available.MaxBufferBytes
                || comp.Budget.LocalUsedBufferBytes > comp.Budget.Available.MaxBufferBytes - aligned)
            {
                HandleCompartmentFaultLocked(comp, KernelErrorCodes.QuotaExceeded, "Exceeded compartment max_buffer_bytes quota.", 0, out notifications);
                result = KernelResult.Fail<BufferCap>(KernelErrorCodes.QuotaExceeded);
            }
            else
            {
                BufferCap cap;
                if (_peripheralBus is not null)
                {
                    if (!_peripheralBus.Buffers.TryAllocate(
                        comp.PrimaryActorId,
                        aligned,
                        permissions,
                        comp.Budget.Available.MaxBufferBytes,
                        out cap,
                        out _))
                    {
                        HandleCompartmentFaultLocked(comp, KernelErrorCodes.QuotaExceeded, "Hardware BufferCap allocation failed.", 0, out notifications);
                        result = KernelResult.Fail<BufferCap>(KernelErrorCodes.QuotaExceeded);
                    }
                    else
                    {
                        comp.OwnedBuffers.Add(cap);
                        comp.Budget.LocalUsedBufferBytes = checked(comp.Budget.LocalUsedBufferBytes + aligned);
                        result = KernelResult.Ok(cap);
                    }
                }
                else
                {
                    cap = new BufferCap((uint)(comp.OwnedBuffers.Count + 1), 1, aligned, BufferCap.RequiredAlignment, permissions, comp.PrimaryActorId);
                    comp.OwnedBuffers.Add(cap);
                    comp.Budget.LocalUsedBufferBytes = checked(comp.Budget.LocalUsedBufferBytes + aligned);
                    result = KernelResult.Ok(cap);
                }
            }
        }

        DeliverFaultNotificationsOutsideLock(notifications);
        return result;
    }

    /// <summary>
    /// Triggers a deterministic fault on a compartment and runs its Erlang/OTP RestartPolicy
    /// (OneForOne, Escalate, FreezeForDebug, TerminateSilent). Never destroys RootCompartment (0).
    /// </summary>
    public KernelResult<FaultReport> TriggerFault(
        ulong compartmentId,
        ushort faultCode,
        string diagnostic,
        uint nodeSlotIndex = 0)
    {
        ArgumentNullException.ThrowIfNull(diagnostic);

        if (compartmentId == RootCompartmentId)
        {
            return KernelResult.Fail<FaultReport>(CapErrorCodes.PermissionDenied);
        }

        FaultReport report;
        List<(SupervisorMailbox Mailbox, FaultReport Report)>? notifications;
        lock (_gate)
        {
            if (!_compartments.TryGetValue(compartmentId, out var comp) || comp.State == CompartmentState.Terminated)
            {
                return KernelResult.Fail<FaultReport>(KernelErrorCodes.CompartmentNotFound);
            }

            report = HandleCompartmentFaultLocked(comp, faultCode, diagnostic, nodeSlotIndex, out notifications);
        }

        DeliverFaultNotificationsOutsideLock(notifications);
        return KernelResult.Ok(report);
    }

    /// <summary>
    /// Advances the hierarchical scheduler by one full deterministic epoch across all chip tiles.
    /// </summary>
    public EpochExecutionSummary RunSchedulingEpoch(ulong? maxTotalStepsOverride = null) =>
        _scheduler.RunEpoch(this, maxTotalStepsOverride);

    /// <summary>
    /// Universal capability-checked ABI command dispatcher for opcodes 0x0100..0x0107
    /// (SPEC-HERMJOLLOS-MICROKERNEL-ABI Section 2.2).
    /// </summary>
    public KernelResult<object?> DispatchAbiCommand(
        CapabilityToken callerCap,
        ulong opcode,
        ulong targetCompartmentId,
        object? payload = null)
    {
        switch (opcode)
        {
            case CompartmentManagerCommandIds.SpawnCompartment:
                {
                    if (payload is not SpawnRequest spawnReq)
                    {
                        return KernelResult.Fail<object?>(ErrCodes.ContractViolation);
                    }

                    if (targetCompartmentId != spawnReq.ParentCompartmentId)
                    {
                        return KernelResult.Fail<object?>(CapErrorCodes.ScopeViolation);
                    }

                    ushort spawnAuth;
                    lock (_gate)
                    {
                        if (!_compartments.TryGetValue(spawnReq.ParentCompartmentId, out var parent))
                        {
                            return KernelResult.Fail<object?>(KernelErrorCodes.CompartmentNotFound);
                        }

                        spawnAuth = ValidatePortCapabilityLocked(callerCap, parent.ControlActorId, CapPermissions.Send | CapPermissions.Write);
                    }

                    if (spawnAuth != CapErrorCodes.None)
                    {
                        return KernelResult.Fail<object?>(spawnAuth);
                    }

                    var res = SpawnCompartment(spawnReq);
                    return res.Succeeded
                        ? KernelResult.Ok<object?>(res.Value)
                        : KernelResult.Fail<object?>(res.ErrorCode);
                }

            case CompartmentManagerCommandIds.TerminateCompartment:
                {
                    var reason = payload is ushort r ? r : (ushort)0;
                    var res = TerminateCompartment(callerCap, targetCompartmentId, reason);
                    return res.Succeeded
                        ? KernelResult.Ok<object?>(null)
                        : KernelResult.Fail<object?>(res.ErrorCode);
                }

            case CompartmentManagerCommandIds.QueryCompartmentStats:
                {
                    var res = QueryCompartmentStats(callerCap, targetCompartmentId);
                    return res.Succeeded
                        ? KernelResult.Ok<object?>(res.Value)
                        : KernelResult.Fail<object?>(res.ErrorCode);
                }

            case CompartmentManagerCommandIds.AdjustBudget:
                {
                    if (payload is not BudgetSlice newBudget)
                    {
                        return KernelResult.Fail<object?>(ErrCodes.ContractViolation);
                    }

                    var res = AdjustBudget(callerCap, targetCompartmentId, newBudget);
                    return res.Succeeded
                        ? KernelResult.Ok<object?>(null)
                        : KernelResult.Fail<object?>(res.ErrorCode);
                }

            case CompartmentManagerCommandIds.BindSupervisor:
                {
                    if (payload is not (CapabilityToken supCap, RestartPolicy policy))
                    {
                        return KernelResult.Fail<object?>(ErrCodes.ContractViolation);
                    }

                    var res = BindSupervisor(callerCap, targetCompartmentId, supCap, policy);
                    return res.Succeeded
                        ? KernelResult.Ok<object?>(null)
                        : KernelResult.Fail<object?>(res.ErrorCode);
                }

            case CompartmentManagerCommandIds.FreezeCompartment:
                {
                    var res = FreezeCompartment(callerCap, targetCompartmentId);
                    return res.Succeeded
                        ? KernelResult.Ok<object?>(null)
                        : KernelResult.Fail<object?>(res.ErrorCode);
                }

            case CompartmentManagerCommandIds.ResumeCompartment:
                {
                    var res = ResumeCompartment(callerCap, targetCompartmentId);
                    return res.Succeeded
                        ? KernelResult.Ok<object?>(null)
                        : KernelResult.Fail<object?>(res.ErrorCode);
                }

            case CompartmentManagerCommandIds.UpgradeCode:
                {
                    if (payload is not (ContentHash newHash, uint entryIdx, bool preserve))
                    {
                        return KernelResult.Fail<object?>(ErrCodes.ContractViolation);
                    }

                    var res = UpgradeCode(callerCap, targetCompartmentId, newHash, entryIdx, preserve);
                    return res.Succeeded
                        ? KernelResult.Ok<object?>(res.Value)
                        : KernelResult.Fail<object?>(res.ErrorCode);
                }

            default:
                return KernelResult.Fail<object?>(ErrCodes.ContractViolation);
        }
    }

    internal QuantumExecutionOutcome ExecuteCompartmentQuantum(Compartment comp, ulong maxSteps, ushort tileId)
    {
        ulong executed = 0;

        while (executed < maxSteps && comp.State == CompartmentState.Running)
        {
            if (_faultInjector.InjectQuotaExhaustion(comp.Id, comp.TotalStepsExecuted))
            {
                TriggerFaultInternal(comp, KernelErrorCodes.QuotaExceeded, "Injected deterministic quota exhaustion.");
                return new QuantumExecutionOutcome(executed, Completed: false, Faulted: true, KernelErrorCodes.QuotaExceeded);
            }

            if (_faultInjector.InjectCompartmentTrap(comp.Id, comp.TotalStepsExecuted, out var trapCode, out var trapDiag))
            {
                TriggerFaultInternal(comp, trapCode, trapDiag);
                return new QuantumExecutionOutcome(executed, Completed: false, Faulted: true, trapCode);
            }

            if (comp.MaxStepBurst > 0 && comp.ContinuousBurstSteps >= comp.MaxStepBurst)
            {
                TriggerFaultInternal(comp, KernelErrorCodes.QuotaExceeded, "Exceeded MaxStepBurst watchdog.");
                return new QuantumExecutionOutcome(executed, Completed: false, Faulted: true, KernelErrorCodes.QuotaExceeded);
            }

            if (comp.Simulator is not null && !comp.SimulatorReachedNormalForm)
            {
                var stepped = comp.Simulator.StepCycle(out _);
                var liveSlots = (uint)comp.Simulator.GetTile(0).LiveSlotCount;
                comp.Budget.LocalUsedNodeSlots = liveSlots;

                if (liveSlots > comp.Budget.Available.MaxNodeSlots)
                {
                    TriggerFaultInternal(comp, KernelErrorCodes.QuotaExceeded, "Exceeded max_node_slots quota during reduction.");
                    return new QuantumExecutionOutcome(executed, Completed: false, Faulted: true, KernelErrorCodes.QuotaExceeded);
                }

                executed++;
                comp.TotalStepsExecuted++;
                comp.ContinuousBurstSteps++;
                comp.Budget.EpochStepsRemaining--;
                comp.OnScheduledStep?.Invoke(comp, tileId, comp.TotalStepsExecuted);

                if (!stepped)
                {
                    comp.SimulatorReachedNormalForm = true;
                    var returnRootIdx = comp.EntryTemplateIndex < (uint)comp.Container.Templates.Length
                        && comp.Container.Templates[(int)comp.EntryTemplateIndex].RootPortCount >= 2
                        ? 1u
                        : 0u;
                    comp.LastNormalForm = comp.Simulator.ReadRootValue(returnRootIdx, 0);
                    return new QuantumExecutionOutcome(executed, Completed: !comp.HasRunnableWork, Faulted: false, KernelErrorCodes.None);
                }
            }
            else if (comp.SimulateInfiniteLoop)
            {
                executed++;
                comp.TotalStepsExecuted++;
                comp.ContinuousBurstSteps++;
                comp.Budget.EpochStepsRemaining--;
                comp.OnScheduledStep?.Invoke(comp, tileId, comp.TotalStepsExecuted);
            }
            else if (comp.SyntheticPendingSteps > 0)
            {
                comp.SyntheticPendingSteps--;
                executed++;
                comp.TotalStepsExecuted++;
                comp.ContinuousBurstSteps++;
                comp.Budget.EpochStepsRemaining--;
                comp.OnScheduledStep?.Invoke(comp, tileId, comp.TotalStepsExecuted);

                if (comp.SyntheticPendingSteps == 0)
                {
                    return new QuantumExecutionOutcome(executed, Completed: !comp.HasRunnableWork, Faulted: false, KernelErrorCodes.None);
                }
            }
            else
            {
                return new QuantumExecutionOutcome(executed, Completed: true, Faulted: false, KernelErrorCodes.None);
            }
        }

        return new QuantumExecutionOutcome(executed, Completed: !comp.HasRunnableWork, Faulted: false, KernelErrorCodes.None);
    }

    private void TriggerFaultInternal(Compartment comp, ushort faultCode, string diagnostic)
    {
        List<(SupervisorMailbox Mailbox, FaultReport Report)>? notifications;
        lock (_gate)
        {
            HandleCompartmentFaultLocked(comp, faultCode, diagnostic, 0, out notifications);
        }

        DeliverFaultNotificationsOutsideLock(notifications);
    }

    private FaultReport HandleCompartmentFaultLocked(
        Compartment comp,
        ushort faultCode,
        string diagnostic,
        uint nodeSlotIndex,
        out List<(SupervisorMailbox Mailbox, FaultReport Report)> notifications)
    {
        notifications = new List<(SupervisorMailbox, FaultReport)>(3);
        var report = new FaultReport(
            comp.Id,
            comp.PrimaryActorId,
            faultCode,
            _clock.CurrentTicks,
            comp.CodeBundleHash,
            comp.EntryTemplateIndex,
            nodeSlotIndex,
            comp.RestartCount,
            diagnostic);

        notifications.Add((comp.Supervisor, report));
        _compartments.TryGetValue(comp.ParentId, out var parent);

        if (comp.Id == RootCompartmentId)
        {
            return report;
        }

        switch (comp.RestartPolicy)
        {
            case RestartPolicy.OneForOne:
                if (parent is not null && !parent.Supervisor.TryRecordRestart(comp.Id, _clock.CurrentTicks, comp.SupervisorConfig))
                {
                    var escalated = report with
                    {
                        FaultCode = KernelErrorCodes.RestartLimitExceeded,
                        Diagnostic = $"Restart limit ({comp.SupervisorConfig.MaxRestartsPerWindow}) exceeded within window.",
                    };
                    notifications.Add((comp.Supervisor, escalated));
                    notifications.Add((parent.Supervisor, escalated));
                    TerminateSubtreeLocked(comp, KernelErrorCodes.RestartLimitExceeded);
                    return escalated;
                }

                // Reclaim leaked buffers, terminate secondary actors, bump primary generation, reload CodeBundle cleanly.
                ReclaimCompartmentBuffersLocked(comp);
                for (var i = 1; i < comp.MutableActorIds.Count; i++)
                {
                    _actors.TerminateActor(comp.MutableActorIds[i]);
                }

                if (comp.MutableActorIds.Count > 1)
                {
                    comp.MutableActorIds.RemoveRange(1, comp.MutableActorIds.Count - 1);
                }

                comp.Budget.LocalUsedActors = 1;
                comp.Generation++;
                comp.RestartCount++;
                comp.ContinuousBurstSteps = 0;
                _actors.RevokeActorCapabilities(comp.PrimaryActorId);

                if (comp.Simulator is not null)
                {
                    comp.InitializeSimulator(comp.Container, comp.EntryTemplateIndex);
                }

                comp.State = CompartmentState.Running;
                comp.Budget.EpochStepsRemaining = comp.Budget.Available.StepsPerEpoch;
                return report;

            case RestartPolicy.Escalate:
                if (parent is not null)
                {
                    notifications.Add((parent.Supervisor, report));
                }

                TerminateSubtreeLocked(comp, faultCode);
                return report;

            case RestartPolicy.FreezeForDebug:
                comp.State = CompartmentState.FrozenFault;
                if (parent is not null)
                {
                    notifications.Add((parent.Supervisor, report));
                }

                return report;

            case RestartPolicy.TerminateSilent:
                TerminateSubtreeLocked(comp, faultCode);
                return report;

            default:
                TerminateSubtreeLocked(comp, faultCode);
                return report;
        }
    }

    private static void DeliverFaultNotificationsOutsideLock(List<(SupervisorMailbox Mailbox, FaultReport Report)>? notifications)
    {
        if (notifications is null)
        {
            return;
        }

        for (var i = 0; i < notifications.Count; i++)
        {
            var (mailbox, report) = notifications[i];
            mailbox.Deliver(report);
        }
    }

    private void TerminateSubtreeLocked(Compartment rootOfSubtree, ushort reasonCode)
    {
        _ = reasonCode;
        var parentId = rootOfSubtree.ParentId;
        var rootCarvedBudget = rootOfSubtree.Budget.Total;

        // O(subtree_size) iterative DFS traversal — never scans unrelated compartments!
        var stack = new Stack<Compartment>();
        stack.Push(rootOfSubtree);

        while (stack.Count > 0)
        {
            var current = stack.Pop();
            foreach (var childId in current.Children)
            {
                if (_compartments.TryGetValue(childId, out var child))
                {
                    stack.Push(child);
                }
            }

            current.MutableChildren.Clear();
            TerminateSingleNodeCleanupLocked(current);
            _compartments.Remove(current.Id);
        }

        // Return 100% of the terminated subtree's carved budget immediately to parent in O(1).
        if (_compartments.TryGetValue(parentId, out var parent))
        {
            parent.MutableChildren.Remove(rootOfSubtree.Id);
            parent.Supervisor.ClearChildHistory(rootOfSubtree.Id);
            parent.Budget.Reclaim(rootCarvedBudget);
        }
    }

    private void TerminateSingleNodeCleanupLocked(Compartment comp)
    {
        comp.State = CompartmentState.Terminated;
        comp.Generation++;
        comp.Capabilities.RevokeAll();
        comp.Mailbox.Clear();

        ReclaimCompartmentBuffersLocked(comp);

        for (var i = 0; i < comp.MutableActorIds.Count; i++)
        {
            _actors.TerminateActor(comp.MutableActorIds[i]);
        }

        _actors.TerminateActor(comp.ControlActorId);
        _actors.TerminateActor(comp.LogActorId);
        _actors.TerminateActor(comp.InspectActorId);
        _actors.TerminateActor(comp.UpgradeActorId);
    }

    private void ReclaimCompartmentBuffersLocked(Compartment comp)
    {
        if (_peripheralBus is not null && comp.OwnedBuffers.Count > 0)
        {
            _peripheralBus.Buffers.ReclaimAllForDevice(comp.PrimaryActorId);
        }

        comp.OwnedBuffers.Clear();
        comp.Budget.LocalUsedBufferBytes = 0;
    }

    private ushort ValidatePortCapabilityLocked(CapabilityToken cap, uint expectedActorId, CapPermissions requiredPerms)
    {
        if (!cap.IsCapabilityTagged)
        {
            return CapErrorCodes.Revoked;
        }

        if (cap.TargetActorId != expectedActorId)
        {
            return CapErrorCodes.ScopeViolation;
        }

        if (!_actors.IsCapabilityValid(cap.TargetActorId, cap.Generation))
        {
            return CapErrorCodes.Revoked;
        }

        if (!cap.HasPermissions(requiredPerms))
        {
            return CapErrorCodes.PermissionDenied;
        }

        return CapErrorCodes.None;
    }

    private uint AllocateAndRegisterActorLocked(ushort hostTileId)
    {
        var actorId = _nextActorId++;
        _actors.RegisterActor(actorId, hostTileId, initialGeneration: 1);
        return actorId;
    }
}
