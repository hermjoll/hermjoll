using System.Diagnostics.CodeAnalysis;
using Hermjoll.Network.CacheEngine.Store;
using Laeradr.Isa.Model;

namespace Hermjoll.Network.CacheEngine.Cache;

/// <summary>
/// Event payload emitted when an unpinned object is evicted from S3FifoCache.
/// </summary>
public sealed class CacheEvictedEventArgs : EventArgs
{
    public CacheEvictedEventArgs(ContentHash hash, HermjollObject evictedObject)
    {
        Hash = hash;
        EvictedObject = evictedObject;
    }

    public ContentHash Hash { get; }

    public HermjollObject EvictedObject { get; }
}

/// <summary>
/// Kind-aware amortized O(1) S3-FIFO cache (Small 10% / Main 90% / Ghost metadata-only ring)
/// with pin guard and bounded speculative prefetch budget.
/// </summary>
public sealed class S3FifoCache
{
    private enum QueueMembership
    {
        Pinned = 0,
        Small = 1,
        Main = 2,
    }

    private sealed class CacheEntry
    {
        public required HermjollObject Object { get; init; }

        public required int ByteSize { get; init; }

        public required bool IsPrefetch { get; set; }

        public required QueueMembership Queue { get; set; }

        public int Freq { get; set; }

        public bool Removed { get; set; }
    }

    private readonly long _maxBytes;
    private readonly long _smallBudgetBytes;
    private readonly long _prefetchBudgetBytes;
    private readonly int _ghostMaxEntries;

    private readonly Dictionary<ContentHash, CacheEntry> _entries;
    private readonly Queue<CacheEntry> _smallQueue;
    private readonly Queue<CacheEntry> _mainQueue;
    private readonly LinkedList<ContentHash> _ghostList = new();
    private readonly Dictionary<ContentHash, LinkedListNode<ContentHash>> _ghostIndex;
    private readonly HashSet<ContentHash> _pinnedHashes = [];

    private long _smallBytes;
    private long _mainBytes;
    private long _pinnedBytes;
    private long _prefetchBytes;

    public S3FifoCache(long maxBytes, long? prefetchBudgetBytes = null, int? ghostMaxEntries = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxBytes, 64);
        _maxBytes = maxBytes;
        _smallBudgetBytes = Math.Max(64, maxBytes / 10);
        _prefetchBudgetBytes = prefetchBudgetBytes ?? Math.Max(64, maxBytes / 8);
        _ghostMaxEntries = ghostMaxEntries ?? Math.Max(64, (int)Math.Min(1_000_000, (maxBytes / 256) * 9 / 10));

