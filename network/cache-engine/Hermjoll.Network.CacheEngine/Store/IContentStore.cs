using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using Laeradr.Isa.Model;

namespace Hermjoll.Network.CacheEngine.Store;

/// <summary>
/// Content-addressed immutable object store contract.
/// </summary>
public interface IContentStore
{
    int Count { get; }

    long TotalBytes { get; }

    bool Contains(ContentHash hash);

    bool TryGet(ContentHash hash, [NotNullWhen(true)] out HermjollObject? obj);

    HermjollObject GetRequired(ContentHash hash);

    ContentHash Put(HermjollObject obj);

    ContentHash PutVerified(ReadOnlySpan<byte> rawEnvelope, ContentHash? expectedHash = null);

    bool Remove(ContentHash hash);

    IReadOnlyCollection<ContentHash> EnumerateHashes();
}

/// <summary>
/// Thread-safe O(1) in-memory content-addressed store.
/// </summary>
public sealed class InMemoryContentStore : IContentStore
{
    private readonly ConcurrentDictionary<ContentHash, HermjollObject> _objects = new();
    private long _totalBytes;

    public int Count => _objects.Count;

    public long TotalBytes => Interlocked.Read(ref _totalBytes);

    public bool Contains(ContentHash hash) => _objects.ContainsKey(hash);

    public bool TryGet(ContentHash hash, [NotNullWhen(true)] out HermjollObject? obj) =>
        _objects.TryGetValue(hash, out obj);

    public HermjollObject GetRequired(ContentHash hash)
    {
        if (_objects.TryGetValue(hash, out var obj))
        {
            return obj;
        }

        throw new StoreException(StoreErrorCode.NotFound, $"Object {hash} not found in store.");
    }

    public ContentHash Put(HermjollObject obj)
    {
        ArgumentNullException.ThrowIfNull(obj);
        if (_objects.TryAdd(obj.Hash, obj))
        {
            Interlocked.Add(ref _totalBytes, obj.EnvelopeByteLength);
        }

        return obj.Hash;
    }

    public ContentHash PutVerified(ReadOnlySpan<byte> rawEnvelope, ContentHash? expectedHash = null)
    {
        var decoded = HermjollObjectCodec.Decode(rawEnvelope, expectedHash);
        return Put(decoded);
    }

    public bool Remove(ContentHash hash)
    {
        if (_objects.TryRemove(hash, out var removed))
        {
            Interlocked.Add(ref _totalBytes, -removed.EnvelopeByteLength);
            return true;
        }

        return false;
    }

    public IReadOnlyCollection<ContentHash> EnumerateHashes()
    {
        var list = new List<ContentHash>(_objects.Count);
        foreach (var kvp in _objects)
        {
            list.Add(kvp.Key);
        }

        return list;
    }
}

/// <summary>
/// Local non-volatile directory-backed content-addressed store (T2) with atomic write-and-verify
/// and full ContentHash verification on read.
/// </summary>
public sealed class DiskContentStore : IContentStore
{
    private readonly string _rootDirectory;
    private readonly ConcurrentDictionary<ContentHash, int> _index = new();
    private long _totalBytes;

    public DiskContentStore(string rootDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        _rootDirectory = Path.GetFullPath(rootDirectory);
        Directory.CreateDirectory(_rootDirectory);
        RebuildIndex();
    }

    public string RootDirectory => _rootDirectory;

    public int Count => _index.Count;

    public long TotalBytes => Interlocked.Read(ref _totalBytes);

    public bool Contains(ContentHash hash) => _index.ContainsKey(hash);

    public bool TryGet(ContentHash hash, [NotNullWhen(true)] out HermjollObject? obj)
    {
        if (!_index.ContainsKey(hash))
        {
            obj = null;
            return false;
        }

        var path = GetObjectPath(hash);
        if (!File.Exists(path))
        {
            RemoveIndexEntry(hash);
            obj = null;
            return false;
        }

        var raw = File.ReadAllBytes(path);
        obj = HermjollObjectCodec.Decode(raw, hash);
        return true;
    }

    public HermjollObject GetRequired(ContentHash hash)
    {
        if (TryGet(hash, out var obj))
        {
            return obj;
        }

        throw new StoreException(StoreErrorCode.NotFound, $"Object {hash} not found in disk store.");
    }

    public ContentHash Put(HermjollObject obj)
    {
        ArgumentNullException.ThrowIfNull(obj);
        var raw = obj.RawEnvelope.Span;
        // Re-verify hash integrity before persisting.
        var computed = HermjollObjectCodec.ComputeHash(raw);
        if (computed != obj.Hash)
        {
            throw new StoreException(StoreErrorCode.HashMismatch, $"Object hash mismatch prior to disk write: {obj.Hash} != {computed}.");
        }

        WriteAtomically(obj.Hash, raw);
        return obj.Hash;
    }

    public ContentHash PutVerified(ReadOnlySpan<byte> rawEnvelope, ContentHash? expectedHash = null)
    {
        var decoded = HermjollObjectCodec.Decode(rawEnvelope, expectedHash);
        WriteAtomically(decoded.Hash, decoded.RawEnvelope.Span);
        return decoded.Hash;
    }

    public bool Remove(ContentHash hash)
    {
        var existed = RemoveIndexEntry(hash);
        var path = GetObjectPath(hash);
        if (File.Exists(path))
        {
            File.Delete(path);
            return true;
        }

        return existed;
    }

    public IReadOnlyCollection<ContentHash> EnumerateHashes()
    {
        var list = new List<ContentHash>(_index.Count);
        foreach (var kvp in _index)
        {
            list.Add(kvp.Key);
        }

        return list;
    }

    public string GetObjectPath(ContentHash hash)
    {
        var hex = hash.ToHexString();
        return Path.Combine(_rootDirectory, hex[..2], $"{hex}.hjob");
    }

    private void WriteAtomically(ContentHash hash, ReadOnlySpan<byte> raw)
    {
        if (_index.ContainsKey(hash))
        {
            return;
        }

        var destPath = GetObjectPath(hash);
        var shardDir = Path.GetDirectoryName(destPath)!;
        Directory.CreateDirectory(shardDir);

        var tempPath = Path.Combine(shardDir, $".{hash.ToHexString()}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(raw);
                fs.Flush(flushToDisk: true);
            }

            File.Move(tempPath, destPath, overwrite: true);
            if (_index.TryAdd(hash, raw.Length))
            {
                Interlocked.Add(ref _totalBytes, raw.Length);
            }
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
    }

    private bool RemoveIndexEntry(ContentHash hash)
    {
        if (_index.TryRemove(hash, out var size))
        {
            Interlocked.Add(ref _totalBytes, -size);
            return true;
        }

        return false;
    }

    private void RebuildIndex()
    {
        foreach (var file in Directory.EnumerateFiles(_rootDirectory, "*.hjob", SearchOption.AllDirectories))
        {
            var stem = Path.GetFileNameWithoutExtension(file);
            if (!ContentHash.TryParseHex(stem, out var hash))
            {
                continue;
            }

            var info = new FileInfo(file);
            if (_index.TryAdd(hash, (int)info.Length))
            {
                Interlocked.Add(ref _totalBytes, info.Length);
            }
        }
    }
}
