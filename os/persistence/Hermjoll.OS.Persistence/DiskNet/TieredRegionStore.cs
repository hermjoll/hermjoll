using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using Hermjoll.Network.CacheEngine.Cache;
using Hermjoll.Network.CacheEngine.Store;
using Hermjoll.Network.CacheEngine.Transport;
using Hermjoll.OS.Persistence.ChipMem;
using Laeradr.Isa.Model;
using Laeradr.Simulator.Memory;

namespace Hermjoll.OS.Persistence.DiskNet;

/// <summary>
/// Entry scanned from the durable checksummed "HSRJ" SignedRoot commit journal.
/// </summary>
public readonly record struct SignedRootJournalEntry(
    ulong CompartmentId,
    ContentHash SignedRootHash);

/// <summary>
/// Result of writing an encrypted object or RegionImage into T2.
/// </summary>
public readonly record struct EncryptedWriteResult(
    ContentHash CiphertextHash,
    ReadCap ReadCap,
    int StoredBytes);

/// <summary>
/// Telemetry counters for T2 Local Disk and T3 FLIP Network persistence operations.
/// </summary>
public sealed record DiskNetStats(
    int T2ObjectCount,
    long T2TotalBytes,
    int T2PinCount,
    int T2ManifestCount,
    long T2CorruptionDetectedCount,
    long T2SelfHealCount,
    long T3NetworkFetchCount,
    long T3CoalescedRequestCount);

/// <summary>
/// Bridges T0/T1 (<see cref="ChipMemPager"/>) onto R3-04 <see cref="TieredCacheEngine"/>,
/// <see cref="DiskContentStore"/> (T2), durable <see cref="PinSet"/>, causal fork-preserving
/// <see cref="SignedRootTable"/> + checksummed durable commit journal, and
/// <see cref="FlipPeerNode"/> / <see cref="ReplicationManager"/> (T3).
/// Enforces zero-plaintext ReadCap AEAD confidentiality, compartment byte quotas,
/// strict separation of ContentHash integrity vs. ReadCap authorization, pin-first Phase-2 commits,
/// and automatic T2 bit-flip detection &amp; multi-peer T3 self-healing.
/// </summary>
public sealed class TieredRegionStore
{
    private const int SignedRootJournalBodySize = 4 + 8 + ContentHash.ByteLength; // magic(4) + compartmentId(8) + hash(32) = 44
    private const int SignedRootJournalRecordSize = 4 + SignedRootJournalBodySize + 4; // len(4) + body(44) + crc32c(4) = 52
    private static ReadOnlySpan<byte> SignedRootJournalMagic => "HSRJ"u8;

    private readonly Lock _gate = new();
    private readonly TieredCacheEngine _cacheEngine;
    private readonly FlipPeerNode? _networkNode;
    private readonly ReplicationManager? _replicationManager;
    private readonly Func<ContentHash, CancellationToken, Task<HermjollObject?>>? _customT3Fetcher;
    private readonly IPersistenceFaultInjector _faultInjector;
    private readonly string? _signedRootJournalPath;
    private readonly List<SignedRootJournalEntry> _inMemoryRootJournal = [];
    private readonly Dictionary<ulong, ulong> _compartmentQuotaBytes = [];
    private readonly Dictionary<ulong, Dictionary<ContentHash, int>> _compartmentBlockSizes = [];
    private readonly Dictionary<ulong, ulong> _compartmentUsageBytes = [];

    private long _t2CorruptionDetectedCount;
    private long _t2SelfHealCount;
    private long _t3DirectFetchCount;

