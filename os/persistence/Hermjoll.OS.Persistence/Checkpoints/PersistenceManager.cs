using System.Collections.Immutable;
using System.Security.Cryptography;
using Hermjoll.Network.CacheEngine.Cache;
using Hermjoll.Network.CacheEngine.Store;
using Hermjoll.Network.CacheEngine.Transport;
using Hermjoll.OS.Microkernel.Capabilities;
using Hermjoll.OS.Microkernel.Isolation;
using Hermjoll.OS.Persistence.ChipMem;
using Hermjoll.OS.Persistence.DiskNet;
using Laeradr.Isa.Codec;
using Laeradr.Isa.Model;
using Laeradr.Isa.Validator;
using Laeradr.Peripherals.Bus;
using Laeradr.Simulator;
using Laeradr.Simulator.Memory;
using Laeradr.Simulator.Observability;
using Laeradr.Simulator.Tile;

namespace Hermjoll.OS.Persistence.Checkpoints;

/// <summary>
/// Registration parameters binding a compartment to <see cref="PersistenceManager"/>.
/// </summary>
public sealed record PersistentCompartmentConfig(
    ulong CompartmentId,
    ContentHash CodeBundleHash,
    uint MaxNodeSlots,
    CapabilityToken ControlCap = default,
    ChipSimulator? Simulator = null,
    ushort DefaultTileId = 0,
    ulong? StorageQuotaBytes = null,
    ReadOnlyMemory<byte> StorageKey = default,
    SigningKeyPair? Signer = null,
    uint? NamespaceTag = null,
    bool EncryptRegions = true);

/// <summary>
/// Result returned by TriggerCheckpoint (0x0300) and RestoreCheckpoint (0x0303).
/// </summary>
public sealed record CheckpointCommitResult(
    ulong CompartmentId,
    ContentHash CheckpointHash,
    ContentHash SignedRootHash,
    ulong CheckpointSeq,
    uint RegionCount,
    uint DirtyRegionCount,
    ulong DeltaLogAnchorSeq,
    CheckpointSnapshot Snapshot);

/// <summary>
/// Result returned by CreateWorkspaceBarrier (0x0301).
/// </summary>
public sealed record WorkspaceBarrierResult(
    ulong WorkspaceId,
    ContentHash WorkspaceSnapshotHash,
    ContentHash WorkspaceSignedRootHash,
    ulong BarrierClockTicks,
    ImmutableArray<WorkspaceBarrierMember> Members,
    ImmutableArray<InFlightMessageRecord> InFlightMessages,
    bool AreMessagesEncrypted = false);

/// <summary>
/// Summary entry returned by ListCheckpointHistory (0x0302).
/// </summary>
public sealed record CheckpointHistoryEntry(
    ContentHash CheckpointHash,
    ulong CheckpointSeq,
    ulong ClockTicks,
    ContentHash PrevCheckpointHash,
    uint RegionCount,
    uint DirtyRegionCount,
    bool IsCausalBarrier,
    bool IsEncryptedReadCap);

/// <summary>
/// Per-tier telemetry returned by QueryTierStats (0x0305).
/// </summary>
public sealed record TierStatsSnapshot(
    ChipMemStats ChipAndRam,
    DiskNetStats DiskAndNetwork,
    double T0HitRate,
    double T1HitRate,
    long DeltaJournalBytes,
    int ReclaimableObjectEstimate);

/// <summary>
/// Summary returned by RunGarbageCollect (0x0306).
/// </summary>
public sealed record PersistenceGcSummary(
    int MarkedReachableCount,
    int UnmarkedEvictableCount,
    int ReclaimedObjectCount,
    long ReclaimedBytes,
    int ActivePinCount,
    int ExpiredLeaseCount);

/// <summary>
/// Outcome of re-binding one persisted capability during deterministic power-loss recovery.
/// </summary>
public sealed record RecoveredCapabilityBinding(
    PersistedCapabilityKind Kind,
    OsResourceKind ResourceKind,
    string DisplayLabel,
    bool Rebound,
    ushort ErrorCode,
    uint? CapabilityHandle = null,
    OsCap? ReboundCap = null);

/// <summary>
/// Complete deterministic result of <see cref="PersistenceManager.RecoverAfterPowerLossAsync"/>.
/// </summary>
public sealed record PowerLossRecoveryResult(
    ulong CompartmentId,
    ContentHash RecoveredCheckpointHash,
    ContentHash RecoveredSignedRootHash,
    CheckpointSnapshot Snapshot,
    int RestoredHotChipRegionCount,
    int DemandPagedColdRegionCount,
    ImmutableArray<DeltaJournalRecord> ReplayedDeltaRecords,
    ReplayLog ReplayLog,
    ReplayPlayer ReplayPlayer,
    int TornDeltaTailBytesTruncated,
    ImmutableArray<RecoveredCapabilityBinding> CapabilityBindings);

/// <summary>
/// Structured request envelope for capability-checked <see cref="PersistenceManager.DispatchAbiCommandAsync"/>
/// (opcodes 0x0300..0x0306 per SPEC-HERMJOLLOS-ORTHOGONAL-PERSISTENCE Section 4).
/// </summary>
public sealed record PersistenceAbiRequest(
    ulong CommandOpcode,
    ulong CompartmentId = 0,
    ulong WorkspaceId = 0,
    IReadOnlyList<ulong>? WorkspaceCompartmentIds = null,
    IReadOnlyList<InFlightMessageRecord>? InFlightMessages = null,
    ContentHash TargetCheckpointHash = default,
    int HistoryLimit = 64,
    ContentHash? HistoryCursor = null,
    byte RegionId = 0,
    PinClass PinClass = PinClass.WarmRam,
    int TargetReplicationFactor = 1,
    bool ReplicateToT3 = false,
    IReadOnlyList<FlipSession>? ReplicationPeers = null,
    bool RemoveUnmarkedImmediately = true);

/// <summary>
/// Structured response returned by capability-checked <see cref="PersistenceManager.DispatchAbiCommandAsync"/>.
/// </summary>
public sealed record PersistenceAbiResponse(
    ulong CommandOpcode,
    CheckpointCommitResult? Checkpoint = null,
    WorkspaceBarrierResult? WorkspaceBarrier = null,
    IReadOnlyList<CheckpointHistoryEntry>? History = null,
    TierStatsSnapshot? TierStats = null,
    PersistenceGcSummary? GcSummary = null);

/// <summary>
/// HermjollOS orthogonal persistence coordinator implementing the full capability-gated PersistenceManager
/// actor ABI (0x0300..0x0306), O(dirty_regions) two-phase copy-on-write checkpoints, encrypted cross-compartment
/// causal workspace barriers, non-destructive time-travel Undo, fork preservation &amp; verified merge,
/// and deterministic power-loss recovery with (MergeChoice, IoReply) delta replay and safe OsCap re-binding.
/// </summary>
public sealed class PersistenceManager
{
    private const int MaxLinksPerStructNode = 1900;

    private sealed class MintedCapRecord
    {
        public required ulong CapId { get; init; }

        public required PersistenceCapScope Scope { get; init; }

        public required ulong ScopeId { get; init; }

        public required uint Generation { get; set; }

        public required CapPermissions Permissions { get; init; }

        public bool Revoked { get; set; }
    }

    private sealed class ManagedCompartment
    {
        public required ulong CompartmentId { get; init; }

        public required ContentHash CodeBundleHash { get; set; }

        public required CapabilityToken ControlCap { get; set; }

        public required byte[] StorageKey { get; init; }

        public required SigningKeyPair Signer { get; init; }

        public required uint NamespaceTag { get; init; }

        public required bool EncryptRegions { get; init; }

        public ulong CheckpointSeq { get; set; }

        public ContentHash LatestCheckpointHash { get; set; }

        public ContentHash LatestSignedRootHash { get; set; }

        public Dictionary<byte, PersistedRegionRecord> CommittedRegions { get; } = [];

        public List<PersistedCapabilityRecord> PersistedCapabilities { get; } = [];

        public Queue<(ContentHash CheckpointHash, ContentHash SignedRootHash)> RetainedCheckpoints { get; } = new();

        public HashSet<ContentHash> ExplicitUndoPins { get; } = [];
    }

    private readonly Lock _gate = new();
    private readonly ChipMemPager _pager;
    private readonly TieredRegionStore _store;
    private readonly DeltaJournal _deltaJournal;
    private readonly SigningKeyPair _defaultSigner;
    private readonly CompartmentManager? _compartmentManager;
    private readonly Func<ulong> _clockProvider;
    private readonly int _retainLatestCheckpoints;
    private readonly Dictionary<ulong, ManagedCompartment> _compartments = [];
    private readonly Dictionary<ulong, byte[]> _workspaceKeys = [];
    private readonly Dictionary<ulong, MintedCapRecord> _capabilities = [];
    private ulong _nextCapId = 1;
    private ulong _syntheticClockTicks;

    public PersistenceManager(
        ChipMemPager pager,
        TieredRegionStore store,
        DeltaJournal deltaJournal,
        SigningKeyPair? defaultSigner = null,
        CompartmentManager? compartmentManager = null,
        Func<ulong>? clockProvider = null,
        int retainLatestCheckpoints = 8)
    {
        ArgumentNullException.ThrowIfNull(pager);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(deltaJournal);
        ArgumentOutOfRangeException.ThrowIfLessThan(retainLatestCheckpoints, 1);

        _pager = pager;
        _store = store;
        _deltaJournal = deltaJournal;
        _defaultSigner = defaultSigner ?? SigningKeyPair.Generate(SigAlg.Ed25519);
        _compartmentManager = compartmentManager;
        _clockProvider = clockProvider ?? (() =>
            compartmentManager?.Clock.CurrentTicks ?? Interlocked.Increment(ref _syntheticClockTicks));
        _retainLatestCheckpoints = retainLatestCheckpoints;
    }

    public ChipMemPager Pager => _pager;

    public TieredRegionStore Store => _store;

    public DeltaJournal DeltaJournal => _deltaJournal;

    public SigningKeyPair DefaultSigner => _defaultSigner;

    public CompartmentManager? CompartmentManager => _compartmentManager;

    /// <summary>
    /// Mints a revocable, attenuatable per-compartment persistence capability (persist_cap).
    /// </summary>
    public PersistenceCapability MintCompartmentCapability(
        ulong compartmentId,
        CapPermissions permissions = CapPermissions.Read | CapPermissions.Write | CapPermissions.Admin | CapPermissions.Attenuate) =>
        MintCapabilityInternal(PersistenceCapScope.Compartment, compartmentId, permissions);

    /// <summary>
    /// Mints a revocable, attenuatable workspace persistence capability (workspace_persist_cap).
    /// </summary>
    public PersistenceCapability MintWorkspaceCapability(
        ulong workspaceId,
        CapPermissions permissions = CapPermissions.Read | CapPermissions.Write | CapPermissions.Attenuate) =>
        MintCapabilityInternal(PersistenceCapScope.Workspace, workspaceId, permissions);

    /// <summary>
    /// Mints a revocable, attenuatable global persistence admin capability (persist_admin_cap).
    /// </summary>
    public PersistenceCapability MintAdminCapability(
        CapPermissions permissions = CapPermissions.Read | CapPermissions.Write | CapPermissions.Admin | CapPermissions.Attenuate) =>
        MintCapabilityInternal(PersistenceCapScope.Admin, 0, permissions);

    /// <summary>
    /// Monotonically attenuates an existing live persistence capability (enforcing Attenuate permission).
    /// </summary>
    public PersistenceResult<PersistenceCapability> AttenuateCapability(
        PersistenceCapability source,
        CapPermissions allowedMask)
    {
        lock (_gate)
        {
            if (!_capabilities.TryGetValue(source.CapId, out var rec)
                || rec.Revoked
                || rec.Generation != source.Generation
                || rec.Scope != source.Scope
                || rec.ScopeId != source.ScopeId)
            {
                return PersistenceResult.Fail<PersistenceCapability>(CapErrorCodes.Revoked);
            }

            if ((rec.Permissions & CapPermissions.Attenuate) == 0)
            {
                return PersistenceResult.Fail<PersistenceCapability>(CapErrorCodes.NonDelegatable);
            }

            var narrowed = rec.Permissions & allowedMask;
            var childId = _nextCapId++;
            var child = new MintedCapRecord
            {
                CapId = childId,
                Scope = rec.Scope,
                ScopeId = rec.ScopeId,
                Generation = 1,
                Permissions = narrowed,
            };
            _capabilities[childId] = child;
            return PersistenceResult.Ok(new PersistenceCapability(childId, child.Scope, child.ScopeId, child.Generation, child.Permissions));
        }
    }

    /// <summary>
    /// Revokes a minted persistence capability in O(1).
    /// </summary>
    public bool RevokeCapability(ulong capId)
    {
        lock (_gate)
        {
            if (!_capabilities.TryGetValue(capId, out var rec) || rec.Revoked)
            {
                return false;
            }

            rec.Revoked = true;
            rec.Generation++;
            return true;
        }
    }

