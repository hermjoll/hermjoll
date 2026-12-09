using System.Diagnostics.CodeAnalysis;
using Hermjoll.Network.CacheEngine.Cache;
using Hermjoll.Network.CacheEngine.Store;
using Laeradr.Isa.Model;
using Laeradr.Simulator;
using Laeradr.Simulator.Memory;
using Laeradr.Simulator.Tile;

namespace Hermjoll.OS.Persistence.ChipMem;

/// <summary>
/// Immutable O(1) residency snapshot for a single region managed across T0 Chip SRAM and T1 Host RAM.
/// </summary>
public sealed record RegionResidencyEntry(
    ulong CompartmentId,
    ushort TileId,
    byte RegionId,
    bool IsResidentT0,
    bool IsDirty,
    ulong LastAccessEpoch,
    ContentHash LastCommittedHash,
    ReadCap? ReadCap,
    PinClass PinClass,
    uint SlotCount,
    int TargetReplicationFactor = 1,
    bool HasSpilledHashReady = false);

/// <summary>
/// Telemetry counters for T0 Chip SRAM and T1 Host RAM paging activity.
/// </summary>
public sealed record ChipMemStats(
    ulong T0ResidentSlots,
    ulong T0ResidentBytes,
    long T0HitCount,
    long T0MissCount,
    long T0SpillCount,
    long T0RestoreCount,
    long T1ResidentBytes,
    long T1HitCount,
    long T1MissCount,
    long T1EvictionCount,
    int ActiveStalledFaults,
    int TotalDirtyRegions);

/// <summary>
/// Callback resolving a missing region from lower tiers (T2 Disk -> T3 FLIP Network).
/// </summary>
public delegate Task<PersistenceResult<RegionImage>> LowerTierRegionResolver(
    ulong compartmentId,
    byte regionId,
    ContentHash contentHash,
    ReadCap? readCap,
    CancellationToken cancellationToken);

/// <summary>
/// Callback persisting a spilled T0 region down to T2/T3 when evicted under SRAM pressure or explicit spill.
/// </summary>
public delegate PersistenceResult<(ContentHash Hash, ReadCap? ReadCap)> RegionSpillSink(
    ulong compartmentId,
    byte regionId,
    RegionImage image);

/// <summary>
/// Thread-safe T0 (Laeradr Chip SRAM) &lt;-&gt; T1 (Host RAM S3FifoCache) transparent zero-fixup RegionImage
/// pager with O(1) dirty-bit tracking, O(1) LRU eviction respecting HotChip pinning and compartment
/// max_node_slots budgets, atomic spill-before-evict durability, and cancellation-safe per-region fault isolation.
/// </summary>
public sealed class ChipMemPager
{
    private sealed class RegionFaultWaiter
    {
        public TaskCompletionSource Tcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // 0 = Waiting, 1 = Granted, 2 = Canceled
        public int State;
    }

    private sealed class MutableRegionState
    {
        public required ulong CompartmentId { get; init; }

        public required ushort TileId { get; set; }

        public required byte RegionId { get; init; }

        public bool IsResidentT0 { get; set; }

        public bool IsDirty { get; set; }

        public bool HasSpilledHashReady { get; set; }

        public ulong MutationVersion { get; set; }

        public ulong LastAccessEpoch { get; set; }

        public ContentHash LastCommittedHash { get; set; }

        public ReadCap? ReadCap { get; set; }

        public PinClass PinClass { get; set; } = PinClass.WarmRam;

        public uint SlotCount { get; set; }

        public int TargetReplicationFactor { get; set; } = 1;

        public RegionImage? StagedImage { get; set; }

        public LinkedListNode<byte>? T0LruNode { get; set; }

        public RegionResidencyEntry ToSnapshot() => new(
            CompartmentId,
            TileId,
            RegionId,
            IsResidentT0,
            IsDirty,
            LastAccessEpoch,
            LastCommittedHash,
            ReadCap,
            PinClass,
            SlotCount,
            TargetReplicationFactor,
            HasSpilledHashReady);
    }

    private sealed class CompartmentPagingState
    {
        public required ulong CompartmentId { get; init; }

        public ChipSimulator? Simulator { get; set; }

        public uint MaxNodeSlots { get; set; }

        public ushort DefaultTileId { get; set; }

        public uint T0UsedSlots { get; set; }

        public Dictionary<byte, MutableRegionState> Regions { get; } = [];

        public HashSet<byte> DirtyRegions { get; } = [];

        public LinkedList<byte> T0LruOrder { get; } = new();
    }

    private readonly Lock _gate = new();
    private readonly Lock _faultQueueGate = new();
    private readonly S3FifoCache _t1Cache;
    private readonly IPersistenceFaultInjector _faultInjector;
    private readonly Dictionary<ulong, CompartmentPagingState> _compartments = [];
    private readonly Dictionary<ContentHash, (ContentHash PlaintextHash, ReadCap? ExpectedCap)> _t1AliasIndex = [];
    private readonly HashSet<(ulong CompartmentId, byte RegionId)> _inFlightRegionFaults = [];
    private readonly Dictionary<(ulong CompartmentId, byte RegionId), Queue<RegionFaultWaiter>> _regionFaultWaiters = [];

