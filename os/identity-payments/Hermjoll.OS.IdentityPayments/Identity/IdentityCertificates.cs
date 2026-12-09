using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using Hermjoll.Network.CacheEngine.Store;
using Hermjoll.Network.CacheEngine.Transport;
using Hermjoll.OS.Microkernel.Capabilities;
using Laeradr.Isa.Model;
using Org.BouncyCastle.Crypto.Agreement;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Kems;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;

namespace Hermjoll.OS.IdentityPayments.Identity;

/// <summary>
/// Internal canonical little-endian binary reader/writer and domain-separated hashing helpers
/// shared across all HermjollOS identity certificates and manifests.
/// </summary>
internal static class IdentityWireCodec
{
    public static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static void WriteU16(List<byte> buf, ushort value)
    {
        Span<byte> tmp = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(tmp, value);
        buf.AddRange(tmp);
    }

    public static void WriteU32(List<byte> buf, uint value)
    {
        Span<byte> tmp = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(tmp, value);
        buf.AddRange(tmp);
    }

    public static void WriteU64(List<byte> buf, ulong value)
    {
        Span<byte> tmp = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(tmp, value);
        buf.AddRange(tmp);
    }

    public static void WritePrincipalId(List<byte> buf, PrincipalId id)
    {
        Span<byte> tmp = stackalloc byte[PrincipalId.ByteLength];
        id.WriteTo(tmp);
        buf.AddRange(tmp);
    }

    public static void WriteHash(List<byte> buf, ContentHash hash)
    {
        Span<byte> tmp = stackalloc byte[ContentHash.ByteLength];
        hash.WriteTo(tmp);
        buf.AddRange(tmp);
    }

    public static void WriteNodeId(List<byte> buf, NodeId nodeId)
    {
        Span<byte> tmp = stackalloc byte[NodeId.ByteLength];
        nodeId.WriteTo(tmp);
        buf.AddRange(tmp);
    }

    public static void WriteBytesU16(List<byte> buf, ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length > ushort.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(bytes), "Byte field exceeds 65535 bytes.");
        }

        WriteU16(buf, (ushort)bytes.Length);
        buf.AddRange(bytes);
    }

    public static void WriteStringU16(List<byte> buf, string value, int maxUtf8Bytes = ushort.MaxValue)
    {
        var utf8 = StrictUtf8.GetBytes(value);
        if (utf8.Length > maxUtf8Bytes)
        {
            throw new ArgumentOutOfRangeException(nameof(value), $"UTF-8 string exceeds {maxUtf8Bytes} bytes.");
        }

        WriteBytesU16(buf, utf8);
    }

    public static bool TryReadU8(ReadOnlySpan<byte> src, ref int cursor, out byte value)
    {
        if (src.Length - cursor < 1)
        {
            value = 0;
            return false;
        }

        value = src[cursor++];
        return true;
    }

    public static bool TryReadU16(ReadOnlySpan<byte> src, ref int cursor, out ushort value)
    {
        if (src.Length - cursor < 2)
        {
            value = 0;
            return false;
        }

        value = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(cursor, 2));
        cursor += 2;
        return true;
    }

    public static bool TryReadU32(ReadOnlySpan<byte> src, ref int cursor, out uint value)
    {
        if (src.Length - cursor < 4)
        {
            value = 0;
            return false;
        }

        value = BinaryPrimitives.ReadUInt32LittleEndian(src.Slice(cursor, 4));
        cursor += 4;
        return true;
    }

    public static bool TryReadU64(ReadOnlySpan<byte> src, ref int cursor, out ulong value)
    {
        if (src.Length - cursor < 8)
        {
            value = 0;
            return false;
        }

        value = BinaryPrimitives.ReadUInt64LittleEndian(src.Slice(cursor, 8));
        cursor += 8;
        return true;
    }

    public static bool TryReadPrincipalId(ReadOnlySpan<byte> src, ref int cursor, out PrincipalId value)
    {
        if (src.Length - cursor < PrincipalId.ByteLength)
        {
            value = PrincipalId.Zero;
            return false;
        }

        value = PrincipalId.FromBytes(src.Slice(cursor, PrincipalId.ByteLength));
        cursor += PrincipalId.ByteLength;
        return true;
    }

    public static bool TryReadHash(ReadOnlySpan<byte> src, ref int cursor, out ContentHash value)
    {
        if (src.Length - cursor < ContentHash.ByteLength)
        {
            value = ContentHash.Zero;
            return false;
        }

        value = ContentHash.FromBytes(src.Slice(cursor, ContentHash.ByteLength));
        cursor += ContentHash.ByteLength;
        return true;
    }

    public static bool TryReadNodeId(ReadOnlySpan<byte> src, ref int cursor, out NodeId value)
    {
        if (src.Length - cursor < NodeId.ByteLength)
        {
            value = NodeId.Zero;
            return false;
        }

        value = NodeId.FromBytes(src.Slice(cursor, NodeId.ByteLength));
        cursor += NodeId.ByteLength;
        return true;
    }

    public static bool TryReadBytesU16(ReadOnlySpan<byte> src, ref int cursor, out byte[] bytes)
    {
        if (!TryReadU16(src, ref cursor, out var len) || src.Length - cursor < len)
        {
            bytes = [];
            return false;
        }

        bytes = src.Slice(cursor, len).ToArray();
        cursor += len;
        return true;
    }

    public static bool TryReadStringU16(ReadOnlySpan<byte> src, ref int cursor, int maxUtf8Bytes, out string value)
    {
        if (!TryReadBytesU16(src, ref cursor, out var bytes) || bytes.Length > maxUtf8Bytes)
        {
            value = string.Empty;
            return false;
        }

        try
        {
            value = StrictUtf8.GetString(bytes);
            return true;
        }
        catch (DecoderFallbackException)
        {
            value = string.Empty;
            return false;
        }
    }

    public static bool TryReadBool(ReadOnlySpan<byte> src, ref int cursor, out bool value)
    {
        if (!TryReadU8(src, ref cursor, out var b) || b > 1)
        {
            value = false;
            return false;
        }

        value = b == 1;
        return true;
    }

    public static bool IsKnownSigAlg(byte raw) =>
        (SigAlg)raw is SigAlg.Ed25519 or SigAlg.MlDsa65 or SigAlg.HybridEd25519MlDsa65 or SigAlg.SlhDsaSha2128s;

    public static bool IsKnownSigAlgOrNone(byte raw) => raw == 0 || IsKnownSigAlg(raw);

    public static bool IsKnownAutoIntroPolicy(byte raw) =>
        (AutoIntroPolicy)raw is AutoIntroPolicy.Deny or AutoIntroPolicy.AllowMembersToContact or AutoIntroPolicy.AllowMembersToContactAndComment;

    public static bool IsKnownContactPolicy(byte raw) =>
        (ContactPolicy)raw is ContactPolicy.RequireIntroduction or ContactPolicy.AllowSharedDomainAutoIntro or ContactPolicy.AllowDirectAndSharedDomain;

    public static bool TryCheckedAddU64(ulong a, ulong b, out ulong result)
    {
        if (b > ulong.MaxValue - a)
        {
            result = 0;
            return false;
        }

        result = a + b;
        return true;
    }

    public static byte[] HashDomainSeparated(ReadOnlySpan<byte> domain, ReadOnlySpan<byte> body)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hasher.AppendData(domain);
        hasher.AppendData(body);
        return hasher.GetHashAndReset();
    }
}

/// <summary>
/// Signed Domain-scoped directory entry mapping a human-readable name to a PersonaId
/// (SPEC-HERMJOLLOS-IDENTITY Section 4 Layer 2).
/// </summary>
public sealed class DomainDirectoryEntry
{
    public const int MaxDirectoryNameUtf8Bytes = 64;
    private static ReadOnlySpan<byte> SignDomain => "hermjoll:dir-entry:v1\0"u8;

    public DomainDirectoryEntry(
        PrincipalId domainId,
        PrincipalId personaId,
        string directoryName,
        ulong issuedTicks,
        SigAlg sigAlg,
        ReadOnlyMemory<byte> domainPublicKey,
        ReadOnlyMemory<byte> signature)
    {
        DomainId = domainId;
        PersonaId = personaId;
        DirectoryName = directoryName;
        IssuedTicks = issuedTicks;
        SigAlg = sigAlg;
        DomainPublicKey = domainPublicKey;
        Signature = signature;
    }

    public PrincipalId DomainId { get; }

    public PrincipalId PersonaId { get; }

    public string DirectoryName { get; }

    public ulong IssuedTicks { get; }

    public SigAlg SigAlg { get; }

    public ReadOnlyMemory<byte> DomainPublicKey { get; }

    public ReadOnlyMemory<byte> Signature { get; }

    public static DomainDirectoryEntry CreateSigned(
        PrincipalId domainId,
        PrincipalId personaId,
        string directoryName,
        ulong issuedTicks,
        SigningKeyPair domainSigner)
    {
        ArgumentNullException.ThrowIfNull(domainSigner);
        ArgumentException.ThrowIfNullOrWhiteSpace(directoryName);

        var pub = domainSigner.GetPublicKeyCopy();
        var body = EncodeUnsigned(domainId, personaId, directoryName, issuedTicks, domainSigner.Algorithm, pub);
        var digest = IdentityWireCodec.HashDomainSeparated(SignDomain, body);
        var sig = domainSigner.Sign(digest);
        return new DomainDirectoryEntry(domainId, personaId, directoryName, issuedTicks, domainSigner.Algorithm, pub, sig);
    }

    public bool Verify(SigAlg expectedDomainAlg, ReadOnlySpan<byte> expectedDomainPubKey)
    {
        if (SigAlg != expectedDomainAlg || !DomainPublicKey.Span.SequenceEqual(expectedDomainPubKey))
        {
            return false;
        }

        var body = EncodeUnsigned(DomainId, PersonaId, DirectoryName, IssuedTicks, SigAlg, DomainPublicKey.Span);
        var digest = IdentityWireCodec.HashDomainSeparated(SignDomain, body);
        return SigningKeyPair.Verify(SigAlg, DomainPublicKey.Span, digest, Signature.Span);
    }

    public byte[] Encode()
    {
        var buf = new List<byte>(128);
        WriteTo(buf);
        return [.. buf];
    }

    internal void WriteTo(List<byte> buf)
    {
        IdentityWireCodec.WritePrincipalId(buf, DomainId);
        IdentityWireCodec.WritePrincipalId(buf, PersonaId);
        IdentityWireCodec.WriteStringU16(buf, DirectoryName, MaxDirectoryNameUtf8Bytes);
        IdentityWireCodec.WriteU64(buf, IssuedTicks);
        buf.Add((byte)SigAlg);
        IdentityWireCodec.WriteBytesU16(buf, DomainPublicKey.Span);
        IdentityWireCodec.WriteBytesU16(buf, Signature.Span);
    }

    public static bool TryDecode(ReadOnlySpan<byte> src, [NotNullWhen(true)] out DomainDirectoryEntry? entry)
    {
        var cursor = 0;
        if (!TryReadFrom(src, ref cursor, out entry) || cursor != src.Length)
        {
            entry = null;
            return false;
        }

        return true;
    }

    internal static bool TryReadFrom(ReadOnlySpan<byte> src, ref int cursor, [NotNullWhen(true)] out DomainDirectoryEntry? entry)
    {
        entry = null;
        if (!IdentityWireCodec.TryReadPrincipalId(src, ref cursor, out var domainId) ||
            !IdentityWireCodec.TryReadPrincipalId(src, ref cursor, out var personaId) ||
            !IdentityWireCodec.TryReadStringU16(src, ref cursor, MaxDirectoryNameUtf8Bytes, out var name) ||
            !IdentityWireCodec.TryReadU64(src, ref cursor, out var issued) ||
            !IdentityWireCodec.TryReadU8(src, ref cursor, out var rawAlg) ||
            !IdentityWireCodec.IsKnownSigAlg(rawAlg) ||
            !IdentityWireCodec.TryReadBytesU16(src, ref cursor, out var pub) ||
            !IdentityWireCodec.TryReadBytesU16(src, ref cursor, out var sig))
        {
            return false;
        }

        entry = new DomainDirectoryEntry(domainId, personaId, name, issued, (SigAlg)rawAlg, pub, sig);
        return true;
    }

    private static byte[] EncodeUnsigned(
        PrincipalId domainId,
        PrincipalId personaId,
        string directoryName,
        ulong issuedTicks,
        SigAlg sigAlg,
        ReadOnlySpan<byte> domainPubKey)
    {
        var buf = new List<byte>(128);
        IdentityWireCodec.WritePrincipalId(buf, domainId);
        IdentityWireCodec.WritePrincipalId(buf, personaId);
        IdentityWireCodec.WriteStringU16(buf, directoryName, MaxDirectoryNameUtf8Bytes);
        IdentityWireCodec.WriteU64(buf, issuedTicks);
        buf.Add((byte)sigAlg);
        IdentityWireCodec.WriteBytesU16(buf, domainPubKey);
        return [.. buf];
    }
}

/// <summary>
/// Signed authorization from a parent Domain delegating a Sub-Domain in an acyclic tree (max_depth = 16).
/// </summary>
public sealed class SubDomainCert
{
    public const int MaxDomainDepth = 16;
    private static ReadOnlySpan<byte> Magic => "HSDM"u8;
    private static ReadOnlySpan<byte> SignDomain => "hermjoll:subdomain:v1\0"u8;

    public SubDomainCert(
        PrincipalId parentDomainId,
        PrincipalId childDomainId,
        SigAlg childSigAlg,
        ReadOnlyMemory<byte> childGenesisRootPublicKey,
        ulong issuedTicks,
        ulong notAfterTicks,
        SigAlg parentSigAlg,
        ReadOnlyMemory<byte> parentPublicKey,
        ReadOnlyMemory<byte> signature)
    {
        ParentDomainId = parentDomainId;
        ChildDomainId = childDomainId;
        ChildSigAlg = childSigAlg;
        ChildGenesisRootPublicKey = childGenesisRootPublicKey;
        IssuedTicks = issuedTicks;
        NotAfterTicks = notAfterTicks;
        ParentSigAlg = parentSigAlg;
        ParentPublicKey = parentPublicKey;
        Signature = signature;
    }

    public PrincipalId ParentDomainId { get; }

    public PrincipalId ChildDomainId { get; }

    public SigAlg ChildSigAlg { get; }

    public ReadOnlyMemory<byte> ChildGenesisRootPublicKey { get; }

    public ulong IssuedTicks { get; }

    public ulong NotAfterTicks { get; }

    public SigAlg ParentSigAlg { get; }