    /// <summary>
    /// Authorizes a PersistenceManager ABI command against a minted capability, enforcing
    /// exact normative scope &amp; Read/Write/Admin permissions per SPEC-HERMJOLLOS-ORTHOGONAL-PERSISTENCE Section 4.
    /// </summary>
    public ushort AuthorizeCommand(PersistenceCapability cap, ulong commandOpcode, ulong? targetScopeId = null)
    {
        MintedCapRecord? rec;
        lock (_gate)
        {
            if (!_capabilities.TryGetValue(cap.CapId, out rec)
                || rec.Revoked
                || rec.Generation != cap.Generation
                || rec.Scope != cap.Scope
                || rec.ScopeId != cap.ScopeId
                || rec.Permissions != cap.Permissions)
            {
                return CapErrorCodes.Revoked;
            }
        }

        CapPermissions requiredPerms;
        PersistenceCapScope requiredScope;

        switch (commandOpcode)
        {
            case PersistenceCommandIds.TriggerCheckpoint:
            case PersistenceCommandIds.SetPinClass:
                requiredPerms = CapPermissions.Write;
                requiredScope = PersistenceCapScope.Compartment;
                break;

            case PersistenceCommandIds.CreateWorkspaceBarrier:
                requiredPerms = CapPermissions.Write;
                requiredScope = PersistenceCapScope.Workspace;
                break;

            case PersistenceCommandIds.ListCheckpointHistory:
                requiredPerms = CapPermissions.Read;
                requiredScope = PersistenceCapScope.Compartment;
                break;

            case PersistenceCommandIds.QueryTierStats:
                requiredPerms = CapPermissions.Read;
                requiredScope = targetScopeId.HasValue ? PersistenceCapScope.Compartment : PersistenceCapScope.Admin;
                break;

            case PersistenceCommandIds.RestoreCheckpoint:
                requiredPerms = CapPermissions.Admin;
                requiredScope = PersistenceCapScope.Compartment;
                break;

            case PersistenceCommandIds.RunGarbageCollect:
                requiredPerms = CapPermissions.Admin;
                requiredScope = PersistenceCapScope.Admin;
                break;

            default:
                return CapErrorCodes.PermissionDenied;
        }

        if ((rec.Permissions & requiredPerms) != requiredPerms)
        {
            return CapErrorCodes.PermissionDenied;
        }

        if (rec.Scope == PersistenceCapScope.Admin)
        {
            return PersistenceErrorCodes.None;
        }

        if (rec.Scope != requiredScope)
        {
            return CapErrorCodes.PermissionDenied;
        }

        if (targetScopeId is ulong expectedId && rec.ScopeId != expectedId)
        {
            return CapErrorCodes.ScopeViolation;
        }

        return PersistenceErrorCodes.None;
    }

    /// <summary>
    /// Unified capability-checked PersistenceManager actor ABI dispatcher (opcodes 0x0300..0x0306).
    /// </summary>
    public async Task<PersistenceResult<PersistenceAbiResponse>> DispatchAbiCommandAsync(
        PersistenceCapability capability,
        PersistenceAbiRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        ulong? scopeId = request.CommandOpcode switch
        {
            PersistenceCommandIds.CreateWorkspaceBarrier => request.WorkspaceId,
            PersistenceCommandIds.RunGarbageCollect => null,
            PersistenceCommandIds.QueryTierStats => request.CompartmentId == 0 ? null : request.CompartmentId,
            _ => request.CompartmentId,
        };

        var authErr = AuthorizeCommand(capability, request.CommandOpcode, scopeId);
        if (authErr != PersistenceErrorCodes.None)
        {
            return PersistenceResult.Fail<PersistenceAbiResponse>(authErr);
        }

        switch (request.CommandOpcode)
        {
            case PersistenceCommandIds.TriggerCheckpoint:
                {
                    var res = await TriggerCheckpointAsync(
                        request.CompartmentId,
                        request.ReplicateToT3,
                        request.ReplicationPeers,
                        cancellationToken).ConfigureAwait(false);
                    return res.Succeeded
                        ? PersistenceResult.Ok(new PersistenceAbiResponse(request.CommandOpcode, Checkpoint: res.Value))
                        : PersistenceResult.Fail<PersistenceAbiResponse>(res.ErrorCode);
                }

            case PersistenceCommandIds.CreateWorkspaceBarrier:
                {
                    var res = CreateWorkspaceBarrier(
                        request.WorkspaceId,
                        request.WorkspaceCompartmentIds ?? [],
                        request.InFlightMessages);
                    return res.Succeeded
                        ? PersistenceResult.Ok(new PersistenceAbiResponse(request.CommandOpcode, WorkspaceBarrier: res.Value))
                        : PersistenceResult.Fail<PersistenceAbiResponse>(res.ErrorCode);
                }

            case PersistenceCommandIds.ListCheckpointHistory:
                {
                    var res = ListCheckpointHistory(request.CompartmentId, request.HistoryLimit, request.HistoryCursor);
                    return res.Succeeded
                        ? PersistenceResult.Ok(new PersistenceAbiResponse(request.CommandOpcode, History: res.Value))
                        : PersistenceResult.Fail<PersistenceAbiResponse>(res.ErrorCode);
                }

            case PersistenceCommandIds.RestoreCheckpoint:
                {
                    var res = await RestoreCheckpointAsync(
                        request.CompartmentId,
                        request.TargetCheckpointHash,
                        cancellationToken).ConfigureAwait(false);
                    return res.Succeeded
                        ? PersistenceResult.Ok(new PersistenceAbiResponse(request.CommandOpcode, Checkpoint: res.Value))
                        : PersistenceResult.Fail<PersistenceAbiResponse>(res.ErrorCode);
                }

            case PersistenceCommandIds.SetPinClass:
                {
                    var res = SetPinClass(
                        request.CompartmentId,
                        request.RegionId,
                        request.PinClass,
                        request.TargetReplicationFactor);
                    return res.Succeeded
                        ? PersistenceResult.Ok(new PersistenceAbiResponse(request.CommandOpcode))
                        : PersistenceResult.Fail<PersistenceAbiResponse>(res.ErrorCode);
                }

            case PersistenceCommandIds.QueryTierStats:
                {
                    var res = QueryTierStats(request.CompartmentId == 0 ? null : request.CompartmentId);
                    return res.Succeeded
                        ? PersistenceResult.Ok(new PersistenceAbiResponse(request.CommandOpcode, TierStats: res.Value))
                        : PersistenceResult.Fail<PersistenceAbiResponse>(res.ErrorCode);
                }

            case PersistenceCommandIds.RunGarbageCollect:
                {
                    var res = RunGarbageCollect(request.RemoveUnmarkedImmediately);
                    return res.Succeeded
                        ? PersistenceResult.Ok(new PersistenceAbiResponse(request.CommandOpcode, GcSummary: res.Value))
                        : PersistenceResult.Fail<PersistenceAbiResponse>(res.ErrorCode);
                }

            default:
                return PersistenceResult.Fail<PersistenceAbiResponse>(CapErrorCodes.PermissionDenied);
        }
    }

    /// <summary>
    /// Registers a compartment for orthogonal persistence and T0..T3 demand paging.
    /// </summary>
    public byte[] RegisterCompartment(PersistentCompartmentConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        byte[] storageKey;
        if (!config.StorageKey.IsEmpty)
        {
            if (config.StorageKey.Length != ReadCap.KeyByteLength)
            {
                throw new ArgumentException($"StorageKey must be {ReadCap.KeyByteLength} bytes.", nameof(config));
            }

            storageKey = config.StorageKey.ToArray();
        }
        else
        {
            storageKey = new byte[ReadCap.KeyByteLength];
            RandomNumberGenerator.Fill(storageKey);
        }

        _pager.RegisterCompartment(
            config.CompartmentId,
            config.Simulator,
            config.MaxNodeSlots,
            config.DefaultTileId);

        if (config.StorageQuotaBytes is ulong quota)
        {
            _store.SetCompartmentQuota(config.CompartmentId, quota);
        }

        var nsTag = config.NamespaceTag ?? (uint)(config.CompartmentId & 0xFFFF_FFFFUL);
        lock (_gate)
        {
            _compartments[config.CompartmentId] = new ManagedCompartment
            {
                CompartmentId = config.CompartmentId,
                CodeBundleHash = config.CodeBundleHash,
                ControlCap = config.ControlCap,
                StorageKey = storageKey,
                Signer = config.Signer ?? _defaultSigner,
                NamespaceTag = nsTag,
                EncryptRegions = config.EncryptRegions,
            };
        }

        return (byte[])storageKey.Clone();
    }

    /// <summary>
    /// Returns (or generates) the 32-byte ChaCha20-Poly1305 storage key protecting encrypted
    /// workspace barrier in-flight messages for <paramref name="workspaceId"/>.
    /// </summary>
    public byte[] GetOrCreateWorkspaceStorageKey(ulong workspaceId, ReadOnlyMemory<byte> explicitKey = default)
    {
        lock (_gate)
        {
            if (!explicitKey.IsEmpty)
            {
                if (explicitKey.Length != ReadCap.KeyByteLength)
                {
                    throw new ArgumentException($"Workspace storage key must be {ReadCap.KeyByteLength} bytes.", nameof(explicitKey));
                }

                var copy = explicitKey.ToArray();
                _workspaceKeys[workspaceId] = copy;
                return (byte[])copy.Clone();
            }

            if (!_workspaceKeys.TryGetValue(workspaceId, out var existing))
            {
                existing = new byte[ReadCap.KeyByteLength];
                RandomNumberGenerator.Fill(existing);
                _workspaceKeys[workspaceId] = existing;
            }

            return (byte[])existing.Clone();
        }
    }

    /// <summary>
    /// Convenience registration attaching an already-spawned microkernel <see cref="Compartment"/>.
    /// </summary>
    public byte[] RegisterMicrokernelCompartment(
        Compartment compartment,
        CapabilityToken controlCap,
        ulong? storageQuotaBytes = null,
        ReadOnlyMemory<byte> storageKey = default,
        SigningKeyPair? signer = null,
        bool encryptRegions = true)
    {
        ArgumentNullException.ThrowIfNull(compartment);

        return RegisterCompartment(new PersistentCompartmentConfig(
            CompartmentId: compartment.Id,
            CodeBundleHash: compartment.CodeBundleHash,
            MaxNodeSlots: Math.Max(1u, compartment.Budget.Total.MaxNodeSlots),
            ControlCap: controlCap,
            Simulator: compartment.Simulator,
            DefaultTileId: compartment.HomeTileId,
            StorageQuotaBytes: storageQuotaBytes,
            StorageKey: storageKey,
            Signer: signer,
            EncryptRegions: encryptRegions));
    }

    /// <summary>
    /// Attaches an OsCap to a compartment's persisted capability set.
    /// ReadCaps and CapTokens persist directly; logical services persist by logical name;
    /// ephemeral HardwareCaps persist ONLY as non-pointer EphemeralHardwareMarkers.
    /// </summary>
    public PersistenceResult TrackCapability(
        ulong compartmentId,
        OsCap capability,
        string? logicalServiceName = null)
    {
        ArgumentNullException.ThrowIfNull(capability);

        PersistedCapabilityRecord record = capability.Layer switch
        {
            OsCapLayer.ReadCap => new PersistedCapabilityRecord(
                PersistedCapabilityKind.ReadCap,
                capability.ResourceKind,
                CapPermissions.Read,
                capability.DisplayLabel,
                ReadCap: capability.ReadCap),

            OsCapLayer.Token => new PersistedCapabilityRecord(
                PersistedCapabilityKind.CapToken,
                capability.ResourceKind,
                capability.Token!.Links[^1].AttenuatedPerms,
                capability.DisplayLabel,
                CapTokenBytes: capability.Token.Encode()),

            OsCapLayer.Hardware when !string.IsNullOrWhiteSpace(logicalServiceName) => new PersistedCapabilityRecord(
                PersistedCapabilityKind.LogicalService,
                capability.ResourceKind,
                capability.HardwareCap.Permissions,
                capability.DisplayLabel,
                LogicalServiceName: logicalServiceName),

            OsCapLayer.Hardware => new PersistedCapabilityRecord(
                PersistedCapabilityKind.EphemeralHardwareMarker,
                capability.ResourceKind,
                capability.HardwareCap.Permissions,
                capability.DisplayLabel),

            _ => throw new ArgumentException($"Unsupported OsCapLayer '{capability.Layer}'.", nameof(capability)),
        };

        lock (_gate)
        {
            if (!_compartments.TryGetValue(compartmentId, out var comp))
            {
                return PersistenceResult.Fail(PersistenceErrorCodes.RegionFaultFailed);
            }

            comp.PersistedCapabilities.Add(record);
            return PersistenceResult.Ok();
        }
    }

