using Hermjoll.Network.CacheEngine.Store;
using Hermjoll.Network.CacheEngine.Transport;
using Laeradr.Isa.Model;

namespace Hermjoll.Network.CacheEngine.Cache;

public sealed record TieredCacheConfig(
    long T1RamMaxBytes = 16 * 1024 * 1024,
    long T2DiskUnpinnedMaxBytes = 128 * 1024 * 1024,
    int PrefetchWindow = 4,
    long? PrefetchBudgetBytes = null);

/// <summary>
/// Unified multi-tier content-addressed caching engine bridging T1 Host RAM (S3FifoCache)
/// <-> T2 Local Disk/Store (IContentStore + PinSet + unpinned S3-FIFO quota)
/// <-> T3 Peer Network (FlipPeerNode), with singleflight coalescing and bounded Merkle-sibling prefetch.
/// </summary>
public sealed class TieredCacheEngine
{
    public const int MaxPrefetchWindow = 16;

    private sealed class InFlightFetch
    {
        private int _hasDemandCaller;

        public InFlightFetch(bool isDemand)
        {
            _hasDemandCaller = isDemand ? 1 : 0;
        }

        public bool HasDemandCaller => Volatile.Read(ref _hasDemandCaller) != 0;

        public void UpgradeToDemand() => Interlocked.Exchange(ref _hasDemandCaller, 1);

        public required Lazy<Task<HermjollObject?>> LazyTask { get; init; }
    }

    private readonly S3FifoCache _t1Cache;
    private readonly S3FifoCache _t2UnpinnedTracker;
    private readonly IContentStore _t2Store;
    private readonly PinSet _pinSet;
    private readonly SignedRootTable _signedRoots;
    private readonly FlipPeerNode? _networkNode;
    private readonly INetworkClock _clock;
    private readonly int _prefetchWindow;
    private readonly Lock _cacheGate = new();
    private readonly Lock _inFlightGate = new();
    private readonly Dictionary<ContentHash, InFlightFetch> _inFlightFetches = [];
    private readonly Func<ContentHash, CancellationToken, Task<HermjollObject?>>? _customRemoteFetcher;
    private long _networkFetchCount;
    private long _coalescedRequestCount;
    private long _prefetchScheduledCount;

    public TieredCacheEngine(
        IContentStore t2Store,
        PinSet? pinSet = null,
        SignedRootTable? signedRoots = null,
        FlipPeerNode? networkNode = null,
        TieredCacheConfig? config = null,
        INetworkClock? clock = null,
        Func<ContentHash, CancellationToken, Task<HermjollObject?>>? customRemoteFetcher = null)
    {
        ArgumentNullException.ThrowIfNull(t2Store);
        var cfg = config ?? new TieredCacheConfig();
        _t2Store = t2Store;
        _pinSet = pinSet ?? new PinSet();
        _signedRoots = signedRoots ?? networkNode?.SignedRoots ?? new SignedRootTable();
        _networkNode = networkNode;
        _clock = clock ?? SystemNetworkClock.Instance;
        _prefetchWindow = Math.Clamp(cfg.PrefetchWindow, 0, MaxPrefetchWindow);
        _customRemoteFetcher = customRemoteFetcher;

        _t1Cache = new S3FifoCache(cfg.T1RamMaxBytes, cfg.PrefetchBudgetBytes);
        _t2UnpinnedTracker = new S3FifoCache(cfg.T2DiskUnpinnedMaxBytes);
        _t2UnpinnedTracker.Evicted += OnT2UnpinnedEvicted;
    }

    public S3FifoCache T1Cache => _t1Cache;

    public S3FifoCache T2UnpinnedTracker => _t2UnpinnedTracker;

    public IContentStore T2Store => _t2Store;

    public PinSet PinSet => _pinSet;

    public SignedRootTable SignedRoots => _signedRoots;

    public long NetworkFetchCount => Interlocked.Read(ref _networkFetchCount);

