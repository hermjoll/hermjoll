using System.Buffers.Binary;
using System.Security.Cryptography;
using Hermjoll.Network.CacheEngine.Store;
using Laeradr.Isa.Model;

namespace Hermjoll.Network.CacheEngine.Cache;

public enum FreshnessMode
{
    CacheOnly = 0,
    StaleWhileRevalidate = 1,
    QuorumFresh = 2,
}

public enum RootIngestStatus
{
    None = 0,
    AcceptedClean = 1,
    AcceptedForked = 2,
    Duplicate = 3,
    StaleIgnored = 4,
    InvalidSignature = 5,
    InvalidEpoch = 6,
}

/// <summary>
/// Canonical lookup key for a mutable SignedRoot stream: (signer_sig_alg, signer_pubkey, namespace_tag).
/// </summary>
public readonly record struct SignedRootKey(ContentHash KeyHash)
{
    private static ReadOnlySpan<byte> Domain => "HERMJOLL-ROOT-KEY-V1\0"u8;

    public static SignedRootKey Compute(SigAlg sigAlg, ReadOnlySpan<byte> signerPublicKey, uint namespaceTag)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hasher.AppendData(Domain);
        Span<byte> meta = stackalloc byte[6];
        BinaryPrimitives.WriteUInt16LittleEndian(meta[0..2], (ushort)sigAlg);
        BinaryPrimitives.WriteUInt32LittleEndian(meta[2..6], namespaceTag);
        hasher.AppendData(meta);
        hasher.AppendData(signerPublicKey);
        Span<byte> digest = stackalloc byte[32];
        hasher.GetHashAndReset(digest);
        return new SignedRootKey(ContentHash.FromBytes(digest));
    }

    public static SignedRootKey FromObject(HermjollObject signedRoot)
    {
        ArgumentNullException.ThrowIfNull(signedRoot);
        if (signedRoot.SignedRoot is null)
        {
            throw new StoreException(StoreErrorCode.InvalidEnvelope, "Object is not a SignedRoot.");
        }

        return Compute(
            signedRoot.SignedRoot.Header.SigAlg,
            signedRoot.SignedRoot.PublicKey.Span,
            signedRoot.Header.SchemaOrCodecTag);
    }
}

public sealed record RootResolution(
    bool IsForked,
    IReadOnlyList<HermjollObject> Heads,
    ulong MaxSeqEpoch);

/// <summary>
/// Causal SignedRoot frontier table implementing monotonic (seq_epoch, links[1..]) dominance,
/// explicit ForkSet preservation on concurrent partitioned writes, and multi-parent merge collapse.
/// </summary>
public sealed class SignedRootTable
{
    public const int MaxAncestryDepth = 64;

    private readonly Dictionary<SignedRootKey, List<HermjollObject>> _heads = [];
    private readonly Dictionary<ContentHash, HermjollObject> _history = [];
    private readonly Lock _gate = new();

