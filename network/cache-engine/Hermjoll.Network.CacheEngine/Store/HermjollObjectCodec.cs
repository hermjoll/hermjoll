using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using Laeradr.Isa.Model;

namespace Hermjoll.Network.CacheEngine.Store;

/// <summary>
/// Canonical binary encoder, decoder, domain-separated SHA-256 hasher, and structural validator
/// for HermjollObject envelopes (32-byte LE "HJOB" header + <= 65536 B body).
/// </summary>
public static class HermjollObjectCodec
{
    public const int HeaderSize = 32;
    public const int MaxBodySize = 65536;
    public const int MaxEnvelopeSize = HeaderSize + MaxBodySize;
    public const int MaxMerkleHeight = 32;
    public const int MinRegionImagePayloadSize = 32;
    public const int MinEncryptedPayloadSize = 4 + 12 + 16;

    private static ReadOnlySpan<byte> Magic => "HJOB"u8;
    private static ReadOnlySpan<byte> ObjectHashDomain => "HERMJOLL-OBJ-V1\0"u8;
    private static ReadOnlySpan<byte> RootSigDomain => "HERMJOLL-ROOT-SIG-V1\0"u8;

    private const byte AllowedFlagsMask = (byte)(ObjectFlags.Encrypted | ObjectFlags.CompressedZstd);