    /// <summary>
    /// Handles a transparent T0 EXT_MEM / PROXY region fault through T1 -> T2 -> T3 with automatic
    /// T2 bit-flip self-healing and T0 SRAM quota enforcement.
    /// </summary>
    public Task<PersistenceResult<RegionImage>> HandleRegionFaultAsync(
        ulong compartmentId,
        byte regionId,
        ContentHash contentHash,
        ReadCap? readCap,
        bool forceEvictPinnedIfNeeded = false,
        bool bypassT1Cache = false,
        CancellationToken cancellationToken = default)
    {
        bool encryptSpills;
        lock (_gate)
        {
            encryptSpills = !_compartments.TryGetValue(compartmentId, out var c) || c.EncryptRegions;
        }

        return _pager.HandleRegionFaultAsync(
            compartmentId,
            regionId,
            contentHash,
            readCap,
            lowerTierResolver: (_, _, hash, cap, ct) =>
                _store.ReadRegionImageAsync(hash, cap, FreshnessMode.StaleWhileRevalidate, ct),
            spillEvictionSink: (cid, _, img) =>
            {
                var writeRes = _store.WriteRegionImage(cid, img, encrypt: encryptSpills);
                return writeRes.Succeeded
                    ? PersistenceResult.Ok((writeRes.Value.Hash, writeRes.Value.ReadCap))
                    : PersistenceResult.Fail<(ContentHash, ReadCap?)>(writeRes.ErrorCode);
            },
            forceEvictPinnedIfNeeded: forceEvictPinnedIfNeeded,
            bypassT1Cache: bypassT1Cache,
            cancellationToken: cancellationToken);
    }

    /// <summary>
    /// Command 0x0300 TriggerCheckpoint: executes an incremental O(dirty_regions) two-phase checkpoint
    /// (FreezeCompartment -> serialize &amp; encrypt ONLY dirty regions -> ResumeCompartment ->
    /// pin-first atomic PQ-signed SignedRoot + HSRJ commit -> truncate covered HDLT delta entries).
    /// </summary>
    public Task<PersistenceResult<CheckpointCommitResult>> TriggerCheckpointAsync(
        ulong compartmentId,
        bool replicateToT3 = false,
        IReadOnlyList<FlipSession>? replicationPeers = null,
        CancellationToken cancellationToken = default) =>
        TriggerCheckpointAsync(
            compartmentId,
            replicateToT3,
            replicationPeers,
            pushPaymentTokenProvider: null,
            cancellationToken);

    public async Task<PersistenceResult<CheckpointCommitResult>> TriggerCheckpointAsync(
        ulong compartmentId,
        bool replicateToT3,
        IReadOnlyList<FlipSession>? replicationPeers,
        Func<FlipSession, ContentHash, int, ReadOnlyMemory<byte>>? pushPaymentTokenProvider,
        CancellationToken cancellationToken = default)
    {
        var result = ExecuteCheckpointCore(
            compartmentId,
            CheckpointFlags.None,
            explicitClockTicks: null,
            alreadyFrozenByCaller: false,
            out var blocksToReplicate,
            out var maxTargetRf,
            out var ownerSigner);

        if (!result.Succeeded || result.Value is null)
        {
            return result;
        }

        if ((replicateToT3 || maxTargetRf > 1) && replicationPeers is { Count: > 0 })
        {
            cancellationToken.ThrowIfCancellationRequested();
            var rf = Math.Max(2, maxTargetRf);
            await _store.ReplicateToPeersAsync(
                blocksToReplicate,
                rf,
                replicationPeers,
                ownerSigner,
                pushPaymentTokenProvider: pushPaymentTokenProvider).ConfigureAwait(false);
        }

        return result;
    }

    /// <summary>
    /// Synchronous convenience wrapper for local TriggerCheckpoint (0x0300) without T3 replication.
    /// </summary>
    public PersistenceResult<CheckpointCommitResult> TriggerCheckpoint(ulong compartmentId) =>
        ExecuteCheckpointCore(
            compartmentId,
            CheckpointFlags.None,
            explicitClockTicks: null,
            alreadyFrozenByCaller: false,
            out _,
            out _,
            out _);

    /// <summary>
    /// Command 0x0301 CreateWorkspaceBarrier: freezes all participating compartments in deterministic
    /// sorted order at a shared Lamport clock boundary, captures causally consistent member checkpoints
    /// plus in-flight messages (ReadCap-encrypted whenever any participating compartment is encrypted!),
    /// and commits one atomic pin-first WorkspaceSnapshot + SignedRoot.
    /// </summary>
    public PersistenceResult<WorkspaceBarrierResult> CreateWorkspaceBarrier(
        ulong workspaceId,
        IReadOnlyList<ulong> compartmentIds,
        IReadOnlyList<InFlightMessageRecord>? inFlightMessages = null)
    {
        ArgumentNullException.ThrowIfNull(compartmentIds);
        if (compartmentIds.Count == 0)
        {
            return PersistenceResult.Fail<WorkspaceBarrierResult>(PersistenceErrorCodes.CheckpointCorrupted);
        }

        // Deduplicate & sort compartment IDs deterministically to prevent cross-compartment freeze deadlocks.
        var sortedIds = compartmentIds.Distinct().OrderBy(static id => id).ToArray();
        var controlCaps = new CapabilityToken[sortedIds.Length];
        var anyEncryptedMember = false;

        lock (_gate)
        {
            for (var i = 0; i < sortedIds.Length; i++)
            {
                if (!_compartments.TryGetValue(sortedIds[i], out var c))
                {
                    return PersistenceResult.Fail<WorkspaceBarrierResult>(PersistenceErrorCodes.CheckpointCorrupted);
                }

                controlCaps[i] = c.ControlCap;
                if (c.EncryptRegions)
                {
                    anyEncryptedMember = true;
                }
            }
        }

        var frozenCount = 0;
        var barrierTicks = _clockProvider();
        var members = ImmutableArray.CreateBuilder<WorkspaceBarrierMember>(sortedIds.Length);
        var memberLinks = new List<ContentHash>(sortedIds.Length + 1);

        try
        {
            // Freeze all participating compartments together at the Lamport barrier cut.
            if (_compartmentManager is not null)
            {
                for (var i = 0; i < sortedIds.Length; i++)
                {
                    if (_compartmentManager.TryGetCompartment(sortedIds[i], out _))
                    {
                        var freezeRes = _compartmentManager.FreezeCompartment(controlCaps[i], sortedIds[i]);
                        if (!freezeRes.Succeeded)
                        {
                            return PersistenceResult.Fail<WorkspaceBarrierResult>(PersistenceErrorCodes.CheckpointCorrupted);
                        }

                        frozenCount = i + 1;
                    }
                }
            }

            // Capture consistent causal-barrier checkpoint for each member.
            for (var i = 0; i < sortedIds.Length; i++)
            {
                var memberRes = ExecuteCheckpointCore(
                    sortedIds[i],
                    CheckpointFlags.IsCausalBarrier,
                    explicitClockTicks: barrierTicks,
                    alreadyFrozenByCaller: true,
                    out _,
                    out _,
                    out _);

                if (!memberRes.Succeeded || memberRes.Value is null)
                {
                    return PersistenceResult.Fail<WorkspaceBarrierResult>(memberRes.ErrorCode);
                }

                var commit = memberRes.Value;
                members.Add(new WorkspaceBarrierMember(sortedIds[i], commit.CheckpointHash, commit.SignedRootHash));
                memberLinks.Add(commit.CheckpointHash);
            }
        }
        finally
        {
            if (_compartmentManager is not null)
            {
                for (var i = frozenCount - 1; i >= 0; i--)
                {
                    if (_compartmentManager.TryGetCompartment(sortedIds[i], out _))
                    {
                        _compartmentManager.ResumeCompartment(controlCaps[i], sortedIds[i]);
                    }
                }
            }
        }

        var membersImmutable = members.MoveToImmutable();
        var messagesImmutable = inFlightMessages is null ? [] : ImmutableArray.CreateRange(inFlightMessages);

        // Commit one atomic WorkspaceSnapshot ("HCHK" with IsCausalBarrier) referencing all member checkpoints.
        var wsNsTag = (uint)(workspaceId ^ 0x5753_0000UL);
        var workspaceKey = SignedRootKey.Compute(_defaultSigner.Algorithm, _defaultSigner.PublicKey.Span, wsNsTag);
        ContentHash prevWsRoot = ContentHash.Zero;
        ContentHash prevWsChk = ContentHash.Zero;
        ulong nextWsSeq = 1;

        if (_store.SignedRoots.TryGetResolution(workspaceKey, out var existingWs) && existingWs is not null && !existingWs.IsForked)
        {
            prevWsRoot = existingWs.Heads[0].Hash;
            prevWsChk = existingWs.Heads[0].Links.Span[0];
            nextWsSeq = existingWs.MaxSeqEpoch + 1;
        }

        // Encrypt InFlightMessages into a ReadCap-protected ciphertext RawLeaf whenever any member is encrypted!
        var wsFlags = CheckpointFlags.IsCausalBarrier;
        var sealedWsKeyBag = ReadOnlyMemory<byte>.Empty;
        var messagesRootHash = ContentHash.Zero;
        var plaintextMessagesForHeader = messagesImmutable;
        var encryptedMessages = false;

        if (anyEncryptedMember && !messagesImmutable.IsEmpty)
        {
            var msgBytes = CheckpointSnapshot.EncodeInFlightMessages(messagesImmutable.AsSpan());
            var msgLeaf = HermjollObject.CreateRawLeaf(msgBytes);
            var encMsgRes = _store.StoreEncryptedObject(workspaceId, msgLeaf, powerCutPhase: PowerCutPhase.Phase1RegionWrite);
            if (!encMsgRes.Succeeded)
            {
                return PersistenceResult.Fail<WorkspaceBarrierResult>(encMsgRes.ErrorCode);
            }

            var wsStorageKey = GetOrCreateWorkspaceStorageKey(workspaceId);
            sealedWsKeyBag = CheckpointSnapshot.SealSingleReadCap(wsStorageKey, workspaceId, nextWsSeq, encMsgRes.Value.ReadCap);
            messagesRootHash = encMsgRes.Value.CiphertextHash;
            memberLinks.Add(messagesRootHash);
            wsFlags |= CheckpointFlags.IsEncryptedReadCap;
            plaintextMessagesForHeader = [];
            encryptedMessages = true;
        }

        var workspaceSnapshot = new CheckpointSnapshot(
            CheckpointSnapshot.CurrentVersion,
            wsFlags,
            workspaceId,
            nextWsSeq,
            barrierTicks,
            prevWsChk,
            ContentHash.Zero,
            ContentHash.Zero,
            messagesRootHash,
            DeltaLogAnchorSeq: 0,
            RegionCount: (uint)sortedIds.Length,
            DirtyRegionCount: (uint)sortedIds.Length,
            SealedKeyBag: sealedWsKeyBag,
            BarrierMembers: membersImmutable,
            InFlightMessages: plaintextMessagesForHeader);

        var wsObj = HermjollObject.CreateStructNode(memberLinks.ToArray(), workspaceSnapshot.EncodePayload());
        var wsStoreRes = _store.StorePlaintextObject(workspaceId, wsObj, chargeQuota: false);
        if (!wsStoreRes.Succeeded)
        {
            return PersistenceResult.Fail<WorkspaceBarrierResult>(wsStoreRes.ErrorCode);
        }

        ReadOnlySpan<ContentHash> prevRoots = prevWsRoot == ContentHash.Zero ? [] : [prevWsRoot];
        var wsSignedRoot = HermjollObject.CreateSignedRoot(
            wsObj.Hash,
            prevRoots,
            nextWsSeq,
            barrierTicks,
            _defaultSigner,
            namespaceTag: wsNsTag);

        var commitWsRes = _store.CommitSignedRoot(workspaceId, wsSignedRoot, requiredTargetDagRoot: wsObj.Hash);
        if (!commitWsRes.Succeeded)
        {
            return PersistenceResult.Fail<WorkspaceBarrierResult>(commitWsRes.ErrorCode);
        }

        return PersistenceResult.Ok(new WorkspaceBarrierResult(
            workspaceId,
            wsObj.Hash,
            wsSignedRoot.Hash,
            barrierTicks,
            membersImmutable,
            messagesImmutable,
            encryptedMessages));
    }