    public RootIngestStatus TryIngest(HermjollObject candidate, IContentStore? backingStore = null)
    {
        ArgumentNullException.ThrowIfNull(candidate);

        if (candidate.Header.Kind != ObjectKind.SignedRoot || candidate.SignedRoot is null || candidate.IsEncrypted)
        {
            return RootIngestStatus.InvalidSignature;
        }

        if (!HermjollObjectCodec.VerifySignedRootSignature(candidate))
        {
            return RootIngestStatus.InvalidSignature;
        }

        var candidateEpoch = candidate.SignedRoot.Header.SeqEpoch;
        if (candidateEpoch == 0)
        {
            return RootIngestStatus.InvalidEpoch;
        }

        var key = SignedRootKey.FromObject(candidate);

        lock (_gate)
        {
            // Validate any already-known causal parents have strictly lower seq_epoch and same signer/namespace.
            var links = candidate.Links.Span;
            for (var i = 1; i < links.Length; i++)
            {
                if (TryResolveHistorical(links[i], backingStore, out var parentObj) && parentObj is not null)
                {
                    if (parentObj.SignedRoot is null ||
                        SignedRootKey.FromObject(parentObj) != key ||
                        parentObj.SignedRoot.Header.SeqEpoch >= candidateEpoch)
                    {
                        return RootIngestStatus.InvalidEpoch;
                    }
                }
            }

            if (!_heads.TryGetValue(key, out var currentHeads))
            {
                _heads[key] = [candidate];
                _history[candidate.Hash] = candidate;
                backingStore?.Put(candidate);
                return RootIngestStatus.AcceptedClean;
            }

            // Already a current head?
            for (var i = 0; i < currentHeads.Count; i++)
            {
                if (currentHeads[i].Hash == candidate.Hash)
                {
                    return RootIngestStatus.Duplicate;
                }
            }

            // Is candidate already a causal ancestor of any current head (stale replay)?
            for (var i = 0; i < currentHeads.Count; i++)
            {
                if (IsAncestor(candidate.Hash, currentHeads[i], backingStore))
                {
                    return RootIngestStatus.StaleIgnored;
                }
            }

            // Find all current heads dominated by candidate (strictly lower epoch AND reachable in candidate's causal parents).
            var remainingHeads = new List<HermjollObject>(currentHeads.Count + 1);
            for (var i = 0; i < currentHeads.Count; i++)
            {
                var existing = currentHeads[i];
                var existingEpoch = existing.SignedRoot!.Header.SeqEpoch;
                if (candidateEpoch > existingEpoch && IsAncestor(existing.Hash, candidate, backingStore))
                {
                    continue;
                }

                // Reject disjoint lower-epoch update when no causal relationship exists and it claims an epoch strictly below all existing heads
                // unless it shares a common ancestor (genuine partition fork).
                remainingHeads.Add(existing);
            }

            // If candidate has strictly lower epoch than EVERY existing head and does not dominate any head,
            // verify it is a genuine fork (shares a causal common ancestor with an existing head within MaxAncestryDepth),
            // otherwise reject stale lower-epoch disjoint claim.
            if (remainingHeads.Count == currentHeads.Count)
            {
                var minExistingEpoch = currentHeads.Min(static h => h.SignedRoot!.Header.SeqEpoch);
                if (candidateEpoch < minExistingEpoch && !SharesCommonAncestor(candidate, currentHeads, backingStore))
                {
                    return RootIngestStatus.InvalidEpoch;
                }
            }

            remainingHeads.Add(candidate);
            _heads[key] = remainingHeads;
            _history[candidate.Hash] = candidate;
            backingStore?.Put(candidate);

            return remainingHeads.Count > 1
                ? RootIngestStatus.AcceptedForked
                : RootIngestStatus.AcceptedClean;
        }
    }

    public bool TryGetResolution(SignedRootKey key, out RootResolution? resolution)
    {
        lock (_gate)
        {
            if (!_heads.TryGetValue(key, out var heads) || heads.Count == 0)
            {
                resolution = null;
                return false;
            }

            var copy = heads.ToArray();
            ulong maxEpoch = 0;
            for (var i = 0; i < copy.Length; i++)
            {
                var ep = copy[i].SignedRoot!.Header.SeqEpoch;
                if (ep > maxEpoch)
                {
                    maxEpoch = ep;
                }
            }

            resolution = new RootResolution(copy.Length > 1, copy, maxEpoch);
            return true;
        }
    }

    public IReadOnlyList<HermjollObject> FindHeadsByHint(ulong signerIdHint, uint namespaceTag, ulong minSeqEpoch = 0)
    {
        lock (_gate)
        {
            var result = new List<HermjollObject>();
            foreach (var list in _heads.Values)
            {
                for (var i = 0; i < list.Count; i++)
                {
                    var obj = list[i];
                    if (obj.SignedRoot is { } sr &&
                        sr.Header.SignerIdHint == signerIdHint &&
                        obj.Header.SchemaOrCodecTag == namespaceTag &&
                        sr.Header.SeqEpoch >= minSeqEpoch)
                    {
                        result.Add(obj);
                    }
                }
            }

            return result;
        }
    }