    public ReadOnlyMemory<byte> ParentPublicKey { get; }

    public ReadOnlyMemory<byte> Signature { get; }

    public static SubDomainCert CreateSigned(
        PrincipalId parentDomainId,
        PrincipalId childDomainId,
        SigAlg childSigAlg,
        ReadOnlySpan<byte> childGenesisRootPublicKey,
        ulong issuedTicks,
        ulong notAfterTicks,
        SigningKeyPair parentSigner)
    {
        ArgumentNullException.ThrowIfNull(parentSigner);
        var parentPub = parentSigner.GetPublicKeyCopy();
        var body = EncodeUnsigned(parentDomainId, childDomainId, childSigAlg, childGenesisRootPublicKey, issuedTicks, notAfterTicks, parentSigner.Algorithm, parentPub);
        var digest = IdentityWireCodec.HashDomainSeparated(SignDomain, body);
        var sig = parentSigner.Sign(digest);
        return new SubDomainCert(
            parentDomainId,
            childDomainId,
            childSigAlg,
            childGenesisRootPublicKey.ToArray(),
            issuedTicks,
            notAfterTicks,
            parentSigner.Algorithm,
            parentPub,
            sig);
    }

    public ContentHash ComputeHash() => ContentHash.ComputeSha256(Encode());

    public bool Verify(SigAlg expectedParentAlg, ReadOnlySpan<byte> expectedParentPubKey, ulong nowTicks)
    {
        if (ParentDomainId == ChildDomainId || ParentDomainId.IsZero || ChildDomainId.IsZero)
        {
            return false;
        }

        if (NotAfterTicks > 0 && nowTicks > NotAfterTicks)
        {
            return false;
        }

        if (ParentSigAlg != expectedParentAlg || !ParentPublicKey.Span.SequenceEqual(expectedParentPubKey))
        {
            return false;
        }

        var body = EncodeUnsigned(ParentDomainId, ChildDomainId, ChildSigAlg, ChildGenesisRootPublicKey.Span, IssuedTicks, NotAfterTicks, ParentSigAlg, ParentPublicKey.Span);
        var digest = IdentityWireCodec.HashDomainSeparated(SignDomain, body);
        return SigningKeyPair.Verify(ParentSigAlg, ParentPublicKey.Span, digest, Signature.Span);
    }

    public byte[] Encode()
    {
        var buf = new List<byte>(256);
        buf.AddRange(Magic);
        buf.Add(0x01);
        IdentityWireCodec.WritePrincipalId(buf, ParentDomainId);
        IdentityWireCodec.WritePrincipalId(buf, ChildDomainId);
        buf.Add((byte)ChildSigAlg);
        IdentityWireCodec.WriteBytesU16(buf, ChildGenesisRootPublicKey.Span);
        IdentityWireCodec.WriteU64(buf, IssuedTicks);
        IdentityWireCodec.WriteU64(buf, NotAfterTicks);
        buf.Add((byte)ParentSigAlg);
        IdentityWireCodec.WriteBytesU16(buf, ParentPublicKey.Span);
        IdentityWireCodec.WriteBytesU16(buf, Signature.Span);
        return [.. buf];
    }

    public static bool TryDecode(ReadOnlySpan<byte> src, [NotNullWhen(true)] out SubDomainCert? cert)
    {
        cert = null;
        if (src.Length < 5 || !src[0..4].SequenceEqual(Magic) || src[4] != 0x01)
        {
            return false;
        }

        var cursor = 5;
        if (!IdentityWireCodec.TryReadPrincipalId(src, ref cursor, out var parentId) ||
            !IdentityWireCodec.TryReadPrincipalId(src, ref cursor, out var childId) ||
            !IdentityWireCodec.TryReadU8(src, ref cursor, out var childAlg) ||
            !IdentityWireCodec.IsKnownSigAlg(childAlg) ||
            !IdentityWireCodec.TryReadBytesU16(src, ref cursor, out var childPub) ||
            !IdentityWireCodec.TryReadU64(src, ref cursor, out var issued) ||
            !IdentityWireCodec.TryReadU64(src, ref cursor, out var notAfter) ||
            !IdentityWireCodec.TryReadU8(src, ref cursor, out var parentAlg) ||
            !IdentityWireCodec.IsKnownSigAlg(parentAlg) ||
            !IdentityWireCodec.TryReadBytesU16(src, ref cursor, out var parentPub) ||
            !IdentityWireCodec.TryReadBytesU16(src, ref cursor, out var sig) ||
            cursor != src.Length)
        {
            return false;
        }

        cert = new SubDomainCert(parentId, childId, (SigAlg)childAlg, childPub, issued, notAfter, (SigAlg)parentAlg, parentPub, sig);
        return true;
    }

    private static byte[] EncodeUnsigned(
        PrincipalId parentId,
        PrincipalId childId,
        SigAlg childAlg,
        ReadOnlySpan<byte> childPub,
        ulong issued,
        ulong notAfter,
        SigAlg parentAlg,
        ReadOnlySpan<byte> parentPub)
    {
        var buf = new List<byte>(256);
        buf.AddRange(Magic);
        buf.Add(0x01);
        IdentityWireCodec.WritePrincipalId(buf, parentId);
        IdentityWireCodec.WritePrincipalId(buf, childId);
        buf.Add((byte)childAlg);
        IdentityWireCodec.WriteBytesU16(buf, childPub);
        IdentityWireCodec.WriteU64(buf, issued);
        IdentityWireCodec.WriteU64(buf, notAfter);
        buf.Add((byte)parentAlg);
        IdentityWireCodec.WriteBytesU16(buf, parentPub);
        return [.. buf];
    }
}

/// <summary>
/// Content-addressed authoritative state of a Domain anchored in its SignedRoot.
/// </summary>
public sealed class DomainManifest
{
    private static ReadOnlySpan<byte> Magic => "HDMN"u8;

    public DomainManifest(
        PrincipalId domainId,
        PrincipalId parentDomainId,
        ContentHash subDomainCertHash,
        SigAlg activeRootSigAlg,
        ReadOnlyMemory<byte> activeRootPublicKey,
        uint keyEpoch,
        ulong revocationEpoch,
        AutoIntroPolicy autoIntroPolicy,
        ulong seqEpoch,
        ulong clockTicks,
        ImmutableArray<DomainDirectoryEntry> directoryEntries,
        ImmutableArray<ContentHash> revokedMembershipIds)
    {
        DomainId = domainId;
        ParentDomainId = parentDomainId;
        SubDomainCertHash = subDomainCertHash;
        ActiveRootSigAlg = activeRootSigAlg;
        ActiveRootPublicKey = activeRootPublicKey;
        KeyEpoch = keyEpoch;
        RevocationEpoch = revocationEpoch;
        AutoIntroPolicy = autoIntroPolicy;
        SeqEpoch = seqEpoch;
        ClockTicks = clockTicks;
        DirectoryEntries = directoryEntries.IsDefault ? [] : directoryEntries;
        RevokedMembershipIds = revokedMembershipIds.IsDefault ? [] : revokedMembershipIds;
    }

    public PrincipalId DomainId { get; }

    public PrincipalId ParentDomainId { get; }

    public ContentHash SubDomainCertHash { get; }

    public SigAlg ActiveRootSigAlg { get; }

    public ReadOnlyMemory<byte> ActiveRootPublicKey { get; }

    public uint KeyEpoch { get; }

    public ulong RevocationEpoch { get; }

    public AutoIntroPolicy AutoIntroPolicy { get; }

    public ulong SeqEpoch { get; }

    public ulong ClockTicks { get; }

    public ImmutableArray<DomainDirectoryEntry> DirectoryEntries { get; }

    public ImmutableArray<ContentHash> RevokedMembershipIds { get; }

    public bool IsRootDomain => ParentDomainId.IsZero;

    public ContentHash ComputeHash() => ContentHash.ComputeSha256(Encode());

    public byte[] Encode()
    {
        var buf = new List<byte>(256);
        buf.AddRange(Magic);
        buf.Add(0x01);
        IdentityWireCodec.WritePrincipalId(buf, DomainId);
        IdentityWireCodec.WritePrincipalId(buf, ParentDomainId);
        IdentityWireCodec.WriteHash(buf, SubDomainCertHash);
        buf.Add((byte)ActiveRootSigAlg);
        IdentityWireCodec.WriteBytesU16(buf, ActiveRootPublicKey.Span);
        IdentityWireCodec.WriteU32(buf, KeyEpoch);
        IdentityWireCodec.WriteU64(buf, RevocationEpoch);
        buf.Add((byte)AutoIntroPolicy);
        IdentityWireCodec.WriteU64(buf, SeqEpoch);
        IdentityWireCodec.WriteU64(buf, ClockTicks);
        IdentityWireCodec.WriteU16(buf, (ushort)DirectoryEntries.Length);
        for (var i = 0; i < DirectoryEntries.Length; i++)
        {
            DirectoryEntries[i].WriteTo(buf);
        }

        IdentityWireCodec.WriteU16(buf, (ushort)RevokedMembershipIds.Length);
        for (var i = 0; i < RevokedMembershipIds.Length; i++)
        {
            IdentityWireCodec.WriteHash(buf, RevokedMembershipIds[i]);
        }

        return [.. buf];
    }

    public static bool TryDecode(ReadOnlySpan<byte> src, [NotNullWhen(true)] out DomainManifest? manifest)
    {
        manifest = null;
        if (src.Length < 5 || !src[0..4].SequenceEqual(Magic) || src[4] != 0x01)
        {
            return false;
        }

        var cursor = 5;
        if (!IdentityWireCodec.TryReadPrincipalId(src, ref cursor, out var domainId) ||
            !IdentityWireCodec.TryReadPrincipalId(src, ref cursor, out var parentId) ||
            !IdentityWireCodec.TryReadHash(src, ref cursor, out var subCertHash) ||
            !IdentityWireCodec.TryReadU8(src, ref cursor, out var alg) ||
            !IdentityWireCodec.IsKnownSigAlg(alg) ||
            !IdentityWireCodec.TryReadBytesU16(src, ref cursor, out var rootPub) ||
            !IdentityWireCodec.TryReadU32(src, ref cursor, out var keyEpoch) ||
            !IdentityWireCodec.TryReadU64(src, ref cursor, out var revEpoch) ||
            !IdentityWireCodec.TryReadU8(src, ref cursor, out var introPolicy) ||
            !IdentityWireCodec.IsKnownAutoIntroPolicy(introPolicy) ||
            !IdentityWireCodec.TryReadU64(src, ref cursor, out var seqEpoch) ||
            !IdentityWireCodec.TryReadU64(src, ref cursor, out var clockTicks) ||
            !IdentityWireCodec.TryReadU16(src, ref cursor, out var dirCount))
        {
            return false;
        }

        var dirBuilder = ImmutableArray.CreateBuilder<DomainDirectoryEntry>(dirCount);
        for (var i = 0; i < dirCount; i++)
        {
            if (!DomainDirectoryEntry.TryReadFrom(src, ref cursor, out var entry))
            {
                return false;
            }

            dirBuilder.Add(entry);
        }

        if (!IdentityWireCodec.TryReadU16(src, ref cursor, out var revokedCount))
        {
            return false;
        }

        var revBuilder = ImmutableArray.CreateBuilder<ContentHash>(revokedCount);
        for (var i = 0; i < revokedCount; i++)
        {
            if (!IdentityWireCodec.TryReadHash(src, ref cursor, out var h))
            {
                return false;
            }

            revBuilder.Add(h);
        }

        if (cursor != src.Length)
        {
            return false;
        }

        manifest = new DomainManifest(
            domainId,
            parentId,
            subCertHash,
            (SigAlg)alg,
            rootPub,
            keyEpoch,
            revEpoch,
            (AutoIntroPolicy)introPolicy,
            seqEpoch,
            clockTicks,
            dirBuilder.MoveToImmutable(),
            revBuilder.MoveToImmutable());
        return true;
    }
}

/// <summary>
/// Tier 1 -> Tier 2 per-device delegation certificate bound to a FLIP NodeId, individually revocable.
/// </summary>
public sealed class DeviceDelegationCert
{
    private static ReadOnlySpan<byte> Magic => "HDEV"u8;
    private static ReadOnlySpan<byte> SignDomain => "hermjoll:device-cert:v1\0"u8;

    public DeviceDelegationCert(
        PrincipalId principalId,
        NodeId deviceNodeId,
        SigAlg deviceSigAlg,
        ReadOnlyMemory<byte> devicePublicKey,
        uint keyEpoch,
        ulong issuedTicks,
        ulong notAfterTicks,
        SigAlg issuerSigAlg,
        ReadOnlyMemory<byte> issuerPublicKey,
        ReadOnlyMemory<byte> signature)
    {
        PrincipalId = principalId;
        DeviceNodeId = deviceNodeId;
        DeviceSigAlg = deviceSigAlg;
        DevicePublicKey = devicePublicKey;
        KeyEpoch = keyEpoch;
        IssuedTicks = issuedTicks;
        NotAfterTicks = notAfterTicks;
        IssuerSigAlg = issuerSigAlg;
        IssuerPublicKey = issuerPublicKey;
        Signature = signature;
    }

    public PrincipalId PrincipalId { get; }

    public NodeId DeviceNodeId { get; }

    public SigAlg DeviceSigAlg { get; }

    public ReadOnlyMemory<byte> DevicePublicKey { get; }

    public uint KeyEpoch { get; }

    public ulong IssuedTicks { get; }

    public ulong NotAfterTicks { get; }

    public SigAlg IssuerSigAlg { get; }

    public ReadOnlyMemory<byte> IssuerPublicKey { get; }

    public ReadOnlyMemory<byte> Signature { get; }

    public static DeviceDelegationCert CreateSigned(
        PrincipalId principalId,
        NodeId deviceNodeId,
        SigAlg deviceSigAlg,
        ReadOnlySpan<byte> devicePublicKey,
        uint keyEpoch,
        ulong issuedTicks,
        ulong notAfterTicks,
        SigningKeyPair rootSigner)
    {
        ArgumentNullException.ThrowIfNull(rootSigner);
        var issuerPub = rootSigner.GetPublicKeyCopy();
        var body = EncodeUnsigned(principalId, deviceNodeId, deviceSigAlg, devicePublicKey, keyEpoch, issuedTicks, notAfterTicks, rootSigner.Algorithm, issuerPub);
        var digest = IdentityWireCodec.HashDomainSeparated(SignDomain, body);
        var sig = rootSigner.Sign(digest);
        return new DeviceDelegationCert(
            principalId,
            deviceNodeId,
            deviceSigAlg,
            devicePublicKey.ToArray(),
            keyEpoch,
            issuedTicks,
            notAfterTicks,
            rootSigner.Algorithm,
            issuerPub,
            sig);
    }