    /// <summary>
    /// Decrypts and authenticates the encrypted InFlightMessages stored inside a workspace causal barrier snapshot.
    /// </summary>
    public async Task<PersistenceResult<ImmutableArray<InFlightMessageRecord>>> ReadWorkspaceInFlightMessagesAsync(
        ContentHash workspaceSnapshotHash,
        ReadOnlyMemory<byte> workspaceStorageKey = default,
        CancellationToken cancellationToken = default)
    {
        if (!_store.T2Store.TryGet(workspaceSnapshotHash, out var wsObj))
        {
            return PersistenceResult.Fail<ImmutableArray<InFlightMessageRecord>>(PersistenceErrorCodes.UnknownCheckpoint);
        }

        if (!CheckpointSnapshot.TryDecodePayload(wsObj.Payload.Span, out var snap, out var decodeErr))
        {
            return PersistenceResult.Fail<ImmutableArray<InFlightMessageRecord>>(decodeErr);
        }

        if (!snap.IsEncryptedReadCap || snap.CapTableRoot == ContentHash.Zero)
        {
            return PersistenceResult.Ok(snap.InFlightMessages.IsDefault ? [] : snap.InFlightMessages);
        }

        var keyBytes = !workspaceStorageKey.IsEmpty
            ? workspaceStorageKey.ToArray()
            : GetOrCreateWorkspaceStorageKey(snap.CompartmentId);

        if (!CheckpointSnapshot.TryUnsealSingleReadCap(
                keyBytes,
                snap.CompartmentId,
                snap.CheckpointSeq,
                snap.SealedKeyBag.Span,
                out var msgReadCap))
        {
            return PersistenceResult.Fail<ImmutableArray<InFlightMessageRecord>>(PersistenceErrorCodes.CheckpointCorrupted);
        }

        var msgObjRes = await _store.ReadVerifiedObjectAsync(
            snap.CapTableRoot,
            msgReadCap,
            FreshnessMode.StaleWhileRevalidate,
            cancellationToken).ConfigureAwait(false);
        if (!msgObjRes.Succeeded || msgObjRes.Value is null
            || !CheckpointSnapshot.TryDecodeInFlightMessages(msgObjRes.Value.Payload.Span, out var messages))
        {
            return PersistenceResult.Fail<ImmutableArray<InFlightMessageRecord>>(PersistenceErrorCodes.CheckpointCorrupted);
        }

        return PersistenceResult.Ok(messages);
    }

    /// <summary>
    /// Command 0x0302 ListCheckpointHistory: iteratively traverses prev_checkpoint_hash chain
    /// (zero recursion) for Undo / version browser.
    /// </summary>
    public PersistenceResult<IReadOnlyList<CheckpointHistoryEntry>> ListCheckpointHistory(
        ulong compartmentId,
        int limit = 64,
        ContentHash? cursor = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(limit, 0);

        ContentHash startHash;
        lock (_gate)
        {
            if (cursor.HasValue && cursor.Value != ContentHash.Zero)
            {
                startHash = cursor.Value;
            }
            else if (_compartments.TryGetValue(compartmentId, out var comp) && comp.LatestCheckpointHash != ContentHash.Zero)
            {
                startHash = comp.LatestCheckpointHash;
            }
            else
            {
                return PersistenceResult.Ok<IReadOnlyList<CheckpointHistoryEntry>>([]);
            }
        }

        var entries = new List<CheckpointHistoryEntry>(Math.Min(limit, 64));
        var visited = new HashSet<ContentHash>();
        var current = startHash;

        while (current != ContentHash.Zero && entries.Count < limit)
        {
            if (!visited.Add(current))
            {
                return PersistenceResult.Fail<IReadOnlyList<CheckpointHistoryEntry>>(PersistenceErrorCodes.CheckpointCorrupted);
            }

            if (!_store.T2Store.TryGet(current, out var obj))
            {
                if (entries.Count == 0 && cursor.HasValue)
                {
                    return PersistenceResult.Fail<IReadOnlyList<CheckpointHistoryEntry>>(PersistenceErrorCodes.UnknownCheckpoint);
                }

                break;
            }

            if (!CheckpointSnapshot.TryDecodePayload(obj.Payload.Span, out var snap, out var decodeErr))
            {
                return PersistenceResult.Fail<IReadOnlyList<CheckpointHistoryEntry>>(decodeErr);
            }

            if (snap.CompartmentId != compartmentId)
            {
                return PersistenceResult.Fail<IReadOnlyList<CheckpointHistoryEntry>>(PersistenceErrorCodes.CheckpointCorrupted);
            }

            entries.Add(new CheckpointHistoryEntry(
                current,
                snap.CheckpointSeq,
                snap.ClockTicks,
                snap.PrevCheckpointHash,
                snap.RegionCount,
                snap.DirtyRegionCount,
                snap.IsCausalBarrier,
                snap.IsEncryptedReadCap));

            current = snap.PrevCheckpointHash;
        }

        return PersistenceResult.Ok<IReadOnlyList<CheckpointHistoryEntry>>(entries);
    }

    /// <summary>
    /// Explicitly marks a historical checkpoint hash as Undo-pinned so retention pruning will not unpin it.
    /// </summary>
    public PersistenceResult PinForUndo(ulong compartmentId, ContentHash checkpointHash)
    {
        if (!_store.T2Store.Contains(checkpointHash))
        {
            return PersistenceResult.Fail(PersistenceErrorCodes.UnknownCheckpoint);
        }

        var pinRes = _store.TryPinRoot(compartmentId, new PinRecord(checkpointHash, PinKind.RecursiveDag));
        if (!pinRes.Succeeded)
        {
            return pinRes;
        }

        lock (_gate)
        {
            if (_compartments.TryGetValue(compartmentId, out var comp))
            {
                comp.ExplicitUndoPins.Add(checkpointHash);
            }
        }

        return PersistenceResult.Ok();
    }

    /// <summary>
    /// Command 0x0303 RestoreCheckpoint (Non-destructive Undo): restores a compartment to an earlier
    /// retained checkpoint_hash by committing a NEW causal revision S(k+1) pointing to the target's
    /// region_table_root and cap_table_root without destroying intermediate revisions (allowing Undo of Undo!).
    /// </summary>
    public async Task<PersistenceResult<CheckpointCommitResult>> RestoreCheckpointAsync(
        ulong compartmentId,
        ContentHash targetCheckpointHash,
        CancellationToken cancellationToken = default)
    {
        if (targetCheckpointHash == ContentHash.Zero)
        {
            return PersistenceResult.Fail<CheckpointCommitResult>(PersistenceErrorCodes.UnknownCheckpoint);
        }

        ManagedCompartment comp;
        byte[] storageKey;
        SignedRootKey rootKey;
        lock (_gate)
        {
            if (!_compartments.TryGetValue(compartmentId, out comp!))
            {
                return PersistenceResult.Fail<CheckpointCommitResult>(PersistenceErrorCodes.UnknownCheckpoint);
            }

            storageKey = (byte[])comp.StorageKey.Clone();
            rootKey = SignedRootKey.Compute(comp.Signer.Algorithm, comp.Signer.PublicKey.Span, comp.NamespaceTag);
        }

        // Reject silent overwrite when compartment has unresolved concurrent fork heads!
        if (_store.SignedRoots.TryGetResolution(rootKey, out var currentRes) && currentRes is not null && currentRes.IsForked)
        {
            return PersistenceResult.Fail<CheckpointCommitResult>(PersistenceErrorCodes.ForkConflict);
        }

        if (!_store.T2Store.TryGet(targetCheckpointHash, out var targetObj))
        {
            return PersistenceResult.Fail<CheckpointCommitResult>(PersistenceErrorCodes.UnknownCheckpoint);
        }

        if (!_store.VerifyCompleteDag(targetCheckpointHash, out _))
        {
            return PersistenceResult.Fail<CheckpointCommitResult>(PersistenceErrorCodes.CheckpointCorrupted);
        }

        if (!CheckpointSnapshot.TryDecodePayload(targetObj.Payload.Span, out var targetSnap, out var decodeErr))
        {
            return PersistenceResult.Fail<CheckpointCommitResult>(decodeErr);
        }

        if (targetSnap.CompartmentId != compartmentId)
        {
            return PersistenceResult.Fail<CheckpointCommitResult>(PersistenceErrorCodes.UnknownCheckpoint);
        }

        // Load target checkpoint's persisted region table and cap table.
        var tablesRes = await LoadCheckpointTablesAsync(targetSnap, storageKey, cancellationToken).ConfigureAwait(false);
        if (!tablesRes.Succeeded)
        {
            return PersistenceResult.Fail<CheckpointCommitResult>(tablesRes.ErrorCode);
        }

        var (regions, caps, regionTableCap, capTableCap) = tablesRes.Value;

        // Re-bind regions into ChipMemPager: restore HotChip immediately into T0, leave cold regions demand-paged.
        var restoreRes = await ApplyRecoveredRegionsAsync(compartmentId, regions, cancellationToken).ConfigureAwait(false);
        if (!restoreRes.Succeeded)
        {
            return PersistenceResult.Fail<CheckpointCommitResult>(restoreRes.ErrorCode);
        }

        // Commit a NEW causal revision S(k+1) pointing to target's region_table_root & cap_table_root!
        ulong nextSeq;
        ContentHash prevChkHash;
        ContentHash prevRootHash;
        SigningKeyPair signer;
        uint nsTag;
        var nowTicks = _clockProvider();
        var deltaAnchor = _deltaJournal.GetLastSequence(compartmentId);

        lock (_gate)
        {
            nextSeq = comp.CheckpointSeq + 1;
            prevChkHash = comp.LatestCheckpointHash;
            prevRootHash = comp.LatestSignedRootHash;
            signer = comp.Signer;
            nsTag = comp.NamespaceTag;
        }

        var resealedKeyBag = targetSnap.IsEncryptedReadCap && regionTableCap.HasValue && capTableCap.HasValue
            ? CheckpointSnapshot.SealTableReadCaps(storageKey, compartmentId, nextSeq, regionTableCap.Value, capTableCap.Value)
            : ReadOnlyMemory<byte>.Empty;

        var newSnap = new CheckpointSnapshot(
            CheckpointSnapshot.CurrentVersion,
            targetSnap.Flags,
            compartmentId,
            nextSeq,
            nowTicks,
            prevChkHash,
            targetSnap.CodeBundleHash,
            targetSnap.RegionTableRoot,
            targetSnap.CapTableRoot,
            deltaAnchor,
            targetSnap.RegionCount,
            DirtyRegionCount: 0,
            SealedKeyBag: resealedKeyBag);

        var links = BuildCheckpointLinks(targetSnap.RegionTableRoot, targetSnap.CapTableRoot, targetSnap.CodeBundleHash);
        var newChkObj = HermjollObject.CreateStructNode(links, newSnap.EncodePayload());
        var putChkRes = _store.StorePlaintextObject(compartmentId, newChkObj, PowerCutPhase.Phase1RegionWrite);
        if (!putChkRes.Succeeded)
        {
            return PersistenceResult.Fail<CheckpointCommitResult>(putChkRes.ErrorCode);
        }

        ReadOnlySpan<ContentHash> prevRoots = prevRootHash == ContentHash.Zero ? [] : [prevRootHash];
        var newSignedRoot = HermjollObject.CreateSignedRoot(
            newChkObj.Hash,
            prevRoots,
            nextSeq,
            nowTicks,
            signer,
            namespaceTag: nsTag);

        var commitRes = _store.CommitSignedRoot(compartmentId, newSignedRoot, requiredTargetDagRoot: newChkObj.Hash);
        if (!commitRes.Succeeded)
        {
            return PersistenceResult.Fail<CheckpointCommitResult>(commitRes.ErrorCode);
        }

        List<(ContentHash CheckpointHash, ContentHash SignedRootHash)>? toUnpin;
        lock (_gate)
        {
            comp.CheckpointSeq = nextSeq;
            comp.LatestCheckpointHash = newChkObj.Hash;
            comp.LatestSignedRootHash = newSignedRoot.Hash;
            comp.CommittedRegions.Clear();
            for (var i = 0; i < regions.Length; i++)
            {
                comp.CommittedRegions[regions[i].RegionId] = regions[i];
            }

            comp.PersistedCapabilities.Clear();
            comp.PersistedCapabilities.AddRange(caps);
            toUnpin = RecordRetentionLocked(comp, newChkObj.Hash, newSignedRoot.Hash);
        }

        UnpinEvictedCheckpointsOutsideLock(toUnpin);

        return PersistenceResult.Ok(new CheckpointCommitResult(
            compartmentId,
            newChkObj.Hash,
            newSignedRoot.Hash,
            nextSeq,
            newSnap.RegionCount,
            DirtyRegionCount: 0,
            deltaAnchor,
            newSnap));
    }