    public long CoalescedRequestCount => Interlocked.Read(ref _coalescedRequestCount);

    public long PrefetchScheduledCount => Interlocked.Read(ref _prefetchScheduledCount);

    public ContentHash PutLocal(HermjollObject obj, bool isPrefetch = false)
    {
        ArgumentNullException.ThrowIfNull(obj);
        lock (_cacheGate)
        {
            _t2Store.Put(obj);
            _t2UnpinnedTracker.Put(obj, isPrefetch);
            _t1Cache.Put(obj, isPrefetch);
        }

        if (obj.Header.Kind == ObjectKind.SignedRoot && !obj.IsEncrypted)
        {
            _signedRoots.TryIngest(obj, _t2Store);
        }

        return obj.Hash;
    }

    public bool TryPin(PinRecord record, out ContentHash? missingHash)
    {
        if (!_pinSet.TryPin(record, _t2Store, out missingHash))
        {
            return false;
        }

        // Protect only the newly pinned root's reachable subgraph in T2; T1 RAM stays strictly bounded by T1RamMaxBytes.
        var reachable = PinSet.CollectReachableHashes(record.RootHash, record.Kind, _t2Store);
        lock (_cacheGate)
        {
            foreach (var hash in reachable)
            {
                _t2UnpinnedTracker.MarkPinned(hash);
            }
        }

        return true;
    }

    public bool Unpin(ContentHash rootHash)
    {
        if (!_pinSet.Unpin(rootHash))
        {
            return false;
        }

        RunGc();
        return true;
    }

    public GcReport RunGc()
    {
        var report = _pinSet.RunMarkAndSweepGc(_t2Store, _clock.NowTicks);
        lock (_cacheGate)
        {
            foreach (var hash in report.MarkedReachable)
            {
                _t2UnpinnedTracker.MarkPinned(hash);
            }

            for (var i = 0; i < report.UnmarkedEvictable.Count; i++)
            {
                var hash = report.UnmarkedEvictable[i];
                _t2UnpinnedTracker.UnmarkPinned(hash);
            }
        }

        return report;
    }

    public Task<HermjollObject?> GetAsync(
        ContentHash hash,
        FreshnessMode freshness = FreshnessMode.StaleWhileRevalidate,
        CancellationToken cancellationToken = default)
    {
        // T1 Host RAM lookup
        lock (_cacheGate)
        {
            if (_t1Cache.TryGet(hash, out var ramObj))
            {
                return Task.FromResult<HermjollObject?>(ramObj);
            }
        }

        // T2 Local Disk/Store lookup
        if (_t2Store.TryGet(hash, out var diskObj))
        {
            lock (_cacheGate)
            {
                _t1Cache.Put(diskObj);
                _t2UnpinnedTracker.TryGet(hash, out _);
            }

            return Task.FromResult<HermjollObject?>(diskObj);
        }

        if (freshness == FreshnessMode.CacheOnly)
        {
            return Task.FromResult<HermjollObject?>(null);
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<HermjollObject?>(cancellationToken);
        }

        // T3 Peer Network with strict lock-guarded Lazy singleflight coalescing: N concurrent misses -> at most 1 outbound fetch!
        var created = false;
        InFlightFetch entry;
        lock (_inFlightGate)
        {
            if (!_inFlightFetches.TryGetValue(hash, out entry!))
            {
                created = true;
                InFlightFetch? createdEntry = null;
                createdEntry = new InFlightFetch(isDemand: true)
                {
                    LazyTask = new Lazy<Task<HermjollObject?>>(
                        () => FetchRemoteAndPromoteAsync(hash, createdEntry!, initialIsPrefetch: false),
                        LazyThreadSafetyMode.ExecutionAndPublication),
                };
                entry = createdEntry;
                _inFlightFetches[hash] = entry;
            }
            else
            {
                entry.UpgradeToDemand();
            }
        }

        if (!created)
        {
            Interlocked.Increment(ref _coalescedRequestCount);
        }

        var sharedTask = entry.LazyTask.Value;
        return AwaitDemandFetchAsync(sharedTask, cancellationToken);
    }