    public ContentHash ComputeHash() => ContentHash.ComputeSha256(Encode());

    public IdentityResult Verify(
        SigAlg expectedRootAlg,
        ReadOnlySpan<byte> expectedRootPubKey,
        ulong nowTicks,
        PrincipalId? expectedPrincipalId = null)
    {
        if (expectedPrincipalId is PrincipalId expected && PrincipalId != expected)
        {
            return IdentityResult.Fail(IdentityErrorCodes.InvalidCertChain);
        }

        if (NotAfterTicks == 0 || nowTicks > NotAfterTicks)
        {
            return IdentityResult.Fail(IdentityErrorCodes.InvalidCertChain);
        }

        if (IssuerSigAlg != expectedRootAlg || !IssuerPublicKey.Span.SequenceEqual(expectedRootPubKey))
        {
            return IdentityResult.Fail(IdentityErrorCodes.InvalidCertChain);
        }

        var body = EncodeUnsigned(PrincipalId, DeviceNodeId, DeviceSigAlg, DevicePublicKey.Span, KeyEpoch, IssuedTicks, NotAfterTicks, IssuerSigAlg, IssuerPublicKey.Span);
        var digest = IdentityWireCodec.HashDomainSeparated(SignDomain, body);
        return SigningKeyPair.Verify(IssuerSigAlg, IssuerPublicKey.Span, digest, Signature.Span)
            ? IdentityResult.Ok()
            : IdentityResult.Fail(IdentityErrorCodes.InvalidCertChain);
    }

    public byte[] Encode()
    {
        var buf = new List<byte>(256);
        WriteUnsigned(buf, PrincipalId, DeviceNodeId, DeviceSigAlg, DevicePublicKey.Span, KeyEpoch, IssuedTicks, NotAfterTicks, IssuerSigAlg, IssuerPublicKey.Span);
        IdentityWireCodec.WriteBytesU16(buf, Signature.Span);
        return [.. buf];
    }

    public static bool TryDecode(ReadOnlySpan<byte> src, [NotNullWhen(true)] out DeviceDelegationCert? cert)
    {
        cert = null;
        if (src.Length < 5 || !src[0..4].SequenceEqual(Magic) || src[4] != 0x01)
        {
            return false;
        }

        var cursor = 5;
        if (!IdentityWireCodec.TryReadPrincipalId(src, ref cursor, out var principalId) ||
            !IdentityWireCodec.TryReadNodeId(src, ref cursor, out var nodeId) ||
            !IdentityWireCodec.TryReadU8(src, ref cursor, out var devAlg) ||
            !IdentityWireCodec.IsKnownSigAlg(devAlg) ||
            !IdentityWireCodec.TryReadBytesU16(src, ref cursor, out var devPub) ||
            !IdentityWireCodec.TryReadU32(src, ref cursor, out var keyEpoch) ||
            !IdentityWireCodec.TryReadU64(src, ref cursor, out var issued) ||
            !IdentityWireCodec.TryReadU64(src, ref cursor, out var notAfter) ||
            !IdentityWireCodec.TryReadU8(src, ref cursor, out var issuerAlg) ||
            !IdentityWireCodec.IsKnownSigAlg(issuerAlg) ||
            !IdentityWireCodec.TryReadBytesU16(src, ref cursor, out var issuerPub) ||
            !IdentityWireCodec.TryReadBytesU16(src, ref cursor, out var sig) ||
            cursor != src.Length)
        {
            return false;
        }

        cert = new DeviceDelegationCert(principalId, nodeId, (SigAlg)devAlg, devPub, keyEpoch, issued, notAfter, (SigAlg)issuerAlg, issuerPub, sig);
        return true;
    }

    private static byte[] EncodeUnsigned(
        PrincipalId principalId,
        NodeId deviceNodeId,
        SigAlg deviceSigAlg,
        ReadOnlySpan<byte> devicePublicKey,
        uint keyEpoch,
        ulong issuedTicks,
        ulong notAfterTicks,
        SigAlg issuerSigAlg,
        ReadOnlySpan<byte> issuerPublicKey)
    {
        var buf = new List<byte>(256);
        WriteUnsigned(buf, principalId, deviceNodeId, deviceSigAlg, devicePublicKey, keyEpoch, issuedTicks, notAfterTicks, issuerSigAlg, issuerPublicKey);
        return [.. buf];
    }

    private static void WriteUnsigned(
        List<byte> buf,
        PrincipalId principalId,
        NodeId deviceNodeId,
        SigAlg deviceSigAlg,
        ReadOnlySpan<byte> devicePublicKey,
        uint keyEpoch,
        ulong issuedTicks,
        ulong notAfterTicks,
        SigAlg issuerSigAlg,
        ReadOnlySpan<byte> issuerPublicKey)
    {
        buf.AddRange(Magic);
        buf.Add(0x01);
        IdentityWireCodec.WritePrincipalId(buf, principalId);
        IdentityWireCodec.WriteNodeId(buf, deviceNodeId);
        buf.Add((byte)deviceSigAlg);
        IdentityWireCodec.WriteBytesU16(buf, devicePublicKey);
        IdentityWireCodec.WriteU32(buf, keyEpoch);
        IdentityWireCodec.WriteU64(buf, issuedTicks);
        IdentityWireCodec.WriteU64(buf, notAfterTicks);
        buf.Add((byte)issuerSigAlg);
        IdentityWireCodec.WriteBytesU16(buf, issuerPublicKey);
    }
}

/// <summary>
/// Tier 2 -> Tier 3 short-lived ephemeral SigningSubkey certificate signed by a DeviceSubkey.
/// </summary>
public sealed class SigningSubkeyCert
{
    private static ReadOnlySpan<byte> Magic => "HSUB"u8;
    private static ReadOnlySpan<byte> SignDomain => "hermjoll:signing-subkey:v1\0"u8;

    public SigningSubkeyCert(
        PrincipalId principalId,
        NodeId deviceNodeId,
        ContentHash deviceCertHash,
        SigAlg signingSigAlg,
        ReadOnlyMemory<byte> signingPublicKey,
        ulong issuedTicks,
        ulong notAfterTicks,
        SigAlg deviceSigAlg,
        ReadOnlyMemory<byte> devicePublicKey,
        ReadOnlyMemory<byte> signature)
    {
        PrincipalId = principalId;
        DeviceNodeId = deviceNodeId;
        DeviceCertHash = deviceCertHash;
        SigningSigAlg = signingSigAlg;
        SigningPublicKey = signingPublicKey;
        IssuedTicks = issuedTicks;
        NotAfterTicks = notAfterTicks;
        DeviceSigAlg = deviceSigAlg;
        DevicePublicKey = devicePublicKey;
        Signature = signature;
    }

    public PrincipalId PrincipalId { get; }

    public NodeId DeviceNodeId { get; }

    public ContentHash DeviceCertHash { get; }

    public SigAlg SigningSigAlg { get; }

    public ReadOnlyMemory<byte> SigningPublicKey { get; }

    public ulong IssuedTicks { get; }

    public ulong NotAfterTicks { get; }

    public SigAlg DeviceSigAlg { get; }

    public ReadOnlyMemory<byte> DevicePublicKey { get; }

    public ReadOnlyMemory<byte> Signature { get; }

    public static SigningSubkeyCert CreateSigned(
        DeviceDelegationCert parentDeviceCert,
        SigningKeyPair deviceSigner,
        SigAlg signingSigAlg,
        ReadOnlySpan<byte> signingPublicKey,
        ulong issuedTicks,
        ulong notAfterTicks)
    {
        ArgumentNullException.ThrowIfNull(parentDeviceCert);
        ArgumentNullException.ThrowIfNull(deviceSigner);

        var devCertHash = parentDeviceCert.ComputeHash();
        var devPub = deviceSigner.GetPublicKeyCopy();
        var boundedNotAfter = Math.Min(notAfterTicks, parentDeviceCert.NotAfterTicks);
        var body = EncodeUnsigned(parentDeviceCert.PrincipalId, parentDeviceCert.DeviceNodeId, devCertHash, signingSigAlg, signingPublicKey, issuedTicks, boundedNotAfter, deviceSigner.Algorithm, devPub);
        var digest = IdentityWireCodec.HashDomainSeparated(SignDomain, body);
        var sig = deviceSigner.Sign(digest);
        return new SigningSubkeyCert(
            parentDeviceCert.PrincipalId,
            parentDeviceCert.DeviceNodeId,
            devCertHash,
            signingSigAlg,
            signingPublicKey.ToArray(),
            issuedTicks,
            boundedNotAfter,
            deviceSigner.Algorithm,
            devPub,
            sig);
    }

    public IdentityResult Verify(DeviceDelegationCert parentDeviceCert, ulong nowTicks)
    {
        ArgumentNullException.ThrowIfNull(parentDeviceCert);

        if (NotAfterTicks == 0 || nowTicks > NotAfterTicks || NotAfterTicks > parentDeviceCert.NotAfterTicks)
        {
            return IdentityResult.Fail(IdentityErrorCodes.InvalidCertChain);
        }

        if (PrincipalId != parentDeviceCert.PrincipalId ||
            DeviceNodeId != parentDeviceCert.DeviceNodeId ||
            DeviceCertHash != parentDeviceCert.ComputeHash() ||
            DeviceSigAlg != parentDeviceCert.DeviceSigAlg ||
            !DevicePublicKey.Span.SequenceEqual(parentDeviceCert.DevicePublicKey.Span))
        {
            return IdentityResult.Fail(IdentityErrorCodes.InvalidCertChain);
        }

        var body = EncodeUnsigned(PrincipalId, DeviceNodeId, DeviceCertHash, SigningSigAlg, SigningPublicKey.Span, IssuedTicks, NotAfterTicks, DeviceSigAlg, DevicePublicKey.Span);
        var digest = IdentityWireCodec.HashDomainSeparated(SignDomain, body);
        return SigningKeyPair.Verify(DeviceSigAlg, DevicePublicKey.Span, digest, Signature.Span)
            ? IdentityResult.Ok()
            : IdentityResult.Fail(IdentityErrorCodes.InvalidCertChain);
    }

    /// <summary>
    /// O(1) verification of the fixed 3-tier key hierarchy: Root -> DeviceDelegationCert -> SigningSubkeyCert.
    /// </summary>
    public static IdentityResult VerifyThreeTierChain(
        SigAlg activeRootSigAlg,
        ReadOnlySpan<byte> activeRootPubKey,
        DeviceDelegationCert deviceCert,
        SigningSubkeyCert signingCert,
        bool isDeviceRevoked,
        ulong nowTicks,
        PrincipalId? expectedPrincipalId = null)
    {
        ArgumentNullException.ThrowIfNull(deviceCert);
        ArgumentNullException.ThrowIfNull(signingCert);

        if (isDeviceRevoked)
        {
            return IdentityResult.Fail(IdentityErrorCodes.DeviceRevoked);
        }

        var tier2 = deviceCert.Verify(activeRootSigAlg, activeRootPubKey, nowTicks, expectedPrincipalId);
        if (!tier2.Succeeded)
        {
            return tier2;
        }

        return signingCert.Verify(deviceCert, nowTicks);
    }

    public byte[] Encode()
    {
        var buf = new List<byte>(256);
        WriteUnsigned(buf, PrincipalId, DeviceNodeId, DeviceCertHash, SigningSigAlg, SigningPublicKey.Span, IssuedTicks, NotAfterTicks, DeviceSigAlg, DevicePublicKey.Span);
        IdentityWireCodec.WriteBytesU16(buf, Signature.Span);
        return [.. buf];
    }

    public static bool TryDecode(ReadOnlySpan<byte> src, [NotNullWhen(true)] out SigningSubkeyCert? cert)
    {
        cert = null;
        if (src.Length < 5 || !src[0..4].SequenceEqual(Magic) || src[4] != 0x01)
        {
            return false;
        }

        var cursor = 5;
        if (!IdentityWireCodec.TryReadPrincipalId(src, ref cursor, out var principalId) ||
            !IdentityWireCodec.TryReadNodeId(src, ref cursor, out var nodeId) ||
            !IdentityWireCodec.TryReadHash(src, ref cursor, out var devCertHash) ||
            !IdentityWireCodec.TryReadU8(src, ref cursor, out var signAlg) ||
            !IdentityWireCodec.IsKnownSigAlg(signAlg) ||
            !IdentityWireCodec.TryReadBytesU16(src, ref cursor, out var signPub) ||
            !IdentityWireCodec.TryReadU64(src, ref cursor, out var issued) ||
            !IdentityWireCodec.TryReadU64(src, ref cursor, out var notAfter) ||
            !IdentityWireCodec.TryReadU8(src, ref cursor, out var devAlg) ||
            !IdentityWireCodec.IsKnownSigAlg(devAlg) ||
            !IdentityWireCodec.TryReadBytesU16(src, ref cursor, out var devPub) ||
            !IdentityWireCodec.TryReadBytesU16(src, ref cursor, out var sig) ||
            cursor != src.Length)
        {
            return false;
        }

        cert = new SigningSubkeyCert(principalId, nodeId, devCertHash, (SigAlg)signAlg, signPub, issued, notAfter, (SigAlg)devAlg, devPub, sig);
        return true;
    }

    private static byte[] EncodeUnsigned(
        PrincipalId principalId,
        NodeId deviceNodeId,
        ContentHash deviceCertHash,
        SigAlg signingSigAlg,
        ReadOnlySpan<byte> signingPublicKey,
        ulong issuedTicks,
        ulong notAfterTicks,
        SigAlg deviceSigAlg,
        ReadOnlySpan<byte> devicePublicKey)
    {
        var buf = new List<byte>(256);
        WriteUnsigned(buf, principalId, deviceNodeId, deviceCertHash, signingSigAlg, signingPublicKey, issuedTicks, notAfterTicks, deviceSigAlg, devicePublicKey);
        return [.. buf];
    }

    private static void WriteUnsigned(
        List<byte> buf,
        PrincipalId principalId,
        NodeId deviceNodeId,
        ContentHash deviceCertHash,
        SigAlg signingSigAlg,
        ReadOnlySpan<byte> signingPublicKey,
        ulong issuedTicks,
        ulong notAfterTicks,
        SigAlg deviceSigAlg,
        ReadOnlySpan<byte> devicePublicKey)
    {
        buf.AddRange(Magic);
        buf.Add(0x01);
        IdentityWireCodec.WritePrincipalId(buf, principalId);
        IdentityWireCodec.WriteNodeId(buf, deviceNodeId);
        IdentityWireCodec.WriteHash(buf, deviceCertHash);
        buf.Add((byte)signingSigAlg);
        IdentityWireCodec.WriteBytesU16(buf, signingPublicKey);
        IdentityWireCodec.WriteU64(buf, issuedTicks);
        IdentityWireCodec.WriteU64(buf, notAfterTicks);
        buf.Add((byte)deviceSigAlg);
        IdentityWireCodec.WriteBytesU16(buf, devicePublicKey);
    }
}