    public TieredRegionStore(
        IContentStore t2Store,
        PinSet? pinSet = null,
        SignedRootTable? signedRoots = null,
        FlipPeerNode? networkNode = null,
        ReplicationManager? replicationManager = null,
        TieredCacheConfig? cacheConfig = null,
        INetworkClock? clock = null,
        IPersistenceFaultInjector? faultInjector = null,
        string? signedRootJournalPath = null,
        Func<ContentHash, CancellationToken, Task<HermjollObject?>>? customT3Fetcher = null,
        Func<FlipSession, ContentHash, ReadOnlyMemory<byte>>? fetchPaymentTokenProvider = null)
    {
        ArgumentNullException.ThrowIfNull(t2Store);

        var resolvedPinSet = pinSet ?? new PinSet();
        var resolvedSignedRoots = signedRoots ?? networkNode?.SignedRoots ?? new SignedRootTable();
        _networkNode = networkNode;
        _replicationManager = replicationManager
            ?? (networkNode is not null ? new ReplicationManager(networkNode, resolvedPinSet, clock) : null);
        _customT3Fetcher = customT3Fetcher;
        FetchPaymentTokenProvider = fetchPaymentTokenProvider;
        _faultInjector = faultInjector ?? NullPersistenceFaultInjector.Instance;
        _signedRootJournalPath = signedRootJournalPath;

        _cacheEngine = new TieredCacheEngine(
            t2Store,
            resolvedPinSet,
            resolvedSignedRoots,
            networkNode,
            cacheConfig,
            clock,
            customT3Fetcher);

        if (!string.IsNullOrWhiteSpace(_signedRootJournalPath))
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(_signedRootJournalPath));
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }
        }
    }

    public TieredCacheEngine CacheEngine => _cacheEngine;

    public IContentStore T2Store => _cacheEngine.T2Store;

    public PinSet PinSet => _cacheEngine.PinSet;

    public SignedRootTable SignedRoots => _cacheEngine.SignedRoots;

    public FlipPeerNode? NetworkNode => _networkNode;

    public ReplicationManager? ReplicationManager => _replicationManager;

    public Func<FlipSession, ContentHash, ReadOnlyMemory<byte>>? FetchPaymentTokenProvider { get; set; }

    public long T2CorruptionDetectedCount => Interlocked.Read(ref _t2CorruptionDetectedCount);

    public long T2SelfHealCount => Interlocked.Read(ref _t2SelfHealCount);

    public void SetCompartmentQuota(ulong compartmentId, ulong quotaBytes)
    {
        lock (_gate)
        {
            _compartmentQuotaBytes[compartmentId] = quotaBytes;
        }
    }

    public ulong? GetCompartmentQuota(ulong compartmentId)
    {
        lock (_gate)
        {
            return _compartmentQuotaBytes.TryGetValue(compartmentId, out var q) ? q : null;
        }
    }

    public ulong GetCompartmentUsageBytes(ulong compartmentId)
    {
        lock (_gate)
        {
            return _compartmentUsageBytes.TryGetValue(compartmentId, out var used) ? used : 0UL;
        }
    }

    /// <summary>
    /// Validates whether adding <paramref name="additionalBytes"/> would remain within the compartment's QuotaBytes.
    /// </summary>
    public bool CanAccommodateQuota(ulong compartmentId, ulong additionalBytes)
    {
        lock (_gate)
        {
            if (!_compartmentQuotaBytes.TryGetValue(compartmentId, out var quota))
            {
                return true;
            }

            var used = _compartmentUsageBytes.TryGetValue(compartmentId, out var u) ? u : 0UL;
            return ulong.MaxValue - used >= additionalBytes && used + additionalBytes <= quota;
        }
    }

    /// <summary>
    /// Encrypts a plaintext HermjollObject using AEAD ReadCap (ChaCha20-Poly1305 default) and stores
    /// ONLY the ciphertext envelope in T2 (zero plaintext ever written to disk or network).
    /// </summary>
    public PersistenceResult<EncryptedWriteResult> StoreEncryptedObject(
        ulong compartmentId,
        HermjollObject plaintextObject,
        CipherId cipherId = CipherId.ChaCha20Poly1305,
        KeyMode keyMode = KeyMode.Random,
        ReadOnlySpan<byte> ownerDomainSalt = default,
        PowerCutPhase powerCutPhase = PowerCutPhase.Phase1RegionWrite)
    {
        ArgumentNullException.ThrowIfNull(plaintextObject);

        if (_faultInjector.InjectPowerCut(powerCutPhase))
        {
            return PersistenceResult.Fail<EncryptedWriteResult>(PersistenceErrorCodes.CheckpointCorrupted);
        }

        var (encrypted, readCap) = ObjectEncryption.Encrypt(
            plaintextObject,
            cipherId,
            keyMode,
            ownerDomainSalt);

        var quotaErr = TryReserveCompartmentBytes(compartmentId, encrypted.Hash, encrypted.EnvelopeByteLength);
        if (quotaErr != PersistenceErrorCodes.None)
        {
            return PersistenceResult.Fail<EncryptedWriteResult>(quotaErr);
        }

        _cacheEngine.PutLocal(encrypted);
        return PersistenceResult.Ok(new EncryptedWriteResult(encrypted.Hash, readCap, encrypted.EnvelopeByteLength));
    }

    /// <summary>
    /// Stores an unencrypted structural/public HermjollObject (e.g., SignedRoot, HCHK StructNode, CodeBundle)
    /// into T2 while enforcing compartment quota and optional power-cut fault injection.
    /// </summary>
    public PersistenceResult<ContentHash> StorePlaintextObject(
        ulong compartmentId,
        HermjollObject obj,
        PowerCutPhase powerCutPhase = PowerCutPhase.None,
        bool chargeQuota = true)
    {
        ArgumentNullException.ThrowIfNull(obj);

        if (powerCutPhase != PowerCutPhase.None && _faultInjector.InjectPowerCut(powerCutPhase))
        {
            return PersistenceResult.Fail<ContentHash>(PersistenceErrorCodes.CheckpointCorrupted);
        }

        if (chargeQuota)
        {
            var quotaErr = TryReserveCompartmentBytes(compartmentId, obj.Hash, obj.EnvelopeByteLength);
            if (quotaErr != PersistenceErrorCodes.None)
            {
                return PersistenceResult.Fail<ContentHash>(quotaErr);
            }
        }

        _cacheEngine.PutLocal(obj);
        return PersistenceResult.Ok(obj.Hash);
    }

    /// <summary>
    /// Encodes a zero-fixup RegionImage, encrypts it via ReadCap AEAD when <paramref name="encrypt"/> is true,
    /// and stores it durably in T2.
    /// </summary>
    public PersistenceResult<(ContentHash Hash, ReadCap? ReadCap, HermjollObject PlaintextObject)> WriteRegionImage(
        ulong compartmentId,
        RegionImage image,
        bool encrypt = true,
        CipherId cipherId = CipherId.ChaCha20Poly1305,
        KeyMode keyMode = KeyMode.Random,
        ReadOnlySpan<byte> ownerDomainSalt = default)
    {
        ArgumentNullException.ThrowIfNull(image);

        var plaintextObj = RegionImageCodec.EncodeObject(image);
        if (!encrypt)
        {
            var plainRes = StorePlaintextObject(compartmentId, plaintextObj, PowerCutPhase.Phase1RegionWrite);
            if (!plainRes.Succeeded)
            {
                return PersistenceResult.Fail<(ContentHash, ReadCap?, HermjollObject)>(plainRes.ErrorCode);
            }

            return PersistenceResult.Ok<(ContentHash, ReadCap?, HermjollObject)>((plainRes.Value, null, plaintextObj));
        }

        var encRes = StoreEncryptedObject(
            compartmentId,
            plaintextObj,
            cipherId,
            keyMode,
            ownerDomainSalt,
            PowerCutPhase.Phase1RegionWrite);
        if (!encRes.Succeeded)
        {
            return PersistenceResult.Fail<(ContentHash, ReadCap?, HermjollObject)>(encRes.ErrorCode);
        }

        return PersistenceResult.Ok<(ContentHash, ReadCap?, HermjollObject)>(
            (encRes.Value.CiphertextHash, encRes.Value.ReadCap, plaintextObj));
    }

    /// <summary>
    /// Reads and verifies an object from T2 (falling back to T3 unless <see cref="FreshnessMode.CacheOnly"/>).
    /// Strictly separates ContentHash integrity verification from ReadCap authorization: a wrong or missing
    /// ReadCap NEVER evicts or deletes a hash-valid T2 block!
    /// On genuine T2 corruption (disk bit-flip or HashMismatch), evicts the corrupt local block, iterates T3
    /// peers for a verified replica, preserves pin &amp; quota state on heal, or fails closed with ERR(RegionFaultFailed).
    /// </summary>
    public async Task<PersistenceResult<HermjollObject>> ReadVerifiedObjectAsync(
        ContentHash hash,
        ReadCap? readCap = null,
        FreshnessMode freshness = FreshnessMode.StaleWhileRevalidate,
        CancellationToken cancellationToken = default)
    {
        var injectedBitFlip = _faultInjector.InjectT2BitFlip(hash);
        if (injectedBitFlip)
        {
            _cacheEngine.T1Cache.Remove(hash);
            CorruptLocalT2IfDiskBacked(hash);
        }

        HermjollObject? localRaw = null;
        var localCorrupted = false;

        try
        {
            if (_cacheEngine.T2Store.TryGet(hash, out var diskObj))
            {
                localRaw = diskObj;
            }
        }
        catch (StoreException)
        {
            localCorrupted = true;
        }

        if (localRaw is not null)
        {
            if (injectedBitFlip && _cacheEngine.T2Store is not DiskContentStore)
            {
                var tampered = localRaw.RawEnvelope.ToArray();
                tampered[^1] ^= 0x01;
                try
                {
                    _ = HermjollObjectCodec.Decode(tampered, hash);
                }
                catch (StoreException)
                {
                    localCorrupted = true;
                    localRaw = null;
                }
            }
            else if (!TryVerifyIntegrity(localRaw, hash))
            {
                localCorrupted = true;
                localRaw = null;
            }
            else
            {
                // Integrity is 100% valid! Check ReadCap decryption/authorization WITHOUT ever deleting the intact block.
                if (TryDecryptOrAuthorize(localRaw, readCap, out var verifiedLocal))
                {
                    return PersistenceResult.Ok(verifiedLocal);
                }

                return PersistenceResult.Fail<HermjollObject>(PersistenceErrorCodes.RegionFaultFailed);
            }
        }

        var wasPinnedInT2Tracker = false;
        List<(ulong CompartmentId, int Size)>? priorQuotaHolders = null;

        if (localCorrupted)
        {
            Interlocked.Increment(ref _t2CorruptionDetectedCount);
            wasPinnedInT2Tracker = _cacheEngine.T2UnpinnedTracker.IsPinned(hash)
                || _cacheEngine.PinSet.TryGetPin(hash, out _);
            priorQuotaHolders = SnapshotQuotaHoldersForHash(hash);
            EvictCorruptLocalBlock(hash);
        }

        // Strictly honor FreshnessMode.CacheOnly (zero outbound T3 network traffic).
        if (freshness == FreshnessMode.CacheOnly)
        {
            return PersistenceResult.Fail<HermjollObject>(PersistenceErrorCodes.RegionFaultFailed);
        }

        // Attempt T3 peer fetch (iterating all available peers until a hash+ReadCap-verified replica is obtained).
        var (remoteRaw, verifiedRemote) = await FetchVerifiedFromT3Async(hash, readCap, cancellationToken).ConfigureAwait(false);
        if (remoteRaw is null || verifiedRemote is null)
        {
            return PersistenceResult.Fail<HermjollObject>(PersistenceErrorCodes.RegionFaultFailed);
        }

        // Heal T2 and T1 with the cryptographically verified replica, preserving pin protection & quota accounting!
        _cacheEngine.PutLocal(remoteRaw);
        if (wasPinnedInT2Tracker)
        {
            _cacheEngine.T2UnpinnedTracker.MarkPinned(hash);
        }

        if (priorQuotaHolders is { Count: > 0 })
        {
            RestoreQuotaHoldersForHash(hash, priorQuotaHolders, remoteRaw.EnvelopeByteLength);
        }

        if (localCorrupted)
        {
            Interlocked.Increment(ref _t2SelfHealCount);
        }

        return PersistenceResult.Ok(verifiedRemote);
    }

    public async Task<PersistenceResult<RegionImage>> ReadRegionImageAsync(
        ContentHash hash,
        ReadCap? readCap = null,
        FreshnessMode freshness = FreshnessMode.StaleWhileRevalidate,
        CancellationToken cancellationToken = default)
    {
        var objRes = await ReadVerifiedObjectAsync(hash, readCap, freshness, cancellationToken).ConfigureAwait(false);
        if (!objRes.Succeeded || objRes.Value is null)
        {
            return PersistenceResult.Fail<RegionImage>(objRes.ErrorCode);
        }

        if (!RegionImageCodec.TryDecodeObject(objRes.Value, out var image))
        {
            return PersistenceResult.Fail<RegionImage>(PersistenceErrorCodes.RegionFaultFailed);
        }

        return PersistenceResult.Ok(image);
    }

    /// <summary>
    /// Verifies and pins a root atomically in PinSet (enforcing compartment QuotaBytes and complete DAG verification).
    /// </summary>
    public PersistenceResult TryPinRoot(
        ulong compartmentId,
        PinRecord record,
        ulong additionalQuotaEstimateBytes = 0)
    {
        if (additionalQuotaEstimateBytes > 0 && !CanAccommodateQuota(compartmentId, additionalQuotaEstimateBytes))
        {
            return PersistenceResult.Fail(PersistenceErrorCodes.StorageQuotaExceeded);
        }

        if (!_cacheEngine.TryPin(record, out _))
        {
            return PersistenceResult.Fail(PersistenceErrorCodes.CheckpointCorrupted);
        }

        return PersistenceResult.Ok();
    }

    /// <summary>
    /// Unpins a root and immediately runs mark-and-sweep GC.
    /// </summary>
    public bool UnpinRoot(ContentHash rootHash) => _cacheEngine.Unpin(rootHash);

    /// <summary>
    /// Unpins a root in O(1) without triggering a full O(V + E) GC scan (reclamation runs on RunGarbageCollect).
    /// </summary>
    public bool UnpinRootDeferredGc(ContentHash rootHash)
    {
        if (!_cacheEngine.PinSet.Unpin(rootHash))
        {
            return false;
        }

        _cacheEngine.T2UnpinnedTracker.UnmarkPinned(rootHash);
        return true;
    }

    /// <summary>
    /// Phase-2 atomic SignedRoot commit:
    /// 1. Validates SignedRoot signature before writing to T2Store (unverified roots never pollute T2Store).
    /// 2. Checks compartment quota (when enabled) and pins target DAG root (if provided) BEFORE committing HSRJ.
    /// 3. Validates causal epoch/dominance via SignedRootTable.TryIngest (atomically storing accepted root in T2Store).
    /// 4. Respects PowerCutPhase.Phase2SignedRootCommit by emitting a torn HSRJ tail without committing.
    /// 5. Pins the SignedRoot in PinSet BEFORE appending the final durable "HSRJ" journal record!
    /// </summary>
    public PersistenceResult<RootIngestStatus> CommitSignedRoot(
        ulong compartmentId,
        HermjollObject signedRoot,
        ContentHash? requiredTargetDagRoot = null,
        int targetReplicationFactor = 1,
        bool chargeQuota = false)
    {
        ArgumentNullException.ThrowIfNull(signedRoot);

        if (signedRoot.Header.Kind != ObjectKind.SignedRoot
            || signedRoot.SignedRoot is null
            || signedRoot.IsEncrypted
            || !HermjollObjectCodec.VerifySignedRootSignature(signedRoot))
        {
            return PersistenceResult.Fail<RootIngestStatus>(PersistenceErrorCodes.CheckpointCorrupted);
        }

        if (chargeQuota && !CanAccommodateQuota(compartmentId, (ulong)signedRoot.EnvelopeByteLength))
        {
            return PersistenceResult.Fail<RootIngestStatus>(PersistenceErrorCodes.StorageQuotaExceeded);
        }

        if (requiredTargetDagRoot is ContentHash targetDag)
        {
            var pinTargetRes = TryPinRoot(
                compartmentId,
                new PinRecord(targetDag, PinKind.RecursiveDag, TargetReplicationFactor: Math.Max(1, targetReplicationFactor)));
            if (!pinTargetRes.Succeeded)
            {
                return PersistenceResult.Fail<RootIngestStatus>(pinTargetRes.ErrorCode);
            }
        }

        if (_faultInjector.InjectPowerCut(PowerCutPhase.Phase2SignedRootCommit))
        {
            if (requiredTargetDagRoot is ContentHash orphanTarget)
            {
                UnpinRootDeferredGc(orphanTarget);
            }

            WriteTornSignedRootJournalTail(compartmentId, signedRoot.Hash);
            return PersistenceResult.Fail<RootIngestStatus>(PersistenceErrorCodes.CheckpointCorrupted);
        }

        // TryIngest verifies signature, causal epoch, and writes into T2Store ONLY if accepted!
        var status = _cacheEngine.SignedRoots.TryIngest(signedRoot, _cacheEngine.T2Store);
        if (status is RootIngestStatus.InvalidSignature or RootIngestStatus.InvalidEpoch)
        {
            if (requiredTargetDagRoot is ContentHash orphanTarget)
            {
                UnpinRootDeferredGc(orphanTarget);
            }

            return PersistenceResult.Fail<RootIngestStatus>(PersistenceErrorCodes.CheckpointCorrupted);
        }

        if (chargeQuota)
        {
            _ = TryReserveCompartmentBytes(compartmentId, signedRoot.Hash, signedRoot.EnvelopeByteLength);
        }

        // Pin SignedRoot BEFORE appending durable "HSRJ" so GC can never sweep a committed journal head!
        var pinRootRes = TryPinRoot(
            compartmentId,
            new PinRecord(signedRoot.Hash, PinKind.LocalPersistent, TargetReplicationFactor: Math.Max(1, targetReplicationFactor)));
        if (!pinRootRes.Succeeded)
        {
            if (requiredTargetDagRoot is ContentHash orphanTarget)
            {
                UnpinRootDeferredGc(orphanTarget);
            }

            return PersistenceResult.Fail<RootIngestStatus>(pinRootRes.ErrorCode);
        }

        AppendSignedRootJournal(compartmentId, signedRoot.Hash);
        _cacheEngine.T1Cache.Put(signedRoot);

        if (status == RootIngestStatus.AcceptedForked)
        {
            return PersistenceResult.Fail<RootIngestStatus>(PersistenceErrorCodes.ForkConflict);
        }

        return PersistenceResult.Ok(status);
    }

    /// <summary>
    /// Durably persists an already-ingested remote SignedRoot (including fork heads!) into PinSet + "HSRJ"
    /// so remote causal heads survive power loss and reboot.
    /// </summary>
    public PersistenceResult PersistRemoteSignedRootDurably(ulong compartmentId, HermjollObject signedRoot)
    {
        ArgumentNullException.ThrowIfNull(signedRoot);

        if (!_cacheEngine.T2Store.Contains(signedRoot.Hash))
        {
            _cacheEngine.T2Store.Put(signedRoot);
        }

        var pinRes = TryPinRoot(compartmentId, new PinRecord(signedRoot.Hash, PinKind.LocalPersistent));
        if (!pinRes.Succeeded)
        {
            return pinRes;
        }

        AppendSignedRootJournal(compartmentId, signedRoot.Hash);
        return PersistenceResult.Ok();
    }

    /// <summary>
    /// Scans the durable "HSRJ" SignedRoot commit journal (truncating any torn crash tail cleanly)
    /// and returns all valid committed entries in order.
    /// </summary>
    public IReadOnlyList<SignedRootJournalEntry> ScanSignedRootJournal(bool truncateTornTail = true)
    {
        lock (_gate)
        {
            if (string.IsNullOrWhiteSpace(_signedRootJournalPath))
            {
                return [.. _inMemoryRootJournal];
            }

            if (!File.Exists(_signedRootJournalPath))
            {
                return [];
            }

            var bytes = File.ReadAllBytes(_signedRootJournalPath);
            var entries = new List<SignedRootJournalEntry>();
            var validOffset = 0;

            while (validOffset + SignedRootJournalRecordSize <= bytes.Length)
            {
                var record = bytes.AsSpan(validOffset, SignedRootJournalRecordSize);
                var bodyLen = BinaryPrimitives.ReadUInt32LittleEndian(record[0..4]);
                if (bodyLen != SignedRootJournalBodySize || !record[4..8].SequenceEqual(SignedRootJournalMagic))
                {
                    break;
                }

                var expectedCrc = BinaryPrimitives.ReadUInt32LittleEndian(record[(4 + SignedRootJournalBodySize)..SignedRootJournalRecordSize]);
                var actualCrc = Crc32C.Compute(record[..(4 + SignedRootJournalBodySize)]);
                if (expectedCrc != actualCrc)
                {
                    break;
                }

                var compId = BinaryPrimitives.ReadUInt64LittleEndian(record[8..16]);
                var rootHash = ContentHash.FromBytes(record.Slice(16, ContentHash.ByteLength));
                entries.Add(new SignedRootJournalEntry(compId, rootHash));
                validOffset += SignedRootJournalRecordSize;
            }

            if (truncateTornTail && validOffset < bytes.Length)
            {
                using var fs = new FileStream(_signedRootJournalPath, FileMode.Open, FileAccess.Write, FileShare.Read);
                fs.SetLength(validOffset);
                fs.Flush(flushToDisk: true);
            }

            _inMemoryRootJournal.Clear();
            _inMemoryRootJournal.AddRange(entries);
            return entries;
        }
    }

    /// <summary>
    /// Iteratively verifies that every transitively reachable plaintext link from <paramref name="rootHash"/>
    /// exists in T2 with valid ContentHash (zero recursion, cycle-safe, height-bounded).
    /// </summary>
    public bool VerifyCompleteDag(ContentHash rootHash, out ContentHash? missingOrCorruptHash)
    {
        var visited = new HashSet<ContentHash>();
        var stack = new Stack<(ContentHash Hash, int Depth)>();
        stack.Push((rootHash, 0));

        while (stack.Count > 0)
        {
            var (hash, depth) = stack.Pop();
            if (depth > HermjollObjectCodec.MaxMerkleHeight)
            {
                missingOrCorruptHash = hash;
                return false;
            }

            if (!visited.Add(hash))
            {
                continue;
            }

            HermjollObject? obj;
            try
            {
                if (!_cacheEngine.T2Store.TryGet(hash, out obj))
                {
                    missingOrCorruptHash = hash;
                    return false;
                }
            }
            catch (StoreException)
            {
                missingOrCorruptHash = hash;
                return false;
            }

            if (HermjollObjectCodec.ComputeHash(obj.RawEnvelope.Span) != hash)
            {
                missingOrCorruptHash = hash;
                return false;
            }

            if (obj.IsEncrypted || obj.Links.Length == 0)
            {
                continue;
            }

            var nextDepth = obj.Header.Kind == ObjectKind.MerkleBranch ? depth + 1 : depth;
            var links = obj.Links.Span;
            for (var i = links.Length - 1; i >= 0; i--)
            {
                if (!visited.Contains(links[i]))
                {
                    stack.Push((links[i], nextDepth));
                }
            }
        }

        missingOrCorruptHash = null;
        return true;
    }

    /// <summary>
    /// Replicates a checkpoint/region block set to T3 peers (RF = targetRf) using ReplicationManager
    /// and optionally admits a flat signed PinManifest for untrusted encrypted pinners.
    /// </summary>
    public async Task<int> ReplicateToPeersAsync(
        IReadOnlyList<ContentHash> blockHashes,
        int targetRf,
        IReadOnlyList<FlipSession> candidateSessions,
        SigningKeyPair? ownerKey = null,
        ulong leaseTicks = 60_000,
        Func<FlipSession, ContentHash, int, ReadOnlyMemory<byte>>? pushPaymentTokenProvider = null)
    {
        ArgumentNullException.ThrowIfNull(blockHashes);
        ArgumentNullException.ThrowIfNull(candidateSessions);

        if (_replicationManager is null || targetRf <= 1 || candidateSessions.Count == 0)
        {
            return 0;
        }

        if (ownerKey is not null && blockHashes.Count > 0)
        {
            var manifest = PinManifest.CreateSigned(
                manifestId: (ulong)blockHashes[0].GetHashCode(),
                ownerKey,
                leaseExpiryTicks: 0,
                blockHashes.ToArray());
            _cacheEngine.PinSet.TryAdmitManifest(manifest, _cacheEngine.T2Store);
        }

        var replicatedCount = 0;
        for (var i = 0; i < blockHashes.Count; i++)
        {
            var rf = await _replicationManager.ReplicateObjectAsync(
                blockHashes[i],
                targetRf,
                candidateSessions,
                leaseTicks,
                pushPaymentTokenProvider).ConfigureAwait(false);
            if (rf >= targetRf)
            {
                replicatedCount++;
            }
        }

        return replicatedCount;
    }

    /// <summary>
    /// Runs iterative O(V + E) mark-and-sweep GC on T2, evicting unmarked unpinned blocks cleanly
    /// and updating per-compartment quota accounting.
    /// </summary>
    public (GcReport Report, int ReclaimedObjects, long ReclaimedBytes) RunGarbageCollect(bool removeUnmarkedImmediately = true)
    {
        var report = _cacheEngine.RunGc();
        var reclaimedObjects = 0;
        long reclaimedBytes = 0;

        if (removeUnmarkedImmediately)
        {
            for (var i = 0; i < report.UnmarkedEvictable.Count; i++)
            {
                var hash = report.UnmarkedEvictable[i];
                var size = 0;
                try
                {
                    if (_cacheEngine.T2Store.TryGet(hash, out var obj))
                    {
                        size = obj.EnvelopeByteLength;
                    }
                }
                catch (StoreException)
                {
                    size = 0;
                }

                if (_cacheEngine.T2Store.Remove(hash))
                {
                    _cacheEngine.T1Cache.Remove(hash);
                    _cacheEngine.T2UnpinnedTracker.Remove(hash);
                    reclaimedObjects++;
                    reclaimedBytes += size;
                    ReleaseHashFromQuotas(hash);
                }
            }
        }

        return (report, reclaimedObjects, reclaimedBytes);
    }

    public DiskNetStats QueryStats() => new(
        T2ObjectCount: _cacheEngine.T2Store.Count,
        T2TotalBytes: _cacheEngine.T2Store.TotalBytes,
        T2PinCount: _cacheEngine.PinSet.PinCount,
        T2ManifestCount: _cacheEngine.PinSet.ManifestCount,
        T2CorruptionDetectedCount: T2CorruptionDetectedCount,
        T2SelfHealCount: T2SelfHealCount,
        T3NetworkFetchCount: _cacheEngine.NetworkFetchCount + Interlocked.Read(ref _t3DirectFetchCount),
        T3CoalescedRequestCount: _cacheEngine.CoalescedRequestCount);

    private ushort TryReserveCompartmentBytes(ulong compartmentId, ContentHash hash, int byteSize)
    {
        lock (_gate)
        {
            if (!_compartmentBlockSizes.TryGetValue(compartmentId, out var blocks))
            {
                blocks = [];
                _compartmentBlockSizes[compartmentId] = blocks;
            }

            if (blocks.ContainsKey(hash))
            {
                return PersistenceErrorCodes.None;
            }

            var used = _compartmentUsageBytes.TryGetValue(compartmentId, out var u) ? u : 0UL;
            var added = (ulong)Math.Max(0, byteSize);
            if (_compartmentQuotaBytes.TryGetValue(compartmentId, out var quota)
                && (ulong.MaxValue - used < added || used + added > quota))
            {
                return PersistenceErrorCodes.StorageQuotaExceeded;
            }

            blocks[hash] = byteSize;
            _compartmentUsageBytes[compartmentId] = used + added;
            return PersistenceErrorCodes.None;
        }
    }

    private List<(ulong CompartmentId, int Size)> SnapshotQuotaHoldersForHash(ContentHash hash)
    {
        lock (_gate)
        {
            var holders = new List<(ulong CompartmentId, int Size)>();
            foreach (var (compId, blocks) in _compartmentBlockSizes)
            {
                if (blocks.TryGetValue(hash, out var size))
                {
                    holders.Add((compId, size));
                }
            }

            return holders;
        }
    }

    private void RestoreQuotaHoldersForHash(
        ContentHash hash,
        List<(ulong CompartmentId, int Size)> holders,
        int healedByteLength)
    {
        lock (_gate)
        {
            for (var i = 0; i < holders.Count; i++)
            {
                var (compId, _) = holders[i];
                if (!_compartmentBlockSizes.TryGetValue(compId, out var blocks))
                {
                    blocks = [];
                    _compartmentBlockSizes[compId] = blocks;
                }

                if (!blocks.ContainsKey(hash))
                {
                    blocks[hash] = healedByteLength;
                    var used = _compartmentUsageBytes.TryGetValue(compId, out var u) ? u : 0UL;
                    _compartmentUsageBytes[compId] = used + (ulong)Math.Max(0, healedByteLength);
                }
            }
        }
    }

    private void ReleaseHashFromQuotas(ContentHash hash)
    {
        lock (_gate)
        {
            foreach (var (compId, blocks) in _compartmentBlockSizes)
            {
                if (blocks.Remove(hash, out var size))
                {
                    var used = _compartmentUsageBytes.TryGetValue(compId, out var u) ? u : 0UL;
                    var delta = (ulong)Math.Max(0, size);
                    _compartmentUsageBytes[compId] = used >= delta ? used - delta : 0UL;
                }
            }
        }
    }

    private static bool TryVerifyIntegrity(HermjollObject candidate, ContentHash expectedHash) =>
        candidate.Hash == expectedHash
        && HermjollObjectCodec.ComputeHash(candidate.RawEnvelope.Span) == expectedHash;

    private static bool TryDecryptOrAuthorize(
        HermjollObject candidate,
        ReadCap? readCap,
        [NotNullWhen(true)] out HermjollObject? verified)
    {
        verified = null;

        if (readCap.HasValue)
        {
            if (!candidate.IsEncrypted)
            {
                return false;
            }

            try
            {
                verified = ObjectEncryption.Decrypt(candidate, readCap.Value);
                return true;
            }
            catch (StoreException)
            {
                return false;
            }
        }

        if (candidate.IsEncrypted)
        {
            return false;
        }

        verified = candidate;
        return true;
    }

    private void CorruptLocalT2IfDiskBacked(ContentHash hash)
    {
        if (_cacheEngine.T2Store is DiskContentStore diskStore)
        {
            var path = diskStore.GetObjectPath(hash);
            if (File.Exists(path))
            {
                var bytes = File.ReadAllBytes(path);
                if (bytes.Length > 0)
                {
                    bytes[^1] ^= 0x01;
                    File.WriteAllBytes(path, bytes);
                }
            }
        }
    }

    private void EvictCorruptLocalBlock(ContentHash hash)
    {
        _cacheEngine.T1Cache.UnmarkPinned(hash);
        _cacheEngine.T1Cache.Remove(hash);
        _cacheEngine.T2UnpinnedTracker.UnmarkPinned(hash);
        _cacheEngine.T2UnpinnedTracker.Remove(hash);
        _cacheEngine.T2Store.Remove(hash);
        ReleaseHashFromQuotas(hash);
    }

    private async Task<(HermjollObject? Raw, HermjollObject? Verified)> FetchVerifiedFromT3Async(
        ContentHash hash,
        ReadCap? readCap,
        CancellationToken cancellationToken)
    {
        if (_customT3Fetcher is not null)
        {
            Interlocked.Increment(ref _t3DirectFetchCount);
            var candidate = await _customT3Fetcher(hash, cancellationToken).ConfigureAwait(false);
            if (candidate is not null
                && TryVerifyIntegrity(candidate, hash)
                && TryDecryptOrAuthorize(candidate, readCap, out var verified))
            {
                return (candidate, verified);
            }

            return (null, null);
        }

        if (_networkNode is not null)
        {
            var sessions = _networkNode.SnapshotActiveSessions();
            for (var i = 0; i < sessions.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Interlocked.Increment(ref _t3DirectFetchCount);
                try
                {
                    var tokenProvider = FetchPaymentTokenProvider;
                    var paymentToken = tokenProvider is not null
                        ? tokenProvider(sessions[i], hash)
                        : ReadOnlyMemory<byte>.Empty;
                    var candidate = await _networkNode.GetBlockAsync(sessions[i], hash, paymentToken: paymentToken).ConfigureAwait(false);
                    if (candidate is not null
                        && TryVerifyIntegrity(candidate, hash)
                        && TryDecryptOrAuthorize(candidate, readCap, out var verified))
                    {
                        return (candidate, verified);
                    }
                }
                catch (StoreException)
                {
                    // Peer sent corrupt bytes -> continue to remaining replicas!
                }
                catch (TransportException)
                {
                    // Peer timed out or disconnected -> continue to remaining replicas!
                }
            }
        }

        return (null, null);
    }

    private void AppendSignedRootJournal(ulong compartmentId, ContentHash signedRootHash)
    {
        lock (_gate)
        {
            _inMemoryRootJournal.Add(new SignedRootJournalEntry(compartmentId, signedRootHash));
            if (string.IsNullOrWhiteSpace(_signedRootJournalPath))
            {
                return;
            }

            Span<byte> buf = stackalloc byte[SignedRootJournalRecordSize];
            EncodeSignedRootJournalRecord(compartmentId, signedRootHash, buf);

            using var fs = new FileStream(_signedRootJournalPath, FileMode.Append, FileAccess.Write, FileShare.Read);
            fs.Write(buf);
            fs.Flush(flushToDisk: true);
        }
    }

    private void WriteTornSignedRootJournalTail(ulong compartmentId, ContentHash signedRootHash)
    {
        lock (_gate)
        {
            if (string.IsNullOrWhiteSpace(_signedRootJournalPath))
            {
                return;
            }

            Span<byte> buf = stackalloc byte[SignedRootJournalRecordSize];
            EncodeSignedRootJournalRecord(compartmentId, signedRootHash, buf);

            using var fs = new FileStream(_signedRootJournalPath, FileMode.Append, FileAccess.Write, FileShare.Read);
            // Simulate abrupt power cut mid-record: write only partial prefix.
            fs.Write(buf[..20]);
            fs.Flush(flushToDisk: true);
        }
    }

    private static void EncodeSignedRootJournalRecord(ulong compartmentId, ContentHash signedRootHash, Span<byte> destination)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(destination[0..4], SignedRootJournalBodySize);
        SignedRootJournalMagic.CopyTo(destination[4..8]);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[8..16], compartmentId);
        signedRootHash.WriteTo(destination.Slice(16, ContentHash.ByteLength));
        var crc = Crc32C.Compute(destination[..(4 + SignedRootJournalBodySize)]);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[(4 + SignedRootJournalBodySize)..SignedRootJournalRecordSize], crc);
    }
}
