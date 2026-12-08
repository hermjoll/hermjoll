using System.Buffers.Binary;
using System.Security.Cryptography;
using Hermjoll.Network.CacheEngine.Store;
using Laeradr.Isa.Model;

namespace Hermjoll.Network.CacheEngine.Cache;

public enum PinKind
{
    None = 0,
    LocalPersistent = 0x01,
    RecursiveDag = 0x02,
    EphemeralLease = 0x03,
}

public readonly record struct PinRecord(
    ContentHash RootHash,
    PinKind Kind,
    ulong LeaseExpiryTicks = 0,
    int TargetReplicationFactor = 1);

/// <summary>
/// Flat signed PinManifest enabling untrusted remote pinners to pin encrypted ciphertext subgraphs
/// without decrypting or inspecting internal links.
/// </summary>
public sealed class PinManifest
{
    private static ReadOnlySpan<byte> Domain => "HERMJOLL-PIN-MANIFEST-V1\0"u8;

    public PinManifest(
        ulong manifestId,
        SigAlg ownerSigAlg,
        byte[] ownerPublicKey,
        ulong leaseExpiryTicks,
        ContentHash[] ciphertextHashes,
        byte[] signature)
    {
        ManifestId = manifestId;
        OwnerSigAlg = ownerSigAlg;
        OwnerPublicKey = ownerPublicKey;
        LeaseExpiryTicks = leaseExpiryTicks;
        CiphertextHashes = ciphertextHashes;
        Signature = signature;
        OwnerSignerIdHint = SigningKeyPair.ComputeSignerIdHint(ownerSigAlg, ownerPublicKey);
    }

    public ulong ManifestId { get; }

    public SigAlg OwnerSigAlg { get; }

    public ulong OwnerSignerIdHint { get; }

    public ReadOnlyMemory<byte> OwnerPublicKey { get; }

    public ulong LeaseExpiryTicks { get; }

    public IReadOnlyList<ContentHash> CiphertextHashes { get; }

    public ReadOnlyMemory<byte> Signature { get; }

    public static PinManifest CreateSigned(
        ulong manifestId,
        SigningKeyPair ownerKey,
        ulong leaseExpiryTicks,
        ReadOnlySpan<ContentHash> ciphertextHashes)
    {
        ArgumentNullException.ThrowIfNull(ownerKey);

        var hashes = ciphertextHashes.ToArray();
        var pubKey = ownerKey.GetPublicKeyCopy();
        var transcript = ComputeTranscript(manifestId, ownerKey.Algorithm, pubKey, leaseExpiryTicks, hashes);
        var sig = ownerKey.Sign(transcript);
        return new PinManifest(manifestId, ownerKey.Algorithm, pubKey, leaseExpiryTicks, hashes, sig);
    }

    public bool Verify()
    {
        var hashes = CiphertextHashes is ContentHash[] arr ? arr : CiphertextHashes.ToArray();
        var transcript = ComputeTranscript(ManifestId, OwnerSigAlg, OwnerPublicKey.Span, LeaseExpiryTicks, hashes);
        return SigningKeyPair.Verify(OwnerSigAlg, OwnerPublicKey.Span, transcript, Signature.Span);
    }

    private static byte[] ComputeTranscript(
        ulong manifestId,
        SigAlg sigAlg,
        ReadOnlySpan<byte> ownerPubKey,
        ulong leaseExpiryTicks,
        ReadOnlySpan<ContentHash> hashes)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hasher.AppendData(Domain);

        Span<byte> meta = stackalloc byte[22];
        BinaryPrimitives.WriteUInt64LittleEndian(meta[0..8], manifestId);
        BinaryPrimitives.WriteUInt16LittleEndian(meta[8..10], (ushort)sigAlg);
        BinaryPrimitives.WriteUInt64LittleEndian(meta[10..18], leaseExpiryTicks);
        BinaryPrimitives.WriteInt32LittleEndian(meta[18..22], hashes.Length);
        hasher.AppendData(meta);
        hasher.AppendData(ownerPubKey);

        Span<byte> hBuf = stackalloc byte[ContentHash.ByteLength];
        for (var i = 0; i < hashes.Length; i++)
        {
            hashes[i].WriteTo(hBuf);
            hasher.AppendData(hBuf);
        }

        return hasher.GetHashAndReset();
    }
}

public sealed record GcReport(
    IReadOnlySet<ContentHash> MarkedReachable,
    IReadOnlyList<ContentHash> UnmarkedEvictable,
    int ActivePinCount,
    int ExpiredLeaseCount);