        var estimatedEntries = (int)Math.Clamp(maxBytes / 512, 16, 65_536);
        _entries = new Dictionary<ContentHash, CacheEntry>(estimatedEntries);
        _smallQueue = new Queue<CacheEntry>(Math.Max(16, estimatedEntries / 8));
        _mainQueue = new Queue<CacheEntry>(estimatedEntries);
        _ghostIndex = new Dictionary<ContentHash, LinkedListNode<ContentHash>>(Math.Min(estimatedEntries, _ghostMaxEntries));
    }

    public long MaxBytes => _maxBytes;

    public long SmallBytes => _smallBytes;

    public long MainBytes => _mainBytes;

    public long PinnedBytes => _pinnedBytes;

    public long PrefetchBytes => _prefetchBytes;

    public long UnpinnedBytes => _smallBytes + _mainBytes;

    public long TotalBytes => _smallBytes + _mainBytes + _pinnedBytes;

    public int Count => _entries.Count;

    public int GhostCount => _ghostIndex.Count;

    public long HitCount { get; private set; }

    public long MissCount { get; private set; }

    public long EvictionCount { get; private set; }

    public event EventHandler<CacheEvictedEventArgs>? Evicted;

    public bool Contains(ContentHash hash) => _entries.ContainsKey(hash);

    public bool IsPinned(ContentHash hash) => _pinnedHashes.Contains(hash);

    public bool TryGet(ContentHash hash, [NotNullWhen(true)] out HermjollObject? obj)
    {
        if (_entries.TryGetValue(hash, out var entry) && !entry.Removed)
        {
            HitCount++;
            if (entry.Freq < 3)
            {
                entry.Freq++;
            }

            if (entry.IsPrefetch)
            {
                entry.IsPrefetch = false;
                _prefetchBytes -= entry.ByteSize;
            }

            obj = entry.Object;
            return true;
        }

        MissCount++;
        obj = null;
        return false;
    }

    public bool Put(HermjollObject obj, bool isPrefetch = false)
    {
        ArgumentNullException.ThrowIfNull(obj);

        var hash = obj.Hash;
        if (_entries.TryGetValue(hash, out var existing) && !existing.Removed)
        {
            if (existing.Freq < 3)
            {
                existing.Freq++;
            }

            if (!isPrefetch && existing.IsPrefetch)
            {
                existing.IsPrefetch = false;
                _prefetchBytes -= existing.ByteSize;
            }

            return true;
        }

        var byteSize = obj.EnvelopeByteLength;
        var isPinned = _pinnedHashes.Contains(hash);

        if (isPinned)
        {
            var pinnedEntry = new CacheEntry
            {
                Object = obj,
                ByteSize = byteSize,
                IsPrefetch = false,
                Queue = QueueMembership.Pinned,
                Freq = 3,
            };
            _entries[hash] = pinnedEntry;
            _pinnedBytes += byteSize;
            return true;
        }

        if (isPrefetch)
        {
            // Speculative prefetches strictly respect their dedicated byte budget and never evict demand/pinned entries.
            if (byteSize > _prefetchBudgetBytes || _prefetchBytes + byteSize > _prefetchBudgetBytes || UnpinnedBytes + byteSize > _maxBytes)
            {
                return false;
            }
        }
        else if (byteSize > _maxBytes)
        {
            return false;
        }

        var inGhost = false;
        if (_ghostIndex.Remove(hash, out var ghostNode))
        {
            _ghostList.Remove(ghostNode);
            inGhost = true;
        }
        var kind = obj.Header.Kind;
        var directToMain = inGhost ||
            (!isPrefetch && kind is ObjectKind.CodeBundle or ObjectKind.RegionImage or ObjectKind.SignedRoot);

        while (!isPrefetch && UnpinnedBytes + byteSize > _maxBytes)
        {
            if (!EvictOne())
            {
                break;
            }
        }

        var initialFreq = directToMain
            ? (kind is ObjectKind.CodeBundle or ObjectKind.RegionImage or ObjectKind.SignedRoot ? 1 : 0)
            : (kind is ObjectKind.StructNode or ObjectKind.MerkleBranch ? 1 : 0);

        var entry = new CacheEntry
        {
            Object = obj,
            ByteSize = byteSize,
            IsPrefetch = isPrefetch,
            Queue = directToMain ? QueueMembership.Main : QueueMembership.Small,
            Freq = initialFreq,
        };

        _entries[hash] = entry;
        if (isPrefetch)
        {
            _prefetchBytes += byteSize;
        }

        if (directToMain)
        {
            _mainQueue.Enqueue(entry);
            _mainBytes += byteSize;
        }
        else
        {
            _smallQueue.Enqueue(entry);
            _smallBytes += byteSize;
        }

        return true;
    }

    public void MarkPinned(ContentHash hash)
    {
        if (!_pinnedHashes.Add(hash))
        {
            return;
        }

        if (_entries.TryGetValue(hash, out var oldEntry) && !oldEntry.Removed && oldEntry.Queue != QueueMembership.Pinned)
        {
            if (oldEntry.Queue == QueueMembership.Small)
            {
                _smallBytes -= oldEntry.ByteSize;
            }
            else if (oldEntry.Queue == QueueMembership.Main)
            {
                _mainBytes -= oldEntry.ByteSize;
            }

            if (oldEntry.IsPrefetch)
            {
                oldEntry.IsPrefetch = false;
                _prefetchBytes -= oldEntry.ByteSize;
            }

            oldEntry.Removed = true;
            var pinnedEntry = new CacheEntry
            {
                Object = oldEntry.Object,
                ByteSize = oldEntry.ByteSize,
                IsPrefetch = false,
                Queue = QueueMembership.Pinned,
                Freq = 3,
            };
            _entries[hash] = pinnedEntry;
            _pinnedBytes += pinnedEntry.ByteSize;
        }
    }

    public void UnmarkPinned(ContentHash hash)
    {
        if (!_pinnedHashes.Remove(hash))
        {
            return;
        }

        if (_entries.TryGetValue(hash, out var oldEntry) && !oldEntry.Removed && oldEntry.Queue == QueueMembership.Pinned)
        {
            _pinnedBytes -= oldEntry.ByteSize;
            oldEntry.Removed = true;

            var unpinnedEntry = new CacheEntry
            {
                Object = oldEntry.Object,
                ByteSize = oldEntry.ByteSize,
                IsPrefetch = false,
                Queue = QueueMembership.Main,
                Freq = 1,
            };
            _entries[hash] = unpinnedEntry;
            _mainQueue.Enqueue(unpinnedEntry);
            _mainBytes += unpinnedEntry.ByteSize;

            while (UnpinnedBytes > _maxBytes)
            {
                if (!EvictOne())
                {
                    break;
                }
            }
        }
    }

    public bool Remove(ContentHash hash)
    {
        if (!_entries.TryGetValue(hash, out var entry))
        {
            return false;
        }

        _entries.Remove(hash);
        entry.Removed = true;
        if (entry.IsPrefetch)
        {
            _prefetchBytes -= entry.ByteSize;
        }

        switch (entry.Queue)
        {
            case QueueMembership.Pinned:
                _pinnedBytes -= entry.ByteSize;
                break;
            case QueueMembership.Small:
                _smallBytes -= entry.ByteSize;
                break;
            case QueueMembership.Main:
                _mainBytes -= entry.ByteSize;
                break;
        }

        return true;
    }

    private bool EvictOne()
    {
        if (_smallBytes > _smallBudgetBytes || _mainBytes == 0)
        {
            if (EvictFromSmall())
            {
                return true;
            }
        }

        if (EvictFromMain())
        {
            return true;
        }

        return EvictFromSmall();
    }

    private bool EvictFromSmall()
    {
        while (_smallQueue.Count > 0)
        {
            var entry = _smallQueue.Dequeue();
            if (entry.Removed || entry.Queue != QueueMembership.Small)
            {
                continue;
            }

            _smallBytes -= entry.ByteSize;
            if (entry.Freq > 0)
            {
                entry.Freq = 0;
                entry.Queue = QueueMembership.Main;
                _mainQueue.Enqueue(entry);
                _mainBytes += entry.ByteSize;

                if (UnpinnedBytes > _maxBytes)
                {
                    return EvictFromMain();
                }

                continue;
            }

            FinishEviction(entry, addToGhost: true);
            return true;
        }

        return false;
    }

    private bool EvictFromMain()
    {
        while (_mainQueue.Count > 0)
        {
            var entry = _mainQueue.Dequeue();
            if (entry.Removed || entry.Queue != QueueMembership.Main)
            {
                continue;
            }

            if (entry.Freq > 0)
            {
                entry.Freq--;
                _mainQueue.Enqueue(entry);
                continue;
            }

            _mainBytes -= entry.ByteSize;
            FinishEviction(entry, addToGhost: false);
            return true;
        }

        return false;
    }

    private void FinishEviction(CacheEntry entry, bool addToGhost)
    {
        entry.Removed = true;
        _entries.Remove(entry.Object.Hash);
        if (entry.IsPrefetch)
        {
            _prefetchBytes -= entry.ByteSize;
        }

        EvictionCount++;
        if (addToGhost)
        {
            AddToGhost(entry.Object.Hash);
        }

        Evicted?.Invoke(this, new CacheEvictedEventArgs(entry.Object.Hash, entry.Object));
    }

    private void AddToGhost(ContentHash hash)
    {
        if (_ghostIndex.ContainsKey(hash))
        {
            return;
        }

        if (_ghostIndex.Count >= _ghostMaxEntries && _ghostList.First is { } oldest)
        {
            _ghostList.RemoveFirst();
            _ghostIndex.Remove(oldest.Value);
            oldest.Value = hash;
            _ghostList.AddLast(oldest);
            _ghostIndex[hash] = oldest;
            return;
        }

        var node = _ghostList.AddLast(hash);
        _ghostIndex[hash] = node;
    }
}
