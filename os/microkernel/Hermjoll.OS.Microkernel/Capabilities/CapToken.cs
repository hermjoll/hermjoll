using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using Hermjoll.Network.CacheEngine.Store;
using Hermjoll.Network.CacheEngine.Transport;
using Laeradr.Isa.Model;
using Laeradr.Simulator.Tile;

namespace Hermjoll.OS.Microkernel.Capabilities;

/// <summary>
/// Flags stored in the 96-byte canonical HCAP CapToken header.
/// </summary>
[Flags]
[SuppressMessage("Naming", "CA1711:Identifiers should not have incorrect suffix", Justification = "Matches normative SPEC-HERMJOLLOS-CAPABILITY-MODEL flags field.")]
public enum CapTokenFlags
{
    None = 0,
    Delegatable = 1 << 0,
    Bearer = 1 << 1,
    MembraneWrapped = 1 << 2,
}

/// <summary>
/// Fixed 96-byte little-endian canonical header for cross-machine CapTokens ("HCAP").
/// </summary>
public readonly record struct CapTokenHeader(
    byte Version,
    CapTokenFlags Flags,
    CapPermissions BasePerms,
    FlipAddr TargetFlipAddr,
    ContentHash IssuerId,
    ulong RevocationEpoch,
    ulong NotAfterTicks,
    uint TokenNonce,
    OsResourceKind ResourceKind,
    ushort LinkCount)
{
    public const int ByteSize = 96;
    public const byte CurrentVersion = 0x01;
}

/// <summary>
/// One PQ-signed attenuation/delegation link in a CapToken chain.
/// </summary>
public sealed class CapDelegationLink
{
    public CapDelegationLink(
        CapPermissions attenuatedPerms,
        ulong delegatedNotAfterTicks,
        ContentHash holderPubKeyHash,
        ImmutableArray<Caveat> caveats,
        SigAlg sigAlg,
        ReadOnlyMemory<byte> signerPublicKey,
        ReadOnlyMemory<byte> signature,
        ContentHash linkHash)
    {
        AttenuatedPerms = attenuatedPerms;
        DelegatedNotAfterTicks = delegatedNotAfterTicks;
        HolderPubKeyHash = holderPubKeyHash;
        Caveats = caveats.IsDefault ? [] : caveats;
        SigAlg = sigAlg;
        SignerPublicKey = signerPublicKey;
        Signature = signature;
        LinkHash = linkHash;
    }

    public CapPermissions AttenuatedPerms { get; }

    public ulong DelegatedNotAfterTicks { get; }

    public ContentHash HolderPubKeyHash { get; }

    public ImmutableArray<Caveat> Caveats { get; }

    public SigAlg SigAlg { get; }

    public ReadOnlyMemory<byte> SignerPublicKey { get; }

    public ReadOnlyMemory<byte> Signature { get; }

    public ContentHash LinkHash { get; }
}

/// <summary>
/// Verified effective authority computed from a validated CapToken chain.
/// </summary>
public sealed record CapTokenVerification(
    CapPermissions EffectivePerms,
    ulong EffectiveNotAfterTicks,
    ContentHash TerminalHolderPubKeyHash,
    ImmutableArray<Caveat> EffectiveCaveats,
    ushort DelegationDepth);

/// <summary>
/// Post-quantum-agile offline-delegatable capability token ("HCAP", SPEC-HERMJOLLOS-CAPABILITY-MODEL Section 2).
/// Supports Ed25519, ML-DSA-65, and Hybrid Ed25519 + ML-DSA-65 delegation chains up to depth 16.
/// </summary>
public sealed class CapToken
{
    public const int MaxDelegationDepth = 16;
    public const int MaxTotalCaveats = 64;
    public const int MaxTokenBytes = 65536;
    public const ulong DefaultMaxLeaseTicks = 24UL * 3600UL * 1_000_000_000UL;

    private const byte AllowedFlagsMask = (byte)(CapTokenFlags.Delegatable | CapTokenFlags.Bearer | CapTokenFlags.MembraneWrapped);

    private static ReadOnlySpan<byte> Magic => "HCAP"u8;
    private static ReadOnlySpan<byte> LinkSignDomain => "HERMJOLL-CAP-LINK-V1\0"u8;
    private static ReadOnlySpan<byte> KeyIdDomain => "HERMJOLL-CAP-KEYID-V1\0"u8;

    private readonly byte[] _encodedBytes;

    private CapToken(CapTokenHeader header, ImmutableArray<CapDelegationLink> links, byte[] encodedBytes)
    {
        Header = header;
        Links = links;
        _encodedBytes = encodedBytes;
    }