/// <summary>
/// PQ-signed multi-Domain association certificate issued by a Domain to an internal or external Persona.
/// </summary>
public sealed class MembershipCert
{
    private static ReadOnlySpan<byte> Magic => "HMEM"u8;
    private static ReadOnlySpan<byte> SignDomain => "hermjoll:membership:v1\0"u8;

    public MembershipCert(
        PrincipalId domainId,
        PrincipalId personaId,
        ImmutableArray<string> roleTags,
        ushort permissionsTemplate,
        ulong issuedTicks,
        ulong notAfterTicks,
        ulong domainRevocationEpoch,
        SigAlg sigAlg,
        ReadOnlyMemory<byte> domainPublicKey,
        ReadOnlyMemory<byte> signature)
    {
        DomainId = domainId;
        PersonaId = personaId;
        RoleTags = roleTags.IsDefault ? [] : roleTags;
        PermissionsTemplate = permissionsTemplate;
        IssuedTicks = issuedTicks;
        NotAfterTicks = notAfterTicks;
        DomainRevocationEpoch = domainRevocationEpoch;
        SigAlg = sigAlg;
        DomainPublicKey = domainPublicKey;
        Signature = signature;
    }

    public PrincipalId DomainId { get; }

    public PrincipalId PersonaId { get; }

    public ImmutableArray<string> RoleTags { get; }

    public ushort PermissionsTemplate { get; }

    public ulong IssuedTicks { get; }

    public ulong NotAfterTicks { get; }

    public ulong DomainRevocationEpoch { get; }

    public SigAlg SigAlg { get; }

    public ReadOnlyMemory<byte> DomainPublicKey { get; }

    public ReadOnlyMemory<byte> Signature { get; }

    public static MembershipCert CreateSigned(
        PrincipalId domainId,
        PrincipalId personaId,
        ImmutableArray<string> roleTags,
        ushort permissionsTemplate,
        ulong issuedTicks,
        ulong notAfterTicks,
        ulong domainRevocationEpoch,
        SigningKeyPair domainSigner)
    {
        ArgumentNullException.ThrowIfNull(domainSigner);
        var tags = roleTags.IsDefault ? [] : roleTags;
        var pub = domainSigner.GetPublicKeyCopy();
        var body = EncodeUnsigned(domainId, personaId, tags, permissionsTemplate, issuedTicks, notAfterTicks, domainRevocationEpoch, domainSigner.Algorithm, pub);
        var digest = IdentityWireCodec.HashDomainSeparated(SignDomain, body);
        var sig = domainSigner.Sign(digest);
        return new MembershipCert(domainId, personaId, tags, permissionsTemplate, issuedTicks, notAfterTicks, domainRevocationEpoch, domainSigner.Algorithm, pub, sig);
    }

    public ContentHash ComputeHash() => ContentHash.ComputeSha256(Encode());

    public bool Verify(
        SigAlg expectedDomainAlg,
        ReadOnlySpan<byte> expectedDomainPubKey,
        ulong currentDomainRevocationEpoch,
        IReadOnlySet<ContentHash>? revokedMembershipHashes,
        ulong nowTicks)
    {
        if (NotAfterTicks > 0 && nowTicks > NotAfterTicks)
        {
            return false;
        }

        if (DomainRevocationEpoch < currentDomainRevocationEpoch)
        {
            return false;
        }

        if (revokedMembershipHashes is not null && revokedMembershipHashes.Contains(ComputeHash()))
        {
            return false;
        }

        if (SigAlg != expectedDomainAlg || !DomainPublicKey.Span.SequenceEqual(expectedDomainPubKey))
        {
            return false;
        }

        var body = EncodeUnsigned(DomainId, PersonaId, RoleTags, PermissionsTemplate, IssuedTicks, NotAfterTicks, DomainRevocationEpoch, SigAlg, DomainPublicKey.Span);
        var digest = IdentityWireCodec.HashDomainSeparated(SignDomain, body);
        return SigningKeyPair.Verify(SigAlg, DomainPublicKey.Span, digest, Signature.Span);
    }

    public byte[] Encode()
    {
        var buf = new List<byte>(256);
        WriteUnsigned(buf, DomainId, PersonaId, RoleTags, PermissionsTemplate, IssuedTicks, NotAfterTicks, DomainRevocationEpoch, SigAlg, DomainPublicKey.Span);
        IdentityWireCodec.WriteBytesU16(buf, Signature.Span);
        return [.. buf];
    }

    public static bool TryDecode(ReadOnlySpan<byte> src, [NotNullWhen(true)] out MembershipCert? cert)
    {
        cert = null;
        if (src.Length < 5 || !src[0..4].SequenceEqual(Magic) || src[4] != 0x01)
        {
            return false;
        }

        var cursor = 5;
        if (!IdentityWireCodec.TryReadPrincipalId(src, ref cursor, out var domainId) ||
            !IdentityWireCodec.TryReadPrincipalId(src, ref cursor, out var personaId) ||
            !IdentityWireCodec.TryReadU16(src, ref cursor, out var tagCount))
        {
            return false;
        }

        var tagsBuilder = ImmutableArray.CreateBuilder<string>(tagCount);
        for (var i = 0; i < tagCount; i++)
        {
            if (!IdentityWireCodec.TryReadStringU16(src, ref cursor, 64, out var tag))
            {
                return false;
            }

            tagsBuilder.Add(tag);
        }

        if (!IdentityWireCodec.TryReadU16(src, ref cursor, out var perms) ||
            !IdentityWireCodec.TryReadU64(src, ref cursor, out var issued) ||
            !IdentityWireCodec.TryReadU64(src, ref cursor, out var notAfter) ||
            !IdentityWireCodec.TryReadU64(src, ref cursor, out var revEpoch) ||
            !IdentityWireCodec.TryReadU8(src, ref cursor, out var alg) ||
            !IdentityWireCodec.IsKnownSigAlg(alg) ||
            !IdentityWireCodec.TryReadBytesU16(src, ref cursor, out var pub) ||
            !IdentityWireCodec.TryReadBytesU16(src, ref cursor, out var sig) ||
            cursor != src.Length)
        {
            return false;
        }

        cert = new MembershipCert(domainId, personaId, tagsBuilder.MoveToImmutable(), perms, issued, notAfter, revEpoch, (SigAlg)alg, pub, sig);
        return true;
    }

    private static byte[] EncodeUnsigned(
        PrincipalId domainId,
        PrincipalId personaId,
        ImmutableArray<string> roleTags,
        ushort permissionsTemplate,
        ulong issuedTicks,
        ulong notAfterTicks,
        ulong domainRevocationEpoch,
        SigAlg sigAlg,
        ReadOnlySpan<byte> domainPublicKey)
    {
        var buf = new List<byte>(256);
        WriteUnsigned(buf, domainId, personaId, roleTags, permissionsTemplate, issuedTicks, notAfterTicks, domainRevocationEpoch, sigAlg, domainPublicKey);
        return [.. buf];
    }

    private static void WriteUnsigned(
        List<byte> buf,
        PrincipalId domainId,
        PrincipalId personaId,
        ImmutableArray<string> roleTags,
        ushort permissionsTemplate,
        ulong issuedTicks,
        ulong notAfterTicks,
        ulong domainRevocationEpoch,
        SigAlg sigAlg,
        ReadOnlySpan<byte> domainPublicKey)
    {
        buf.AddRange(Magic);
        buf.Add(0x01);
        IdentityWireCodec.WritePrincipalId(buf, domainId);
        IdentityWireCodec.WritePrincipalId(buf, personaId);
        IdentityWireCodec.WriteU16(buf, (ushort)roleTags.Length);
        for (var i = 0; i < roleTags.Length; i++)
        {
            IdentityWireCodec.WriteStringU16(buf, roleTags[i], 64);
        }

        IdentityWireCodec.WriteU16(buf, permissionsTemplate);
        IdentityWireCodec.WriteU64(buf, issuedTicks);
        IdentityWireCodec.WriteU64(buf, notAfterTicks);
        IdentityWireCodec.WriteU64(buf, domainRevocationEpoch);
        buf.Add((byte)sigAlg);
        IdentityWireCodec.WriteBytesU16(buf, domainPublicKey);
    }
}

/// <summary>
/// Content-addressed authoritative state of a single-owner Persona anchored in its SignedRoot.
/// </summary>
public sealed class PersonaManifest
{
    private static ReadOnlySpan<byte> Magic => "HPRS"u8;

    public PersonaManifest(
        PrincipalId personaId,
        PrincipalId ownerDomainId,
        SigAlg activeRootSigAlg,
        ReadOnlyMemory<byte> activeRootPublicKey,
        uint keyEpoch,
        ulong revocationEpoch,
        ImmutableArray<ContentHash> deviceCertHashes,
        ImmutableArray<ContentHash> membershipCertHashes,
        ContactPolicy contactPolicy,
        ulong seqEpoch,
        ulong clockTicks,
        ContentHash previousRootHash,
        ContentHash ownershipTransferCertHash)
    {
        if (ownerDomainId.IsZero)
        {
            throw new ArgumentException("A Persona MUST have exactly one non-zero owning Domain.", nameof(ownerDomainId));
        }

        PersonaId = personaId;
        OwnerDomainId = ownerDomainId;
        ActiveRootSigAlg = activeRootSigAlg;
        ActiveRootPublicKey = activeRootPublicKey;
        KeyEpoch = keyEpoch;
        RevocationEpoch = revocationEpoch;
        DeviceCertHashes = deviceCertHashes.IsDefault ? [] : deviceCertHashes;
        MembershipCertHashes = membershipCertHashes.IsDefault ? [] : membershipCertHashes;
        ContactPolicy = contactPolicy;
        SeqEpoch = seqEpoch;
        ClockTicks = clockTicks;
        PreviousRootHash = previousRootHash;
        OwnershipTransferCertHash = ownershipTransferCertHash;
    }

    public PrincipalId PersonaId { get; }

    public PrincipalId OwnerDomainId { get; }

    public SigAlg ActiveRootSigAlg { get; }

    public ReadOnlyMemory<byte> ActiveRootPublicKey { get; }

    public uint KeyEpoch { get; }

    public ulong RevocationEpoch { get; }

    public ImmutableArray<ContentHash> DeviceCertHashes { get; }

    public ImmutableArray<ContentHash> MembershipCertHashes { get; }

    public ContactPolicy ContactPolicy { get; }

    public ulong SeqEpoch { get; }

    public ulong ClockTicks { get; }

    public ContentHash PreviousRootHash { get; }

    public ContentHash OwnershipTransferCertHash { get; }

    public ContentHash ComputeHash() => ContentHash.ComputeSha256(Encode());

    public byte[] Encode()
    {
        var buf = new List<byte>(256);
        buf.AddRange(Magic);
        buf.Add(0x01);
        IdentityWireCodec.WritePrincipalId(buf, PersonaId);
        IdentityWireCodec.WritePrincipalId(buf, OwnerDomainId);
        buf.Add((byte)ActiveRootSigAlg);
        IdentityWireCodec.WriteBytesU16(buf, ActiveRootPublicKey.Span);
        IdentityWireCodec.WriteU32(buf, KeyEpoch);
        IdentityWireCodec.WriteU64(buf, RevocationEpoch);
        IdentityWireCodec.WriteU16(buf, (ushort)DeviceCertHashes.Length);
        for (var i = 0; i < DeviceCertHashes.Length; i++)
        {
            IdentityWireCodec.WriteHash(buf, DeviceCertHashes[i]);
        }

        IdentityWireCodec.WriteU16(buf, (ushort)MembershipCertHashes.Length);
        for (var i = 0; i < MembershipCertHashes.Length; i++)
        {
            IdentityWireCodec.WriteHash(buf, MembershipCertHashes[i]);
        }

        buf.Add((byte)ContactPolicy);
        IdentityWireCodec.WriteU64(buf, SeqEpoch);
        IdentityWireCodec.WriteU64(buf, ClockTicks);
        IdentityWireCodec.WriteHash(buf, PreviousRootHash);
        IdentityWireCodec.WriteHash(buf, OwnershipTransferCertHash);
        return [.. buf];
    }

    public static bool TryDecode(ReadOnlySpan<byte> src, [NotNullWhen(true)] out PersonaManifest? manifest)
    {
        manifest = null;
        if (src.Length < 5 || !src[0..4].SequenceEqual(Magic) || src[4] != 0x01)
        {
            return false;
        }

        var cursor = 5;
        if (!IdentityWireCodec.TryReadPrincipalId(src, ref cursor, out var personaId) ||
            !IdentityWireCodec.TryReadPrincipalId(src, ref cursor, out var ownerDomainId) ||
            ownerDomainId.IsZero ||
            !IdentityWireCodec.TryReadU8(src, ref cursor, out var alg) ||
            !IdentityWireCodec.IsKnownSigAlg(alg) ||
            !IdentityWireCodec.TryReadBytesU16(src, ref cursor, out var rootPub) ||
            !IdentityWireCodec.TryReadU32(src, ref cursor, out var keyEpoch) ||
            !IdentityWireCodec.TryReadU64(src, ref cursor, out var revEpoch) ||
            !IdentityWireCodec.TryReadU16(src, ref cursor, out var devCount))
        {
            return false;
        }

        var devBuilder = ImmutableArray.CreateBuilder<ContentHash>(devCount);
        for (var i = 0; i < devCount; i++)
        {
            if (!IdentityWireCodec.TryReadHash(src, ref cursor, out var h))
            {
                return false;
            }

            devBuilder.Add(h);
        }

        if (!IdentityWireCodec.TryReadU16(src, ref cursor, out var memCount))
        {
            return false;
        }

        var memBuilder = ImmutableArray.CreateBuilder<ContentHash>(memCount);
        for (var i = 0; i < memCount; i++)
        {
            if (!IdentityWireCodec.TryReadHash(src, ref cursor, out var h))
            {
                return false;
            }

            memBuilder.Add(h);
        }

        if (!IdentityWireCodec.TryReadU8(src, ref cursor, out var policy) ||
            !IdentityWireCodec.IsKnownContactPolicy(policy) ||
            !IdentityWireCodec.TryReadU64(src, ref cursor, out var seqEpoch) ||
            !IdentityWireCodec.TryReadU64(src, ref cursor, out var clockTicks) ||
            !IdentityWireCodec.TryReadHash(src, ref cursor, out var prevHash) ||
            !IdentityWireCodec.TryReadHash(src, ref cursor, out var transferHash) ||
            cursor != src.Length)
        {
            return false;
        }

        manifest = new PersonaManifest(
            personaId,
            ownerDomainId,
            (SigAlg)alg,
            rootPub,
            keyEpoch,
            revEpoch,
            devBuilder.MoveToImmutable(),
            memBuilder.MoveToImmutable(),
            (ContactPolicy)policy,
            seqEpoch,
            clockTicks,
            prevHash,
            transferHash);
        return true;
    }
}