    /// <summary>
    /// Command 0x0304 SetPinClass: adjusts a region's PinClass (HotChip, WarmRam, DurableDisk, ReplicatedNet)
    /// while enforcing compartment QuotaBytes with overflow-safe UInt128 arithmetic.
    /// </summary>
    public PersistenceResult SetPinClass(
        ulong compartmentId,
        byte regionId,
        PinClass pinClass,
        int targetReplicationFactor = 1)
    {
        if (pinClass is < PinClass.HotChip or > PinClass.ReplicatedNet || targetReplicationFactor < 1)
        {
            return PersistenceResult.Fail(PersistenceErrorCodes.RegionFaultFailed);
        }

        if (!_pager.TryGetEntry(compartmentId, regionId, out var entry))
        {
            return PersistenceResult.Fail(PersistenceErrorCodes.RegionFaultFailed);
        }

        var effectiveRf = pinClass == PinClass.ReplicatedNet ? Math.Max(2, targetReplicationFactor) : targetReplicationFactor;
        var projected128 = (UInt128)entry.SlotCount * (UInt128)NodeSlot.ByteSize * (UInt128)effectiveRf;
        if (projected128 > ulong.MaxValue || !_store.CanAccommodateQuota(compartmentId, (ulong)projected128))
        {
            return PersistenceResult.Fail(PersistenceErrorCodes.StorageQuotaExceeded);
        }

        return _pager.SetPinClass(compartmentId, regionId, pinClass, effectiveRf);
    }

    /// <summary>
    /// Command 0x0305 QueryTierStats: returns per-tier (T0..T3) resident bytes, hit rates,
    /// dirty region count, delta journal size, and GC reclaimable estimate.
    /// </summary>
    public PersistenceResult<TierStatsSnapshot> QueryTierStats(ulong? compartmentId = null)
    {
        var chipRam = _pager.QueryStats(compartmentId);
        var diskNet = _store.QueryStats();

        var t0Total = chipRam.T0HitCount + chipRam.T0MissCount;
        var t0Rate = t0Total == 0 ? 1.0 : (double)chipRam.T0HitCount / t0Total;
        var t1Total = chipRam.T1HitCount + chipRam.T1MissCount;
        var t1Rate = t1Total == 0 ? 1.0 : (double)chipRam.T1HitCount / t1Total;
        var reclaimEstimate = Math.Max(0, diskNet.T2ObjectCount - diskNet.T2PinCount);

        return PersistenceResult.Ok(new TierStatsSnapshot(
            chipRam,
            diskNet,
            t0Rate,
            t1Rate,
            _deltaJournal.CurrentBytes,
            reclaimEstimate));
    }

    /// <summary>
    /// Command 0x0306 RunGarbageCollect: executes iterative O(V + E) mark-and-sweep GC on unpinned T2 blocks.
    /// </summary>
    public PersistenceResult<PersistenceGcSummary> RunGarbageCollect(bool removeUnmarkedImmediately = true)
    {
        var (report, reclaimedCount, reclaimedBytes) = _store.RunGarbageCollect(removeUnmarkedImmediately);
        return PersistenceResult.Ok(new PersistenceGcSummary(
            MarkedReachableCount: report.MarkedReachable.Count,
            UnmarkedEvictableCount: report.UnmarkedEvictable.Count,
            ReclaimedObjectCount: reclaimedCount,
            ReclaimedBytes: reclaimedBytes,
            ActivePinCount: report.ActivePinCount,
            ExpiredLeaseCount: report.ExpiredLeaseCount));
    }

    /// <summary>
    /// Ingests a remote peer's SignedRoot for a compartment. Enforces strict signer+namespace binding,
    /// durably persists accepted/forked heads to PinSet + "HSRJ" so fork heads survive reboot, and returns
    /// ERR(ForkConflict) on concurrent offline edits instead of silently overwriting either head!
    /// </summary>
    public PersistenceResult<RootResolution> IngestRemoteSignedRoot(
        ulong compartmentId,
        HermjollObject remoteSignedRoot)
    {
        ArgumentNullException.ThrowIfNull(remoteSignedRoot);

        SignedRootKey expectedKey;
        lock (_gate)
        {
            if (!_compartments.TryGetValue(compartmentId, out var comp))
            {
                return PersistenceResult.Fail<RootResolution>(PersistenceErrorCodes.UnknownCheckpoint);
            }

            expectedKey = SignedRootKey.Compute(comp.Signer.Algorithm, comp.Signer.PublicKey.Span, comp.NamespaceTag);
        }

        if (remoteSignedRoot.Header.Kind != ObjectKind.SignedRoot
            || remoteSignedRoot.SignedRoot is null
            || remoteSignedRoot.IsEncrypted
            || !HermjollObjectCodec.VerifySignedRootSignature(remoteSignedRoot))
        {
            return PersistenceResult.Fail<RootResolution>(PersistenceErrorCodes.CheckpointCorrupted);
        }

        if (SignedRootKey.FromObject(remoteSignedRoot) != expectedKey)
        {
            return PersistenceResult.Fail<RootResolution>(PersistenceErrorCodes.CheckpointCorrupted);
        }

        var status = _store.SignedRoots.TryIngest(remoteSignedRoot, _store.T2Store);
        if (status is RootIngestStatus.InvalidSignature or RootIngestStatus.InvalidEpoch)
        {
            return PersistenceResult.Fail<RootResolution>(PersistenceErrorCodes.CheckpointCorrupted);
        }

        if (status is RootIngestStatus.AcceptedClean or RootIngestStatus.AcceptedForked)
        {
            var persistRes = _store.PersistRemoteSignedRootDurably(compartmentId, remoteSignedRoot);
            if (!persistRes.Succeeded)
            {
                return PersistenceResult.Fail<RootResolution>(persistRes.ErrorCode);
            }
        }

        _store.SignedRoots.TryGetResolution(expectedKey, out var resolution);

        if (status == RootIngestStatus.AcceptedForked || (resolution is not null && resolution.IsForked))
        {
            return PersistenceResult.Fail<RootResolution>(PersistenceErrorCodes.ForkConflict);
        }

        if (status == RootIngestStatus.AcceptedClean && resolution is not null)
        {
            lock (_gate)
            {
                if (_compartments.TryGetValue(compartmentId, out var comp))
                {
                    comp.LatestSignedRootHash = remoteSignedRoot.Hash;
                    comp.LatestCheckpointHash = remoteSignedRoot.Links.Span[0];
                    comp.CheckpointSeq = remoteSignedRoot.SignedRoot.Header.SeqEpoch;
                }
            }
        }

        return PersistenceResult.Ok(resolution!);
    }

    /// <summary>
    /// Returns the current SignedRoot causal frontier (1 head if clean, >= 2 heads if forked).
    /// </summary>
    public RootResolution? GetCausalFrontier(ulong compartmentId)
    {
        SignedRootKey key;
        lock (_gate)
        {
            if (!_compartments.TryGetValue(compartmentId, out var comp))
            {
                return null;
            }

            key = SignedRootKey.Compute(comp.Signer.Algorithm, comp.Signer.PublicKey.Span, comp.NamespaceTag);
        }

        return _store.SignedRoots.TryGetResolution(key, out var res) ? res : null;
    }

    /// <summary>
    /// Resolves an explicit fork conflict by verifying the merged checkpoint DAG &amp; compartment binding,
    /// synchronizing live pager/committed state with the merged snapshot, and committing a pin-first
    /// multi-parent SignedRoot referencing ALL current fork heads (collapsing ForkSet cleanly back to 1 head).
    /// </summary>
    public async Task<PersistenceResult<CheckpointCommitResult>> ResolveForkMergeAsync(
        ulong compartmentId,
        ContentHash mergedCheckpointHash,
        CancellationToken cancellationToken = default)
    {
        if (!_store.T2Store.TryGet(mergedCheckpointHash, out var mergedObj)
            || !CheckpointSnapshot.TryDecodePayload(mergedObj.Payload.Span, out var mergedSnap, out _))
        {
            return PersistenceResult.Fail<CheckpointCommitResult>(PersistenceErrorCodes.UnknownCheckpoint);
        }

        if (mergedSnap.CompartmentId != compartmentId)
        {
            return PersistenceResult.Fail<CheckpointCommitResult>(PersistenceErrorCodes.UnknownCheckpoint);
        }

        if (!_store.VerifyCompleteDag(mergedCheckpointHash, out _))
        {
            return PersistenceResult.Fail<CheckpointCommitResult>(PersistenceErrorCodes.CheckpointCorrupted);
        }

        ManagedCompartment comp;
        SignedRootKey key;
        SigningKeyPair signer;
        uint nsTag;
        byte[] storageKey;
        lock (_gate)
        {
            if (!_compartments.TryGetValue(compartmentId, out comp!))
            {
                return PersistenceResult.Fail<CheckpointCommitResult>(PersistenceErrorCodes.UnknownCheckpoint);
            }

            signer = comp.Signer;
            nsTag = comp.NamespaceTag;
            storageKey = (byte[])comp.StorageKey.Clone();
            key = SignedRootKey.Compute(signer.Algorithm, signer.PublicKey.Span, nsTag);
        }

        if (!_store.SignedRoots.TryGetResolution(key, out var frontier) || frontier is null || frontier.Heads.Count == 0)
        {
            return PersistenceResult.Fail<CheckpointCommitResult>(PersistenceErrorCodes.UnknownCheckpoint);
        }

        // Load & synchronize merged checkpoint's region table & cap table before committing merge root!
        var tablesRes = await LoadCheckpointTablesAsync(mergedSnap, storageKey, cancellationToken).ConfigureAwait(false);
        if (!tablesRes.Succeeded)
        {
            return PersistenceResult.Fail<CheckpointCommitResult>(tablesRes.ErrorCode);
        }

        var (regions, caps, _, _) = tablesRes.Value;
        var applyRes = await ApplyRecoveredRegionsAsync(compartmentId, regions, cancellationToken).ConfigureAwait(false);
        if (!applyRes.Succeeded)
        {
            return PersistenceResult.Fail<CheckpointCommitResult>(applyRes.ErrorCode);
        }

        var parentRootHashes = new ContentHash[frontier.Heads.Count];
        for (var i = 0; i < frontier.Heads.Count; i++)
        {
            parentRootHashes[i] = frontier.Heads[i].Hash;
        }

        var mergeEpoch = frontier.MaxSeqEpoch + 1;
        var nowTicks = _clockProvider();
        var mergeRoot = HermjollObject.CreateSignedRoot(
            mergedCheckpointHash,
            parentRootHashes,
            mergeEpoch,
            nowTicks,
            signer,
            namespaceTag: nsTag);

        var commitRes = _store.CommitSignedRoot(compartmentId, mergeRoot, requiredTargetDagRoot: mergedCheckpointHash);
        if (!commitRes.Succeeded)
        {
            return PersistenceResult.Fail<CheckpointCommitResult>(commitRes.ErrorCode);
        }

        List<(ContentHash CheckpointHash, ContentHash SignedRootHash)>? toUnpin;
        lock (_gate)
        {
            comp.CheckpointSeq = mergeEpoch;
            comp.LatestCheckpointHash = mergedCheckpointHash;
            comp.LatestSignedRootHash = mergeRoot.Hash;
            comp.CommittedRegions.Clear();
            for (var i = 0; i < regions.Length; i++)
            {
                comp.CommittedRegions[regions[i].RegionId] = regions[i];
            }

            comp.PersistedCapabilities.Clear();
            comp.PersistedCapabilities.AddRange(caps);
            toUnpin = RecordRetentionLocked(comp, mergedCheckpointHash, mergeRoot.Hash);
        }

        UnpinEvictedCheckpointsOutsideLock(toUnpin);

        return PersistenceResult.Ok(new CheckpointCommitResult(
            compartmentId,
            mergedCheckpointHash,
            mergeRoot.Hash,
            mergeEpoch,
            mergedSnap.RegionCount,
            mergedSnap.DirtyRegionCount,
            mergedSnap.DeltaLogAnchorSeq,
            mergedSnap));
    }

    /// <summary>
    /// Synchronous convenience wrapper for <see cref="ResolveForkMergeAsync"/>.
    /// </summary>
    public PersistenceResult<CheckpointCommitResult> ResolveForkMerge(
        ulong compartmentId,
        ContentHash mergedCheckpointHash) =>
        ResolveForkMergeAsync(compartmentId, mergedCheckpointHash).GetAwaiter().GetResult();