/// <summary>
/// Durable local PinSet with checksummed append-only pin journal, atomic RecursiveDag completeness
/// verification, flat signed PinManifest support, and iterative O(V + E) mark-and-sweep GC.
/// </summary>
public sealed class PinSet
{
    private const byte JournalOpPin = 1;
    private const byte JournalOpUnpin = 2;
    private const int JournalPayloadSize = 1 + ContentHash.ByteLength + 1 + 8 + 4;
    private const int JournalRecordSize = JournalPayloadSize + 32; // + SHA-256 checksum

    private readonly string? _journalPath;
    private readonly Dictionary<ContentHash, PinRecord> _pins = [];
    private readonly Dictionary<ulong, PinManifest> _manifests = [];
    private readonly Lock _gate = new();

    public PinSet(string? journalPath = null)
    {
        _journalPath = journalPath;
        if (!string.IsNullOrWhiteSpace(_journalPath))
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(_journalPath));
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            if (File.Exists(_journalPath))
            {
                ReplayJournal(_journalPath);
            }
        }
    }

    public int PinCount
    {
        get
        {
            lock (_gate)
            {
                return _pins.Count;
            }
        }
    }

    public int ManifestCount
    {
        get
        {
            lock (_gate)
            {
                return _manifests.Count;
            }
        }
    }

    public IReadOnlyList<PinRecord> SnapshotPins()
    {
        lock (_gate)
        {
            return [.. _pins.Values];
        }
    }

    public bool TryGetPin(ContentHash rootHash, out PinRecord record)
    {
        lock (_gate)
        {
            return _pins.TryGetValue(rootHash, out record);
        }
    }

    /// <summary>
    /// Pins a root atomically. For RecursiveDag pins, verifies all transitively reachable children
    /// exist in <paramref name="store"/> before writing to the pin journal or committing the pin.
    /// </summary>
    public bool TryPin(PinRecord record, IContentStore store, out ContentHash? missingHash)
    {
        ArgumentNullException.ThrowIfNull(store);
        missingHash = null;

        if (record.Kind == PinKind.None || record.TargetReplicationFactor < 1)
        {
            return false;
        }

        if (!store.Contains(record.RootHash))
        {
            missingHash = record.RootHash;
            return false;
        }

        if (record.Kind == PinKind.RecursiveDag)
        {
            if (!VerifyCompleteDag(record.RootHash, store, out missingHash))
            {
                return false;
            }
        }

        lock (_gate)
        {
            AppendJournalEntry(JournalOpPin, record);
            _pins[record.RootHash] = record;
        }

        return true;
    }

    public void Pin(PinRecord record, IContentStore store)
    {
        if (!TryPin(record, store, out var missing))
        {
            throw new StoreException(
                StoreErrorCode.NotFound,
                missing.HasValue
                    ? $"Cannot commit {record.Kind} pin for {record.RootHash}: referenced block {missing.Value} is missing."
                    : $"Invalid pin record for {record.RootHash}.");
        }
    }

    public bool Unpin(ContentHash rootHash)
    {
        lock (_gate)
        {
            if (!_pins.TryGetValue(rootHash, out var existing))
            {
                return false;
            }

            AppendJournalEntry(JournalOpUnpin, existing);
            return _pins.Remove(rootHash);
        }
    }

    public bool TryAdmitManifest(PinManifest manifest, IContentStore store)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(store);

        if (!manifest.Verify())
        {
            return false;
        }

        for (var i = 0; i < manifest.CiphertextHashes.Count; i++)
        {
            if (!store.Contains(manifest.CiphertextHashes[i]))
            {
                return false;
            }
        }

        lock (_gate)
        {
            _manifests[manifest.ManifestId] = manifest;
        }

        return true;
    }

    public bool RemoveManifest(ulong manifestId)
    {
        lock (_gate)
        {
            return _manifests.Remove(manifestId);
        }
    }

    /// <summary>
    /// Executes iterative O(V + E) mark-and-sweep GC over all active pins and non-expired
    /// EphemeralLeases and PinManifests. Zero recursion; cycle-safe; height-bounded.
    /// </summary>
    public GcReport RunMarkAndSweepGc(IContentStore store, ulong nowTicks)
    {
        ArgumentNullException.ThrowIfNull(store);

        List<PinRecord> snapshotPins;
        List<PinManifest> snapshotManifests;
        var expiredLeases = 0;

        lock (_gate)
        {
            snapshotPins = new List<PinRecord>(_pins.Count);
            List<PinRecord>? expiredPinRecords = null;
            foreach (var pin in _pins.Values)
            {
                if (pin.Kind == PinKind.EphemeralLease && pin.LeaseExpiryTicks > 0 && nowTicks > pin.LeaseExpiryTicks)
                {
                    expiredLeases++;
                    (expiredPinRecords ??= []).Add(pin);
                    continue;
                }

                snapshotPins.Add(pin);
            }

            if (expiredPinRecords is not null)
            {
                for (var i = 0; i < expiredPinRecords.Count; i++)
                {
                    var expired = expiredPinRecords[i];
                    AppendJournalEntry(JournalOpUnpin, expired);
                    _pins.Remove(expired.RootHash);
                }
            }

            snapshotManifests = new List<PinManifest>(_manifests.Count);
            List<ulong>? expiredManifestIds = null;
            foreach (var m in _manifests.Values)
            {
                if (m.LeaseExpiryTicks > 0 && nowTicks > m.LeaseExpiryTicks)
                {
                    expiredLeases++;
                    (expiredManifestIds ??= []).Add(m.ManifestId);
                    continue;
                }

                snapshotManifests.Add(m);
            }

            if (expiredManifestIds is not null)
            {
                for (var i = 0; i < expiredManifestIds.Count; i++)
                {
                    _manifests.Remove(expiredManifestIds[i]);
                }
            }
        }

        var marked = new HashSet<ContentHash>(store.Count);
        var stack = new Stack<(ContentHash Hash, int Depth)>(Math.Max(16, Math.Min(store.Count, 4096)));

        foreach (var pin in snapshotPins)
        {
            if (marked.Add(pin.RootHash) && pin.Kind == PinKind.RecursiveDag)
            {
                stack.Push((pin.RootHash, 0));
            }
        }

        while (stack.Count > 0)
        {
            var (currentHash, depth) = stack.Pop();
            if (!store.TryGet(currentHash, out var obj) || obj.IsEncrypted)
            {
                continue;
            }

            var links = obj.Links.Span;
            var nextDepth = obj.Header.Kind == ObjectKind.MerkleBranch ? depth + 1 : depth;
            if (nextDepth > HermjollObjectCodec.MaxMerkleHeight)
            {
                continue;
            }

            for (var i = 0; i < links.Length; i++)
            {
                if (marked.Add(links[i]))
                {
                    stack.Push((links[i], nextDepth));
                }
            }
        }

        foreach (var manifest in snapshotManifests)
        {
            for (var i = 0; i < manifest.CiphertextHashes.Count; i++)
            {
                marked.Add(manifest.CiphertextHashes[i]);
            }
        }

        var unmarked = new List<ContentHash>(Math.Max(0, store.Count - marked.Count));
        foreach (var hash in store.EnumerateHashes())
        {
            if (!marked.Contains(hash))
            {
                unmarked.Add(hash);
            }
        }

        return new GcReport(marked, unmarked, snapshotPins.Count + snapshotManifests.Count, expiredLeases);
    }

    /// <summary>
    /// Iteratively collects all content hashes reachable from <paramref name="rootHash"/> for the given
    /// <paramref name="kind"/> in O(V_sub + E_sub) without scanning unrelated store objects.
    /// </summary>
    public static IReadOnlyCollection<ContentHash> CollectReachableHashes(
        ContentHash rootHash,
        PinKind kind,
        IContentStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (kind != PinKind.RecursiveDag)
        {
            return [rootHash];
        }

        var marked = new HashSet<ContentHash> { rootHash };
        var stack = new Stack<(ContentHash Hash, int Depth)>();
        stack.Push((rootHash, 0));

        while (stack.Count > 0)
        {
            var (currentHash, depth) = stack.Pop();
            if (!store.TryGet(currentHash, out var obj) || obj.IsEncrypted)
            {
                continue;
            }

            var nextDepth = obj.Header.Kind == ObjectKind.MerkleBranch ? depth + 1 : depth;
            if (nextDepth > HermjollObjectCodec.MaxMerkleHeight)
            {
                continue;
            }

            var links = obj.Links.Span;
            for (var i = 0; i < links.Length; i++)
            {
                if (marked.Add(links[i]))
                {
                    stack.Push((links[i], nextDepth));
                }
            }
        }

        return marked;
    }

    private static bool VerifyCompleteDag(ContentHash rootHash, IContentStore store, out ContentHash? missingHash)
    {
        var heightMemo = new Dictionary<ContentHash, int>(16);
        var inProgress = new HashSet<ContentHash>(16);
        var stack = new Stack<(ContentHash Hash, int Depth, int Step, HermjollObject? Obj, bool PostVisit)>(16);
        stack.Push((rootHash, 0, 0, null, false));

        while (stack.Count > 0)
        {
            var (hash, depth, step, postObj, postVisit) = stack.Pop();
            if (postVisit)
            {
                var links = postObj!.Links.Span;
                var maxChildHeight = 0;
                for (var i = 0; i < links.Length; i++)
                {
                    var childHeight = heightMemo[links[i]];
                    if (childHeight > maxChildHeight)
                    {
                        maxChildHeight = childHeight;
                    }
                }

                var subtreeHeight = step + maxChildHeight;
                if (depth + subtreeHeight > HermjollObjectCodec.MaxMerkleHeight)
                {
                    missingHash = hash;
                    return false;
                }

                inProgress.Remove(hash);
                heightMemo[hash] = subtreeHeight;
                continue;
            }

            if (depth > HermjollObjectCodec.MaxMerkleHeight)
            {
                missingHash = hash;
                return false;
            }

            if (heightMemo.TryGetValue(hash, out var cachedHeight))
            {
                if (depth + cachedHeight > HermjollObjectCodec.MaxMerkleHeight)
                {
                    missingHash = hash;
                    return false;
                }

                continue;
            }

            if (!inProgress.Add(hash))
            {
                missingHash = hash;
                return false;
            }

            if (!store.TryGet(hash, out var obj))
            {
                missingHash = hash;
                return false;
            }

            if (obj.IsEncrypted || obj.Links.Length == 0)
            {
                inProgress.Remove(hash);
                heightMemo[hash] = 0;
                continue;
            }

            var nodeStep = obj.Header.Kind == ObjectKind.MerkleBranch ? 1 : 0;
            var nextDepth = depth + nodeStep;
            if (nextDepth > HermjollObjectCodec.MaxMerkleHeight)
            {
                missingHash = hash;
                return false;
            }

            stack.Push((hash, depth, nodeStep, obj, true));
            var childLinks = obj.Links.Span;
            for (var i = childLinks.Length - 1; i >= 0; i--)
            {
                stack.Push((childLinks[i], nextDepth, 0, null, false));
            }
        }

        missingHash = null;
        return true;
    }

    private void AppendJournalEntry(byte op, PinRecord record)
    {
        if (string.IsNullOrWhiteSpace(_journalPath))
        {
            return;
        }

        Span<byte> buf = stackalloc byte[JournalRecordSize];
        buf[0] = op;
        record.RootHash.WriteTo(buf.Slice(1, ContentHash.ByteLength));
        buf[33] = (byte)record.Kind;
        BinaryPrimitives.WriteUInt64LittleEndian(buf.Slice(34, 8), record.LeaseExpiryTicks);
        BinaryPrimitives.WriteInt32LittleEndian(buf.Slice(42, 4), record.TargetReplicationFactor);

        SHA256.HashData(buf[..JournalPayloadSize], buf[JournalPayloadSize..]);

        using var fs = new FileStream(_journalPath, FileMode.Append, FileAccess.Write, FileShare.Read);
        fs.Write(buf);
        fs.Flush(flushToDisk: true);
    }

    private void ReplayJournal(string path)
    {
        var bytes = File.ReadAllBytes(path);
        Span<byte> computed = stackalloc byte[32];
        var validOffset = 0;

        for (var offset = 0; offset + JournalRecordSize <= bytes.Length; offset += JournalRecordSize)
        {
            var recordSpan = bytes.AsSpan(offset, JournalRecordSize);
            SHA256.HashData(recordSpan[..JournalPayloadSize], computed);
            if (!CryptographicOperations.FixedTimeEquals(computed, recordSpan[JournalPayloadSize..]))
            {
                // Stop cleanly at corrupted crash tail without losing prior committed pins.
                break;
            }

            var op = recordSpan[0];
            var hash = ContentHash.FromBytes(recordSpan.Slice(1, ContentHash.ByteLength));
            var kind = (PinKind)recordSpan[33];
            var expiry = BinaryPrimitives.ReadUInt64LittleEndian(recordSpan.Slice(34, 8));
            var rf = BinaryPrimitives.ReadInt32LittleEndian(recordSpan.Slice(42, 4));

            if (op == JournalOpPin)
            {
                _pins[hash] = new PinRecord(hash, kind, expiry, Math.Max(1, rf));
            }
            else if (op == JournalOpUnpin)
            {
                _pins.Remove(hash);
            }

            validOffset = offset + JournalRecordSize;
        }

        if (validOffset < bytes.Length)
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.Read);
            fs.SetLength(validOffset);
            fs.Flush(flushToDisk: true);
        }
    }
}