/// <summary>
/// Part 1 of a two-party Persona ownership transfer, signed by OldDomain.
/// </summary>
public sealed class TransferOffer
{
    private static ReadOnlySpan<byte> SignDomain => "hermjoll:transfer-offer:v1\0"u8;

    public TransferOffer(
        PrincipalId personaId,
        PrincipalId fromDomainId,
        PrincipalId toDomainId,
        ulong fromSeq,
        ulong notAfterTicks,
        SigAlg oldDomainSigAlg,
        ReadOnlyMemory<byte> oldDomainPublicKey,
        ReadOnlyMemory<byte> oldDomainSignature)
    {
        PersonaId = personaId;
        FromDomainId = fromDomainId;
        ToDomainId = toDomainId;
        FromSeq = fromSeq;
        NotAfterTicks = notAfterTicks;
        OldDomainSigAlg = oldDomainSigAlg;
        OldDomainPublicKey = oldDomainPublicKey;
        OldDomainSignature = oldDomainSignature;
    }

    public PrincipalId PersonaId { get; }

    public PrincipalId FromDomainId { get; }

    public PrincipalId ToDomainId { get; }

    public ulong FromSeq { get; }

    public ulong NotAfterTicks { get; }

    public SigAlg OldDomainSigAlg { get; }

    public ReadOnlyMemory<byte> OldDomainPublicKey { get; }

    public ReadOnlyMemory<byte> OldDomainSignature { get; }

    public static TransferOffer CreateSigned(
        PrincipalId personaId,
        PrincipalId fromDomainId,
        PrincipalId toDomainId,
        ulong fromSeq,
        ulong notAfterTicks,
        SigningKeyPair oldDomainSigner)
    {
        ArgumentNullException.ThrowIfNull(oldDomainSigner);
        var pub = oldDomainSigner.GetPublicKeyCopy();
        var body = EncodeUnsigned(personaId, fromDomainId, toDomainId, fromSeq, notAfterTicks, oldDomainSigner.Algorithm, pub);
        var digest = IdentityWireCodec.HashDomainSeparated(SignDomain, body);
        var sig = oldDomainSigner.Sign(digest);
        return new TransferOffer(personaId, fromDomainId, toDomainId, fromSeq, notAfterTicks, oldDomainSigner.Algorithm, pub, sig);
    }

    public ContentHash ComputeHash() => ContentHash.ComputeSha256(Encode());

    public bool Verify(SigAlg expectedOldDomainAlg, ReadOnlySpan<byte> expectedOldDomainPubKey, ulong nowTicks)
    {
        if (PersonaId.IsZero || FromDomainId.IsZero || ToDomainId.IsZero || FromDomainId == ToDomainId)
        {
            return false;
        }

        if (NotAfterTicks == 0 || nowTicks > NotAfterTicks)
        {
            return false;
        }

        if (OldDomainSigAlg != expectedOldDomainAlg || !OldDomainPublicKey.Span.SequenceEqual(expectedOldDomainPubKey))
        {
            return false;
        }

        var body = EncodeUnsigned(PersonaId, FromDomainId, ToDomainId, FromSeq, NotAfterTicks, OldDomainSigAlg, OldDomainPublicKey.Span);
        var digest = IdentityWireCodec.HashDomainSeparated(SignDomain, body);
        return SigningKeyPair.Verify(OldDomainSigAlg, OldDomainPublicKey.Span, digest, OldDomainSignature.Span);
    }

    public byte[] Encode()
    {
        var buf = new List<byte>(256);
        WriteTo(buf);
        return [.. buf];
    }

    internal void WriteTo(List<byte> buf)
    {
        WriteUnsigned(buf, PersonaId, FromDomainId, ToDomainId, FromSeq, NotAfterTicks, OldDomainSigAlg, OldDomainPublicKey.Span);
        IdentityWireCodec.WriteBytesU16(buf, OldDomainSignature.Span);
    }

    internal static bool TryReadFrom(ReadOnlySpan<byte> src, ref int cursor, [NotNullWhen(true)] out TransferOffer? offer)
    {
        offer = null;
        if (!IdentityWireCodec.TryReadPrincipalId(src, ref cursor, out var personaId) ||
            !IdentityWireCodec.TryReadPrincipalId(src, ref cursor, out var fromId) ||
            !IdentityWireCodec.TryReadPrincipalId(src, ref cursor, out var toId) ||
            !IdentityWireCodec.TryReadU64(src, ref cursor, out var fromSeq) ||
            !IdentityWireCodec.TryReadU64(src, ref cursor, out var notAfter) ||
            !IdentityWireCodec.TryReadU8(src, ref cursor, out var alg) ||
            !IdentityWireCodec.IsKnownSigAlg(alg) ||
            !IdentityWireCodec.TryReadBytesU16(src, ref cursor, out var pub) ||
            !IdentityWireCodec.TryReadBytesU16(src, ref cursor, out var sig))
        {
            return false;
        }

        offer = new TransferOffer(personaId, fromId, toId, fromSeq, notAfter, (SigAlg)alg, pub, sig);
        return true;
    }

    private static byte[] EncodeUnsigned(
        PrincipalId personaId,
        PrincipalId fromDomainId,
        PrincipalId toDomainId,
        ulong fromSeq,
        ulong notAfterTicks,
        SigAlg alg,
        ReadOnlySpan<byte> pub)
    {
        var buf = new List<byte>(256);
        WriteUnsigned(buf, personaId, fromDomainId, toDomainId, fromSeq, notAfterTicks, alg, pub);
        return [.. buf];
    }

    private static void WriteUnsigned(
        List<byte> buf,
        PrincipalId personaId,
        PrincipalId fromDomainId,
        PrincipalId toDomainId,
        ulong fromSeq,
        ulong notAfterTicks,
        SigAlg alg,
        ReadOnlySpan<byte> pub)
    {
        IdentityWireCodec.WritePrincipalId(buf, personaId);
        IdentityWireCodec.WritePrincipalId(buf, fromDomainId);
        IdentityWireCodec.WritePrincipalId(buf, toDomainId);
        IdentityWireCodec.WriteU64(buf, fromSeq);
        IdentityWireCodec.WriteU64(buf, notAfterTicks);
        buf.Add((byte)alg);
        IdentityWireCodec.WriteBytesU16(buf, pub);
    }
}

/// <summary>
/// Part 2 of a two-party Persona ownership transfer, countersigned by NewDomain.
/// </summary>
public sealed class TransferAccept
{
    private static ReadOnlySpan<byte> SignDomain => "hermjoll:transfer-accept:v1\0"u8;

    public TransferAccept(
        ContentHash offerHash,
        bool hasRotatedRootKey,
        SigAlg newRootSigAlg,
        ReadOnlyMemory<byte> newRootPublicKey,
        SigAlg newDomainSigAlg,
        ReadOnlyMemory<byte> newDomainPublicKey,
        ReadOnlyMemory<byte> newDomainSignature)
    {
        OfferHash = offerHash;
        HasRotatedRootKey = hasRotatedRootKey;
        NewRootSigAlg = newRootSigAlg;
        NewRootPublicKey = newRootPublicKey;
        NewDomainSigAlg = newDomainSigAlg;
        NewDomainPublicKey = newDomainPublicKey;
        NewDomainSignature = newDomainSignature;
    }

    public ContentHash OfferHash { get; }

    public bool HasRotatedRootKey { get; }

    public SigAlg NewRootSigAlg { get; }

    public ReadOnlyMemory<byte> NewRootPublicKey { get; }

    public SigAlg NewDomainSigAlg { get; }

    public ReadOnlyMemory<byte> NewDomainPublicKey { get; }

    public ReadOnlyMemory<byte> NewDomainSignature { get; }

    public static TransferAccept CreateSigned(
        TransferOffer offer,
        SigningKeyPair newDomainSigner,
        SigAlg newRootSigAlg = SigAlg.None,
        ReadOnlySpan<byte> newRootPublicKey = default)
    {
        ArgumentNullException.ThrowIfNull(offer);
        ArgumentNullException.ThrowIfNull(newDomainSigner);

        var offerHash = offer.ComputeHash();
        var hasRotated = !newRootPublicKey.IsEmpty;
        var effectiveRootAlg = hasRotated ? newRootSigAlg : SigAlg.None;
        var domPub = newDomainSigner.GetPublicKeyCopy();
        var body = EncodeUnsigned(offerHash, hasRotated, effectiveRootAlg, newRootPublicKey, newDomainSigner.Algorithm, domPub);
        var digest = IdentityWireCodec.HashDomainSeparated(SignDomain, body);
        var sig = newDomainSigner.Sign(digest);
        return new TransferAccept(
            offerHash,
            hasRotated,
            effectiveRootAlg,
            hasRotated ? newRootPublicKey.ToArray() : ReadOnlyMemory<byte>.Empty,
            newDomainSigner.Algorithm,
            domPub,
            sig);
    }

    public bool Verify(ContentHash expectedOfferHash, SigAlg expectedNewDomainAlg, ReadOnlySpan<byte> expectedNewDomainPubKey)
    {
        if (OfferHash != expectedOfferHash)
        {
            return false;
        }

        if (HasRotatedRootKey)
        {
            if (NewRootSigAlg == SigAlg.None || NewRootPublicKey.IsEmpty)
            {
                return false;
            }
        }
        else if (NewRootSigAlg != SigAlg.None || !NewRootPublicKey.IsEmpty)
        {
            return false;
        }

        if (NewDomainSigAlg != expectedNewDomainAlg || !NewDomainPublicKey.Span.SequenceEqual(expectedNewDomainPubKey))
        {
            return false;
        }

        var body = EncodeUnsigned(OfferHash, HasRotatedRootKey, NewRootSigAlg, NewRootPublicKey.Span, NewDomainSigAlg, NewDomainPublicKey.Span);
        var digest = IdentityWireCodec.HashDomainSeparated(SignDomain, body);
        return SigningKeyPair.Verify(NewDomainSigAlg, NewDomainPublicKey.Span, digest, NewDomainSignature.Span);
    }

    internal void WriteTo(List<byte> buf)
    {
        WriteUnsigned(buf, OfferHash, HasRotatedRootKey, NewRootSigAlg, NewRootPublicKey.Span, NewDomainSigAlg, NewDomainPublicKey.Span);
        IdentityWireCodec.WriteBytesU16(buf, NewDomainSignature.Span);
    }

    internal static bool TryReadFrom(ReadOnlySpan<byte> src, ref int cursor, [NotNullWhen(true)] out TransferAccept? accept)
    {
        accept = null;
        if (!IdentityWireCodec.TryReadHash(src, ref cursor, out var offerHash) ||
            !IdentityWireCodec.TryReadBool(src, ref cursor, out var hasRotated) ||
            !IdentityWireCodec.TryReadU8(src, ref cursor, out var rootAlg) ||
            !IdentityWireCodec.IsKnownSigAlgOrNone(rootAlg) ||
            !IdentityWireCodec.TryReadBytesU16(src, ref cursor, out var rootPub) ||
            !IdentityWireCodec.TryReadU8(src, ref cursor, out var domAlg) ||
            !IdentityWireCodec.IsKnownSigAlg(domAlg) ||
            !IdentityWireCodec.TryReadBytesU16(src, ref cursor, out var domPub) ||
            !IdentityWireCodec.TryReadBytesU16(src, ref cursor, out var sig))
        {
            return false;
        }

        accept = new TransferAccept(offerHash, hasRotated, (SigAlg)rootAlg, rootPub, (SigAlg)domAlg, domPub, sig);
        return true;
    }

    private static byte[] EncodeUnsigned(
        ContentHash offerHash,
        bool hasRotated,
        SigAlg newRootAlg,
        ReadOnlySpan<byte> newRootPub,
        SigAlg newDomainAlg,
        ReadOnlySpan<byte> newDomainPub)
    {
        var buf = new List<byte>(256);
        WriteUnsigned(buf, offerHash, hasRotated, newRootAlg, newRootPub, newDomainAlg, newDomainPub);
        return [.. buf];
    }

    private static void WriteUnsigned(
        List<byte> buf,
        ContentHash offerHash,
        bool hasRotated,
        SigAlg newRootAlg,
        ReadOnlySpan<byte> newRootPub,
        SigAlg newDomainAlg,
        ReadOnlySpan<byte> newDomainPub)
    {
        IdentityWireCodec.WriteHash(buf, offerHash);
        buf.Add(hasRotated ? (byte)1 : (byte)0);
        buf.Add((byte)newRootAlg);
        IdentityWireCodec.WriteBytesU16(buf, newRootPub);
        buf.Add((byte)newDomainAlg);
        IdentityWireCodec.WriteBytesU16(buf, newDomainPub);
    }
}

/// <summary>
/// Two-party cryptographic Persona ownership transfer certificate requiring BOTH OldDomain release
/// and NewDomain acceptance signatures (SPEC-HERMJOLLOS-IDENTITY Section 1.3).
/// </summary>
public sealed class OwnershipTransferCert
{
    private static ReadOnlySpan<byte> Magic => "HXFR"u8;

    public OwnershipTransferCert(TransferOffer? offer, TransferAccept? accept)
    {
        Offer = offer;
        Accept = accept;
    }

    public TransferOffer? Offer { get; }

    public TransferAccept? Accept { get; }

    public ContentHash ComputeHash() => ContentHash.ComputeSha256(Encode());

    public IdentityResult Verify(
        PrincipalId expectedCurrentOwner,
        ulong expectedCurrentSeq,
        SigAlg oldDomainAlg,
        ReadOnlySpan<byte> oldDomainPubKey,
        SigAlg newDomainAlg,
        ReadOnlySpan<byte> newDomainPubKey,
        ulong nowTicks)
    {
        if (Offer is null || Accept is null)
        {
            return IdentityResult.Fail(IdentityErrorCodes.InvalidTransfer);
        }

        if (Offer.FromDomainId != expectedCurrentOwner || Offer.FromSeq != expectedCurrentSeq)
        {
            return IdentityResult.Fail(IdentityErrorCodes.InvalidTransfer);
        }

        if (!Offer.Verify(oldDomainAlg, oldDomainPubKey, nowTicks))
        {
            return IdentityResult.Fail(IdentityErrorCodes.InvalidTransfer);
        }

        if (!Accept.Verify(Offer.ComputeHash(), newDomainAlg, newDomainPubKey))
        {
            return IdentityResult.Fail(IdentityErrorCodes.InvalidTransfer);
        }

        return IdentityResult.Ok();
    }

