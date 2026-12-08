using Laeradr.Isa.Model;

namespace Hermjoll.Network.CacheEngine.Store;

/// <summary>
/// Fixed 40-byte entry inside a MerkleBranch body: (child_hash [32 B], subtree_bytes [8 B LE]).
/// </summary>
public readonly record struct BranchEntry(ContentHash ChildHash, ulong SubtreeBytes)
{
    public const int ByteLength = 40;
}

/// <summary>
/// Fixed 32-byte post-quantum-agile header at the start of a SignedRoot payload.
/// </summary>
public readonly record struct SignedRootHeader(
    ulong SeqEpoch,
    ulong ClockTicks,
    SigAlg SigAlg,
    ushort Flags,
    ushort PublicKeyLength,
    ushort SignatureLength,
    ulong SignerIdHint)
{
    public const int ByteLength = 32;
}

/// <summary>
/// Parsed SignedRoot payload view (32-byte header + variable signer_pubkey + signature).
/// </summary>
public sealed class SignedRootPayload
{
    public SignedRootPayload(
        SignedRootHeader header,
        ReadOnlyMemory<byte> publicKey,
        ReadOnlyMemory<byte> signature)
    {
        Header = header;
        PublicKey = publicKey;
        Signature = signature;
    }

    public SignedRootHeader Header { get; }

    public ReadOnlyMemory<byte> PublicKey { get; }

    public ReadOnlyMemory<byte> Signature { get; }
}

/// <summary>
/// Fixed 32-byte little-endian canonical header for every HermjollObject envelope.
/// </summary>
public readonly record struct HermjollObjectHeader(
    byte Version,
    HashAlg HashAlg,
    ObjectKind Kind,
    ObjectFlags Flags,
    uint LinkCount,
    uint PayloadLength,
    ulong LogicalSize,
    uint SchemaOrCodecTag,
    uint Reserved)
{
    public const int ByteLength = 32;
    public const byte CurrentVersion = 0x01;
}

/// <summary>
/// Immutable, verified content-addressed object in the Hermjoll Merkle DAG.
/// </summary>
public sealed class HermjollObject
{
    internal HermjollObject(
        HermjollObjectHeader header,
        ContentHash hash,
        byte[] rawEnvelope,
        ContentHash[] links,
        BranchEntry[] branchEntries,
        int payloadOffset,
        int payloadLength,
        SignedRootPayload? signedRoot)
    {
        Header = header;
        Hash = hash;
        RawEnvelope = rawEnvelope;
        Links = links;
        BranchEntries = branchEntries;
        Payload = rawEnvelope.AsMemory(payloadOffset, payloadLength);
        SignedRoot = signedRoot;
    }

    public HermjollObjectHeader Header { get; }

    public ContentHash Hash { get; }

    public ReadOnlyMemory<byte> RawEnvelope { get; }

    public ReadOnlyMemory<ContentHash> Links { get; }

    public ReadOnlyMemory<BranchEntry> BranchEntries { get; }

    public ReadOnlyMemory<byte> Payload { get; }

    public SignedRootPayload? SignedRoot { get; }

    public bool IsEncrypted => (Header.Flags & ObjectFlags.Encrypted) != 0;

    public int EnvelopeByteLength => RawEnvelope.Length;

    public static HermjollObject CreateRawLeaf(
        ReadOnlySpan<byte> payload,
        uint schemaOrCodecTag = 0,
        ObjectFlags flags = ObjectFlags.None,
        ulong? uncompressedLogicalSize = null)
    {
        return HermjollObjectCodec.EncodeRawLeaf(payload, schemaOrCodecTag, flags, uncompressedLogicalSize);
    }

    public static HermjollObject CreateMerkleBranch(
        ReadOnlySpan<BranchEntry> entries,
        ChunkerProfile profile = ChunkerProfile.Fixed4KiB)
    {
        return HermjollObjectCodec.EncodeMerkleBranch(entries, (uint)profile);
    }

    public static HermjollObject CreateStructNode(
        ReadOnlySpan<ContentHash> links,
        ReadOnlySpan<byte> scalarPayload,
        uint schemaTag = 0)
    {
        return HermjollObjectCodec.EncodeStandardLinked(
            ObjectKind.StructNode,
            links,
            scalarPayload,
            (ulong)scalarPayload.Length,
            schemaTag,
            ObjectFlags.None);
    }

    public static HermjollObject CreateCodeBundle(
        ReadOnlySpan<ContentHash> importLinks,
        ReadOnlySpan<byte> lbcContainerBytes,
        uint lbcFormatVersion = 1)
    {
        return HermjollObjectCodec.EncodeStandardLinked(
            ObjectKind.CodeBundle,
            importLinks,
            lbcContainerBytes,
            (ulong)lbcContainerBytes.Length,
            lbcFormatVersion,
            ObjectFlags.None);
    }

    public static HermjollObject CreateRegionImage(
        ReadOnlySpan<ContentHash> childLinks,
        ReadOnlySpan<byte> regionMetadataAndSlots,
        uint tileArchId = 1,
        ObjectFlags flags = ObjectFlags.None,
        ulong? uncompressedLogicalSize = null)
    {
        return HermjollObjectCodec.EncodeStandardLinked(
            ObjectKind.RegionImage,
            childLinks,
            regionMetadataAndSlots,
            uncompressedLogicalSize ?? (ulong)regionMetadataAndSlots.Length,
            tileArchId,
            flags);
    }

    public static HermjollObject CreateSignedRoot(
        ContentHash targetRootHash,
        ReadOnlySpan<ContentHash> previousRootHashes,
        ulong seqEpoch,
        ulong clockTicks,
        SigningKeyPair signer,
        uint namespaceTag = 0,
        ushort signedRootFlags = 0)
    {
        return HermjollObjectCodec.EncodeSignedRoot(
            targetRootHash,
            previousRootHashes,
            seqEpoch,
            clockTicks,
            signer,
            namespaceTag,
            signedRootFlags);
    }
}