    private ulong _accessEpoch;
    private long _t0HitCount;
    private long _t0MissCount;
    private long _t0SpillCount;
    private long _t0RestoreCount;
    private int _activeStalledFaults;

    public ChipMemPager(
        long t1RamMaxBytes = 16 * 1024 * 1024,
        IPersistenceFaultInjector? faultInjector = null)
    {
        _t1Cache = new S3FifoCache(t1RamMaxBytes);
        _faultInjector = faultInjector ?? NullPersistenceFaultInjector.Instance;
    }

    public S3FifoCache T1Cache => _t1Cache;

    public void RegisterCompartment(
        ulong compartmentId,
        ChipSimulator? simulator,
        uint maxNodeSlots,
        ushort defaultTileId = 0)
    {
        ArgumentOutOfRangeException.ThrowIfZero(maxNodeSlots);

        lock (_gate)
        {
            if (_compartments.TryGetValue(compartmentId, out var existing))
            {
                existing.Simulator = simulator;
                existing.MaxNodeSlots = maxNodeSlots;
                existing.DefaultTileId = defaultTileId;
                return;
            }

            _compartments[compartmentId] = new CompartmentPagingState
            {
                CompartmentId = compartmentId,
                Simulator = simulator,
                MaxNodeSlots = maxNodeSlots,
                DefaultTileId = defaultTileId,
            };
        }
    }

    public bool UpdateCompartmentSlotBudget(ulong compartmentId, uint maxNodeSlots)
    {
        ArgumentOutOfRangeException.ThrowIfZero(maxNodeSlots);

        lock (_gate)
        {
            if (!_compartments.TryGetValue(compartmentId, out var comp))
            {
                return false;
            }

            comp.MaxNodeSlots = maxNodeSlots;
            return true;
        }
    }

    public bool UnregisterCompartment(ulong compartmentId)
    {
        lock (_gate)
        {
            return _compartments.Remove(compartmentId);
        }
    }

    /// <summary>
    /// Registers or updates a region's T0 residency and metadata in O(1).
    /// </summary>
    public PersistenceResult RegisterRegion(
        ulong compartmentId,
        byte regionId,
        ushort tileId,
        uint slotCount,
        PinClass pinClass = PinClass.WarmRam,
        ContentHash lastCommittedHash = default,
        ReadCap? readCap = null,
        bool isResidentT0 = true,
        bool isDirty = false,
        RegionImage? liveImage = null,
        int targetReplicationFactor = 1)
    {
        if (pinClass is < PinClass.HotChip or > PinClass.ReplicatedNet || targetReplicationFactor < 1)
        {
            return PersistenceResult.Fail(PersistenceErrorCodes.RegionFaultFailed);
        }

        lock (_gate)
        {
            if (!_compartments.TryGetValue(compartmentId, out var comp))
            {
                return PersistenceResult.Fail(PersistenceErrorCodes.RegionFaultFailed);
            }

            var epoch = ++_accessEpoch;
            if (comp.Regions.TryGetValue(regionId, out var existing))
            {
                if (existing.IsResidentT0)
                {
                    comp.T0UsedSlots = comp.T0UsedSlots >= existing.SlotCount
                        ? comp.T0UsedSlots - existing.SlotCount
                        : 0u;
                    DetachLruLocked(comp, existing);
                }

                existing.TileId = tileId;
                existing.SlotCount = slotCount;
                existing.PinClass = pinClass;
                existing.TargetReplicationFactor = targetReplicationFactor;
                existing.LastAccessEpoch = epoch;
                existing.MutationVersion++;
                existing.HasSpilledHashReady = false;
                if (lastCommittedHash != ContentHash.Zero)
                {
                    existing.LastCommittedHash = lastCommittedHash;
                }

                if (readCap.HasValue)
                {
                    existing.ReadCap = readCap;
                }

                existing.IsResidentT0 = isResidentT0;
                existing.StagedImage = liveImage ?? existing.StagedImage;

                if (isResidentT0)
                {
                    comp.T0UsedSlots = checked(comp.T0UsedSlots + slotCount);
                    AttachLruTailLocked(comp, existing);
                }

                if (isDirty)
                {
                    existing.IsDirty = true;
                    comp.DirtyRegions.Add(regionId);
                }
                else
                {
                    existing.IsDirty = false;
                    comp.DirtyRegions.Remove(regionId);
                }

                return PersistenceResult.Ok();
            }

            var entry = new MutableRegionState
            {
                CompartmentId = compartmentId,
                TileId = tileId,
                RegionId = regionId,
                IsResidentT0 = isResidentT0,
                IsDirty = isDirty,
                HasSpilledHashReady = false,
                MutationVersion = 1,
                LastAccessEpoch = epoch,
                LastCommittedHash = lastCommittedHash,
                ReadCap = readCap,
                PinClass = pinClass,
                SlotCount = slotCount,
                TargetReplicationFactor = targetReplicationFactor,
                StagedImage = liveImage,
            };

            comp.Regions[regionId] = entry;
            if (isResidentT0)
            {
                comp.T0UsedSlots = checked(comp.T0UsedSlots + slotCount);
                AttachLruTailLocked(comp, entry);
            }

            if (isDirty)
            {
                comp.DirtyRegions.Add(regionId);
            }

            return PersistenceResult.Ok();
        }
    }