    /// <summary>
    /// Deterministic &amp; idempotent power-loss recovery procedure (SPEC-HERMJOLLOS-ORTHOGONAL-PERSISTENCE Section 3.2):
    /// 1. Scans durable T2 SignedRoot journal (truncating torn tail) enforcing strict signer+namespace binding.
    /// 2. Detects &amp; surfaces ERR(ForkConflict) if multiple concurrent valid heads exist.
    /// 3. Loads highest valid SignedRoot passing VerifyCompleteDag, "HCHK" validation, and IsaValidator.
    /// 4. Validates &amp; recovers "HDLT" delta journal BEFORE mutating live pager/TileEngine state, seeding the
    ///    post-recovery sequence floor >= max(HighestLogSeq, DeltaLogAnchorSeq).
    /// 5. Idempotently re-pins recovered checkpoint &amp; SignedRoot in PinSet, lazily binds regions (HotChip to T0,
    ///    cold demand-paged), and safely re-binds OsCaps (zero dangling ephemeral hardware pointers!).
    /// </summary>
    public async Task<PersistenceResult<PowerLossRecoveryResult>> RecoverAfterPowerLossAsync(
        ulong compartmentId,
        CapabilityTable? targetCapabilityTable = null,
        Func<string, OsResourceKind, CapPermissions, OsCap?>? logicalServiceBinder = null,
        bool requireCodeBundleInStore = false,
        CancellationToken cancellationToken = default)
    {
        ManagedCompartment comp;
        byte[] storageKey;
        SignedRootKey rootKey;
        lock (_gate)
        {
            if (!_compartments.TryGetValue(compartmentId, out comp!))
            {
                return PersistenceResult.Fail<PowerLossRecoveryResult>(PersistenceErrorCodes.UnknownCheckpoint);
            }

            storageKey = (byte[])comp.StorageKey.Clone();
            rootKey = SignedRootKey.Compute(comp.Signer.Algorithm, comp.Signer.PublicKey.Span, comp.NamespaceTag);
        }

        // Step 1: Scan durable SignedRoot journal (truncating any torn Phase-2 crash tail) with strict signer+namespace binding!
        var journalEntries = _store.ScanSignedRootJournal(truncateTornTail: true);
        var candidateRoots = new List<HermjollObject>();
        var seenRoots = new HashSet<ContentHash>();

        for (var i = 0; i < journalEntries.Count; i++)
        {
            if (journalEntries[i].CompartmentId != compartmentId)
            {
                continue;
            }

            var rootHash = journalEntries[i].SignedRootHash;
            if (!seenRoots.Add(rootHash))
            {
                continue;
            }

            try
            {
                if (_store.T2Store.TryGet(rootHash, out var obj)
                    && obj.Header.Kind == ObjectKind.SignedRoot
                    && obj.SignedRoot is not null
                    && !obj.IsEncrypted
                    && HermjollObjectCodec.VerifySignedRootSignature(obj)
                    && SignedRootKey.FromObject(obj) == rootKey)
                {
                    _store.SignedRoots.TryIngest(obj, _store.T2Store);
                    candidateRoots.Add(obj);
                }
            }
            catch (StoreException)
            {
                // Corrupt candidate ignored; recovery falls back to highest intact SignedRoot.
            }
        }

        // Also inspect current SignedRootTable resolution (e.g., if synced from peers or in-memory).
        if (_store.SignedRoots.TryGetResolution(rootKey, out var resolution) && resolution is not null)
        {
            if (resolution.IsForked)
            {
                return PersistenceResult.Fail<PowerLossRecoveryResult>(PersistenceErrorCodes.ForkConflict);
            }

            for (var i = 0; i < resolution.Heads.Count; i++)
            {
                if (seenRoots.Add(resolution.Heads[i].Hash))
                {
                    candidateRoots.Add(resolution.Heads[i]);
                }
            }
        }

        if (candidateRoots.Count == 0)
        {
            return PersistenceResult.Fail<PowerLossRecoveryResult>(PersistenceErrorCodes.UnknownCheckpoint);
        }

        // Step 2: Pick highest-epoch valid SignedRoot passing VerifyCompleteDag and "HCHK" validation.
        candidateRoots.Sort(static (a, b) => b.SignedRoot!.Header.SeqEpoch.CompareTo(a.SignedRoot!.Header.SeqEpoch));

        HermjollObject? chosenRoot = null;
        ContentHash chosenCheckpointHash = ContentHash.Zero;
        CheckpointSnapshot? chosenSnapshot = null;

        for (var i = 0; i < candidateRoots.Count; i++)
        {
            var cand = candidateRoots[i];
            if (cand.Links.Length == 0)
            {
                continue;
            }

            var chkHash = cand.Links.Span[0];
            if (!_store.VerifyCompleteDag(chkHash, out _))
            {
                continue;
            }

            if (!_store.T2Store.TryGet(chkHash, out var chkObj))
            {
                continue;
            }

            if (!CheckpointSnapshot.TryDecodePayload(chkObj.Payload.Span, out var snap, out _))
            {
                continue;
            }

            if (snap.CompartmentId != compartmentId)
            {
                continue;
            }

            chosenRoot = cand;
            chosenCheckpointHash = chkHash;
            chosenSnapshot = snap;
            break;
        }

        if (chosenRoot is null || chosenSnapshot is null)
        {
            return PersistenceResult.Fail<PowerLossRecoveryResult>(PersistenceErrorCodes.CheckpointCorrupted);
        }

        // Step 3: Re-validate CodeBundle via LbcCodec + IsaValidator if present or required.
        if (chosenSnapshot.CodeBundleHash != ContentHash.Zero)
        {
            if (_store.T2Store.TryGet(chosenSnapshot.CodeBundleHash, out var codeObj))
            {
                if (codeObj.Header.Kind != ObjectKind.CodeBundle
                    || codeObj.IsEncrypted
                    || HermjollObjectCodec.ComputeHash(codeObj.RawEnvelope.Span) != chosenSnapshot.CodeBundleHash)
                {
                    return PersistenceResult.Fail<PowerLossRecoveryResult>(PersistenceErrorCodes.CheckpointCorrupted);
                }

                var decoded = LbcCodec.Decode(codeObj.Payload.Span);
                if (!decoded.IsSuccess || decoded.Value is null)
                {
                    return PersistenceResult.Fail<PowerLossRecoveryResult>(PersistenceErrorCodes.CheckpointCorrupted);
                }

                var validated = IsaValidator.Validate(decoded.Value, ValidationOptions.Default);
                if (!validated.IsSuccess)
                {
                    return PersistenceResult.Fail<PowerLossRecoveryResult>(PersistenceErrorCodes.CheckpointCorrupted);
                }
            }
            else if (requireCodeBundleInStore)
            {
                return PersistenceResult.Fail<PowerLossRecoveryResult>(PersistenceErrorCodes.CheckpointCorrupted);
            }
        }

        // Step 4: Load & decrypt region_table_root & cap_table_root AND verify HDLT delta journal BEFORE mutating live T0 state!
        var tablesRes = await LoadCheckpointTablesAsync(chosenSnapshot, storageKey, cancellationToken).ConfigureAwait(false);
        if (!tablesRes.Succeeded)
        {
            return PersistenceResult.Fail<PowerLossRecoveryResult>(tablesRes.ErrorCode);
        }

        var deltaRes = _deltaJournal.ReadAndRecover(
            compartmentIdFilter: compartmentId,
            afterSeq: chosenSnapshot.DeltaLogAnchorSeq,
            truncateTornTail: true);
        if (!deltaRes.Succeeded || deltaRes.Value is null)
        {
            return PersistenceResult.Fail<PowerLossRecoveryResult>(deltaRes.ErrorCode);
        }

        // Seed monotonic sequence floor so post-reboot appends NEVER reset below DeltaLogAnchorSeq!
        var floorSeq = Math.Max(deltaRes.Value.HighestLogSeq, chosenSnapshot.DeltaLogAnchorSeq);
        _deltaJournal.SeedSequenceFloor(compartmentId, floorSeq);

        // Idempotently ensure recovered checkpoint & SignedRoot are pinned in PinSet (guards against Phase-2 crash before pin).
        var repinChk = _store.TryPinRoot(compartmentId, new PinRecord(chosenCheckpointHash, PinKind.RecursiveDag));
        if (!repinChk.Succeeded)
        {
            return PersistenceResult.Fail<PowerLossRecoveryResult>(repinChk.ErrorCode);
        }

        var repinRoot = _store.TryPinRoot(compartmentId, new PinRecord(chosenRoot.Hash, PinKind.LocalPersistent));
        if (!repinRoot.Succeeded)
        {
            return PersistenceResult.Fail<PowerLossRecoveryResult>(repinRoot.ErrorCode);
        }

        // Step 5: Lazily bind regions (HotChip restored immediately into T0; cold regions demand-paged).
        var (regions, caps, _, _) = tablesRes.Value;
        var applyRes = await ApplyRecoveredRegionsAsync(compartmentId, regions, cancellationToken).ConfigureAwait(false);
        if (!applyRes.Succeeded)
        {
            return PersistenceResult.Fail<PowerLossRecoveryResult>(applyRes.ErrorCode);
        }

        var (hotRestored, coldDemandPaged) = applyRes.Value;

        // Step 6: Re-bind persisted capabilities safely (zero dangling ephemeral hardware pointers!).
        var boundCaps = RebindPersistedCapabilities(caps, targetCapabilityTable, logicalServiceBinder);

        lock (_gate)
        {
            comp.CodeBundleHash = chosenSnapshot.CodeBundleHash;
            comp.CheckpointSeq = chosenSnapshot.CheckpointSeq;
            comp.LatestCheckpointHash = chosenCheckpointHash;
            comp.LatestSignedRootHash = chosenRoot.Hash;
            comp.CommittedRegions.Clear();
            for (var i = 0; i < regions.Length; i++)
            {
                comp.CommittedRegions[regions[i].RegionId] = regions[i];
            }

            comp.PersistedCapabilities.Clear();
            comp.PersistedCapabilities.AddRange(caps);
        }

        return PersistenceResult.Ok(new PowerLossRecoveryResult(
            compartmentId,
            chosenCheckpointHash,
            chosenRoot.Hash,
            chosenSnapshot,
            hotRestored,
            coldDemandPaged,
            deltaRes.Value.Records,
            deltaRes.Value.ReplayLog,
            deltaRes.Value.ReplayPlayer,
            deltaRes.Value.TornTailBytesTruncated,
            boundCaps));
    }

    private PersistenceCapability MintCapabilityInternal(PersistenceCapScope scope, ulong scopeId, CapPermissions perms)
    {
        lock (_gate)
        {
            var id = _nextCapId++;
            var rec = new MintedCapRecord
            {
                CapId = id,
                Scope = scope,
                ScopeId = scopeId,
                Generation = 1,
                Permissions = perms,
            };
            _capabilities[id] = rec;
            return new PersistenceCapability(id, scope, scopeId, rec.Generation, perms);
        }
    }