    public byte[] Encode()
    {
        var buf = new List<byte>(512);
        buf.AddRange(Magic);
        buf.Add(0x01);
        buf.Add(Offer is not null ? (byte)1 : (byte)0);
        Offer?.WriteTo(buf);
        buf.Add(Accept is not null ? (byte)1 : (byte)0);
        Accept?.WriteTo(buf);
        return [.. buf];
    }

    public static bool TryDecode(ReadOnlySpan<byte> src, [NotNullWhen(true)] out OwnershipTransferCert? cert)
    {
        cert = null;
        if (src.Length < 7 || !src[0..4].SequenceEqual(Magic) || src[4] != 0x01)
        {
            return false;
        }

        var cursor = 5;
        if (!IdentityWireCodec.TryReadBool(src, ref cursor, out var hasOffer))
        {
            return false;
        }

        TransferOffer? offer = null;
        if (hasOffer && !TransferOffer.TryReadFrom(src, ref cursor, out offer))
        {
            return false;
        }

        if (!IdentityWireCodec.TryReadBool(src, ref cursor, out var hasAccept))
        {
            return false;
        }

        TransferAccept? accept = null;
        if (hasAccept && !TransferAccept.TryReadFrom(src, ref cursor, out accept))
        {
            return false;
        }

        if (cursor != src.Length)
        {
            return false;
        }

        cert = new OwnershipTransferCert(offer, accept);
        return true;
    }
}

/// <summary>
/// Owned-Persona key recovery certificate signed strictly by the Persona's current owner_domain_id
/// with an optional cancelable min_delay_ticks time-lock (SPEC-HERMJOLLOS-IDENTITY Section 2.1).
/// </summary>
public sealed class PersonaKeyResetCert
{
    private static ReadOnlySpan<byte> Magic => "HRST"u8;
    private static ReadOnlySpan<byte> SignDomain => "hermjoll:persona-key-reset:v1\0"u8;

    public PersonaKeyResetCert(
        PrincipalId personaId,
        PrincipalId signerDomainId,
        SigAlg newRootSigAlg,
        ReadOnlyMemory<byte> newRootPublicKey,
        DeviceDelegationCert newDeviceCert,
        ulong minDelayTicks,
        ulong issuedTicks,
        SigAlg ownerSigAlg,
        ReadOnlyMemory<byte> ownerPublicKey,
        ReadOnlyMemory<byte> ownerSignature)
    {
        PersonaId = personaId;
        SignerDomainId = signerDomainId;
        NewRootSigAlg = newRootSigAlg;
        NewRootPublicKey = newRootPublicKey;
        NewDeviceCert = newDeviceCert;
        MinDelayTicks = minDelayTicks;
        IssuedTicks = issuedTicks;
        OwnerSigAlg = ownerSigAlg;
        OwnerPublicKey = ownerPublicKey;
        OwnerSignature = ownerSignature;
    }

    public PrincipalId PersonaId { get; }

    public PrincipalId SignerDomainId { get; }

    public SigAlg NewRootSigAlg { get; }

    public ReadOnlyMemory<byte> NewRootPublicKey { get; }

    public DeviceDelegationCert NewDeviceCert { get; }

    public ulong MinDelayTicks { get; }

    public ulong IssuedTicks { get; }

    public SigAlg OwnerSigAlg { get; }

    public ReadOnlyMemory<byte> OwnerPublicKey { get; }

    public ReadOnlyMemory<byte> OwnerSignature { get; }

    public ulong EffectiveAtTicks =>
        IdentityWireCodec.TryCheckedAddU64(IssuedTicks, MinDelayTicks, out var effective) ? effective : ulong.MaxValue;

    public bool TryGetEffectiveAtTicks(out ulong effectiveAtTicks) =>
        IdentityWireCodec.TryCheckedAddU64(IssuedTicks, MinDelayTicks, out effectiveAtTicks);

    public static PersonaKeyResetCert CreateSigned(
        PrincipalId personaId,
        PrincipalId signerDomainId,
        SigAlg newRootSigAlg,
        ReadOnlySpan<byte> newRootPublicKey,
        DeviceDelegationCert newDeviceCert,
        ulong minDelayTicks,
        ulong issuedTicks,
        SigningKeyPair domainSigner)
    {
        ArgumentNullException.ThrowIfNull(newDeviceCert);
        ArgumentNullException.ThrowIfNull(domainSigner);

        var domPub = domainSigner.GetPublicKeyCopy();
        var body = EncodeUnsigned(personaId, signerDomainId, newRootSigAlg, newRootPublicKey, newDeviceCert.Encode(), minDelayTicks, issuedTicks, domainSigner.Algorithm, domPub);
        var digest = IdentityWireCodec.HashDomainSeparated(SignDomain, body);
        var sig = domainSigner.Sign(digest);
        return new PersonaKeyResetCert(
            personaId,
            signerDomainId,
            newRootSigAlg,
            newRootPublicKey.ToArray(),
            newDeviceCert,
            minDelayTicks,
            issuedTicks,
            domainSigner.Algorithm,
            domPub,
            sig);
    }

    public ContentHash ComputeHash() => ContentHash.ComputeSha256(Encode());

    public IdentityResult Verify(
        PrincipalId actualOwnerDomainId,
        SigAlg actualOwnerAlg,
        ReadOnlySpan<byte> actualOwnerPubKey,
        ulong nowTicks)
    {
        // Strictly reject any PersonaKeyResetCert not signed by the Persona's current owner_domain_id.
        if (SignerDomainId != actualOwnerDomainId ||
            OwnerSigAlg != actualOwnerAlg ||
            !OwnerPublicKey.Span.SequenceEqual(actualOwnerPubKey))
        {
            return IdentityResult.Fail(IdentityErrorCodes.InvalidCertChain);
        }

        if (NewDeviceCert.PrincipalId != PersonaId)
        {
            return IdentityResult.Fail(IdentityErrorCodes.InvalidCertChain);
        }

        var devVerify = NewDeviceCert.Verify(NewRootSigAlg, NewRootPublicKey.Span, nowTicks);
        if (!devVerify.Succeeded)
        {
            return IdentityResult.Fail(IdentityErrorCodes.InvalidCertChain);
        }

        var body = EncodeUnsigned(PersonaId, SignerDomainId, NewRootSigAlg, NewRootPublicKey.Span, NewDeviceCert.Encode(), MinDelayTicks, IssuedTicks, OwnerSigAlg, OwnerPublicKey.Span);
        var digest = IdentityWireCodec.HashDomainSeparated(SignDomain, body);
        return SigningKeyPair.Verify(OwnerSigAlg, OwnerPublicKey.Span, digest, OwnerSignature.Span)
            ? IdentityResult.Ok()
            : IdentityResult.Fail(IdentityErrorCodes.InvalidCertChain);
    }

    public byte[] Encode()
    {
        var buf = new List<byte>(512);
        WriteUnsigned(buf, PersonaId, SignerDomainId, NewRootSigAlg, NewRootPublicKey.Span, NewDeviceCert.Encode(), MinDelayTicks, IssuedTicks, OwnerSigAlg, OwnerPublicKey.Span);
        IdentityWireCodec.WriteBytesU16(buf, OwnerSignature.Span);
        return [.. buf];
    }

    public static bool TryDecode(ReadOnlySpan<byte> src, [NotNullWhen(true)] out PersonaKeyResetCert? cert)
    {
        cert = null;
        if (src.Length < 5 || !src[0..4].SequenceEqual(Magic) || src[4] != 0x01)
        {
            return false;
        }

        var cursor = 5;
        if (!IdentityWireCodec.TryReadPrincipalId(src, ref cursor, out var personaId) ||
            !IdentityWireCodec.TryReadPrincipalId(src, ref cursor, out var signerDomainId) ||
            !IdentityWireCodec.TryReadU8(src, ref cursor, out var newRootAlg) ||
            !IdentityWireCodec.IsKnownSigAlg(newRootAlg) ||
            !IdentityWireCodec.TryReadBytesU16(src, ref cursor, out var newRootPub) ||
            !IdentityWireCodec.TryReadBytesU16(src, ref cursor, out var devCertBytes) ||
            !DeviceDelegationCert.TryDecode(devCertBytes, out var devCert) ||
            !IdentityWireCodec.TryReadU64(src, ref cursor, out var minDelayTicks) ||
            !IdentityWireCodec.TryReadU64(src, ref cursor, out var issuedTicks) ||
            !IdentityWireCodec.TryReadU8(src, ref cursor, out var ownerAlg) ||
            !IdentityWireCodec.IsKnownSigAlg(ownerAlg) ||
            !IdentityWireCodec.TryReadBytesU16(src, ref cursor, out var ownerPub) ||
            !IdentityWireCodec.TryReadBytesU16(src, ref cursor, out var ownerSig) ||
            cursor != src.Length)
        {
            return false;
        }

        cert = new PersonaKeyResetCert(
            personaId,
            signerDomainId,
            (SigAlg)newRootAlg,
            newRootPub,
            devCert,
            minDelayTicks,
            issuedTicks,
            (SigAlg)ownerAlg,
            ownerPub,
            ownerSig);
        return true;
    }

    private static byte[] EncodeUnsigned(
        PrincipalId personaId,
        PrincipalId signerDomainId,
        SigAlg newRootSigAlg,
        ReadOnlySpan<byte> newRootPublicKey,
        ReadOnlySpan<byte> encodedDeviceCert,
        ulong minDelayTicks,
        ulong issuedTicks,
        SigAlg ownerSigAlg,
        ReadOnlySpan<byte> ownerPublicKey)
    {
        var buf = new List<byte>(512);
        WriteUnsigned(buf, personaId, signerDomainId, newRootSigAlg, newRootPublicKey, encodedDeviceCert, minDelayTicks, issuedTicks, ownerSigAlg, ownerPublicKey);
        return [.. buf];
    }

    private static void WriteUnsigned(
        List<byte> buf,
        PrincipalId personaId,
        PrincipalId signerDomainId,
        SigAlg newRootSigAlg,
        ReadOnlySpan<byte> newRootPublicKey,
        ReadOnlySpan<byte> encodedDeviceCert,
        ulong minDelayTicks,
        ulong issuedTicks,
        SigAlg ownerSigAlg,
        ReadOnlySpan<byte> ownerPublicKey)
    {
        buf.AddRange(Magic);
        buf.Add(0x01);
        IdentityWireCodec.WritePrincipalId(buf, personaId);
        IdentityWireCodec.WritePrincipalId(buf, signerDomainId);
        buf.Add((byte)newRootSigAlg);
        IdentityWireCodec.WriteBytesU16(buf, newRootPublicKey);
        IdentityWireCodec.WriteBytesU16(buf, encodedDeviceCert);
        IdentityWireCodec.WriteU64(buf, minDelayTicks);
        IdentityWireCodec.WriteU64(buf, issuedTicks);
        buf.Add((byte)ownerSigAlg);
        IdentityWireCodec.WriteBytesU16(buf, ownerPublicKey);
    }
}

/// <summary>
/// Signed cancellation broadcast by an active uncompromised Persona device within min_delay_ticks.
/// </summary>
public sealed class CancelKeyReset
{
    private static ReadOnlySpan<byte> SignDomain => "hermjoll:cancel-key-reset:v1\0"u8;

    public CancelKeyReset(
        ContentHash resetCertHash,
        PrincipalId personaId,
        ulong issuedTicks,
        SigAlg sigAlg,
        ReadOnlyMemory<byte> priorPublicKey,
        ReadOnlyMemory<byte> signature)
    {
        ResetCertHash = resetCertHash;
        PersonaId = personaId;
        IssuedTicks = issuedTicks;
        SigAlg = sigAlg;
        PriorPublicKey = priorPublicKey;
        Signature = signature;
    }

    public ContentHash ResetCertHash { get; }

    public PrincipalId PersonaId { get; }

    public ulong IssuedTicks { get; }

    public SigAlg SigAlg { get; }

    public ReadOnlyMemory<byte> PriorPublicKey { get; }

    public ReadOnlyMemory<byte> Signature { get; }

    public static CancelKeyReset CreateSigned(ContentHash resetCertHash, PrincipalId personaId, ulong issuedTicks, SigningKeyPair priorPersonaSigner)
    {
        ArgumentNullException.ThrowIfNull(priorPersonaSigner);
        var pub = priorPersonaSigner.GetPublicKeyCopy();
        var body = EncodeUnsigned(resetCertHash, personaId, issuedTicks, priorPersonaSigner.Algorithm, pub);
        var digest = IdentityWireCodec.HashDomainSeparated(SignDomain, body);
        var sig = priorPersonaSigner.Sign(digest);
        return new CancelKeyReset(resetCertHash, personaId, issuedTicks, priorPersonaSigner.Algorithm, pub, sig);
    }

    public bool Verify(SigAlg expectedAlg, ReadOnlySpan<byte> expectedPubKey)
    {
        if (SigAlg != expectedAlg || !PriorPublicKey.Span.SequenceEqual(expectedPubKey))
        {
            return false;
        }

        var body = EncodeUnsigned(ResetCertHash, PersonaId, IssuedTicks, SigAlg, PriorPublicKey.Span);
        var digest = IdentityWireCodec.HashDomainSeparated(SignDomain, body);
        return SigningKeyPair.Verify(SigAlg, PriorPublicKey.Span, digest, Signature.Span);
    }

    private static byte[] EncodeUnsigned(ContentHash resetCertHash, PrincipalId personaId, ulong issuedTicks, SigAlg alg, ReadOnlySpan<byte> pub)
    {
        var buf = new List<byte>(128);
        IdentityWireCodec.WriteHash(buf, resetCertHash);
        IdentityWireCodec.WritePrincipalId(buf, personaId);
        IdentityWireCodec.WriteU64(buf, issuedTicks);
        buf.Add((byte)alg);
        IdentityWireCodec.WriteBytesU16(buf, pub);
        return [.. buf];
    }
}

/// <summary>
/// Single Shamir Secret Sharing share over GF(256) with non-zero x-coordinate (1..255).
/// </summary>
public readonly record struct ShamirShare(byte Index, ReadOnlyMemory<byte> Data);