    private bool SharesCommonAncestor(
        HermjollObject candidate,
        List<HermjollObject> existingHeads,
        IContentStore? backingStore)
    {
        var candidateAncestors = CollectAncestors(candidate, backingStore);
        if (candidateAncestors.Count == 0)
        {
            return false;
        }

        var visited = new HashSet<ContentHash>();
        var queue = new Queue<(HermjollObject Obj, int Depth)>();

        for (var i = 0; i < existingHeads.Count; i++)
        {
            visited.Clear();
            queue.Clear();
            queue.Enqueue((existingHeads[i], 0));

            while (queue.Count > 0)
            {
                var (current, depth) = queue.Dequeue();
                if (depth >= MaxAncestryDepth)
                {
                    continue;
                }

                var links = current.Links.Span;
                for (var p = 1; p < links.Length; p++)
                {
                    var parentHash = links[p];
                    if (candidateAncestors.Contains(parentHash))
                    {
                        return true;
                    }

                    if (visited.Add(parentHash) &&
                        TryResolveHistorical(parentHash, backingStore, out var parentObj) &&
                        parentObj is not null)
                    {
                        queue.Enqueue((parentObj, depth + 1));
                    }
                }
            }
        }

        return false;
    }

    private HashSet<ContentHash> CollectAncestors(HermjollObject start, IContentStore? backingStore)
    {
        var ancestors = new HashSet<ContentHash>();
        var queue = new Queue<(HermjollObject Obj, int Depth)>();
        queue.Enqueue((start, 0));

        while (queue.Count > 0)
        {
            var (current, depth) = queue.Dequeue();
            if (depth >= MaxAncestryDepth)
            {
                continue;
            }

            var links = current.Links.Span;
            for (var i = 1; i < links.Length; i++)
            {
                var parentHash = links[i];
                if (ancestors.Add(parentHash) &&
                    TryResolveHistorical(parentHash, backingStore, out var parentObj) &&
                    parentObj is not null)
                {
                    queue.Enqueue((parentObj, depth + 1));
                }
            }
        }

        return ancestors;
    }

    private bool IsAncestor(ContentHash possibleAncestor, HermjollObject descendant, IContentStore? backingStore)
    {
        var visited = new HashSet<ContentHash>();
        var queue = new Queue<(HermjollObject Obj, int Depth)>();
        queue.Enqueue((descendant, 0));

        while (queue.Count > 0)
        {
            var (current, depth) = queue.Dequeue();
            if (depth >= MaxAncestryDepth)
            {
                continue;
            }

            var links = current.Links.Span;
            for (var i = 1; i < links.Length; i++)
            {
                var parentHash = links[i];
                if (parentHash == possibleAncestor)
                {
                    return true;
                }

                if (visited.Add(parentHash) && TryResolveHistorical(parentHash, backingStore, out var parentObj) && parentObj is not null)
                {
                    queue.Enqueue((parentObj, depth + 1));
                }
            }
        }

        return false;
    }

    private bool TryResolveHistorical(ContentHash hash, IContentStore? backingStore, out HermjollObject? obj)
    {
        if (_history.TryGetValue(hash, out obj))
        {
            return true;
        }

        if (backingStore is not null &&
            backingStore.TryGet(hash, out var stored) &&
            stored.Header.Kind == ObjectKind.SignedRoot &&
            !stored.IsEncrypted &&
            HermjollObjectCodec.VerifySignedRootSignature(stored))
        {
            _history[hash] = stored;
            obj = stored;
            return true;
        }

        obj = null;
        return false;
    }
}