    public static ContentHash ComputeHash(ReadOnlySpan<byte> rawEnvelope)
    {
        var totalLength = ObjectHashDomain.Length + rawEnvelope.Length;
        byte[]? rented = null;
        Span<byte> buffer = totalLength <= 4096
            ? stackalloc byte[totalLength]
            : (rented = ArrayPool<byte>.Shared.Rent(totalLength)).AsSpan(0, totalLength);

        try
        {
            ObjectHashDomain.CopyTo(buffer);
            rawEnvelope.CopyTo(buffer[ObjectHashDomain.Length..]);
            return ContentHash.ComputeSha256(buffer);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    public static HermjollObject EncodeRawLeaf(
        ReadOnlySpan<byte> payload,
        uint schemaOrCodecTag = 0,
        ObjectFlags flags = ObjectFlags.None,
        ulong? uncompressedLogicalSize = null)
    {
        if ((flags & ObjectFlags.Encrypted) != 0)
        {
            throw new StoreException(StoreErrorCode.InvalidEnvelope, "Use ObjectEncryption.Encrypt to produce encrypted envelopes.");
        }

        if (payload.Length > MaxBodySize)
        {
            throw new StoreException(StoreErrorCode.InvalidEnvelope, $"RawLeaf payload length {payload.Length} exceeds {MaxBodySize} bytes.");
        }

        var logicalSize = uncompressedLogicalSize ?? (ulong)payload.Length;
        if ((flags & ObjectFlags.CompressedZstd) == 0 && logicalSize != (ulong)payload.Length)
        {
            throw new StoreException(StoreErrorCode.InvalidEnvelope, "Uncompressed RawLeaf logical_size must equal payload_length.");
        }

        var envelope = new byte[HeaderSize + payload.Length];
        WriteHeader(
            envelope,
            new HermjollObjectHeader(
                HermjollObjectHeader.CurrentVersion,
                HashAlg.Sha256,
                ObjectKind.RawLeaf,
                flags,
                LinkCount: 0,
                PayloadLength: (uint)payload.Length,
                LogicalSize: logicalSize,
                SchemaOrCodecTag: schemaOrCodecTag,
                Reserved: 0));
        payload.CopyTo(envelope.AsSpan(HeaderSize));

        var hash = ComputeHash(envelope);
        return new HermjollObject(
            ReadHeaderUnchecked(envelope),
            hash,
            envelope,
            [],
            [],
            HeaderSize,
            payload.Length,
            signedRoot: null);
    }

    public static HermjollObject EncodeMerkleBranch(
        ReadOnlySpan<BranchEntry> entries,
        uint chunkerProfileTag = (uint)ChunkerProfile.Fixed4KiB)
    {
        if (entries.IsEmpty)
        {
            throw new StoreException(StoreErrorCode.InvalidEnvelope, "MerkleBranch requires at least one child entry.");
        }

        var linkBytes = (long)entries.Length * BranchEntry.ByteLength;
        if (linkBytes > MaxBodySize)
        {
            throw new StoreException(StoreErrorCode.InvalidEnvelope, $"MerkleBranch body size {linkBytes} exceeds {MaxBodySize} bytes.");
        }

        ulong totalLogicalSize = 0;
        for (var i = 0; i < entries.Length; i++)
        {
            if (ulong.MaxValue - totalLogicalSize < entries[i].SubtreeBytes)
            {
                throw new StoreException(StoreErrorCode.InvalidEnvelope, "MerkleBranch subtree_bytes sum overflows u64.");
            }

            totalLogicalSize += entries[i].SubtreeBytes;
        }

        var envelope = new byte[HeaderSize + (int)linkBytes];
        WriteHeader(
            envelope,
            new HermjollObjectHeader(
                HermjollObjectHeader.CurrentVersion,
                HashAlg.Sha256,
                ObjectKind.MerkleBranch,
                ObjectFlags.None,
                LinkCount: (uint)entries.Length,
                PayloadLength: 0,
                LogicalSize: totalLogicalSize,
                SchemaOrCodecTag: chunkerProfileTag,
                Reserved: 0));

        var links = new ContentHash[entries.Length];
        var branchEntries = new BranchEntry[entries.Length];
        var offset = HeaderSize;
        for (var i = 0; i < entries.Length; i++)
        {
            var entry = entries[i];
            entry.ChildHash.WriteTo(envelope.AsSpan(offset, ContentHash.ByteLength));
            BinaryPrimitives.WriteUInt64LittleEndian(envelope.AsSpan(offset + ContentHash.ByteLength, 8), entry.SubtreeBytes);
            offset += BranchEntry.ByteLength;
            links[i] = entry.ChildHash;
            branchEntries[i] = entry;
        }

        var hash = ComputeHash(envelope);
        return new HermjollObject(
            ReadHeaderUnchecked(envelope),
            hash,
            envelope,
            links,
            branchEntries,
            envelope.Length,
            0,
            signedRoot: null);
    }

    public static HermjollObject EncodeStandardLinked(
        ObjectKind kind,
        ReadOnlySpan<ContentHash> links,
        ReadOnlySpan<byte> payload,
        ulong logicalSize,
        uint schemaOrCodecTag,
        ObjectFlags flags)
    {
        if (kind is not (ObjectKind.StructNode or ObjectKind.CodeBundle or ObjectKind.RegionImage))
        {
            throw new StoreException(StoreErrorCode.InvalidEnvelope, $"Kind '{kind}' is not a standard linked object kind.");
        }

        if ((flags & ObjectFlags.Encrypted) != 0)
        {
            throw new StoreException(StoreErrorCode.InvalidEnvelope, "Use ObjectEncryption.Encrypt to produce encrypted envelopes.");
        }

        if ((flags & ObjectFlags.CompressedZstd) != 0 && kind != ObjectKind.RegionImage)
        {
            throw new StoreException(StoreErrorCode.InvalidEnvelope, "COMPRESSED_ZSTD is only permitted on RawLeaf or RegionImage.");
        }

        if (kind == ObjectKind.RegionImage && (flags & ObjectFlags.CompressedZstd) == 0 && payload.Length < MinRegionImagePayloadSize)
        {
            throw new StoreException(StoreErrorCode.InvalidEnvelope, $"RegionImage payload requires at least {MinRegionImagePayloadSize} bytes for region metadata header.");
        }

        var linkBytes = (long)links.Length * ContentHash.ByteLength;
        var bodyBytes = linkBytes + payload.Length;
        if (bodyBytes > MaxBodySize)
        {
            throw new StoreException(StoreErrorCode.InvalidEnvelope, $"Object body size {bodyBytes} exceeds {MaxBodySize} bytes.");
        }

        var envelope = new byte[HeaderSize + (int)bodyBytes];
        WriteHeader(
            envelope,
            new HermjollObjectHeader(
                HermjollObjectHeader.CurrentVersion,
                HashAlg.Sha256,
                kind,
                flags,
                LinkCount: (uint)links.Length,
                PayloadLength: (uint)payload.Length,
                LogicalSize: logicalSize,
                SchemaOrCodecTag: schemaOrCodecTag,
                Reserved: 0));

        var linkCopy = new ContentHash[links.Length];
        var offset = HeaderSize;
        for (var i = 0; i < links.Length; i++)
        {
            links[i].WriteTo(envelope.AsSpan(offset, ContentHash.ByteLength));
            offset += ContentHash.ByteLength;
            linkCopy[i] = links[i];
        }

        payload.CopyTo(envelope.AsSpan(offset));

        var hash = ComputeHash(envelope);
        return new HermjollObject(
            ReadHeaderUnchecked(envelope),
            hash,
            envelope,
            linkCopy,
            [],
            offset,
            payload.Length,
            signedRoot: null);
    }

    public static HermjollObject EncodeSignedRoot(
        ContentHash targetRootHash,
        ReadOnlySpan<ContentHash> previousRootHashes,
        ulong seqEpoch,
        ulong clockTicks,
        SigningKeyPair signer,
        uint namespaceTag = 0,
        ushort signedRootFlags = 0)
    {
        ArgumentNullException.ThrowIfNull(signer);

        var links = new ContentHash[1 + previousRootHashes.Length];
        links[0] = targetRootHash;
        for (var i = 0; i < previousRootHashes.Length; i++)
        {
            links[i + 1] = previousRootHashes[i];
        }

        var pubKey = signer.PublicKey.Span;
        var transcript = ComputeSignedRootTranscript(
            links,
            seqEpoch,
            clockTicks,
            signer.Algorithm,
            signedRootFlags,
            pubKey);
        var signature = signer.Sign(transcript);

        var payloadLength = SignedRootHeader.ByteLength + pubKey.Length + signature.Length;
        var linkBytes = links.Length * ContentHash.ByteLength;
        if (linkBytes + payloadLength > MaxBodySize)
        {
            throw new StoreException(StoreErrorCode.InvalidEnvelope, $"SignedRoot body size {linkBytes + payloadLength} exceeds {MaxBodySize} bytes.");
        }

        var envelope = new byte[HeaderSize + linkBytes + payloadLength];
        WriteHeader(
            envelope,
            new HermjollObjectHeader(
                HermjollObjectHeader.CurrentVersion,
                HashAlg.Sha256,
                ObjectKind.SignedRoot,
                ObjectFlags.None,
                LinkCount: (uint)links.Length,
                PayloadLength: (uint)payloadLength,
                LogicalSize: (ulong)payloadLength,
                SchemaOrCodecTag: namespaceTag,
                Reserved: 0));

        var offset = HeaderSize;
        for (var i = 0; i < links.Length; i++)
        {
            links[i].WriteTo(envelope.AsSpan(offset, ContentHash.ByteLength));
            offset += ContentHash.ByteLength;
        }

        var payloadStart = offset;
        var srHeader = new SignedRootHeader(
            seqEpoch,
            clockTicks,
            signer.Algorithm,
            signedRootFlags,
            (ushort)pubKey.Length,
            (ushort)signature.Length,
            signer.SignerIdHint);

        BinaryPrimitives.WriteUInt64LittleEndian(envelope.AsSpan(offset, 8), srHeader.SeqEpoch);
        BinaryPrimitives.WriteUInt64LittleEndian(envelope.AsSpan(offset + 8, 8), srHeader.ClockTicks);
        BinaryPrimitives.WriteUInt16LittleEndian(envelope.AsSpan(offset + 16, 2), (ushort)srHeader.SigAlg);
        BinaryPrimitives.WriteUInt16LittleEndian(envelope.AsSpan(offset + 18, 2), srHeader.Flags);
        BinaryPrimitives.WriteUInt16LittleEndian(envelope.AsSpan(offset + 20, 2), srHeader.PublicKeyLength);
        BinaryPrimitives.WriteUInt16LittleEndian(envelope.AsSpan(offset + 22, 2), srHeader.SignatureLength);
        BinaryPrimitives.WriteUInt64LittleEndian(envelope.AsSpan(offset + 24, 8), srHeader.SignerIdHint);
        offset += SignedRootHeader.ByteLength;

        pubKey.CopyTo(envelope.AsSpan(offset, pubKey.Length));
        var pubKeyMem = envelope.AsMemory(offset, pubKey.Length);
        offset += pubKey.Length;

        signature.CopyTo(envelope.AsSpan(offset, signature.Length));
        var sigMem = envelope.AsMemory(offset, signature.Length);

        var hash = ComputeHash(envelope);
        return new HermjollObject(
            ReadHeaderUnchecked(envelope),
            hash,
            envelope,
            links,
            [],
            payloadStart,
            payloadLength,
            new SignedRootPayload(srHeader, pubKeyMem, sigMem));
    }

    internal static HermjollObject WrapEncryptedEnvelope(byte[] rawEnvelope)
    {
        return Decode(rawEnvelope, expectedHash: null);
    }

    public static HermjollObject Decode(ReadOnlySpan<byte> rawEnvelope, ContentHash? expectedHash = null)
    {
        if (rawEnvelope.Length < HeaderSize || rawEnvelope.Length > MaxEnvelopeSize)
        {
            throw new StoreException(StoreErrorCode.InvalidEnvelope, $"Envelope length {rawEnvelope.Length} out of range [{HeaderSize}, {MaxEnvelopeSize}].");
        }

        if (!rawEnvelope[..4].SequenceEqual(Magic))
        {
            throw new StoreException(StoreErrorCode.InvalidEnvelope, "Invalid envelope magic; expected 'HJOB'.");
        }

        var version = rawEnvelope[4];
        if (version != HermjollObjectHeader.CurrentVersion)
        {
            throw new StoreException(StoreErrorCode.InvalidEnvelope, $"Unsupported envelope version {version}.");
        }

        var hashAlgByte = rawEnvelope[5];
        if (hashAlgByte != (byte)HashAlg.Sha256)
        {
            throw new StoreException(StoreErrorCode.InvalidEnvelope, $"Unsupported or invalid hash_alg 0x{hashAlgByte:X2}.");
        }

        var kindByte = rawEnvelope[6];
        if (kindByte is < (byte)ObjectKind.RawLeaf or > (byte)ObjectKind.SignedRoot)
        {
            throw new StoreException(StoreErrorCode.InvalidEnvelope, $"Unknown object_kind 0x{kindByte:X2}.");
        }

        var kind = (ObjectKind)kindByte;
        var flagsByte = rawEnvelope[7];
        if ((flagsByte & ~AllowedFlagsMask) != 0)
        {
            throw new StoreException(StoreErrorCode.InvalidEnvelope, $"Reserved header flag bits set: 0x{flagsByte:X2}.");
        }

        var flags = (ObjectFlags)flagsByte;
        var isEncrypted = (flags & ObjectFlags.Encrypted) != 0;
        var isCompressed = (flags & ObjectFlags.CompressedZstd) != 0;

        if (isEncrypted && isCompressed)
        {
            throw new StoreException(StoreErrorCode.InvalidEnvelope, "COMPRESSED_ZSTD cannot be combined with ENCRYPTED.");
        }

        if (isCompressed && kind is not (ObjectKind.RawLeaf or ObjectKind.RegionImage))
        {
            throw new StoreException(StoreErrorCode.InvalidEnvelope, $"COMPRESSED_ZSTD is not permitted on kind {kind}.");
        }

        var linkCount = BinaryPrimitives.ReadUInt32LittleEndian(rawEnvelope[8..12]);
        var payloadLength = BinaryPrimitives.ReadUInt32LittleEndian(rawEnvelope[12..16]);
        var logicalSize = BinaryPrimitives.ReadUInt64LittleEndian(rawEnvelope[16..24]);
        var schemaTag = BinaryPrimitives.ReadUInt32LittleEndian(rawEnvelope[24..28]);
        var reserved = BinaryPrimitives.ReadUInt32LittleEndian(rawEnvelope[28..32]);

        if (reserved != 0)
        {
            throw new StoreException(StoreErrorCode.InvalidEnvelope, $"Header reserved field must be zero, got 0x{reserved:X8}.");
        }

        var entryWidth = (!isEncrypted && kind == ObjectKind.MerkleBranch) ? BranchEntry.ByteLength : ContentHash.ByteLength;
        var linkSectionBytes = (long)linkCount * entryWidth;
        var bodyLength = linkSectionBytes + payloadLength;
        if (bodyLength > MaxBodySize)
        {
            throw new StoreException(StoreErrorCode.InvalidEnvelope, $"Envelope body size {bodyLength} exceeds {MaxBodySize} bytes.");
        }

        if (rawEnvelope.Length != HeaderSize + (int)bodyLength)
        {
            throw new StoreException(StoreErrorCode.InvalidEnvelope, $"Envelope length {rawEnvelope.Length} does not match header body length {HeaderSize + bodyLength}.");
        }

        var computedHash = ComputeHash(rawEnvelope);
        if (expectedHash.HasValue && computedHash != expectedHash.Value)
        {
            throw new StoreException(StoreErrorCode.HashMismatch, $"ContentHash mismatch: expected {expectedHash.Value}, computed {computedHash}.");
        }

        var header = new HermjollObjectHeader(
            version,
            (HashAlg)hashAlgByte,
            kind,
            flags,
            linkCount,
            payloadLength,
            logicalSize,
            schemaTag,
            reserved);

        var copy = rawEnvelope.ToArray();
        var payloadOffset = HeaderSize + (int)linkSectionBytes;

        if (isEncrypted)
        {
            if (linkCount != 0)
            {
                throw new StoreException(StoreErrorCode.InvalidEnvelope, "Encrypted objects must have link_count == 0.");
            }

            if (payloadLength < MinEncryptedPayloadSize)
            {
                throw new StoreException(StoreErrorCode.InvalidEnvelope, $"Encrypted payload length {payloadLength} is smaller than minimum {MinEncryptedPayloadSize} bytes.");
            }

            return new HermjollObject(header, computedHash, copy, [], [], payloadOffset, (int)payloadLength, signedRoot: null);
        }

        switch (kind)
        {
            case ObjectKind.RawLeaf:
                if (linkCount != 0)
                {
                    throw new StoreException(StoreErrorCode.InvalidEnvelope, "RawLeaf must have link_count == 0.");
                }

                if (!isCompressed && logicalSize != payloadLength)
                {
                    throw new StoreException(StoreErrorCode.InvalidEnvelope, "Uncompressed RawLeaf logical_size must equal payload_length.");
                }

                return new HermjollObject(header, computedHash, copy, [], [], payloadOffset, (int)payloadLength, signedRoot: null);

            case ObjectKind.MerkleBranch:
                if (linkCount == 0 || payloadLength != 0)
                {
                    throw new StoreException(StoreErrorCode.InvalidEnvelope, "MerkleBranch requires link_count >= 1 and payload_length == 0.");
                }

                var links = new ContentHash[linkCount];
                var entries = new BranchEntry[linkCount];
                ulong sumBytes = 0;
                var pos = HeaderSize;
                for (var i = 0; i < (int)linkCount; i++)
                {
                    var childHash = ContentHash.FromBytes(copy.AsSpan(pos, ContentHash.ByteLength));
                    var subtreeBytes = BinaryPrimitives.ReadUInt64LittleEndian(copy.AsSpan(pos + ContentHash.ByteLength, 8));
                    if (ulong.MaxValue - sumBytes < subtreeBytes)
                    {
                        throw new StoreException(StoreErrorCode.InvalidEnvelope, "MerkleBranch subtree_bytes sum overflows u64.");
                    }

                    sumBytes += subtreeBytes;
                    links[i] = childHash;
                    entries[i] = new BranchEntry(childHash, subtreeBytes);
                    pos += BranchEntry.ByteLength;
                }

                if (sumBytes != logicalSize)
                {
                    throw new StoreException(StoreErrorCode.InvalidEnvelope, $"MerkleBranch logical_size {logicalSize} does not match child sum {sumBytes}.");
                }

                return new HermjollObject(header, computedHash, copy, links, entries, payloadOffset, 0, signedRoot: null);

            case ObjectKind.StructNode:
            case ObjectKind.CodeBundle:
            case ObjectKind.RegionImage:
                if (kind == ObjectKind.RegionImage && !isCompressed && payloadLength < MinRegionImagePayloadSize)
                {
                    throw new StoreException(StoreErrorCode.InvalidEnvelope, $"RegionImage payload requires at least {MinRegionImagePayloadSize} bytes.");
                }

                var stdLinks = ReadLinks(copy, (int)linkCount);
                return new HermjollObject(header, computedHash, copy, stdLinks, [], payloadOffset, (int)payloadLength, signedRoot: null);

            case ObjectKind.SignedRoot:
                if (linkCount < 1)
                {
                    throw new StoreException(StoreErrorCode.InvalidEnvelope, "SignedRoot requires link_count >= 1.");
                }

                if (payloadLength < SignedRootHeader.ByteLength)
                {
                    throw new StoreException(StoreErrorCode.InvalidEnvelope, "SignedRoot payload is smaller than 32-byte SignedRootHeader.");
                }

                var rootLinks = ReadLinks(copy, (int)linkCount);
                var srSpan = copy.AsSpan(payloadOffset, (int)payloadLength);
                var seqEpoch = BinaryPrimitives.ReadUInt64LittleEndian(srSpan[0..8]);
                var clockTicks = BinaryPrimitives.ReadUInt64LittleEndian(srSpan[8..16]);
                var sigAlgVal = (SigAlg)BinaryPrimitives.ReadUInt16LittleEndian(srSpan[16..18]);
                var srFlags = BinaryPrimitives.ReadUInt16LittleEndian(srSpan[18..20]);
                var pubKeyLen = BinaryPrimitives.ReadUInt16LittleEndian(srSpan[20..22]);
                var sigLen = BinaryPrimitives.ReadUInt16LittleEndian(srSpan[22..24]);
                var signerIdHint = BinaryPrimitives.ReadUInt64LittleEndian(srSpan[24..32]);

                if ((uint)(SignedRootHeader.ByteLength + pubKeyLen + sigLen) != payloadLength)
                {
                    throw new StoreException(StoreErrorCode.InvalidEnvelope, "SignedRoot payload_length does not equal 32 + pubkey_len + sig_len.");
                }

                if (!SigningKeyPair.TryGetExpectedLengths(sigAlgVal, out var expectedPubLen, out var expectedSigLen))
                {
                    throw new StoreException(StoreErrorCode.InvalidEnvelope, $"Unrecognized SignedRoot sig_alg 0x{(ushort)sigAlgVal:X4}.");
                }

                if (pubKeyLen != expectedPubLen || sigLen != expectedSigLen)
                {
                    throw new StoreException(StoreErrorCode.InvalidEnvelope, $"SignedRoot key/sig lengths ({pubKeyLen}, {sigLen}) do not match {sigAlgVal} ({expectedPubLen}, {expectedSigLen}).");
                }

                var pubKeyStart = payloadOffset + SignedRootHeader.ByteLength;
                var sigStart = pubKeyStart + pubKeyLen;
                var computedHint = SigningKeyPair.ComputeSignerIdHint(sigAlgVal, copy.AsSpan(pubKeyStart, pubKeyLen));
                if (computedHint != signerIdHint)
                {
                    throw new StoreException(StoreErrorCode.InvalidEnvelope, "SignedRoot signer_id_hint does not match signer_pubkey.");
                }

                var srHeader = new SignedRootHeader(seqEpoch, clockTicks, sigAlgVal, srFlags, pubKeyLen, sigLen, signerIdHint);
                var srPayload = new SignedRootPayload(srHeader, copy.AsMemory(pubKeyStart, pubKeyLen), copy.AsMemory(sigStart, sigLen));
                return new HermjollObject(header, computedHash, copy, rootLinks, [], payloadOffset, (int)payloadLength, srPayload);

            default:
                throw new StoreException(StoreErrorCode.InvalidEnvelope, $"Unhandled object kind {kind}.");
        }
    }

    public static bool VerifySignedRootSignature(HermjollObject obj)
    {
        ArgumentNullException.ThrowIfNull(obj);
        if (obj.Header.Kind != ObjectKind.SignedRoot || obj.SignedRoot is null || obj.IsEncrypted)
        {
            return false;
        }

        var sr = obj.SignedRoot;
        var transcript = ComputeSignedRootTranscript(
            obj.Links.Span,
            sr.Header.SeqEpoch,
            sr.Header.ClockTicks,
            sr.Header.SigAlg,
            sr.Header.Flags,
            sr.PublicKey.Span);

        return SigningKeyPair.Verify(sr.Header.SigAlg, sr.PublicKey.Span, transcript, sr.Signature.Span);
    }

    public static byte[] ComputeSignedRootTranscript(
        ReadOnlySpan<ContentHash> links,
        ulong seqEpoch,
        ulong clockTicks,
        SigAlg sigAlg,
        ushort flags,
        ReadOnlySpan<byte> signerPublicKey)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hasher.AppendData(RootSigDomain);

        Span<byte> hashBuf = stackalloc byte[ContentHash.ByteLength];
        for (var i = 0; i < links.Length; i++)
        {
            links[i].WriteTo(hashBuf);
            hasher.AppendData(hashBuf);
        }

        Span<byte> meta = stackalloc byte[22];
        BinaryPrimitives.WriteUInt64LittleEndian(meta[0..8], seqEpoch);
        BinaryPrimitives.WriteUInt64LittleEndian(meta[8..16], clockTicks);
        BinaryPrimitives.WriteUInt16LittleEndian(meta[16..18], (ushort)sigAlg);
        BinaryPrimitives.WriteUInt16LittleEndian(meta[18..20], flags);
        BinaryPrimitives.WriteUInt16LittleEndian(meta[20..22], (ushort)signerPublicKey.Length);
        hasher.AppendData(meta);
        hasher.AppendData(signerPublicKey);

        return hasher.GetHashAndReset();
    }

    /// <summary>
    /// Iteratively validates a Merkle DAG rooted at <paramref name="rootHash"/> for height &lt;= 32,
    /// child presence, and exact subtree_bytes agreement (non-recursive, O(V + E) post-order height memoization).
    /// </summary>
    public static int ValidateMerkleDag(ContentHash rootHash, IContentStore store)
    {
        ArgumentNullException.ThrowIfNull(store);

        var stack = new Stack<(ContentHash Hash, int Depth, ulong? ExpectedSubtreeBytes, bool PostVisit, HermjollObject? Obj)>();
        var heightMemo = new Dictionary<ContentHash, (int Height, ulong LogicalSize)>();
        var inProgress = new HashSet<ContentHash>();
        stack.Push((rootHash, 0, null, false, null));
        var maxDepth = 0;

        while (stack.Count > 0)
        {
            var (hash, depth, expectedBytes, postVisit, postObj) = stack.Pop();
            if (postVisit)
            {
                var entries = postObj!.BranchEntries.Span;
                var subtreeHeight = 0;
                for (var i = 0; i < entries.Length; i++)
                {
                    var childHeight = heightMemo[entries[i].ChildHash].Height + 1;
                    if (childHeight > subtreeHeight)
                    {
                        subtreeHeight = childHeight;
                    }
                }

                if (depth + subtreeHeight > MaxMerkleHeight)
                {
                    throw new StoreException(StoreErrorCode.HeightLimitExceeded, $"Merkle DAG height exceeded maximum {MaxMerkleHeight}.");
                }

                inProgress.Remove(hash);
                heightMemo[hash] = (subtreeHeight, postObj.Header.LogicalSize);
                if (depth + subtreeHeight > maxDepth)
                {
                    maxDepth = depth + subtreeHeight;
                }

                continue;
            }

            if (depth > MaxMerkleHeight)
            {
                throw new StoreException(StoreErrorCode.HeightLimitExceeded, $"Merkle DAG height exceeded maximum {MaxMerkleHeight}.");
            }

            if (heightMemo.TryGetValue(hash, out var cached))
            {
                if (expectedBytes.HasValue && cached.LogicalSize != expectedBytes.Value)
                {
                    throw new StoreException(StoreErrorCode.InvalidEnvelope, $"Child {hash} logical_size {cached.LogicalSize} does not match parent subtree_bytes {expectedBytes.Value}.");
                }

                if (depth + cached.Height > MaxMerkleHeight)
                {
                    throw new StoreException(StoreErrorCode.HeightLimitExceeded, $"Merkle DAG height exceeded maximum {MaxMerkleHeight}.");
                }

                if (depth + cached.Height > maxDepth)
                {
                    maxDepth = depth + cached.Height;
                }

                continue;
            }

            if (!inProgress.Add(hash))
            {
                throw new StoreException(StoreErrorCode.HeightLimitExceeded, $"Cycle detected in Merkle DAG at {hash}.");
            }

            var obj = store.GetRequired(hash);
            if (expectedBytes.HasValue && obj.Header.LogicalSize != expectedBytes.Value)
            {
                throw new StoreException(StoreErrorCode.InvalidEnvelope, $"Child {hash} logical_size {obj.Header.LogicalSize} does not match parent subtree_bytes {expectedBytes.Value}.");
            }

            if (obj.Header.Kind == ObjectKind.MerkleBranch && !obj.IsEncrypted)
            {
                stack.Push((hash, depth, null, true, obj));
                var entries = obj.BranchEntries.Span;
                for (var i = entries.Length - 1; i >= 0; i--)
                {
                    stack.Push((entries[i].ChildHash, depth + 1, entries[i].SubtreeBytes, false, null));
                }
            }
            else
            {
                inProgress.Remove(hash);
                heightMemo[hash] = (0, obj.Header.LogicalSize);
                if (depth > maxDepth)
                {
                    maxDepth = depth;
                }
            }
        }

        return maxDepth;
    }

    internal static void WriteHeader(Span<byte> dest, HermjollObjectHeader header)
    {
        Magic.CopyTo(dest[..4]);
        dest[4] = header.Version;
        dest[5] = (byte)header.HashAlg;
        dest[6] = (byte)header.Kind;
        dest[7] = (byte)header.Flags;
        BinaryPrimitives.WriteUInt32LittleEndian(dest[8..12], header.LinkCount);
        BinaryPrimitives.WriteUInt32LittleEndian(dest[12..16], header.PayloadLength);
        BinaryPrimitives.WriteUInt64LittleEndian(dest[16..24], header.LogicalSize);
        BinaryPrimitives.WriteUInt32LittleEndian(dest[24..28], header.SchemaOrCodecTag);
        BinaryPrimitives.WriteUInt32LittleEndian(dest[28..32], header.Reserved);
    }

    private static HermjollObjectHeader ReadHeaderUnchecked(ReadOnlySpan<byte> buf) =>
        new(
            buf[4],
            (HashAlg)buf[5],
            (ObjectKind)buf[6],
            (ObjectFlags)buf[7],
            BinaryPrimitives.ReadUInt32LittleEndian(buf[8..12]),
            BinaryPrimitives.ReadUInt32LittleEndian(buf[12..16]),
            BinaryPrimitives.ReadUInt64LittleEndian(buf[16..24]),
            BinaryPrimitives.ReadUInt32LittleEndian(buf[24..28]),
            BinaryPrimitives.ReadUInt32LittleEndian(buf[28..32]));

    private static ContentHash[] ReadLinks(byte[] copy, int linkCount)
    {
        if (linkCount == 0)
        {
            return [];
        }

        var links = new ContentHash[linkCount];
        var pos = HeaderSize;
        for (var i = 0; i < linkCount; i++)
        {
            links[i] = ContentHash.FromBytes(copy.AsSpan(pos, ContentHash.ByteLength));
            pos += ContentHash.ByteLength;
        }

        return links;
    }
}