    /// <summary>
    /// Fetches a child of a MerkleBranch and schedules bounded lookahead prefetches for up to
    /// <c>PrefetchWindow</c> adjacent sibling hashes within the dedicated prefetch byte budget.
    /// </summary>
    public async Task<HermjollObject?> GetMerkleChildWithPrefetchAsync(
        HermjollObject merkleBranch,
        int childIndex,
        FreshnessMode freshness = FreshnessMode.StaleWhileRevalidate,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(merkleBranch);
        if (merkleBranch.Header.Kind != ObjectKind.MerkleBranch)
        {
            throw new StoreException(StoreErrorCode.InvalidEnvelope, "Expected MerkleBranch object.");
        }

        var entries = merkleBranch.BranchEntries.Span;
        if (childIndex < 0 || childIndex >= entries.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(childIndex));
        }

        var targetHash = entries[childIndex].ChildHash;

        // Trigger bounded sibling lookahead prefetch when permitted.
        if (freshness != FreshnessMode.CacheOnly && _prefetchWindow > 0)
        {
            var end = Math.Min(entries.Length, childIndex + 1 + _prefetchWindow);
            for (var s = childIndex + 1; s < end; s++)
            {
                var siblingHash = entries[s].ChildHash;
                bool alreadyLocal;
                lock (_cacheGate)
                {
                    alreadyLocal = _t1Cache.Contains(siblingHash);
                }

                if (alreadyLocal || _t2Store.Contains(siblingHash))
                {
                    continue;
                }

                InFlightFetch? newPrefetch = null;
                lock (_inFlightGate)
                {
                    if (!_inFlightFetches.ContainsKey(siblingHash))
                    {
                        InFlightFetch? createdEntry = null;
                        createdEntry = new InFlightFetch(isDemand: false)
                        {
                            LazyTask = new Lazy<Task<HermjollObject?>>(
                                () => FetchRemoteAndPromoteAsync(siblingHash, createdEntry!, initialIsPrefetch: true),
                                LazyThreadSafetyMode.ExecutionAndPublication),
                        };
                        newPrefetch = createdEntry;
                        _inFlightFetches[siblingHash] = newPrefetch;
                    }
                }

                if (newPrefetch is not null)
                {
                    Interlocked.Increment(ref _prefetchScheduledCount);
                    ObserveFireAndForget(newPrefetch.LazyTask.Value);
                }
            }
        }