    private PersistenceResult<CheckpointCommitResult> ExecuteCheckpointCore(
        ulong compartmentId,
        CheckpointFlags extraFlags,
        ulong? explicitClockTicks,
        bool alreadyFrozenByCaller,
        out List<ContentHash> blocksToReplicate,
        out int maxTargetRf,
        out SigningKeyPair? ownerSigner)
    {
        blocksToReplicate = [];
        maxTargetRf = 1;
        ownerSigner = null;

        ManagedCompartment comp;
        CapabilityToken controlCap;
        byte[] storageKey;
        bool encryptRegions;
        ContentHash codeBundleHash;
        ContentHash prevChkHash;
        ContentHash prevRootHash;
        ulong nextSeq;
        uint nsTag;
        SigningKeyPair signer;
        SignedRootKey rootKey;
        Dictionary<byte, PersistedRegionRecord> workingRegions;
        PersistedCapabilityRecord[] capsSnapshot;

        lock (_gate)
        {
            if (!_compartments.TryGetValue(compartmentId, out comp!))
            {
                return PersistenceResult.Fail<CheckpointCommitResult>(PersistenceErrorCodes.UnknownCheckpoint);
            }

            controlCap = comp.ControlCap;
            storageKey = (byte[])comp.StorageKey.Clone();
            encryptRegions = comp.EncryptRegions;
            codeBundleHash = comp.CodeBundleHash;
            prevChkHash = comp.LatestCheckpointHash;
            prevRootHash = comp.LatestSignedRootHash;
            nextSeq = comp.CheckpointSeq + 1;
            nsTag = comp.NamespaceTag;
            signer = comp.Signer;
            ownerSigner = signer;
            rootKey = SignedRootKey.Compute(signer.Algorithm, signer.PublicKey.Span, nsTag);
            workingRegions = new Dictionary<byte, PersistedRegionRecord>(comp.CommittedRegions);
            capsSnapshot = [.. comp.PersistedCapabilities];
        }

        // Prevent silently clobbering an unresolved fork conflict.
        if (_store.SignedRoots.TryGetResolution(rootKey, out var existingFrontier)
            && existingFrontier is not null
            && existingFrontier.IsForked)
        {
            return PersistenceResult.Fail<CheckpointCommitResult>(PersistenceErrorCodes.ForkConflict);
        }

        var frozeHere = false;
        var newlyWrittenDirty = new List<(byte RegionId, ContentHash Hash, ReadCap? ReadCap, HermjollObject? PlainObj)>();

        try
        {
            // Phase 1: Quiesce compartment via FreezeCompartment and stage ONLY dirty regions to T2.
            if (!alreadyFrozenByCaller
                && _compartmentManager is not null
                && _compartmentManager.TryGetCompartment(compartmentId, out _))
            {
                var freezeRes = _compartmentManager.FreezeCompartment(controlCap, compartmentId);
                if (!freezeRes.Succeeded)
                {
                    return PersistenceResult.Fail<CheckpointCommitResult>(PersistenceErrorCodes.CheckpointCorrupted);
                }

                frozeHere = true;
            }

            // O(dirty_regions): retrieve ONLY dirty region IDs (never re-serializing clean regions!).
            var dirtyRegionIds = _pager.GetDirtyRegionIds(compartmentId);

            // Reconcile newly registered or spilled regions without losing any spilled H2 hashes!
            var allTrackedRegions = _pager.SnapshotCompartmentRegions(compartmentId);
            var dirtySet = new HashSet<byte>(dirtyRegionIds);
            for (var i = 0; i < allTrackedRegions.Count; i++)
            {
                var r = allTrackedRegions[i];
                if (!workingRegions.TryGetValue(r.RegionId, out var prev))
                {
                    if (r.LastCommittedHash != ContentHash.Zero && !r.IsDirty && _store.T2Store.Contains(r.LastCommittedHash))
                    {
                        workingRegions[r.RegionId] = new PersistedRegionRecord(
                            r.RegionId,
                            r.TileId,
                            r.PinClass,
                            r.SlotCount,
                            r.TargetReplicationFactor,
                            r.LastCommittedHash,
                            r.ReadCap);
                    }
                    else
                    {
                        dirtySet.Add(r.RegionId);
                    }
                }
                else if (!dirtySet.Contains(r.RegionId))
                {
                    // Adopt any updated spilled hash if a region was spilled to T2 since the prior checkpoint!
                    var adoptedHash = r.LastCommittedHash != ContentHash.Zero && r.LastCommittedHash != prev.RegionImageHash && _store.T2Store.Contains(r.LastCommittedHash)
                        ? r.LastCommittedHash
                        : prev.RegionImageHash;
                    var adoptedCap = adoptedHash == prev.RegionImageHash ? prev.ReadCap : r.ReadCap;
                    workingRegions[r.RegionId] = prev with
                    {
                        TileId = r.TileId,
                        PinClass = r.PinClass,
                        SlotCount = adoptedHash == prev.RegionImageHash ? prev.SlotCount : r.SlotCount,
                        TargetReplicationFactor = r.TargetReplicationFactor,
                        RegionImageHash = adoptedHash,
                        ReadCap = adoptedCap,
                    };
                }
            }

            foreach (var regionId in dirtySet)
            {
                _pager.TryGetEntry(compartmentId, regionId, out var rEntry);
                var pinClass = rEntry?.PinClass ?? PinClass.WarmRam;
                var targetRf = rEntry?.TargetReplicationFactor ?? 1;

                // Fast path: if dirty region was already encrypted & spilled to T2 under SRAM pressure,
                // adopt its already-stored (LastCommittedHash, ReadCap) directly without re-encrypting!
                if (rEntry is not null
                    && !rEntry.IsResidentT0
                    && rEntry.HasSpilledHashReady
                    && rEntry.LastCommittedHash != ContentHash.Zero
                    && (!encryptRegions || rEntry.ReadCap.HasValue)
                    && _store.T2Store.Contains(rEntry.LastCommittedHash))
                {
                    workingRegions[regionId] = new PersistedRegionRecord(
                        regionId,
                        rEntry.TileId,
                        pinClass,
                        rEntry.SlotCount,
                        targetRf,
                        rEntry.LastCommittedHash,
                        rEntry.ReadCap);
                    newlyWrittenDirty.Add((regionId, rEntry.LastCommittedHash, rEntry.ReadCap, null));
                    blocksToReplicate.Add(rEntry.LastCommittedHash);
                    continue;
                }

                var captureRes = _pager.CaptureRegionImageForCheckpoint(compartmentId, regionId);
                if (!captureRes.Succeeded || captureRes.Value is null)
                {
                    return PersistenceResult.Fail<CheckpointCommitResult>(captureRes.ErrorCode);
                }

                var writeRes = _store.WriteRegionImage(compartmentId, captureRes.Value, encrypt: encryptRegions);
                if (!writeRes.Succeeded)
                {
                    return PersistenceResult.Fail<CheckpointCommitResult>(writeRes.ErrorCode);
                }

                workingRegions[regionId] = new PersistedRegionRecord(
                    regionId,
                    captureRes.Value.SourceTileId,
                    pinClass,
                    (uint)captureRes.Value.SlotCount,
                    targetRf,
                    writeRes.Value.Hash,
                    writeRes.Value.ReadCap);

                newlyWrittenDirty.Add((regionId, writeRes.Value.Hash, writeRes.Value.ReadCap, writeRes.Value.PlaintextObject));
                blocksToReplicate.Add(writeRes.Value.Hash);
            }

            // Build canonical region_table_root & cap_table_root (encrypted when EncryptRegions == true).
            var orderedRegions = new PersistedRegionRecord[workingRegions.Count];
            var idx = 0;
            foreach (var rec in workingRegions.Values)
            {
                orderedRegions[idx++] = rec;
                if (rec.TargetReplicationFactor > maxTargetRf)
                {
                    maxTargetRf = rec.TargetReplicationFactor;
                }
            }

            Array.Sort(orderedRegions, static (a, b) => a.RegionId.CompareTo(b.RegionId));

            var regionTableBytes = CheckpointSnapshot.EncodeRegionTable(orderedRegions);
            var capTableBytes = CheckpointSnapshot.EncodeCapTable(capsSnapshot);

            var regionTablePlainObj = HermjollObject.CreateRawLeaf(regionTableBytes);
            var capTablePlainObj = HermjollObject.CreateRawLeaf(capTableBytes);

            ContentHash regionTableRoot;
            ContentHash capTableRoot;
            ReadOnlyMemory<byte> sealedKeyBag = ReadOnlyMemory<byte>.Empty;
            var flags = extraFlags;

            if (encryptRegions)
            {
                flags |= CheckpointFlags.IsEncryptedReadCap;

                var encRegRes = _store.StoreEncryptedObject(compartmentId, regionTablePlainObj, powerCutPhase: PowerCutPhase.Phase1RegionWrite);
                if (!encRegRes.Succeeded)
                {
                    return PersistenceResult.Fail<CheckpointCommitResult>(encRegRes.ErrorCode);
                }

                var encCapRes = _store.StoreEncryptedObject(compartmentId, capTablePlainObj, powerCutPhase: PowerCutPhase.Phase1RegionWrite);
                if (!encCapRes.Succeeded)
                {
                    return PersistenceResult.Fail<CheckpointCommitResult>(encCapRes.ErrorCode);
                }

                // Wrap ciphertext hashes in an opaque-hash StructNode so PinSet.RecursiveDag & VerifyCompleteDag
                // transitively protect and verify every ciphertext RegionImage with ZERO plaintext exposure!
                var regionWrapperLinks = new ContentHash[1 + orderedRegions.Length];
                regionWrapperLinks[0] = encRegRes.Value.CiphertextHash;
                for (var i = 0; i < orderedRegions.Length; i++)
                {
                    regionWrapperLinks[i + 1] = orderedRegions[i].RegionImageHash;
                }

                var regionWrapperRes = StoreLinkedHashTree(compartmentId, regionWrapperLinks);
                if (!regionWrapperRes.Succeeded)
                {
                    return PersistenceResult.Fail<CheckpointCommitResult>(regionWrapperRes.ErrorCode);
                }

                regionTableRoot = regionWrapperRes.Value;
                capTableRoot = encCapRes.Value.CiphertextHash;
                sealedKeyBag = CheckpointSnapshot.SealTableReadCaps(
                    storageKey,
                    compartmentId,
                    nextSeq,
                    encRegRes.Value.ReadCap,
                    encCapRes.Value.ReadCap);

                blocksToReplicate.Add(encRegRes.Value.CiphertextHash);
                blocksToReplicate.Add(encCapRes.Value.CiphertextHash);
                blocksToReplicate.Add(regionTableRoot);
            }
            else
            {
                var regPutRes = _store.StorePlaintextObject(compartmentId, regionTablePlainObj, PowerCutPhase.Phase1RegionWrite);
                if (!regPutRes.Succeeded)
                {
                    return PersistenceResult.Fail<CheckpointCommitResult>(regPutRes.ErrorCode);
                }

                var capPutRes = _store.StorePlaintextObject(compartmentId, capTablePlainObj, PowerCutPhase.Phase1RegionWrite);
                if (!capPutRes.Succeeded)
                {
                    return PersistenceResult.Fail<CheckpointCommitResult>(capPutRes.ErrorCode);
                }

                var regionWrapperLinks = new ContentHash[1 + orderedRegions.Length];
                regionWrapperLinks[0] = regPutRes.Value;
                for (var i = 0; i < orderedRegions.Length; i++)
                {
                    regionWrapperLinks[i + 1] = orderedRegions[i].RegionImageHash;
                }

                var regionWrapperRes = StoreLinkedHashTree(compartmentId, regionWrapperLinks);
                if (!regionWrapperRes.Succeeded)
                {
                    return PersistenceResult.Fail<CheckpointCommitResult>(regionWrapperRes.ErrorCode);
                }

                regionTableRoot = regionWrapperRes.Value;
                capTableRoot = capPutRes.Value;
                blocksToReplicate.Add(regPutRes.Value);
                blocksToReplicate.Add(capPutRes.Value);
                blocksToReplicate.Add(regionTableRoot);
            }

            var clockTicks = explicitClockTicks ?? _clockProvider();
            var deltaAnchorSeq = _deltaJournal.GetLastSequence(compartmentId);

            var snapshot = new CheckpointSnapshot(
                CheckpointSnapshot.CurrentVersion,
                flags,
                compartmentId,
                nextSeq,
                clockTicks,
                prevChkHash,
                codeBundleHash,
                regionTableRoot,
                capTableRoot,
                deltaAnchorSeq,
                RegionCount: (uint)orderedRegions.Length,
                DirtyRegionCount: (uint)newlyWrittenDirty.Count,
                SealedKeyBag: sealedKeyBag);

            var chkLinks = BuildCheckpointLinks(regionTableRoot, capTableRoot, codeBundleHash);
            var chkObj = HermjollObject.CreateStructNode(chkLinks, snapshot.EncodePayload());
            var putChkRes = _store.StorePlaintextObject(compartmentId, chkObj, PowerCutPhase.Phase1RegionWrite);
            if (!putChkRes.Succeeded)
            {
                return PersistenceResult.Fail<CheckpointCommitResult>(putChkRes.ErrorCode);
            }

            blocksToReplicate.Add(chkObj.Hash);

            // Resume compartment immediately once Phase-1 staging completes!
            if (frozeHere && _compartmentManager is not null)
            {
                _compartmentManager.ResumeCompartment(controlCap, compartmentId);
                frozeHere = false;
            }

            // Phase 2: Pin-first atomic PQ-signed SignedRoot commit + durable HSRJ append + HDLT truncation!
            ReadOnlySpan<ContentHash> prevRoots = prevRootHash == ContentHash.Zero ? [] : [prevRootHash];
            var signedRoot = HermjollObject.CreateSignedRoot(
                chkObj.Hash,
                prevRoots,
                nextSeq,
                clockTicks,
                signer,
                namespaceTag: nsTag);

            var commitRootRes = _store.CommitSignedRoot(
                compartmentId,
                signedRoot,
                requiredTargetDagRoot: chkObj.Hash,
                targetReplicationFactor: maxTargetRf);
            if (!commitRootRes.Succeeded)
            {
                return PersistenceResult.Fail<CheckpointCommitResult>(commitRootRes.ErrorCode);
            }

            blocksToReplicate.Add(signedRoot.Hash);

            // Clear dirty flags ONLY after Phase-2 commit succeeds!
            for (var i = 0; i < newlyWrittenDirty.Count; i++)
            {
                var d = newlyWrittenDirty[i];
                _pager.MarkCleanCommitted(compartmentId, d.RegionId, d.Hash, d.ReadCap, d.PlainObj);
            }

            List<(ContentHash CheckpointHash, ContentHash SignedRootHash)>? toUnpin;
            lock (_gate)
            {
                comp.CheckpointSeq = nextSeq;
                comp.LatestCheckpointHash = chkObj.Hash;
                comp.LatestSignedRootHash = signedRoot.Hash;
                comp.CommittedRegions.Clear();
                for (var i = 0; i < orderedRegions.Length; i++)
                {
                    comp.CommittedRegions[orderedRegions[i].RegionId] = orderedRegions[i];
                }

                toUnpin = RecordRetentionLocked(comp, chkObj.Hash, signedRoot.Hash);
            }

            // Unpin expired retention entries strictly OUTSIDE _gate (O(1), deferred GC)!
            UnpinEvictedCheckpointsOutsideLock(toUnpin);

            if (deltaAnchorSeq > 0)
            {
                _deltaJournal.TruncateUpTo(compartmentId, deltaAnchorSeq);
            }

            return PersistenceResult.Ok(new CheckpointCommitResult(
                compartmentId,
                chkObj.Hash,
                signedRoot.Hash,
                nextSeq,
                snapshot.RegionCount,
                snapshot.DirtyRegionCount,
                deltaAnchorSeq,
                snapshot));
        }
        finally
        {
            if (frozeHere && _compartmentManager is not null)
            {
                _compartmentManager.ResumeCompartment(controlCap, compartmentId);
            }
        }
    }