    /// <summary>
    /// Marks a region dirty in strict O(1) time (single hash-table lookup + dirty-set insert).
    /// </summary>
    public bool MarkDirty(
        ulong compartmentId,
        byte regionId,
        RegionImage? updatedImage = null,
        uint? updatedSlotCount = null)
    {
        lock (_gate)
        {
            if (!_compartments.TryGetValue(compartmentId, out var comp)
                || !comp.Regions.TryGetValue(regionId, out var entry))
            {
                return false;
            }

            if (updatedImage is not null)
            {
                entry.StagedImage = updatedImage;
                updatedSlotCount ??= (uint)updatedImage.SlotCount;
            }

            if (updatedSlotCount is uint newSlots && newSlots != entry.SlotCount)
            {
                if (entry.IsResidentT0)
                {
                    comp.T0UsedSlots = comp.T0UsedSlots >= entry.SlotCount
                        ? checked(comp.T0UsedSlots - entry.SlotCount + newSlots)
                        : newSlots;
                }

                entry.SlotCount = newSlots;
            }

            entry.IsDirty = true;
            entry.HasSpilledHashReady = false;
            entry.MutationVersion++;
            entry.LastAccessEpoch = ++_accessEpoch;
            comp.DirtyRegions.Add(regionId);
            if (entry.IsResidentT0)
            {
                MoveToLruTailLocked(comp, entry);
            }

            return true;
        }
    }

    /// <summary>
    /// Records an O(1) T0 access touch to refresh a region's LRU recency epoch.
    /// </summary>
    public bool TouchRegion(ulong compartmentId, byte regionId)
    {
        lock (_gate)
        {
            if (!_compartments.TryGetValue(compartmentId, out var comp)
                || !comp.Regions.TryGetValue(regionId, out var entry))
            {
                return false;
            }

            entry.LastAccessEpoch = ++_accessEpoch;
            if (entry.IsResidentT0)
            {
                _t0HitCount++;
                MoveToLruTailLocked(comp, entry);
            }

            return true;
        }
    }

    public bool TryGetEntry(
        ulong compartmentId,
        byte regionId,
        [NotNullWhen(true)] out RegionResidencyEntry? entry)
    {
        lock (_gate)
        {
            if (_compartments.TryGetValue(compartmentId, out var comp)
                && comp.Regions.TryGetValue(regionId, out var state))
            {
                entry = state.ToSnapshot();
                return true;
            }

            entry = null;
            return false;
        }
    }

    public IReadOnlyList<RegionResidencyEntry> SnapshotCompartmentRegions(ulong compartmentId)
    {
        lock (_gate)
        {
            if (!_compartments.TryGetValue(compartmentId, out var comp))
            {
                return [];
            }

            var result = new RegionResidencyEntry[comp.Regions.Count];
            var idx = 0;
            foreach (var r in comp.Regions.Values)
            {
                result[idx++] = r.ToSnapshot();
            }

            return result;
        }
    }

    /// <summary>
    /// Returns the exact set of dirty region IDs for a compartment in O(dirty_regions) without scanning clean regions.
    /// </summary>
    public byte[] GetDirtyRegionIds(ulong compartmentId)
    {
        lock (_gate)
        {
            if (!_compartments.TryGetValue(compartmentId, out var comp) || comp.DirtyRegions.Count == 0)
            {
                return [];
            }

            var dirty = new byte[comp.DirtyRegions.Count];
            comp.DirtyRegions.CopyTo(dirty);
            return dirty;
        }
    }

    public int GetDirtyRegionCount(ulong compartmentId)
    {
        lock (_gate)
        {
            return _compartments.TryGetValue(compartmentId, out var comp) ? comp.DirtyRegions.Count : 0;
        }
    }

    public uint GetT0UsedSlots(ulong compartmentId)
    {
        lock (_gate)
        {
            return _compartments.TryGetValue(compartmentId, out var comp) ? comp.T0UsedSlots : 0u;
        }
    }

    /// <summary>
    /// Captures a RegionImage snapshot for checkpoint serialization without evicting a live T0 region.
    /// When a ChipSimulator is attached and has live slots for this region, spills and immediately restores zero-fixup.
    /// </summary>
    public PersistenceResult<RegionImage> CaptureRegionImageForCheckpoint(ulong compartmentId, byte regionId)
    {
        lock (_gate)
        {
            if (!_compartments.TryGetValue(compartmentId, out var comp)
                || !comp.Regions.TryGetValue(regionId, out var entry))
            {
                return PersistenceResult.Fail<RegionImage>(PersistenceErrorCodes.RegionFaultFailed);
            }

            return PersistenceResult.Ok(CaptureImageNonDestructivelyLocked(comp, entry));
        }
    }