        return await GetAsync(targetHash, freshness, cancellationToken).ConfigureAwait(false);
    }

    public async Task<RootResolution?> GetSignedRootAsync(
        SignedRootKey key,
        ulong signerIdHint,
        uint namespaceTag,
        FreshnessMode freshness = FreshnessMode.StaleWhileRevalidate,
        int quorumK = 3)
    {
        if (freshness == FreshnessMode.CacheOnly)
        {
            return _signedRoots.TryGetResolution(key, out var cached) ? cached : null;
        }

        if (freshness == FreshnessMode.StaleWhileRevalidate)
        {
            _signedRoots.TryGetResolution(key, out var local);
            if (_networkNode is not null)
            {
                var sessions = _networkNode.SnapshotActiveSessions();
                for (var i = 0; i < sessions.Count; i++)
                {
                    ObserveFireAndForget(_networkNode.GetSignedRootsAsync(sessions[i], signerIdHint, namespaceTag));
                }
            }

            return local;
        }

        // QuorumFresh: query >= quorumK active sessions before returning the frontier.
        if (_networkNode is null)
        {
            throw new TransportException(TransportErrorCode.QuorumUnavailable, "No network node attached for QuorumFresh query.");
        }

        var peers = _networkNode.SnapshotActiveSessions();
        var required = Math.Max(1, quorumK);
        if (peers.Count < required)
        {
            throw new TransportException(
                TransportErrorCode.QuorumUnavailable,
                $"QuorumFresh requires {required} peers, but only {peers.Count} active peer sessions exist.");
        }

        var tasks = new Task<IReadOnlyList<HermjollObject>>[required];
        for (var i = 0; i < required; i++)
        {
            tasks[i] = _networkNode.GetSignedRootsAsync(peers[i], signerIdHint, namespaceTag);
        }

        var responses = await Task.WhenAll(tasks).ConfigureAwait(false);
        for (var r = 0; r < responses.Length; r++)
        {
            for (var j = 0; j < responses[r].Count; j++)
            {
                _signedRoots.TryIngest(responses[r][j], _t2Store);
            }
        }

        return _signedRoots.TryGetResolution(key, out var resolved) ? resolved : null;
    }

    private async Task<HermjollObject?> AwaitDemandFetchAsync(
        Task<HermjollObject?> sharedTask,
        CancellationToken cancellationToken)
    {
        var result = cancellationToken.CanBeCanceled
            ? await sharedTask.WaitAsync(cancellationToken).ConfigureAwait(false)
            : await sharedTask.ConfigureAwait(false);

        if (result is not null)
        {
            // Guarantee demand promotion into T1/T2 even if this call coalesced onto a prefetch
            // whose prefetch budget was full right before completion.
            lock (_cacheGate)
            {
                if (!_t2Store.Contains(result.Hash))
                {
                    _t2Store.Put(result);
                    _t2UnpinnedTracker.Put(result, isPrefetch: false);
                }

                if (!_t1Cache.Contains(result.Hash))
                {
                    _t1Cache.Put(result, isPrefetch: false);
                }
            }
        }

        return result;
    }

    private async Task<HermjollObject?> FetchRemoteAndPromoteAsync(
        ContentHash hash,
        InFlightFetch entry,
        bool initialIsPrefetch)
    {
        try
        {
            Interlocked.Increment(ref _networkFetchCount);
            HermjollObject? fetched = null;

            if (_customRemoteFetcher is not null)
            {
                // Decouple shared singleflight fetch from any individual caller's cancellation token.
                fetched = await _customRemoteFetcher(hash, CancellationToken.None).ConfigureAwait(false);
            }
            else if (_networkNode is not null)
            {
                var sessions = _networkNode.SnapshotActiveSessions();
                for (var i = 0; i < sessions.Count; i++)
                {
                    var obj = await _networkNode.GetBlockAsync(sessions[i], hash).ConfigureAwait(false);
                    if (obj is not null)
                    {
                        fetched = obj;
                        break;
                    }
                }
            }

            if (fetched is not null)
            {
                if (fetched.Hash != hash)
                {
                    throw new StoreException(StoreErrorCode.HashMismatch, $"Remote peer returned object {fetched.Hash} for requested {hash}.");
                }

                var isPrefetchOnly = initialIsPrefetch && !entry.HasDemandCaller;
                lock (_cacheGate)
                {
                    // Speculative prefetches respect the dedicated T1 prefetch budget and do not evict demand entries.
                    var admittedT1 = _t1Cache.Put(fetched, isPrefetchOnly);
                    if (!isPrefetchOnly || admittedT1)
                    {
                        _t2Store.Put(fetched);
                        _t2UnpinnedTracker.Put(fetched, isPrefetchOnly);
                    }
                }
            }

            return fetched;
        }
        finally
        {
            lock (_inFlightGate)
            {
                if (_inFlightFetches.TryGetValue(hash, out var current) && ReferenceEquals(current, entry))
                {
                    _inFlightFetches.Remove(hash);
                }
            }
        }
    }

    private static void ObserveFireAndForget(Task task)
    {
        if (task.IsCompleted)
        {
            _ = task.Exception;
            return;
        }

        _ = task.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private void OnT2UnpinnedEvicted(object? sender, CacheEvictedEventArgs e)
    {
        if (!_t2UnpinnedTracker.IsPinned(e.Hash))
        {
            _t2Store.Remove(e.Hash);
        }
    }
}