/// <summary>
/// Exact M-of-N Shamir Secret Sharing over GF(256) with irreducible polynomial x^8 + x^4 + x^3 + x + 1 (0x11B).
/// </summary>
public static class ShamirSecretSharing
{
    public static ShamirShare[] Split(ReadOnlySpan<byte> secret, int thresholdM, int totalSharesN, INetworkRng? rng = null)
    {
        if (secret.IsEmpty)
        {
            throw new ArgumentException("Secret cannot be empty.", nameof(secret));
        }

        if (thresholdM < 1 || thresholdM > totalSharesN || totalSharesN > 255)
        {
            throw new ArgumentOutOfRangeException(nameof(thresholdM), "Require 1 <= M <= N <= 255.");
        }

        var rand = rng ?? CryptoNetworkRng.Instance;
        var rawBuffers = new byte[totalSharesN][];
        for (var i = 0; i < totalSharesN; i++)
        {
            rawBuffers[i] = new byte[secret.Length];
        }

        Span<byte> coeffs = stackalloc byte[thresholdM];
        for (var b = 0; b < secret.Length; b++)
        {
            coeffs[0] = secret[b];
            if (thresholdM > 1)
            {
                rand.Fill(coeffs[1..]);
            }

            for (var s = 0; s < totalSharesN; s++)
            {
                var x = (byte)(s + 1);
                byte y = 0;
                for (var c = thresholdM - 1; c >= 0; c--)
                {
                    y = (byte)(GfMul(y, x) ^ coeffs[c]);
                }

                rawBuffers[s][b] = y;
            }
        }

        CryptographicOperations.ZeroMemory(coeffs);
        var shares = new ShamirShare[totalSharesN];
        for (var i = 0; i < totalSharesN; i++)
        {
            shares[i] = new ShamirShare((byte)(i + 1), rawBuffers[i]);
        }

        return shares;
    }

    public static byte[] Combine(ReadOnlySpan<ShamirShare> shares)
    {
        if (shares.IsEmpty)
        {
            throw new ArgumentException("At least one share is required.", nameof(shares));
        }

        var secretLen = shares[0].Data.Length;
        if (secretLen == 0)
        {
            throw new ArgumentException("Share payload cannot be empty.", nameof(shares));
        }

        for (var i = 0; i < shares.Length; i++)
        {
            if (shares[i].Index == 0 || shares[i].Data.Length != secretLen)
            {
                throw new ArgumentException("Invalid share index or mismatched length.", nameof(shares));
            }

            for (var j = i + 1; j < shares.Length; j++)
            {
                if (shares[i].Index == shares[j].Index)
                {
                    throw new ArgumentException("Duplicate share index supplied.", nameof(shares));
                }
            }
        }

        // Precompute Lagrange basis coefficients evaluated at x = 0.
        Span<byte> lagrange = stackalloc byte[shares.Length];
        for (var i = 0; i < shares.Length; i++)
        {
            byte num = 1;
            byte den = 1;
            var xi = shares[i].Index;
            for (var j = 0; j < shares.Length; j++)
            {
                if (i == j)
                {
                    continue;
                }

                var xj = shares[j].Index;
                num = GfMul(num, xj);
                den = GfMul(den, (byte)(xi ^ xj));
            }

            lagrange[i] = GfMul(num, GfInv(den));
        }

        var secret = new byte[secretLen];
        for (var b = 0; b < secretLen; b++)
        {
            byte acc = 0;
            for (var i = 0; i < shares.Length; i++)
            {
                acc ^= GfMul(shares[i].Data.Span[b], lagrange[i]);
            }

            secret[b] = acc;
        }

        return secret;
    }

    private static byte GfMul(byte a, byte b)
    {
        byte p = 0;
        for (var i = 0; i < 8; i++)
        {
            if ((b & 1) != 0)
            {
                p ^= a;
            }

            var hi = (a & 0x80) != 0;
            a <<= 1;
            if (hi)
            {
                a ^= 0x1B;
            }

            b >>= 1;
        }

        return p;
    }

    private static byte GfInv(byte a)
    {
        if (a == 0)
        {
            throw new DivideByZeroException("Zero has no multiplicative inverse in GF(256).");
        }

        // Fermat's little theorem in GF(256): a^(-1) = a^254.
        byte result = 1;
        var baseVal = a;
        var exp = 254;
        while (exp > 0)
        {
            if ((exp & 1) != 0)
            {
                result = GfMul(result, baseVal);
            }

            baseVal = GfMul(baseVal, baseVal);
            exp >>= 1;
        }

        return result;
    }
}

/// <summary>
/// Hybrid X25519 + FIPS 203 ML-KEM-768 key encapsulation pair for guardian recovery share wrapping
/// and per-device IdentityVault key slots (SPEC-HERMJOLLOS-IDENTITY Sections 2.1 & 2.3).
/// </summary>
public sealed class HybridKemKeyPair : IDisposable
{
    public const int X25519KeyLength = 32;
    public const int MlKem768PublicKeyLength = 1184;
    public const int MlKem768CiphertextLength = 1088;

    private static ReadOnlySpan<byte> KdfInfo => "hermjoll:hybrid-kem-wrap:v1"u8;

    private readonly byte[] _x25519Private;
    private readonly byte[] _mlKemPrivate;
    private bool _disposed;

    private HybridKemKeyPair(byte[] x25519Public, byte[] x25519Private, byte[] mlKemPublic, byte[] mlKemPrivate)
    {
        X25519PublicKey = x25519Public;
        _x25519Private = x25519Private;
        MlKemPublicKey = mlKemPublic;
        _mlKemPrivate = mlKemPrivate;
    }

    public ReadOnlyMemory<byte> X25519PublicKey { get; }

    public ReadOnlyMemory<byte> MlKemPublicKey { get; }

    public static HybridKemKeyPair Generate(SecureRandom? random = null)
    {
        var rng = random ?? new SecureRandom();

        var xGen = new X25519KeyPairGenerator();
        xGen.Init(new X25519KeyGenerationParameters(rng));
        var xPair = xGen.GenerateKeyPair();
        var xPub = ((X25519PublicKeyParameters)xPair.Public).GetEncoded();
        var xPriv = ((X25519PrivateKeyParameters)xPair.Private).GetEncoded();

        var kemGen = new MLKemKeyPairGenerator();
        kemGen.Init(new MLKemKeyGenerationParameters(rng, MLKemParameters.ml_kem_768));
        var kemPair = kemGen.GenerateKeyPair();
        var mlPub = ((MLKemPublicKeyParameters)kemPair.Public).GetEncoded();
        var mlPriv = ((MLKemPrivateKeyParameters)kemPair.Private).GetEncoded();

        return new HybridKemKeyPair(xPub, xPriv, mlPub, mlPriv);
    }

    public static byte[] Seal(
        ReadOnlySpan<byte> recipientX25519Pub,
        ReadOnlySpan<byte> recipientMlKemPub,
        ReadOnlySpan<byte> plaintext,
        ReadOnlySpan<byte> aad = default,
        SecureRandom? random = null)
    {
        var rng = random ?? new SecureRandom();

        var ephGen = new X25519KeyPairGenerator();
        ephGen.Init(new X25519KeyGenerationParameters(rng));
        var ephPair = ephGen.GenerateKeyPair();
        var ephPriv = (X25519PrivateKeyParameters)ephPair.Private;
        var ephPub = ((X25519PublicKeyParameters)ephPair.Public).GetEncoded();

        var agreement = new X25519Agreement();
        agreement.Init(ephPriv);
        var ssX = new byte[agreement.AgreementSize];
        agreement.CalculateAgreement(new X25519PublicKeyParameters(recipientX25519Pub.ToArray()), ssX, 0);

        var encapsulator = new MLKemEncapsulator(MLKemParameters.ml_kem_768);
        var ek = MLKemPublicKeyParameters.FromEncoding(MLKemParameters.ml_kem_768, recipientMlKemPub.ToArray());
        encapsulator.Init(new ParametersWithRandom(ek, rng));
        var mlCt = new byte[encapsulator.EncapsulationLength];
        var ssMl = new byte[encapsulator.SecretLength];
        encapsulator.Encapsulate(mlCt, 0, mlCt.Length, ssMl, 0, ssMl.Length);

        var key = new byte[32];
        var nonce = new byte[12];
        try
        {
            DeriveWrapKey(ssX, ssMl, ephPub, mlCt, key);
            RandomNumberGenerator.Fill(nonce);

            var ciphertext = new byte[plaintext.Length];
            var tag = new byte[16];
            using (var aead = new ChaCha20Poly1305(key))
            {
                aead.Encrypt(nonce, plaintext, ciphertext, tag, aad);
            }

            var output = new byte[X25519KeyLength + MlKem768CiphertextLength + 12 + ciphertext.Length + 16];
            var cursor = 0;
            ephPub.CopyTo(output, cursor);
            cursor += X25519KeyLength;
            mlCt.CopyTo(output, cursor);
            cursor += MlKem768CiphertextLength;
            nonce.CopyTo(output, cursor);
            cursor += 12;
            ciphertext.CopyTo(output, cursor);
            cursor += ciphertext.Length;
            tag.CopyTo(output, cursor);
            return output;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(ssX);
            CryptographicOperations.ZeroMemory(ssMl);
            CryptographicOperations.ZeroMemory(key);
        }
    }

    public bool TryOpen(ReadOnlySpan<byte> envelope, ReadOnlySpan<byte> aad, [NotNullWhen(true)] out byte[]? plaintext)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        plaintext = null;
        const int headerLen = X25519KeyLength + MlKem768CiphertextLength + 12;
        if (envelope.Length < headerLen + 16)
        {
            return false;
        }

        var ephPub = envelope[..X25519KeyLength];
        var mlCt = envelope.Slice(X25519KeyLength, MlKem768CiphertextLength);
        var nonce = envelope.Slice(X25519KeyLength + MlKem768CiphertextLength, 12);
        var ctLen = envelope.Length - headerLen - 16;
        var ct = envelope.Slice(headerLen, ctLen);
        var tag = envelope.Slice(headerLen + ctLen, 16);

        var ssX = new byte[32];
        var ssMl = new byte[32];
        var key = new byte[32];
        try
        {
            var agreement = new X25519Agreement();
            agreement.Init(new X25519PrivateKeyParameters(_x25519Private));
            agreement.CalculateAgreement(new X25519PublicKeyParameters(ephPub.ToArray()), ssX, 0);

            var decapsulator = new MLKemDecapsulator(MLKemParameters.ml_kem_768);
            decapsulator.Init(MLKemPrivateKeyParameters.FromEncoding(MLKemParameters.ml_kem_768, _mlKemPrivate));
            var mlCtArr = mlCt.ToArray();
            decapsulator.Decapsulate(mlCtArr, 0, mlCtArr.Length, ssMl, 0, ssMl.Length);

            DeriveWrapKey(ssX, ssMl, ephPub, mlCt, key);
            var pt = new byte[ctLen];
            using (var aead = new ChaCha20Poly1305(key))
            {
                aead.Decrypt(nonce, ct, tag, pt, aad);
            }

            plaintext = pt;
            return true;
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException or Org.BouncyCastle.Crypto.CryptoException)
        {
            return false;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(ssX);
            CryptographicOperations.ZeroMemory(ssMl);
            CryptographicOperations.ZeroMemory(key);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CryptographicOperations.ZeroMemory(_x25519Private);
        CryptographicOperations.ZeroMemory(_mlKemPrivate);
    }

    private static void DeriveWrapKey(
        ReadOnlySpan<byte> ssX,
        ReadOnlySpan<byte> ssMl,
        ReadOnlySpan<byte> ephPub,
        ReadOnlySpan<byte> mlCt,
        Span<byte> outputKey)
    {
        Span<byte> salt = stackalloc byte[32];
        using (var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
        {
            hasher.AppendData(ephPub);
            hasher.AppendData(mlCt);
            hasher.GetHashAndReset(salt);
        }

        Span<byte> ikm = stackalloc byte[ssX.Length + ssMl.Length];
        Span<byte> prk = stackalloc byte[32];
        try
        {
            ssX.CopyTo(ikm);
            ssMl.CopyTo(ikm[ssX.Length..]);

            HKDF.Extract(HashAlgorithmName.SHA256, ikm, salt, prk);
            HKDF.Expand(HashAlgorithmName.SHA256, prk, outputKey, KdfInfo);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(ikm);
            CryptographicOperations.ZeroMemory(prk);
        }
    }
}

/// <summary>
/// Per-device wrapped vault key slot using hybrid X25519 + ML-KEM-768 encapsulation (Section 2.3).
/// </summary>
public sealed record VaultKeySlot(NodeId DeviceNodeId, uint VaultEpoch, ReadOnlyMemory<byte> WrappedVaultRootKey);

/// <summary>
/// Encrypted M-of-N guardian recovery share wrapped with X25519 + ML-KEM-768 hybrid KEM.
/// </summary>
public sealed record GuardianRecoveryShare(PrincipalId GuardianPrincipalId, byte ShareIndex, ReadOnlyMemory<byte> EncryptedShareEnvelope);

/// <summary>
/// M-of-N guardian recovery policy protecting a Domain or Persona root seed with optional cancelable time-lock.
/// </summary>
public sealed class RecoveryPolicy
{
    private static ReadOnlySpan<byte> CommitmentDomain => "hermjoll:recovery-commit:v1\0"u8;

    public RecoveryPolicy(
        PrincipalId targetPrincipalId,
        int thresholdM,
        int totalSharesN,
        ulong timeLockDelayTicks,
        ContentHash rootSeedCommitment,
        ImmutableArray<GuardianRecoveryShare> encryptedShares)
    {
        if (thresholdM < 2 || thresholdM > totalSharesN || totalSharesN > 255)
        {
            throw new ArgumentOutOfRangeException(nameof(thresholdM), "RecoveryPolicy requires 2 <= M <= N <= 255.");
        }

        TargetPrincipalId = targetPrincipalId;
        ThresholdM = thresholdM;
        TotalSharesN = totalSharesN;
        TimeLockDelayTicks = timeLockDelayTicks;
        RootSeedCommitment = rootSeedCommitment;
        EncryptedShares = encryptedShares;
    }

    public PrincipalId TargetPrincipalId { get; }

    public int ThresholdM { get; }

    public int TotalSharesN { get; }

    public ulong TimeLockDelayTicks { get; }

    public ContentHash RootSeedCommitment { get; }

    public ImmutableArray<GuardianRecoveryShare> EncryptedShares { get; }