    private PersistenceResult<ContentHash> StoreLinkedHashTree(ulong compartmentId, ContentHash[] links)
    {
        if (links.Length <= MaxLinksPerStructNode)
        {
            var node = HermjollObject.CreateStructNode(links, []);
            return _store.StorePlaintextObject(compartmentId, node, PowerCutPhase.Phase1RegionWrite);
        }

        // Chunk large link lists into balanced StructNode fan-out so envelope stays strictly <= 64 KiB.
        var childHashes = new List<ContentHash>((links.Length / MaxLinksPerStructNode) + 1);
        for (var offset = 0; offset < links.Length; offset += MaxLinksPerStructNode)
        {
            var len = Math.Min(MaxLinksPerStructNode, links.Length - offset);
            var chunkNode = HermjollObject.CreateStructNode(links.AsSpan(offset, len), []);
            var putRes = _store.StorePlaintextObject(compartmentId, chunkNode, PowerCutPhase.Phase1RegionWrite);
            if (!putRes.Succeeded)
            {
                return putRes;
            }

            childHashes.Add(putRes.Value);
        }

        var rootNode = HermjollObject.CreateStructNode(childHashes.ToArray(), []);
        return _store.StorePlaintextObject(compartmentId, rootNode, PowerCutPhase.Phase1RegionWrite);
    }

    private ContentHash[] BuildCheckpointLinks(
        ContentHash regionTableRoot,
        ContentHash capTableRoot,
        ContentHash codeBundleHash)
    {
        if (codeBundleHash != ContentHash.Zero && _store.T2Store.Contains(codeBundleHash))
        {
            return [regionTableRoot, capTableRoot, codeBundleHash];
        }

        return [regionTableRoot, capTableRoot];
    }

    private async Task<PersistenceResult<(
        ImmutableArray<PersistedRegionRecord> Regions,
        ImmutableArray<PersistedCapabilityRecord> Caps,
        ReadCap? RegionTableCap,
        ReadCap? CapTableCap)>> LoadCheckpointTablesAsync(
        CheckpointSnapshot snapshot,
        byte[] storageKey,
        CancellationToken cancellationToken)
    {
        ReadCap? regionTableCap = null;
        ReadCap? capTableCap = null;

        if (snapshot.IsEncryptedReadCap)
        {
            if (!CheckpointSnapshot.TryUnsealTableReadCaps(
                    storageKey,
                    snapshot.CompartmentId,
                    snapshot.CheckpointSeq,
                    snapshot.SealedKeyBag.Span,
                    out var unsealedRegCap,
                    out var unsealedCapCap))
            {
                return PersistenceResult.Fail<(ImmutableArray<PersistedRegionRecord>, ImmutableArray<PersistedCapabilityRecord>, ReadCap?, ReadCap?)>(
                    PersistenceErrorCodes.CheckpointCorrupted);
            }

            regionTableCap = unsealedRegCap;
            capTableCap = unsealedCapCap;
        }

        // Resolve the first link inside region_table_root wrapper StructNode (holding the region table blob).
        var wrapperRes = await _store.ReadVerifiedObjectAsync(
            snapshot.RegionTableRoot,
            readCap: null,
            FreshnessMode.StaleWhileRevalidate,
            cancellationToken).ConfigureAwait(false);
        if (!wrapperRes.Succeeded || wrapperRes.Value is null || wrapperRes.Value.Links.Length == 0)
        {
            return PersistenceResult.Fail<(ImmutableArray<PersistedRegionRecord>, ImmutableArray<PersistedCapabilityRecord>, ReadCap?, ReadCap?)>(
                PersistenceErrorCodes.CheckpointCorrupted);
        }

        var regionTableBlobHash = wrapperRes.Value.Links.Span[0];
        if (regionTableCap.HasValue && regionTableBlobHash != regionTableCap.Value.Hash)
        {
            // Support chunked wrapper root if link count exceeded MaxLinksPerStructNode.
            var firstChild = await _store.ReadVerifiedObjectAsync(regionTableBlobHash, null, FreshnessMode.StaleWhileRevalidate, cancellationToken).ConfigureAwait(false);
            if (!firstChild.Succeeded || firstChild.Value is null || firstChild.Value.Links.Length == 0)
            {
                return PersistenceResult.Fail<(ImmutableArray<PersistedRegionRecord>, ImmutableArray<PersistedCapabilityRecord>, ReadCap?, ReadCap?)>(
                    PersistenceErrorCodes.CheckpointCorrupted);
            }

            regionTableBlobHash = firstChild.Value.Links.Span[0];
        }

        var regionTableRes = await _store.ReadVerifiedObjectAsync(
            regionTableBlobHash,
            regionTableCap,
            FreshnessMode.StaleWhileRevalidate,
            cancellationToken).ConfigureAwait(false);
        if (!regionTableRes.Succeeded || regionTableRes.Value is null
            || !CheckpointSnapshot.TryDecodeRegionTable(regionTableRes.Value.Payload.Span, out var regions))
        {
            return PersistenceResult.Fail<(ImmutableArray<PersistedRegionRecord>, ImmutableArray<PersistedCapabilityRecord>, ReadCap?, ReadCap?)>(
                PersistenceErrorCodes.CheckpointCorrupted);
        }

        var capTableRes = await _store.ReadVerifiedObjectAsync(
            snapshot.CapTableRoot,
            capTableCap,
            FreshnessMode.StaleWhileRevalidate,
            cancellationToken).ConfigureAwait(false);
        if (!capTableRes.Succeeded || capTableRes.Value is null
            || !CheckpointSnapshot.TryDecodeCapTable(capTableRes.Value.Payload.Span, out var caps))
        {
            return PersistenceResult.Fail<(ImmutableArray<PersistedRegionRecord>, ImmutableArray<PersistedCapabilityRecord>, ReadCap?, ReadCap?)>(
                PersistenceErrorCodes.CheckpointCorrupted);
        }

        return PersistenceResult.Ok((regions, caps, regionTableCap, capTableCap));
    }

    private async Task<PersistenceResult<(int HotRestored, int ColdDemandPaged)>> ApplyRecoveredRegionsAsync(
        ulong compartmentId,
        ImmutableArray<PersistedRegionRecord> regions,
        CancellationToken cancellationToken)
    {
        var hotRestored = 0;
        var coldDemandPaged = 0;

        for (var i = 0; i < regions.Length; i++)
        {
            var r = regions[i];
            if (r.PinClass == PinClass.HotChip)
            {
                _pager.RegisterRegion(
                    compartmentId,
                    r.RegionId,
                    r.TileId,
                    r.SlotCount,
                    r.PinClass,
                    r.RegionImageHash,
                    r.ReadCap,
                    isResidentT0: false,
                    isDirty: false,
                    targetReplicationFactor: r.TargetReplicationFactor);

                var faultRes = await HandleRegionFaultAsync(
                    compartmentId,
                    r.RegionId,
                    r.RegionImageHash,
                    r.ReadCap,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                if (!faultRes.Succeeded)
                {
                    return PersistenceResult.Fail<(int, int)>(faultRes.ErrorCode);
                }

                hotRestored++;
            }
            else
            {
                _pager.RegisterRegion(
                    compartmentId,
                    r.RegionId,
                    r.TileId,
                    r.SlotCount,
                    r.PinClass,
                    r.RegionImageHash,
                    r.ReadCap,
                    isResidentT0: false,
                    isDirty: false,
                    targetReplicationFactor: r.TargetReplicationFactor);
                coldDemandPaged++;
            }
        }

        return PersistenceResult.Ok((hotRestored, coldDemandPaged));
    }

    private static ImmutableArray<RecoveredCapabilityBinding> RebindPersistedCapabilities(
        ImmutableArray<PersistedCapabilityRecord> persistedCaps,
        CapabilityTable? targetTable,
        Func<string, OsResourceKind, CapPermissions, OsCap?>? logicalServiceBinder)
    {
        var builder = ImmutableArray.CreateBuilder<RecoveredCapabilityBinding>(persistedCaps.Length);

        for (var i = 0; i < persistedCaps.Length; i++)
        {
            var rec = persistedCaps[i];
            switch (rec.Kind)
            {
                case PersistedCapabilityKind.ReadCap when rec.ReadCap is ReadCap readCap:
                    {
                        var osCap = OsCap.FromReadCap(readCap, rec.DisplayLabel);
                        uint? handle = targetTable?.Insert(osCap);
                        builder.Add(new RecoveredCapabilityBinding(
                            rec.Kind,
                            rec.ResourceKind,
                            rec.DisplayLabel,
                            Rebound: true,
                            ErrorCode: PersistenceErrorCodes.None,
                            CapabilityHandle: handle,
                            ReboundCap: osCap));
                        break;
                    }

                case PersistedCapabilityKind.CapToken:
                    {
                        if (CapToken.TryDecode(rec.CapTokenBytes.Span, out var token, out var decodeErr))
                        {
                            var osCap = OsCap.FromToken(token, rec.DisplayLabel);
                            uint? handle = targetTable?.Insert(osCap);
                            builder.Add(new RecoveredCapabilityBinding(
                                rec.Kind,
                                rec.ResourceKind,
                                rec.DisplayLabel,
                                Rebound: true,
                                ErrorCode: PersistenceErrorCodes.None,
                                CapabilityHandle: handle,
                                ReboundCap: osCap));
                        }
                        else
                        {
                            builder.Add(new RecoveredCapabilityBinding(
                                rec.Kind,
                                rec.ResourceKind,
                                rec.DisplayLabel,
                                Rebound: false,
                                ErrorCode: decodeErr));
                        }

                        break;
                    }

                case PersistedCapabilityKind.LogicalService:
                    {
                        var rebound = logicalServiceBinder?.Invoke(rec.LogicalServiceName, rec.ResourceKind, rec.Permissions);
                        if (rebound is not null)
                        {
                            uint? handle = targetTable?.Insert(rebound);
                            builder.Add(new RecoveredCapabilityBinding(
                                rec.Kind,
                                rec.ResourceKind,
                                rec.DisplayLabel,
                                Rebound: true,
                                ErrorCode: PersistenceErrorCodes.None,
                                CapabilityHandle: handle,
                                ReboundCap: rebound));
                        }
                        else
                        {
                            builder.Add(new RecoveredCapabilityBinding(
                                rec.Kind,
                                rec.ResourceKind,
                                rec.DisplayLabel,
                                Rebound: false,
                                ErrorCode: CapErrorCodes.Revoked));
                        }

                        break;
                    }

                case PersistedCapabilityKind.EphemeralHardwareMarker:
                    {
                        // Ephemeral hardware device/actor caps NEVER persist dangling pointers across power cuts!
                        var errCode = rec.ResourceKind is OsResourceKind.Device or OsResourceKind.DisplaySurface
                            ? HardwareErrorCodes.DeviceDisconnected
                            : CapErrorCodes.Revoked;
                        builder.Add(new RecoveredCapabilityBinding(
                            rec.Kind,
                            rec.ResourceKind,
                            rec.DisplayLabel,
                            Rebound: false,
                            ErrorCode: errCode));
                        break;
                    }
            }
        }

        return builder.ToImmutable();
    }

    private List<(ContentHash CheckpointHash, ContentHash SignedRootHash)>? RecordRetentionLocked(
        ManagedCompartment comp,
        ContentHash checkpointHash,
        ContentHash signedRootHash)
    {
        comp.RetainedCheckpoints.Enqueue((checkpointHash, signedRootHash));
        List<(ContentHash CheckpointHash, ContentHash SignedRootHash)>? evicted = null;
        while (comp.RetainedCheckpoints.Count > _retainLatestCheckpoints)
        {
            var oldest = comp.RetainedCheckpoints.Dequeue();
            if (!comp.ExplicitUndoPins.Contains(oldest.CheckpointHash))
            {
                (evicted ??= []).Add(oldest);
            }
        }

        return evicted;
    }

    private void UnpinEvictedCheckpointsOutsideLock(List<(ContentHash CheckpointHash, ContentHash SignedRootHash)>? evicted)
    {
        if (evicted is null)
        {
            return;
        }

        for (var i = 0; i < evicted.Count; i++)
        {
            _store.UnpinRootDeferredGc(evicted[i].CheckpointHash);
            _store.UnpinRootDeferredGc(evicted[i].SignedRootHash);
        }
    }
}