    /// <summary>
    /// Clears a region's dirty flag in O(1) after Phase-2 checkpoint commit and updates its committed hash/ReadCap.
    /// </summary>
    public bool MarkCleanCommitted(
        ulong compartmentId,
        byte regionId,
        ContentHash committedHash,
        ReadCap? readCap,
        HermjollObject? plaintextCacheObject = null)
    {
        lock (_gate)
        {
            if (!_compartments.TryGetValue(compartmentId, out var comp)
                || !comp.Regions.TryGetValue(regionId, out var entry))
            {
                return false;
            }

            entry.IsDirty = false;
            entry.HasSpilledHashReady = false;
            entry.LastCommittedHash = committedHash;
            entry.ReadCap = readCap;
            comp.DirtyRegions.Remove(regionId);

            if (plaintextCacheObject is not null)
            {
                CachePlaintextInT1Locked(committedHash, readCap, plaintextCacheObject, entry.PinClass);
            }

            return true;
        }
    }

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

        lock (_gate)
        {
            if (!_compartments.TryGetValue(compartmentId, out var comp)
                || !comp.Regions.TryGetValue(regionId, out var entry))
            {
                return PersistenceResult.Fail(PersistenceErrorCodes.RegionFaultFailed);
            }

            entry.PinClass = pinClass;
            entry.TargetReplicationFactor = targetReplicationFactor;
            if (entry.LastCommittedHash != ContentHash.Zero &&
                _t1AliasIndex.TryGetValue(entry.LastCommittedHash, out var alias))
            {
                if (pinClass is PinClass.HotChip or PinClass.WarmRam)
                {
                    _t1Cache.MarkPinned(alias.PlaintextHash);
                }
                else
                {
                    _t1Cache.UnmarkPinned(alias.PlaintextHash);
                }
            }

            return PersistenceResult.Ok();
        }
    }

    public void InvalidateT1(ContentHash committedHash)
    {
        lock (_gate)
        {
            if (_t1AliasIndex.Remove(committedHash, out var alias))
            {
                _t1Cache.UnmarkPinned(alias.PlaintextHash);
                _t1Cache.Remove(alias.PlaintextHash);
            }

            _t1Cache.UnmarkPinned(committedHash);
            _t1Cache.Remove(committedHash);
        }
    }

    /// <summary>
    /// Explicitly spills a resident T0 region down to T1 (S3FifoCache) and optional T2 sink,
    /// freeing its T0 SRAM slots with zero pointer fixup.
    /// Captures and persists BEFORE evicting from T0 so a failed spillSink NEVER orphans a live region,
    /// and preserves checkpoint-dirtiness (IsDirty remains true until Phase-2 checkpoint commit!).
    /// </summary>
    public PersistenceResult<RegionImage> SpillRegionFromT0(
        ulong compartmentId,
        byte regionId,
        RegionSpillSink? spillSink = null,
        bool forceIfPinned = false)
    {
        RegionImage image;
        PinClass pinClass;
        ContentHash existingHash;
        ReadCap? existingCap;
        bool isDirty;
        ulong capturedVersion;

        lock (_gate)
        {
            if (!_compartments.TryGetValue(compartmentId, out var comp)
                || !comp.Regions.TryGetValue(regionId, out var entry)
                || !entry.IsResidentT0)
            {
                return PersistenceResult.Fail<RegionImage>(PersistenceErrorCodes.RegionFaultFailed);
            }

            if (entry.PinClass == PinClass.HotChip && !forceIfPinned)
            {
                return PersistenceResult.Fail<RegionImage>(PersistenceErrorCodes.StorageQuotaExceeded);
            }

            // Snapshot non-destructively BEFORE calling spillSink so a failing sink leaves T0 100% intact!
            image = CaptureImageNonDestructivelyLocked(comp, entry);
            pinClass = entry.PinClass;
            existingHash = entry.LastCommittedHash;
            existingCap = entry.ReadCap;
            isDirty = entry.IsDirty;
            capturedVersion = entry.MutationVersion;
        }

        // Persist outside lock to prevent lock inversion with T2 DiskContentStore / TieredRegionStore.
        var committedHash = existingHash;
        var committedCap = existingCap;
        var persistedDirtyToT2 = false;

        if (spillSink is not null && (isDirty || committedHash == ContentHash.Zero))
        {
            var persisted = spillSink(compartmentId, regionId, image);
            if (!persisted.Succeeded)
            {
                // Region remains intact and resident in T0!
                return PersistenceResult.Fail<RegionImage>(persisted.ErrorCode);
            }

            committedHash = persisted.Value.Hash;
            committedCap = persisted.Value.ReadCap;
            persistedDirtyToT2 = true;
        }

        var plaintextObj = RegionImageCodec.EncodeObject(image);

        lock (_gate)
        {
            if (!_compartments.TryGetValue(compartmentId, out var comp)
                || !comp.Regions.TryGetValue(regionId, out var entry)
                || !entry.IsResidentT0)
            {
                return PersistenceResult.Fail<RegionImage>(PersistenceErrorCodes.RegionFaultFailed);
            }

            // If region was concurrently mutated while persisting, refuse to discard newer T0 state!
            if (entry.MutationVersion != capturedVersion)
            {
                return PersistenceResult.Fail<RegionImage>(PersistenceErrorCodes.RegionFaultFailed);
            }

            // Now atomically evict from T0!
            EvictFromT0Locked(comp, entry, image);

            if (persistedDirtyToT2)
            {
                entry.LastCommittedHash = committedHash;
                entry.ReadCap = committedCap;
                // Keep IsDirty = true so the next TriggerCheckpoint includes the spilled H2 hash instead of stale H1!
                entry.HasSpilledHashReady = true;
                CachePlaintextInT1Locked(committedHash, committedCap, plaintextObj, pinClass);
            }
            else if (isDirty && existingHash != ContentHash.Zero)
            {
                // Dirty spill without a T2 sink: NEVER overwrite _t1AliasIndex[H1] with uncommitted dirty bytes!
                // Cache strictly under plaintextObj.Hash and keep IsDirty = true + StagedImage = image.
                CachePlaintextInT1Locked(plaintextObj.Hash, readCap: null, plaintextObj, pinClass);
            }
            else
            {
                var cacheKey = committedHash == ContentHash.Zero ? plaintextObj.Hash : committedHash;
                entry.LastCommittedHash = cacheKey;
                entry.ReadCap = committedCap;
                CachePlaintextInT1Locked(cacheKey, committedCap, plaintextObj, pinClass);
            }
        }

        return PersistenceResult.Ok(image);
    }

    /// <summary>
    /// Transparent demand-paging handler for an evicted EXT_MEM / PROXY region fault.
    /// Stalls ONLY the faulting (compartmentId, regionId) pair (cancellation-safe), resolves via T1 -> T2 -> T3
    /// outside locks, enforces T0 max_node_slots budget (spilling coldest unpinned T0 region atomically first,
    /// never HotChip unless forced), and restores the RegionImage zero-fixup into TileEngine in O(1).
    /// </summary>
    public async Task<PersistenceResult<RegionImage>> HandleRegionFaultAsync(
        ulong compartmentId,
        byte regionId,
        ContentHash contentHash,
        ReadCap? readCap,
        LowerTierRegionResolver lowerTierResolver,
        RegionSpillSink? spillEvictionSink = null,
        bool forceEvictPinnedIfNeeded = false,
        bool bypassT1Cache = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(lowerTierResolver);

        var regionKey = (compartmentId, regionId);
        var entered = false;
        Interlocked.Increment(ref _activeStalledFaults);
        try
        {
            await EnterRegionFaultSlotAsync(regionKey, cancellationToken).ConfigureAwait(false);
            entered = true;

            // Fast path 1: Already resident in T0?
            lock (_gate)
            {
                if (_compartments.TryGetValue(compartmentId, out var comp)
                    && comp.Regions.TryGetValue(regionId, out var existing)
                    && existing.IsResidentT0
                    && existing.StagedImage is not null
                    && (contentHash == ContentHash.Zero || existing.LastCommittedHash == contentHash))
                {
                    existing.LastAccessEpoch = ++_accessEpoch;
                    _t0HitCount++;
                    MoveToLruTailLocked(comp, existing);
                    return PersistenceResult.Ok(existing.StagedImage);
                }

                _t0MissCount++;
            }

            // Fast path 2: Try T1 Host RAM (S3FifoCache) unless bypassed (e.g. T2 corruption probe).
            RegionImage? resolvedImage = null;
            HermjollObject? plaintextObj = null;

            if (!bypassT1Cache && contentHash != ContentHash.Zero)
            {
                lock (_gate)
                {
                    if (TryGetFromT1Locked(contentHash, readCap, out var cachedObj)
                        && RegionImageCodec.TryDecodeObject(cachedObj, out var decoded))
                    {
                        resolvedImage = decoded;
                        plaintextObj = cachedObj;
                    }
                }
            }

            // Slow path: Resolve via T2 Disk -> T3 FLIP Network strictly OUTSIDE _gate.
            if (resolvedImage is null)
            {
                var lowerResult = await lowerTierResolver(
                    compartmentId,
                    regionId,
                    contentHash,
                    readCap,
                    cancellationToken).ConfigureAwait(false);

                if (!lowerResult.Succeeded || lowerResult.Value is null)
                {
                    return PersistenceResult.Fail<RegionImage>(
                        lowerResult.ErrorCode == PersistenceErrorCodes.None
                            ? PersistenceErrorCodes.RegionFaultFailed
                            : lowerResult.ErrorCode);
                }

                resolvedImage = lowerResult.Value;
                plaintextObj = RegionImageCodec.EncodeObject(resolvedImage);
            }

            var incomingSlots = (uint)resolvedImage.SlotCount;

            // Enforce T0 max_node_slots budget (respecting InjectT0SramPressure) by spilling coldest unpinned T0 victims first.
            while (true)
            {
                byte victimRegionId;
                RegionImage victimImage;
                PinClass victimPinClass;
                ContentHash victimPrevHash;
                ReadCap? victimPrevCap;
                bool victimDirty;
                ulong victimVersion;

                lock (_gate)
                {
                    if (!_compartments.TryGetValue(compartmentId, out var comp))
                    {
                        return PersistenceResult.Fail<RegionImage>(PersistenceErrorCodes.RegionFaultFailed);
                    }

                    var effectiveLimit = (ulong)_faultInjector.InjectT0SramPressure(comp.MaxNodeSlots);
                    if (incomingSlots > effectiveLimit)
                    {
                        return PersistenceResult.Fail<RegionImage>(PersistenceErrorCodes.StorageQuotaExceeded);
                    }

                    var alreadyCounted = comp.Regions.TryGetValue(regionId, out var targetEntry) && targetEntry.IsResidentT0
                        ? (ulong)targetEntry.SlotCount
                        : 0UL;
                    var projectedSlots = ((ulong)comp.T0UsedSlots >= alreadyCounted
                        ? (ulong)comp.T0UsedSlots - alreadyCounted
                        : 0UL) + incomingSlots;

                    if (projectedSlots <= effectiveLimit)
                    {
                        // Room is available -> restore into T0 atomically under lock!
                        RestoreIntoT0Locked(comp, regionId, resolvedImage, contentHash, readCap, plaintextObj!);
                        return PersistenceResult.Ok(resolvedImage);
                    }

                    if (!TrySelectColdestVictimLocked(comp, excludeRegionId: regionId, allowPinned: forceEvictPinnedIfNeeded, out var victim))
                    {
                        return PersistenceResult.Fail<RegionImage>(PersistenceErrorCodes.StorageQuotaExceeded);
                    }

                    victimRegionId = victim.RegionId;
                    victimPinClass = victim.PinClass;
                    victimPrevHash = victim.LastCommittedHash;
                    victimPrevCap = victim.ReadCap;
                    victimDirty = victim.IsDirty;
                    victimVersion = victim.MutationVersion;
                    // Capture non-destructively BEFORE invoking spillEvictionSink so sink failure never orphans victim!
                    victimImage = CaptureImageNonDestructivelyLocked(comp, victim);
                }

                // Persist evicted victim to T2/T1 strictly OUTSIDE lock.
                var victimHash = victimPrevHash;
                var victimCap = victimPrevCap;
                var persistedVictimDirtyToT2 = false;

                if (spillEvictionSink is not null && (victimDirty || victimHash == ContentHash.Zero))
                {
                    var persisted = spillEvictionSink(compartmentId, victimRegionId, victimImage);
                    if (!persisted.Succeeded)
                    {
                        return PersistenceResult.Fail<RegionImage>(persisted.ErrorCode);
                    }

                    victimHash = persisted.Value.Hash;
                    victimCap = persisted.Value.ReadCap;
                    persistedVictimDirtyToT2 = true;
                }

                var victimObj = RegionImageCodec.EncodeObject(victimImage);

                lock (_gate)
                {
                    if (!_compartments.TryGetValue(compartmentId, out var comp)
                        || !comp.Regions.TryGetValue(victimRegionId, out var vEntry))
                    {
                        continue;
                    }

                    if (!vEntry.IsResidentT0 || vEntry.MutationVersion != victimVersion)
                    {
                        // Victim state changed concurrently; re-evaluate loop cleanly.
                        continue;
                    }

                    EvictFromT0Locked(comp, vEntry, victimImage);

                    if (persistedVictimDirtyToT2)
                    {
                        vEntry.LastCommittedHash = victimHash;
                        vEntry.ReadCap = victimCap;
                        // Preserve IsDirty = true so next checkpoint adopts victimHash instead of stale H1!
                        vEntry.HasSpilledHashReady = true;
                        CachePlaintextInT1Locked(victimHash, victimCap, victimObj, victimPinClass);
                    }
                    else if (victimDirty && victimPrevHash != ContentHash.Zero)
                    {
                        CachePlaintextInT1Locked(victimObj.Hash, readCap: null, victimObj, victimPinClass);
                    }
                    else
                    {
                        var cacheKey = victimHash == ContentHash.Zero ? victimObj.Hash : victimHash;
                        vEntry.LastCommittedHash = cacheKey;
                        vEntry.ReadCap = victimCap;
                        CachePlaintextInT1Locked(cacheKey, victimCap, victimObj, victimPinClass);
                    }
                }
            }
        }
        finally
        {
            if (entered)
            {
                ExitRegionFaultSlot(regionKey);
            }

            Interlocked.Decrement(ref _activeStalledFaults);
        }
    }

    public ChipMemStats QueryStats(ulong? compartmentId = null)
    {
        lock (_gate)
        {
            ulong residentSlots = 0;
            var dirtyCount = 0;

            if (compartmentId is ulong targetId)
            {
                if (_compartments.TryGetValue(targetId, out var comp))
                {
                    residentSlots = comp.T0UsedSlots;
                    dirtyCount = comp.DirtyRegions.Count;
                }
            }
            else
            {
                foreach (var comp in _compartments.Values)
                {
                    residentSlots += comp.T0UsedSlots;
                    dirtyCount += comp.DirtyRegions.Count;
                }
            }

            return new ChipMemStats(
                T0ResidentSlots: residentSlots,
                T0ResidentBytes: residentSlots * NodeSlot.ByteSize,
                T0HitCount: _t0HitCount,
                T0MissCount: _t0MissCount,
                T0SpillCount: _t0SpillCount,
                T0RestoreCount: _t0RestoreCount,
                T1ResidentBytes: _t1Cache.TotalBytes,
                T1HitCount: _t1Cache.HitCount,
                T1MissCount: _t1Cache.MissCount,
                T1EvictionCount: _t1Cache.EvictionCount,
                ActiveStalledFaults: Volatile.Read(ref _activeStalledFaults),
                TotalDirtyRegions: dirtyCount);
        }
    }

    private async Task EnterRegionFaultSlotAsync((ulong CompartmentId, byte RegionId) key, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        RegionFaultWaiter? waiter = null;
        lock (_faultQueueGate)
        {
            if (_inFlightRegionFaults.Add(key))
            {
                return;
            }

            waiter = new RegionFaultWaiter();
            if (!_regionFaultWaiters.TryGetValue(key, out var queue))
            {
                queue = new Queue<RegionFaultWaiter>();
                _regionFaultWaiters[key] = queue;
            }

            queue.Enqueue(waiter);
        }

        if (!cancellationToken.CanBeCanceled)
        {
            await waiter.Tcs.Task.ConfigureAwait(false);
            return;
        }

        using var reg = cancellationToken.Register(
            static state =>
            {
                var w = (RegionFaultWaiter)state!;
                if (Interlocked.CompareExchange(ref w.State, 2, 0) == 0)
                {
                    w.Tcs.TrySetCanceled();
                }
            },
            waiter);

        try
        {
            await waiter.Tcs.Task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // If ExitRegionFaultSlot raced and granted us ownership (State == 1), immediately pass ownership onward!
            if (Volatile.Read(ref waiter.State) == 1)
            {
                ExitRegionFaultSlot(key);
            }

            throw;
        }
    }

    private void ExitRegionFaultSlot((ulong CompartmentId, byte RegionId) key)
    {
        RegionFaultWaiter? next = null;
        lock (_faultQueueGate)
        {
            if (_regionFaultWaiters.TryGetValue(key, out var queue))
            {
                while (queue.Count > 0)
                {
                    var candidate = queue.Dequeue();
                    if (Interlocked.CompareExchange(ref candidate.State, 1, 0) == 0)
                    {
                        next = candidate;
                        break;
                    }
                }

                if (queue.Count == 0)
                {
                    _regionFaultWaiters.Remove(key);
                }
            }

            if (next is null)
            {
                _inFlightRegionFaults.Remove(key);
            }
        }

        next?.Tcs.TrySetResult();
    }

    private static RegionImage CaptureImageNonDestructivelyLocked(CompartmentPagingState comp, MutableRegionState entry)
    {
        if (comp.Simulator is not null && entry.IsResidentT0 && entry.TileId < comp.Simulator.TileCount)
        {
            var tile = comp.Simulator.GetTile(entry.TileId);
            var captured = tile.SpillRegion(entry.RegionId);
            if (captured is not null)
            {
                tile.RestoreRegion(captured);
                entry.StagedImage = captured;
                UpdateSlotCountLocked(comp, entry, (uint)captured.SlotCount);
                return captured;
            }
        }

        if (entry.StagedImage is not null)
        {
            return entry.StagedImage;
        }

        var slots = new NodeSlot[entry.SlotCount];
        var synthetic = new RegionImage(
            entry.RegionId,
            entry.TileId,
            MemoryTier.TileSram,
            PlacementHint.None,
            baseSlotOffset: 0,
            slots,
            [],
            [],
            interactions: 0,
            residencySteps: 0,
            spillCount: 0);
        entry.StagedImage = synthetic;
        return synthetic;
    }

    private void EvictFromT0Locked(CompartmentPagingState comp, MutableRegionState entry, RegionImage capturedImage)
    {
        if (comp.Simulator is not null && entry.TileId < comp.Simulator.TileCount)
        {
            _ = comp.Simulator.GetTile(entry.TileId).SpillRegion(entry.RegionId);
        }

        if (entry.IsResidentT0)
        {
            comp.T0UsedSlots = comp.T0UsedSlots >= entry.SlotCount
                ? comp.T0UsedSlots - entry.SlotCount
                : 0u;
            entry.IsResidentT0 = false;
            DetachLruLocked(comp, entry);
        }

        entry.StagedImage = capturedImage;
        entry.SlotCount = (uint)capturedImage.SlotCount;
        _t0SpillCount++;
    }

    private void RestoreIntoT0Locked(
        CompartmentPagingState comp,
        byte regionId,
        RegionImage image,
        ContentHash contentHash,
        ReadCap? readCap,
        HermjollObject plaintextObj)
    {
        var tileId = image.SourceTileId;
        if (comp.Simulator is not null && tileId < comp.Simulator.TileCount)
        {
            comp.Simulator.GetTile(tileId).RestoreRegion(image);
        }

        var slotCount = (uint)image.SlotCount;
        var epoch = ++_accessEpoch;

        if (!comp.Regions.TryGetValue(regionId, out var entry))
        {
            entry = new MutableRegionState
            {
                CompartmentId = comp.CompartmentId,
                TileId = tileId,
                RegionId = regionId,
                PinClass = PinClass.WarmRam,
            };
            comp.Regions[regionId] = entry;
        }
        else if (entry.IsResidentT0)
        {
            comp.T0UsedSlots = comp.T0UsedSlots >= entry.SlotCount
                ? comp.T0UsedSlots - entry.SlotCount
                : 0u;
            DetachLruLocked(comp, entry);
        }

        entry.TileId = tileId;
        entry.IsResidentT0 = true;
        entry.SlotCount = slotCount;
        entry.LastAccessEpoch = epoch;
        entry.StagedImage = image;
        if (contentHash != ContentHash.Zero)
        {
            entry.LastCommittedHash = contentHash;
        }

        if (readCap.HasValue)
        {
            entry.ReadCap = readCap;
        }

        comp.T0UsedSlots = checked(comp.T0UsedSlots + slotCount);
        AttachLruTailLocked(comp, entry);
        _t0RestoreCount++;

        var cacheKey = contentHash == ContentHash.Zero ? plaintextObj.Hash : contentHash;
        CachePlaintextInT1Locked(cacheKey, readCap, plaintextObj, entry.PinClass);
    }

    private static bool TrySelectColdestVictimLocked(
        CompartmentPagingState comp,
        byte excludeRegionId,
        bool allowPinned,
        [NotNullWhen(true)] out MutableRegionState? victim)
    {
        victim = null;

        // Pass 1: O(1) amortized LRU head scan for coldest unpinned T0 region (never HotChip).
        for (var node = comp.T0LruOrder.First; node is not null; node = node.Next)
        {
            var id = node.Value;
            if (id == excludeRegionId)
            {
                continue;
            }

            if (comp.Regions.TryGetValue(id, out var candidate)
                && candidate.IsResidentT0
                && candidate.PinClass != PinClass.HotChip)
            {
                victim = candidate;
                return true;
            }
        }

        if (!allowPinned)
        {
            return false;
        }

        // Pass 2 (forced only): coldest HotChip region.
        for (var node = comp.T0LruOrder.First; node is not null; node = node.Next)
        {
            var id = node.Value;
            if (id == excludeRegionId)
            {
                continue;
            }

            if (comp.Regions.TryGetValue(id, out var candidate) && candidate.IsResidentT0)
            {
                victim = candidate;
                return true;
            }
        }

        return false;
    }

    private bool TryGetFromT1Locked(
        ContentHash contentHash,
        ReadCap? readCap,
        [NotNullWhen(true)] out HermjollObject? obj)
    {
        if (_t1AliasIndex.TryGetValue(contentHash, out var alias))
        {
            // Enforce ReadCap confidentiality: if cached object was bound to a ReadCap, caller must present matching ReadCap.
            if (alias.ExpectedCap.HasValue && (!readCap.HasValue || readCap.Value != alias.ExpectedCap.Value))
            {
                obj = null;
                return false;
            }

            if (_t1Cache.TryGet(alias.PlaintextHash, out obj))
            {
                return true;
            }

            _t1AliasIndex.Remove(contentHash);
        }

        if (!readCap.HasValue && _t1Cache.TryGet(contentHash, out obj))
        {
            return true;
        }

        obj = null;
        return false;
    }

    private void CachePlaintextInT1Locked(
        ContentHash committedHash,
        ReadCap? readCap,
        HermjollObject plaintextObj,
        PinClass pinClass)
    {
        _t1Cache.Put(plaintextObj);
        if (pinClass is PinClass.HotChip or PinClass.WarmRam)
        {
            _t1Cache.MarkPinned(plaintextObj.Hash);
        }

        _t1AliasIndex[committedHash] = (plaintextObj.Hash, readCap);
    }

    private static void UpdateSlotCountLocked(CompartmentPagingState comp, MutableRegionState entry, uint newSlots)
    {
        if (entry.SlotCount == newSlots)
        {
            return;
        }

        if (entry.IsResidentT0)
        {
            comp.T0UsedSlots = comp.T0UsedSlots >= entry.SlotCount
                ? checked(comp.T0UsedSlots - entry.SlotCount + newSlots)
                : newSlots;
        }

        entry.SlotCount = newSlots;
    }

    private static void AttachLruTailLocked(CompartmentPagingState comp, MutableRegionState entry)
    {
        DetachLruLocked(comp, entry);
        entry.T0LruNode = comp.T0LruOrder.AddLast(entry.RegionId);
    }

    private static void MoveToLruTailLocked(CompartmentPagingState comp, MutableRegionState entry)
    {
        if (entry.T0LruNode is null)
        {
            entry.T0LruNode = comp.T0LruOrder.AddLast(entry.RegionId);
            return;
        }

        if (!ReferenceEquals(entry.T0LruNode, comp.T0LruOrder.Last))
        {
            comp.T0LruOrder.Remove(entry.T0LruNode);
            comp.T0LruOrder.AddLast(entry.T0LruNode);
        }
    }

    private static void DetachLruLocked(CompartmentPagingState comp, MutableRegionState entry)
    {
        if (entry.T0LruNode is not null)
        {
            comp.T0LruOrder.Remove(entry.T0LruNode);
            entry.T0LruNode = null;
        }
    }
}