    public static ContentHash ComputeSeedCommitment(PrincipalId targetPrincipalId, ReadOnlySpan<byte> rootSeed)
    {
        Span<byte> targetBytes = stackalloc byte[PrincipalId.ByteLength];
        targetPrincipalId.WriteTo(targetBytes);
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hasher.AppendData(CommitmentDomain);
        hasher.AppendData(targetBytes);
        hasher.AppendData(rootSeed);
        Span<byte> digest = stackalloc byte[ContentHash.ByteLength];
        hasher.GetHashAndReset(digest);
        return ContentHash.FromBytes(digest);
    }

    public static RecoveryPolicy Create(
        PrincipalId targetPrincipalId,
        ReadOnlySpan<byte> rootSeed,
        int thresholdM,
        IReadOnlyList<(PrincipalId GuardianId, ReadOnlyMemory<byte> X25519Pub, ReadOnlyMemory<byte> MlKemPub)> guardians,
        ulong timeLockDelayTicks = 0,
        INetworkRng? rng = null)
    {
        ArgumentNullException.ThrowIfNull(guardians);
        if (thresholdM < 2 || thresholdM > guardians.Count || guardians.Count > 255)
        {
            throw new ArgumentOutOfRangeException(nameof(thresholdM), "RecoveryPolicy requires 2 <= M <= guardians.Count <= 255.");
        }

        var shares = ShamirSecretSharing.Split(rootSeed, thresholdM, guardians.Count, rng);
        var builder = ImmutableArray.CreateBuilder<GuardianRecoveryShare>(guardians.Count);
        Span<byte> aad = stackalloc byte[PrincipalId.ByteLength + 1];
        targetPrincipalId.WriteTo(aad[..PrincipalId.ByteLength]);

        for (var i = 0; i < guardians.Count; i++)
        {
            aad[PrincipalId.ByteLength] = shares[i].Index;
            var envelope = HybridKemKeyPair.Seal(guardians[i].X25519Pub.Span, guardians[i].MlKemPub.Span, shares[i].Data.Span, aad);
            builder.Add(new GuardianRecoveryShare(guardians[i].GuardianId, shares[i].Index, envelope));
        }

        var commitment = ComputeSeedCommitment(targetPrincipalId, rootSeed);
        return new RecoveryPolicy(targetPrincipalId, thresholdM, guardians.Count, timeLockDelayTicks, commitment, builder.MoveToImmutable());
    }

    public bool TryDecryptGuardianShare(GuardianRecoveryShare share, HybridKemKeyPair guardianKemKey, out ShamirShare decrypted)
    {
        ArgumentNullException.ThrowIfNull(share);
        ArgumentNullException.ThrowIfNull(guardianKemKey);

        Span<byte> aad = stackalloc byte[PrincipalId.ByteLength + 1];
        TargetPrincipalId.WriteTo(aad[..PrincipalId.ByteLength]);
        aad[PrincipalId.ByteLength] = share.ShareIndex;

        if (!guardianKemKey.TryOpen(share.EncryptedShareEnvelope.Span, aad, out var raw))
        {
            decrypted = default;
            return false;
        }

        decrypted = new ShamirShare(share.ShareIndex, raw);
        return true;
    }

    public IdentityResult<byte[]> TryReconstructRootSeed(ReadOnlySpan<ShamirShare> providedShares)
    {
        if (providedShares.Length < ThresholdM)
        {
            return IdentityResult.Fail<byte[]>(IdentityErrorCodes.RecoveryThresholdNotMet);
        }

        try
        {
            var reconstructed = ShamirSecretSharing.Combine(providedShares[..ThresholdM]);
            if (ComputeSeedCommitment(TargetPrincipalId, reconstructed) != RootSeedCommitment)
            {
                CryptographicOperations.ZeroMemory(reconstructed);
                return IdentityResult.Fail<byte[]>(IdentityErrorCodes.RecoveryThresholdNotMet);
            }

            return IdentityResult.Ok(reconstructed);
        }
        catch (ArgumentException)
        {
            return IdentityResult.Fail<byte[]>(IdentityErrorCodes.RecoveryThresholdNotMet);
        }
    }
}

/// <summary>
/// Pending or finalized root key rotation authorized via M-of-N guardian recovery.
/// </summary>
public sealed record RootKeyRotationCert(
    ContentHash RotationId,
    PrincipalId TargetPrincipalId,
    SigAlg NewRootSigAlg,
    ReadOnlyMemory<byte> NewRootPublicKey,
    ulong ProposedAtTicks,
    ulong EffectiveAfterTicks,
    bool IsCancelled,
    bool IsFinalized);

/// <summary>
/// Step 1 of the 3-step mutual-acquaintance Introduction Protocol (SPEC-HERMJOLLOS-IDENTITY Section 3.1).
/// </summary>
public sealed class IntroductionRequest
{
    public const int MaxReasonUtf8Bytes = 256;
    private static ReadOnlySpan<byte> SignDomain => "hermjoll:intro-req:v1\0"u8;

    public IntroductionRequest(
        PrincipalId requesterId,
        PrincipalId introducerId,
        PrincipalId targetId,
        string reason,
        IntroductionCapKind requestedCaps,
        ulong issuedTicks,
        SigAlg sigAlg,
        ReadOnlyMemory<byte> signerPublicKey,
        ReadOnlyMemory<byte> signature)
    {
        RequesterId = requesterId;
        IntroducerId = introducerId;
        TargetId = targetId;
        Reason = reason;
        RequestedCaps = requestedCaps;
        IssuedTicks = issuedTicks;
        SigAlg = sigAlg;
        SignerPublicKey = signerPublicKey;
        Signature = signature;
    }

    public PrincipalId RequesterId { get; }

    public PrincipalId IntroducerId { get; }

    public PrincipalId TargetId { get; }

    public string Reason { get; }

    public IntroductionCapKind RequestedCaps { get; }

    public ulong IssuedTicks { get; }

    public SigAlg SigAlg { get; }

    public ReadOnlyMemory<byte> SignerPublicKey { get; }

    public ReadOnlyMemory<byte> Signature { get; }

    public static IntroductionRequest CreateSigned(
        PrincipalId requesterId,
        PrincipalId introducerId,
        PrincipalId targetId,
        string reason,
        IntroductionCapKind requestedCaps,
        ulong issuedTicks,
        SigningKeyPair requesterSigner)
    {
        ArgumentNullException.ThrowIfNull(requesterSigner);
        var pub = requesterSigner.GetPublicKeyCopy();
        var body = EncodeUnsigned(requesterId, introducerId, targetId, reason ?? string.Empty, requestedCaps, issuedTicks, requesterSigner.Algorithm, pub);
        var digest = IdentityWireCodec.HashDomainSeparated(SignDomain, body);
        var sig = requesterSigner.Sign(digest);
        return new IntroductionRequest(requesterId, introducerId, targetId, reason ?? string.Empty, requestedCaps, issuedTicks, requesterSigner.Algorithm, pub, sig);
    }

    public bool Verify(SigAlg expectedAlg, ReadOnlySpan<byte> expectedPubKey)
    {
        if (SigAlg != expectedAlg || !SignerPublicKey.Span.SequenceEqual(expectedPubKey))
        {
            return false;
        }

        var body = EncodeUnsigned(RequesterId, IntroducerId, TargetId, Reason, RequestedCaps, IssuedTicks, SigAlg, SignerPublicKey.Span);
        var digest = IdentityWireCodec.HashDomainSeparated(SignDomain, body);
        return SigningKeyPair.Verify(SigAlg, SignerPublicKey.Span, digest, Signature.Span);
    }

    private static byte[] EncodeUnsigned(
        PrincipalId requesterId,
        PrincipalId introducerId,
        PrincipalId targetId,
        string reason,
        IntroductionCapKind requestedCaps,
        ulong issuedTicks,
        SigAlg alg,
        ReadOnlySpan<byte> pub)
    {
        var buf = new List<byte>(256);
        IdentityWireCodec.WritePrincipalId(buf, requesterId);
        IdentityWireCodec.WritePrincipalId(buf, introducerId);
        IdentityWireCodec.WritePrincipalId(buf, targetId);
        IdentityWireCodec.WriteStringU16(buf, reason, MaxReasonUtf8Bytes);
        buf.Add((byte)requestedCaps);
        IdentityWireCodec.WriteU64(buf, issuedTicks);
        buf.Add((byte)alg);
        IdentityWireCodec.WriteBytesU16(buf, pub);
        return [.. buf];
    }
}

/// <summary>
/// Step 2 of the 3-step mutual-acquaintance Introduction Protocol, signed by the mutual acquaintance (introducer).
/// </summary>
public sealed class IntroductionVouch
{
    public const int MaxNoteUtf8Bytes = 256;
    private static ReadOnlySpan<byte> SignDomain => "hermjoll:intro-vouch:v1\0"u8;

    public IntroductionVouch(
        PrincipalId requesterId,
        PrincipalId targetId,
        PrincipalId introducerId,
        string note,
        IntroductionCapKind requestedCaps,
        ulong issuedTicks,
        ulong notAfterTicks,
        SigAlg sigAlg,
        ReadOnlyMemory<byte> introducerPublicKey,
        ReadOnlyMemory<byte> signature)
    {
        RequesterId = requesterId;
        TargetId = targetId;
        IntroducerId = introducerId;
        Note = note;
        RequestedCaps = requestedCaps;
        IssuedTicks = issuedTicks;
        NotAfterTicks = notAfterTicks;
        SigAlg = sigAlg;
        IntroducerPublicKey = introducerPublicKey;
        Signature = signature;
    }

    public PrincipalId RequesterId { get; }

    public PrincipalId TargetId { get; }

    public PrincipalId IntroducerId { get; }

    public string Note { get; }

    public IntroductionCapKind RequestedCaps { get; }

    public ulong IssuedTicks { get; }

    public ulong NotAfterTicks { get; }

    public SigAlg SigAlg { get; }

    public ReadOnlyMemory<byte> IntroducerPublicKey { get; }

    public ReadOnlyMemory<byte> Signature { get; }

    public static IntroductionVouch CreateSigned(
        PrincipalId requesterId,
        PrincipalId targetId,
        PrincipalId introducerId,
        string note,
        IntroductionCapKind requestedCaps,
        ulong issuedTicks,
        ulong notAfterTicks,
        SigningKeyPair introducerSigner)
    {
        ArgumentNullException.ThrowIfNull(introducerSigner);
        var pub = introducerSigner.GetPublicKeyCopy();
        var body = EncodeUnsigned(requesterId, targetId, introducerId, note ?? string.Empty, requestedCaps, issuedTicks, notAfterTicks, introducerSigner.Algorithm, pub);
        var digest = IdentityWireCodec.HashDomainSeparated(SignDomain, body);
        var sig = introducerSigner.Sign(digest);
        return new IntroductionVouch(requesterId, targetId, introducerId, note ?? string.Empty, requestedCaps, issuedTicks, notAfterTicks, introducerSigner.Algorithm, pub, sig);
    }

    public ContentHash ComputeHash()
    {
        var buf = new List<byte>(256);
        WriteUnsigned(buf, RequesterId, TargetId, IntroducerId, Note, RequestedCaps, IssuedTicks, NotAfterTicks, SigAlg, IntroducerPublicKey.Span);
        IdentityWireCodec.WriteBytesU16(buf, Signature.Span);
        return ContentHash.ComputeSha256([.. buf]);
    }

    public bool Verify(SigAlg expectedAlg, ReadOnlySpan<byte> expectedPubKey, ulong nowTicks)
    {
        if (NotAfterTicks == 0 || nowTicks > NotAfterTicks)
        {
            return false;
        }

        if (SigAlg != expectedAlg || !IntroducerPublicKey.Span.SequenceEqual(expectedPubKey))
        {
            return false;
        }

        var body = EncodeUnsigned(RequesterId, TargetId, IntroducerId, Note, RequestedCaps, IssuedTicks, NotAfterTicks, SigAlg, IntroducerPublicKey.Span);
        var digest = IdentityWireCodec.HashDomainSeparated(SignDomain, body);
        return SigningKeyPair.Verify(SigAlg, IntroducerPublicKey.Span, digest, Signature.Span);
    }

    private static byte[] EncodeUnsigned(
        PrincipalId requesterId,
        PrincipalId targetId,
        PrincipalId introducerId,
        string note,
        IntroductionCapKind requestedCaps,
        ulong issuedTicks,
        ulong notAfterTicks,
        SigAlg alg,
        ReadOnlySpan<byte> pub)
    {
        var buf = new List<byte>(256);
        WriteUnsigned(buf, requesterId, targetId, introducerId, note, requestedCaps, issuedTicks, notAfterTicks, alg, pub);
        return [.. buf];
    }

    private static void WriteUnsigned(
        List<byte> buf,
        PrincipalId requesterId,
        PrincipalId targetId,
        PrincipalId introducerId,
        string note,
        IntroductionCapKind requestedCaps,
        ulong issuedTicks,
        ulong notAfterTicks,
        SigAlg alg,
        ReadOnlySpan<byte> pub)
    {
        IdentityWireCodec.WritePrincipalId(buf, requesterId);
        IdentityWireCodec.WritePrincipalId(buf, targetId);
        IdentityWireCodec.WritePrincipalId(buf, introducerId);
        IdentityWireCodec.WriteStringU16(buf, note, MaxNoteUtf8Bytes);
        buf.Add((byte)requestedCaps);
        IdentityWireCodec.WriteU64(buf, issuedTicks);
        IdentityWireCodec.WriteU64(buf, notAfterTicks);
        buf.Add((byte)alg);
        IdentityWireCodec.WriteBytesU16(buf, pub);
    }
}

/// <summary>
/// Step 3 (or Direct/Shared-Domain) capability grant issuing ContactCap and/or CommentCap backed by an HCAP CapToken
/// and optional O(1) Membrane RevokeHandle.
/// </summary>
public sealed record IntroductionGrant(
    ContentHash GrantId,
    PrincipalId GrantorId,
    PrincipalId RecipientId,
    IntroductionCapKind GrantedCaps,
    string NamespacePrefix,
    CapToken Token,
    RevokeHandle? RevokeHandle,
    ContentHash VouchHash,
    PrincipalId SharedDomainId);

/// <summary>
/// Structured Zooko-safe display identity resolved in strict trust order:
/// 1. LocalPetname -> 2. DomainDirectory -> 3. IntroductionProvenance -> 4. UnverifiedSelfClaim + fingerprint.
/// </summary>
public sealed record DisplayIdentity(
    PrincipalId PrincipalId,
    DisplayIdentityLayer Layer,
    string DisplayText,
    string ShortFingerprint,
    string? LocalPetname = null,
    string? DomainDirectoryName = null,
    string? DomainDisplayLabel = null,
    string? IntroducerDisplayName = null,
    string? SelfClaimName = null);