    public CapTokenHeader Header { get; }

    public ImmutableArray<CapDelegationLink> Links { get; }

    public ReadOnlyMemory<byte> EncodedBytes => _encodedBytes;

    public int EncodedLength => _encodedBytes.Length;

    /// <summary>
    /// Computes the canonical self-certifying 32-byte key hash for issuer_id and holder_pubkey_hash fields.
    /// </summary>
    public static ContentHash ComputeKeyHash(SigAlg sigAlg, ReadOnlySpan<byte> publicKey)
    {
        var totalLen = KeyIdDomain.Length + 2 + publicKey.Length;
        byte[]? rented = null;
        Span<byte> buffer = totalLen <= 512
            ? stackalloc byte[totalLen]
            : (rented = ArrayPool<byte>.Shared.Rent(totalLen)).AsSpan(0, totalLen);
        try
        {
            KeyIdDomain.CopyTo(buffer);
            BinaryPrimitives.WriteUInt16LittleEndian(buffer.Slice(KeyIdDomain.Length, 2), (ushort)sigAlg);
            publicKey.CopyTo(buffer[(KeyIdDomain.Length + 2)..]);

            Span<byte> digest = stackalloc byte[ContentHash.ByteLength];
            SHA256.HashData(buffer, digest);
            return ContentHash.FromBytes(digest);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    public static ContentHash ComputeKeyHash(SigningKeyPair keyPair)
    {
        ArgumentNullException.ThrowIfNull(keyPair);
        return ComputeKeyHash(keyPair.Algorithm, keyPair.PublicKey.Span);
    }

    /// <summary>
    /// Issues a root (link_count = 1) PQ-signed CapToken.
    /// </summary>
    public static CapResult<CapToken> IssueRoot(
        SigningKeyPair issuerSigner,
        FlipAddr targetFlipAddr,
        CapPermissions basePerms,
        ulong revocationEpoch,
        ulong notAfterTicks,
        uint tokenNonce,
        OsResourceKind resourceKind,
        CapTokenFlags flags,
        ContentHash initialHolderPubKeyHash,
        ImmutableArray<Caveat> initialCaveats = default)
    {
        ArgumentNullException.ThrowIfNull(issuerSigner);

        if (notAfterTicks == 0)
        {
            return CapResult.Fail<CapToken>(CapErrorCodes.InvalidToken);
        }

        if (((ushort)basePerms & ~(ushort)CapPermissions.All) != 0)
        {
            return CapResult.Fail<CapToken>(CapErrorCodes.InvalidToken);
        }

        if (((byte)flags & ~AllowedFlagsMask) != 0)
        {
            return CapResult.Fail<CapToken>(CapErrorCodes.InvalidToken);
        }

        var caveats = initialCaveats.IsDefault ? [] : initialCaveats;
        if (caveats.Length > MaxTotalCaveats)
        {
            return CapResult.Fail<CapToken>(CapErrorCodes.InvalidToken);
        }

        var holderHash = (flags & CapTokenFlags.Bearer) != 0 ? ContentHash.Zero : initialHolderPubKeyHash;
        var issuerId = ComputeKeyHash(issuerSigner);

        var header = new CapTokenHeader(
            CapTokenHeader.CurrentVersion,
            flags,
            basePerms,
            targetFlipAddr,
            issuerId,
            revocationEpoch,
            notAfterTicks,
            tokenNonce,
            resourceKind,
            LinkCount: 1);

        var rootHeaderHash = ComputeHeaderSeedHash(header);
        var link = CreateSignedLink(
            rootHeaderHash,
            basePerms,
            notAfterTicks,
            holderHash,
            caveats,
            issuerSigner);

        var links = ImmutableArray.Create(link);
        var encoded = EncodeRaw(header, links);
        if (encoded.Length > MaxTokenBytes)
        {
            return CapResult.Fail<CapToken>(CapErrorCodes.InvalidToken);
        }

        return CapResult.Ok(new CapToken(header, links, encoded));
    }

    /// <summary>
    /// Offline monotonic attenuation/delegation appending a new PQ-signed CapDelegationLink.
    /// </summary>
    public CapResult<CapToken> Delegate(
        SigningKeyPair currentHolderSigner,
        CapPermissions attenuatedPerms,
        ulong delegatedNotAfterTicks,
        ContentHash nextHolderPubKeyHash,
        ImmutableArray<Caveat> additionalCaveats = default)
    {
        ArgumentNullException.ThrowIfNull(currentHolderSigner);

        var lastLink = Links[^1];

        if ((Header.Flags & CapTokenFlags.Delegatable) == 0 || (lastLink.AttenuatedPerms & CapPermissions.Attenuate) == 0)
        {
            return CapResult.Fail<CapToken>(CapErrorCodes.NonDelegatable);
        }

        if (Links.Length >= MaxDelegationDepth)
        {
            return CapResult.Fail<CapToken>(CapErrorCodes.InvalidToken);
        }

        if (((ushort)attenuatedPerms & ~(ushort)CapPermissions.All) != 0)
        {
            return CapResult.Fail<CapToken>(CapErrorCodes.InvalidToken);
        }

        // Enforce strict monotonic narrowing of permissions and expiry.
        if ((attenuatedPerms & lastLink.AttenuatedPerms) != attenuatedPerms)
        {
            return CapResult.Fail<CapToken>(CapErrorCodes.InvalidToken);
        }

        if (delegatedNotAfterTicks == 0 || delegatedNotAfterTicks > lastLink.DelegatedNotAfterTicks)
        {
            return CapResult.Fail<CapToken>(CapErrorCodes.InvalidToken);
        }

        var isBearer = (Header.Flags & CapTokenFlags.Bearer) != 0;
        if (!isBearer && ComputeKeyHash(currentHolderSigner) != lastLink.HolderPubKeyHash)
        {
            return CapResult.Fail<CapToken>(CapErrorCodes.InvalidToken);
        }

        var newCaveats = additionalCaveats.IsDefault ? [] : additionalCaveats;
        var totalCaveats = newCaveats.Length;
        for (var i = 0; i < Links.Length; i++)
        {
            totalCaveats += Links[i].Caveats.Length;
        }

        if (totalCaveats > MaxTotalCaveats)
        {
            return CapResult.Fail<CapToken>(CapErrorCodes.InvalidToken);
        }

        var holderHash = isBearer ? ContentHash.Zero : nextHolderPubKeyHash;
        var nextLink = CreateSignedLink(
            lastLink.LinkHash,
            attenuatedPerms,
            delegatedNotAfterTicks,
            holderHash,
            newCaveats,
            currentHolderSigner);

        var updatedLinks = Links.Add(nextLink);
        var updatedHeader = Header with { LinkCount = (ushort)updatedLinks.Length };
        var encoded = EncodeRaw(updatedHeader, updatedLinks);
        if (encoded.Length > MaxTokenBytes)
        {
            return CapResult.Fail<CapToken>(CapErrorCodes.InvalidToken);
        }

        return CapResult.Ok(new CapToken(updatedHeader, updatedLinks, encoded));
    }

    /// <summary>
    /// Encodes an arbitrary header + links pair without local policy checks (used for wire-level encoding and negative-control testing).
    /// </summary>
    public static byte[] EncodeRaw(CapTokenHeader header, IReadOnlyList<CapDelegationLink> links)
    {
        ArgumentNullException.ThrowIfNull(links);

        var totalSize = CapTokenHeader.ByteSize;
        for (var i = 0; i < links.Count; i++)
        {
            totalSize += ComputeLinkEncodedLength(links[i]);
        }

        var output = new byte[totalSize];
        var span = output.AsSpan();

        Magic.CopyTo(span[0..4]);
        span[4] = header.Version;
        span[5] = (byte)header.Flags;
        BinaryPrimitives.WriteUInt16LittleEndian(span[6..8], (ushort)header.BasePerms);
        header.TargetFlipAddr.WriteTo(span[8..40]);
        header.IssuerId.WriteTo(span[40..72]);
        BinaryPrimitives.WriteUInt64LittleEndian(span[72..80], header.RevocationEpoch);
        BinaryPrimitives.WriteUInt64LittleEndian(span[80..88], header.NotAfterTicks);
        BinaryPrimitives.WriteUInt32LittleEndian(span[88..92], header.TokenNonce);
        BinaryPrimitives.WriteUInt16LittleEndian(span[92..94], (ushort)header.ResourceKind);
        BinaryPrimitives.WriteUInt16LittleEndian(span[94..96], header.LinkCount);

        var cursor = CapTokenHeader.ByteSize;
        for (var i = 0; i < links.Count; i++)
        {
            var link = links[i];
            cursor += WriteLink(span[cursor..], link);
        }

        return output;
    }

    public byte[] Encode() => (byte[])_encodedBytes.Clone();

    /// <summary>
    /// Decodes a canonical "HCAP" binary token, failing closed on structural corruption or bounds violations.
    /// </summary>
    public static bool TryDecode(
        ReadOnlySpan<byte> data,
        [NotNullWhen(true)] out CapToken? token,
        out ushort errorCode)
    {
        token = null;
        if (data.Length < CapTokenHeader.ByteSize || data.Length > MaxTokenBytes)
        {
            errorCode = CapErrorCodes.InvalidToken;
            return false;
        }

        if (!data[0..4].SequenceEqual(Magic))
        {
            errorCode = CapErrorCodes.InvalidToken;
            return false;
        }

        var version = data[4];
        if (version != CapTokenHeader.CurrentVersion)
        {
            errorCode = CapErrorCodes.InvalidToken;
            return false;
        }

        var rawFlags = data[5];
        if ((rawFlags & ~AllowedFlagsMask) != 0)
        {
            errorCode = CapErrorCodes.InvalidToken;
            return false;
        }

        var rawBasePerms = BinaryPrimitives.ReadUInt16LittleEndian(data[6..8]);
        if ((rawBasePerms & ~(ushort)CapPermissions.All) != 0)
        {
            errorCode = CapErrorCodes.InvalidToken;
            return false;
        }

        var targetFlipAddr = FlipAddr.FromBytes(data[8..40]);
        var issuerId = ContentHash.FromBytes(data[40..72]);
        var revocationEpoch = BinaryPrimitives.ReadUInt64LittleEndian(data[72..80]);
        var notAfterTicks = BinaryPrimitives.ReadUInt64LittleEndian(data[80..88]);
        var tokenNonce = BinaryPrimitives.ReadUInt32LittleEndian(data[88..92]);
        var resourceKind = (OsResourceKind)BinaryPrimitives.ReadUInt16LittleEndian(data[92..94]);
        var linkCount = BinaryPrimitives.ReadUInt16LittleEndian(data[94..96]);

        if (notAfterTicks == 0 || linkCount == 0 || linkCount > MaxDelegationDepth)
        {
            errorCode = CapErrorCodes.InvalidToken;
            return false;
        }

        var header = new CapTokenHeader(
            version,
            (CapTokenFlags)rawFlags,
            (CapPermissions)rawBasePerms,
            targetFlipAddr,
            issuerId,
            revocationEpoch,
            notAfterTicks,
            tokenNonce,
            resourceKind,
            linkCount);

        var linksBuilder = ImmutableArray.CreateBuilder<CapDelegationLink>(linkCount);
        var cursor = CapTokenHeader.ByteSize;
        var totalCaveats = 0;

        for (var i = 0; i < linkCount; i++)
        {
            // Fixed body prefix: attenuated_perms(2) + delegated_not_after(8) + holder_pubkey_hash(32) + caveat_count(2) = 44 bytes.
            if (data.Length - cursor < 44)
            {
                errorCode = CapErrorCodes.InvalidToken;
                return false;
            }

            var linkStart = cursor;
            var rawAttenPerms = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(cursor, 2));
            if ((rawAttenPerms & ~(ushort)CapPermissions.All) != 0)
            {
                errorCode = CapErrorCodes.InvalidToken;
                return false;
            }

            var delegatedNotAfter = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(cursor + 2, 8));
            var holderPubKeyHash = ContentHash.FromBytes(data.Slice(cursor + 10, 32));
            var caveatCount = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(cursor + 42, 2));
            cursor += 44;

            totalCaveats += caveatCount;
            if (totalCaveats > MaxTotalCaveats)
            {
                errorCode = CapErrorCodes.InvalidToken;
                return false;
            }

            var caveatsBuilder = ImmutableArray.CreateBuilder<Caveat>(caveatCount);
            for (var c = 0; c < caveatCount; c++)
            {
                if (!Caveat.TryDecode(data[cursor..], out var caveat, out var consumed, out var cavErr))
                {
                    errorCode = cavErr;
                    return false;
                }

                caveatsBuilder.Add(caveat);
                cursor += consumed;
            }

            // Signature suffix header: sig_alg(2) + pubkey_len(2) + sig_len(2) = 6 bytes.
            if (data.Length - cursor < 6)
            {
                errorCode = CapErrorCodes.InvalidToken;
                return false;
            }

            var sigAlg = (SigAlg)BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(cursor, 2));
            var pubKeyLen = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(cursor + 2, 2));
            var sigLen = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(cursor + 4, 2));
            cursor += 6;

            if (data.Length - cursor < pubKeyLen + sigLen)
            {
                errorCode = CapErrorCodes.InvalidToken;
                return false;
            }

            var pubKey = data.Slice(cursor, pubKeyLen).ToArray();
            cursor += pubKeyLen;
            var sig = data.Slice(cursor, sigLen).ToArray();
            cursor += sigLen;

            var linkHash = ContentHash.ComputeSha256(data[linkStart..cursor]);
            linksBuilder.Add(new CapDelegationLink(
                (CapPermissions)rawAttenPerms,
                delegatedNotAfter,
                holderPubKeyHash,
                caveatsBuilder.MoveToImmutable(),
                sigAlg,
                pubKey,
                sig,
                linkHash));
        }

        if (cursor != data.Length)
        {
            errorCode = CapErrorCodes.InvalidToken;
            return false;
        }

        token = new CapToken(header, linksBuilder.MoveToImmutable(), data.ToArray());
        errorCode = CapErrorCodes.None;
        return true;
    }

    /// <summary>
    /// Full fail-closed verification of a CapToken chain against target address, authorized root issuers,
    /// current revocation epoch, permissions, and conjunctive caveats.
    /// </summary>
    public CapResult<CapTokenVerification> Verify(
        in CaveatEvaluationContext context,
        CapPermissions requiredPerms = CapPermissions.Send,
        FlipAddr? expectedTargetFlipAddr = null,
        IReadOnlySet<ContentHash>? authorizedIssuerIds = null,
        ulong currentServiceRevocationEpoch = 0,
        CaveatEnforcementState? caveatState = null)
    {
        if (_encodedBytes.Length > MaxTokenBytes || Links.Length == 0 || Links.Length > MaxDelegationDepth || Header.LinkCount != Links.Length)
        {
            return CapResult.Fail<CapTokenVerification>(CapErrorCodes.InvalidToken);
        }

        if (expectedTargetFlipAddr is FlipAddr target && Header.TargetFlipAddr != target)
        {
            return CapResult.Fail<CapTokenVerification>(CapErrorCodes.ScopeViolation);
        }

        if (authorizedIssuerIds is not null && !authorizedIssuerIds.Contains(Header.IssuerId))
        {
            return CapResult.Fail<CapTokenVerification>(CapErrorCodes.InvalidToken);
        }

        var isBearer = (Header.Flags & CapTokenFlags.Bearer) != 0;
        var prevPerms = Header.BasePerms;
        var prevNotAfter = Header.NotAfterTicks;
        var prevHash = ComputeHeaderSeedHash(Header);
        var prevHolder = Header.IssuerId;

        var totalCaveats = 0;
        var allCaveats = ImmutableArray.CreateBuilder<Caveat>();
        Span<byte> digest = stackalloc byte[ContentHash.ByteLength];

        for (var i = 0; i < Links.Length; i++)
        {
            var link = Links[i];

            // For delegated links (i >= 1), parent must have allowed delegation.
            if (i > 0)
            {
                if ((Header.Flags & CapTokenFlags.Delegatable) == 0 || (prevPerms & CapPermissions.Attenuate) == 0)
                {
                    return CapResult.Fail<CapTokenVerification>(CapErrorCodes.NonDelegatable);
                }
            }

            // Strict monotonic narrowing of permissions and expiry.
            if ((link.AttenuatedPerms & prevPerms) != link.AttenuatedPerms)
            {
                return CapResult.Fail<CapTokenVerification>(CapErrorCodes.InvalidToken);
            }

            if (link.DelegatedNotAfterTicks == 0 || link.DelegatedNotAfterTicks > prevNotAfter)
            {
                return CapResult.Fail<CapTokenVerification>(CapErrorCodes.InvalidToken);
            }

            totalCaveats += link.Caveats.Length;
            if (totalCaveats > MaxTotalCaveats)
            {
                return CapResult.Fail<CapTokenVerification>(CapErrorCodes.InvalidToken);
            }

            var signerKeyHash = ComputeKeyHash(link.SigAlg, link.SignerPublicKey.Span);
            if (i == 0)
            {
                if (signerKeyHash != Header.IssuerId)
                {
                    return CapResult.Fail<CapTokenVerification>(CapErrorCodes.InvalidToken);
                }
            }
            else if ((!isBearer || prevHolder != ContentHash.Zero) && signerKeyHash != prevHolder)
            {
                return CapResult.Fail<CapTokenVerification>(CapErrorCodes.InvalidToken);
            }

            // Verify PQ-agile signature over SHA256("HERMJOLL-CAP-LINK-V1\0" || prev_link_hash || link_body).
            ComputeLinkSigningDigest(
                prevHash,
                link.AttenuatedPerms,
                link.DelegatedNotAfterTicks,
                link.HolderPubKeyHash,
                link.Caveats,
                digest);

            if (!SigningKeyPair.Verify(link.SigAlg, link.SignerPublicKey.Span, digest, link.Signature.Span))
            {
                return CapResult.Fail<CapTokenVerification>(CapErrorCodes.InvalidToken);
            }

            for (var c = 0; c < link.Caveats.Length; c++)
            {
                allCaveats.Add(link.Caveats[c]);
            }

            prevPerms = link.AttenuatedPerms;
            prevNotAfter = link.DelegatedNotAfterTicks;
            prevHolder = link.HolderPubKeyHash;
            prevHash = link.LinkHash;
        }

        // Revocation epoch check.
        if (Header.RevocationEpoch < currentServiceRevocationEpoch)
        {
            return CapResult.Fail<CapTokenVerification>(CapErrorCodes.Revoked);
        }

        var effectiveCaveats = allCaveats.ToImmutable();
        var effectiveNotAfter = OsCap.ComputeEffectiveNotAfter(prevNotAfter, effectiveCaveats);

        // Mandatory upper-bound expiry check (intersecting header/link expiry with any NotAfter caveats).
        if (context.ClockTicks > effectiveNotAfter)
        {
            return CapResult.Fail<CapTokenVerification>(CapErrorCodes.Expired);
        }

        // Permission check.
        if ((prevPerms & requiredPerms) != requiredPerms)
        {
            return CapResult.Fail<CapTokenVerification>(CapErrorCodes.PermissionDenied);
        }

        // Conjunctive caveat evaluation across all links.
        var caveatErr = Caveat.EvaluateChain(effectiveCaveats, context, caveatState);
        if (caveatErr != CapErrorCodes.None)
        {
            return CapResult.Fail<CapTokenVerification>(caveatErr);
        }

        return CapResult.Ok(new CapTokenVerification(
            prevPerms,
            effectiveNotAfter,
            prevHolder,
            effectiveCaveats,
            (ushort)Links.Length));
    }

    /// <summary>
    /// Phase-1 verification for atomic multi-layer evaluation (e.g. local caretaker + CapBridge/L3 CapToken):
    /// verifies signatures, monotonicity, revocation, expiry, permissions, and prepares caveat updates
    /// without committing stateful counters until the caller completes Phase 2.
    /// </summary>
    internal CapResult<CapTokenVerification> VerifyPreparedUnlocked(
        in CaveatEvaluationContext context,
        CapPermissions requiredPerms,
        FlipAddr? expectedTargetFlipAddr,
        IReadOnlySet<ContentHash>? authorizedIssuerIds,
        ulong currentServiceRevocationEpoch,
        CaveatEnforcementState? caveatState,
        ref List<(CaveatEnforcementState State, CaveatEnforcementState.PendingStateUpdate Update)>? pending)
    {
        if (_encodedBytes.Length > MaxTokenBytes || Links.Length == 0 || Links.Length > MaxDelegationDepth || Header.LinkCount != Links.Length)
        {
            return CapResult.Fail<CapTokenVerification>(CapErrorCodes.InvalidToken);
        }

        if (expectedTargetFlipAddr is FlipAddr target && Header.TargetFlipAddr != target)
        {
            return CapResult.Fail<CapTokenVerification>(CapErrorCodes.ScopeViolation);
        }

        if (authorizedIssuerIds is not null && !authorizedIssuerIds.Contains(Header.IssuerId))
        {
            return CapResult.Fail<CapTokenVerification>(CapErrorCodes.InvalidToken);
        }

        var isBearer = (Header.Flags & CapTokenFlags.Bearer) != 0;
        var prevPerms = Header.BasePerms;
        var prevNotAfter = Header.NotAfterTicks;
        var prevHash = ComputeHeaderSeedHash(Header);
        var prevHolder = Header.IssuerId;

        var totalCaveats = 0;
        var allCaveats = ImmutableArray.CreateBuilder<Caveat>();
        Span<byte> digest = stackalloc byte[ContentHash.ByteLength];

        for (var i = 0; i < Links.Length; i++)
        {
            var link = Links[i];
            if (i > 0 && ((Header.Flags & CapTokenFlags.Delegatable) == 0 || (prevPerms & CapPermissions.Attenuate) == 0))
            {
                return CapResult.Fail<CapTokenVerification>(CapErrorCodes.NonDelegatable);
            }

            if ((link.AttenuatedPerms & prevPerms) != link.AttenuatedPerms)
            {
                return CapResult.Fail<CapTokenVerification>(CapErrorCodes.InvalidToken);
            }

            if (link.DelegatedNotAfterTicks == 0 || link.DelegatedNotAfterTicks > prevNotAfter)
            {
                return CapResult.Fail<CapTokenVerification>(CapErrorCodes.InvalidToken);
            }

            totalCaveats += link.Caveats.Length;
            if (totalCaveats > MaxTotalCaveats)
            {
                return CapResult.Fail<CapTokenVerification>(CapErrorCodes.InvalidToken);
            }

            var signerKeyHash = ComputeKeyHash(link.SigAlg, link.SignerPublicKey.Span);
            if (i == 0)
            {
                if (signerKeyHash != Header.IssuerId)
                {
                    return CapResult.Fail<CapTokenVerification>(CapErrorCodes.InvalidToken);
                }
            }
            else if ((!isBearer || prevHolder != ContentHash.Zero) && signerKeyHash != prevHolder)
            {
                return CapResult.Fail<CapTokenVerification>(CapErrorCodes.InvalidToken);
            }

            ComputeLinkSigningDigest(
                prevHash,
                link.AttenuatedPerms,
                link.DelegatedNotAfterTicks,
                link.HolderPubKeyHash,
                link.Caveats,
                digest);

            if (!SigningKeyPair.Verify(link.SigAlg, link.SignerPublicKey.Span, digest, link.Signature.Span))
            {
                return CapResult.Fail<CapTokenVerification>(CapErrorCodes.InvalidToken);
            }

            for (var c = 0; c < link.Caveats.Length; c++)
            {
                allCaveats.Add(link.Caveats[c]);
            }

            prevPerms = link.AttenuatedPerms;
            prevNotAfter = link.DelegatedNotAfterTicks;
            prevHolder = link.HolderPubKeyHash;
            prevHash = link.LinkHash;
        }

        if (Header.RevocationEpoch < currentServiceRevocationEpoch)
        {
            return CapResult.Fail<CapTokenVerification>(CapErrorCodes.Revoked);
        }

        var effectiveCaveats = allCaveats.ToImmutable();
        var effectiveNotAfter = OsCap.ComputeEffectiveNotAfter(prevNotAfter, effectiveCaveats);

        if (context.ClockTicks > effectiveNotAfter)
        {
            return CapResult.Fail<CapTokenVerification>(CapErrorCodes.Expired);
        }

        if ((prevPerms & requiredPerms) != requiredPerms)
        {
            return CapResult.Fail<CapTokenVerification>(CapErrorCodes.PermissionDenied);
        }

        var caveatErr = Caveat.PrepareChainUnlocked(effectiveCaveats, context, caveatState, ref pending);
        if (caveatErr != CapErrorCodes.None)
        {
            return CapResult.Fail<CapTokenVerification>(caveatErr);
        }

        return CapResult.Ok(new CapTokenVerification(
            prevPerms,
            effectiveNotAfter,
            prevHolder,
            effectiveCaveats,
            (ushort)Links.Length));
    }

    public static CapDelegationLink CreateSignedLink(
        ContentHash prevHash,
        CapPermissions attenuatedPerms,
        ulong delegatedNotAfterTicks,
        ContentHash holderPubKeyHash,
        ImmutableArray<Caveat> caveats,
        SigningKeyPair signer)
    {
        ArgumentNullException.ThrowIfNull(signer);

        Span<byte> digest = stackalloc byte[ContentHash.ByteLength];
        ComputeLinkSigningDigest(
            prevHash,
            attenuatedPerms,
            delegatedNotAfterTicks,
            holderPubKeyHash,
            caveats,
            digest);
        var signature = signer.Sign(digest);
        var pubKey = signer.GetPublicKeyCopy();

        var tempLink = new CapDelegationLink(
            attenuatedPerms,
            delegatedNotAfterTicks,
            holderPubKeyHash,
            caveats,
            signer.Algorithm,
            pubKey,
            signature,
            ContentHash.Zero);

        var encodedLink = new byte[ComputeLinkEncodedLength(tempLink)];
        _ = WriteLink(encodedLink, tempLink);
        var linkHash = ContentHash.ComputeSha256(encodedLink);

        return new CapDelegationLink(
            attenuatedPerms,
            delegatedNotAfterTicks,
            holderPubKeyHash,
            caveats,
            signer.Algorithm,
            pubKey,
            signature,
            linkHash);
    }

    public static ContentHash ComputeHeaderSeedHash(CapTokenHeader header)
    {
        // Hash immutable root header fields excluding mutable LinkCount so delegating new links
        // preserves link 0's signature!
        Span<byte> buf = stackalloc byte[CapTokenHeader.ByteSize - 2];
        Magic.CopyTo(buf[0..4]);
        buf[4] = header.Version;
        buf[5] = (byte)header.Flags;
        BinaryPrimitives.WriteUInt16LittleEndian(buf[6..8], (ushort)header.BasePerms);
        header.TargetFlipAddr.WriteTo(buf[8..40]);
        header.IssuerId.WriteTo(buf[40..72]);
        BinaryPrimitives.WriteUInt64LittleEndian(buf[72..80], header.RevocationEpoch);
        BinaryPrimitives.WriteUInt64LittleEndian(buf[80..88], header.NotAfterTicks);
        BinaryPrimitives.WriteUInt32LittleEndian(buf[88..92], header.TokenNonce);
        BinaryPrimitives.WriteUInt16LittleEndian(buf[92..94], (ushort)header.ResourceKind);
        return ContentHash.ComputeSha256(buf);
    }

    private static void ComputeLinkSigningDigest(
        ContentHash prevHash,
        CapPermissions attenuatedPerms,
        ulong delegatedNotAfterTicks,
        ContentHash holderPubKeyHash,
        ImmutableArray<Caveat> caveats,
        Span<byte> digestDestination)
    {
        var caveatsLen = 0;
        for (var i = 0; i < caveats.Length; i++)
        {
            caveatsLen += caveats[i].EncodedLength;
        }

        var totalLen = LinkSignDomain.Length + ContentHash.ByteLength + 44 + caveatsLen;
        byte[]? rented = null;
        Span<byte> buffer = totalLen <= 1024
            ? stackalloc byte[totalLen]
            : (rented = ArrayPool<byte>.Shared.Rent(totalLen)).AsSpan(0, totalLen);

        try
        {
            var cursor = 0;
            LinkSignDomain.CopyTo(buffer[cursor..]);
            cursor += LinkSignDomain.Length;

            prevHash.WriteTo(buffer.Slice(cursor, ContentHash.ByteLength));
            cursor += ContentHash.ByteLength;

            BinaryPrimitives.WriteUInt16LittleEndian(buffer.Slice(cursor, 2), (ushort)attenuatedPerms);
            BinaryPrimitives.WriteUInt64LittleEndian(buffer.Slice(cursor + 2, 8), delegatedNotAfterTicks);
            holderPubKeyHash.WriteTo(buffer.Slice(cursor + 10, ContentHash.ByteLength));
            BinaryPrimitives.WriteUInt16LittleEndian(buffer.Slice(cursor + 42, 2), (ushort)caveats.Length);
            cursor += 44;

            for (var i = 0; i < caveats.Length; i++)
            {
                var cav = caveats[i];
                cav.WriteTo(buffer[cursor..]);
                cursor += cav.EncodedLength;
            }

            SHA256.HashData(buffer, digestDestination);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    private static int ComputeLinkEncodedLength(CapDelegationLink link)
    {
        var length = 44 + 6 + link.SignerPublicKey.Length + link.Signature.Length;
        for (var i = 0; i < link.Caveats.Length; i++)
        {
            length += link.Caveats[i].EncodedLength;
        }

        return length;
    }

    private static int WriteLink(Span<byte> destination, CapDelegationLink link)
    {
        var cursor = 0;
        BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(cursor, 2), (ushort)link.AttenuatedPerms);
        BinaryPrimitives.WriteUInt64LittleEndian(destination.Slice(cursor + 2, 8), link.DelegatedNotAfterTicks);
        link.HolderPubKeyHash.WriteTo(destination.Slice(cursor + 10, 32));
        BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(cursor + 42, 2), (ushort)link.Caveats.Length);
        cursor += 44;

        for (var i = 0; i < link.Caveats.Length; i++)
        {
            var cav = link.Caveats[i];
            cav.WriteTo(destination[cursor..]);
            cursor += cav.EncodedLength;
        }

        BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(cursor, 2), (ushort)link.SigAlg);
        BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(cursor + 2, 2), (ushort)link.SignerPublicKey.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(cursor + 4, 2), (ushort)link.Signature.Length);
        cursor += 6;

        link.SignerPublicKey.Span.CopyTo(destination.Slice(cursor, link.SignerPublicKey.Length));
        cursor += link.SignerPublicKey.Length;

        link.Signature.Span.CopyTo(destination.Slice(cursor, link.Signature.Length));
        cursor += link.Signature.Length;

        return cursor;
    }
}
