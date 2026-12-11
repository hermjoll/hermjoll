using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using Laeradr.Isa.Codec;
using Laeradr.Isa.Model;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;

namespace Hermjoll.Native.Tcb;

/// <summary>
/// Bundle classification for <c>"HNBI"</c> native boot images (SPEC-OS-NATIVE-BOOT Section 2.1).
/// </summary>
public enum HnbiBundleKind
{
    TcbLasm = 0,
    VerdandiService = 1,
    App = 2,
}

/// <summary>
/// Fixed 40-byte little-endian <c>BudgetSlice</c> matching SPEC-HERMJOLLOS-MICROKERNEL-ABI Section 3.1.
/// </summary>
public readonly record struct HbmfBudgetSlice(
    ulong StepsPerEpoch,
    uint MaxNodeSlots,
    ulong MaxBufferBytes,
    uint MaxActors,
    uint MaxMailboxMsgs,
    byte PriorityClass,
    byte TilePlacement,
    ulong TileMask)
{
    public const int ByteSize = 40;

    public void WriteTo(Span<byte> dest)
    {
        if (dest.Length < ByteSize)
        {
            throw new ArgumentException($"HbmfBudgetSlice requires {ByteSize} bytes.", nameof(dest));
        }

        BinaryPrimitives.WriteUInt64LittleEndian(dest[0..8], StepsPerEpoch);
        BinaryPrimitives.WriteUInt32LittleEndian(dest[8..12], MaxNodeSlots);
        BinaryPrimitives.WriteUInt64LittleEndian(dest[12..20], MaxBufferBytes);
        BinaryPrimitives.WriteUInt32LittleEndian(dest[20..24], MaxActors);
        BinaryPrimitives.WriteUInt32LittleEndian(dest[24..28], MaxMailboxMsgs);
        dest[28] = PriorityClass;
        dest[29] = TilePlacement;
        BinaryPrimitives.WriteUInt16LittleEndian(dest[30..32], 0);
        BinaryPrimitives.WriteUInt64LittleEndian(dest[32..40], TileMask);
    }

    public static bool TryReadFrom(ReadOnlySpan<byte> src, out HbmfBudgetSlice budget)
    {
        if (src.Length < ByteSize)
        {
            budget = default;
            return false;
        }

        var reserved = BinaryPrimitives.ReadUInt16LittleEndian(src[30..32]);
        if (reserved != 0)
        {
            budget = default;
            return false;
        }

        var prio = src[28];
        var placement = src[29];
        if (prio > 2 || placement > 2)
        {
            budget = default;
            return false;
        }

        budget = new HbmfBudgetSlice(
            StepsPerEpoch: BinaryPrimitives.ReadUInt64LittleEndian(src[0..8]),
            MaxNodeSlots: BinaryPrimitives.ReadUInt32LittleEndian(src[8..12]),
            MaxBufferBytes: BinaryPrimitives.ReadUInt64LittleEndian(src[12..20]),
            MaxActors: BinaryPrimitives.ReadUInt32LittleEndian(src[20..24]),
            MaxMailboxMsgs: BinaryPrimitives.ReadUInt32LittleEndian(src[24..28]),
            PriorityClass: prio,
            TilePlacement: placement,
            TileMask: BinaryPrimitives.ReadUInt64LittleEndian(src[32..40]));
        return true;
    }
}

/// <summary>
/// 112-byte little-endian <c>BootServiceEntry</c> in <c>"HBMF"</c> (SPEC-HERMJOLLOS-MICROKERNEL-ABI Section 1.3).
/// </summary>
public sealed record HbmfServiceEntry(
    string ServiceName,
    ContentHash CodeBundleHash,
    HbmfBudgetSlice InitialBudget,
    uint DeviceGrantsMask,
    byte RestartPolicy,
    byte PriorityClass)
{
    public const int NameBytes = 32;
    public const int ByteSize = 32 + 32 + HbmfBudgetSlice.ByteSize + 8;
}

/// <summary>
/// Canonical <c>"HBMF"</c> v1 boot manifest describing verified native OS services and anti-rollback epoch.
/// </summary>
public sealed record HbmfBootManifest(
    ulong BootRollbackEpoch,
    ImmutableArray<HbmfServiceEntry> Services);

/// <summary>
/// Hybrid Ed25519 + ML-DSA-65 signing key pair used offline to sign <c>"HNBI"</c>/<c>"HBMF"</c> boot images.
/// </summary>
public sealed class NativeBootSigningKeyPair
{
    public const int Ed25519PublicKeyLength = 32;
    public const int Ed25519SignatureLength = 64;
    public const int MlDsa65PublicKeyLength = 1952;
    public const int MlDsa65SignatureLength = 3309;
    public const ushort HybridSigAlgId = 3;

    private readonly byte[] _ed25519PublicKey;
    private readonly byte[] _ed25519PrivateKey;
    private readonly byte[] _mlDsa65PublicKey;
    private readonly byte[] _mlDsa65PrivateKey;

    private NativeBootSigningKeyPair(
        byte[] ed25519PublicKey,
        byte[] ed25519PrivateKey,
        byte[] mlDsa65PublicKey,
        byte[] mlDsa65PrivateKey)
    {
        _ed25519PublicKey = ed25519PublicKey;
        _ed25519PrivateKey = ed25519PrivateKey;
        _mlDsa65PublicKey = mlDsa65PublicKey;
        _mlDsa65PrivateKey = mlDsa65PrivateKey;
    }

    public ReadOnlyMemory<byte> Ed25519PublicKey => _ed25519PublicKey;

    public ReadOnlyMemory<byte> MlDsa65PublicKey => _mlDsa65PublicKey;

    public NativeBootTrustAnchor CreateTrustAnchor(ulong lastSealedEpoch = 0) =>
        new(_ed25519PublicKey.ToArray(), _mlDsa65PublicKey.ToArray(), lastSealedEpoch);

    public static NativeBootSigningKeyPair Generate(SecureRandom? random = null)
    {
        var rng = random ?? new SecureRandom();

        var edGen = new Ed25519KeyPairGenerator();
        edGen.Init(new Ed25519KeyGenerationParameters(rng));
        var edPair = edGen.GenerateKeyPair();
        var edPriv = ((Ed25519PrivateKeyParameters)edPair.Private).GetEncoded();
        var edPub = ((Ed25519PublicKeyParameters)edPair.Public).GetEncoded();

        var mlGen = new MLDsaKeyPairGenerator();
        mlGen.Init(new MLDsaKeyGenerationParameters(rng, MLDsaParameters.ml_dsa_65));
        var mlPair = mlGen.GenerateKeyPair();
        var mlPriv = ((MLDsaPrivateKeyParameters)mlPair.Private).GetEncoded();
        var mlPub = ((MLDsaPublicKeyParameters)mlPair.Public).GetEncoded();

        return new NativeBootSigningKeyPair(edPub, edPriv, mlPub, mlPriv);
    }

    public (byte[] Ed25519Signature, byte[] MlDsa65Signature) SignHybrid(ReadOnlySpan<byte> message)
    {
        var msg = message.ToArray();

        var edSigner = new Ed25519Signer();
        edSigner.Init(forSigning: true, new Ed25519PrivateKeyParameters(_ed25519PrivateKey));
        edSigner.BlockUpdate(msg, 0, msg.Length);
        var edSig = edSigner.GenerateSignature();

        var mlPriv = MLDsaPrivateKeyParameters.FromEncoding(MLDsaParameters.ml_dsa_65, _mlDsa65PrivateKey);
        var mlSigner = new MLDsaSigner(MLDsaParameters.ml_dsa_65, deterministic: true);
        mlSigner.Init(forSigning: true, mlPriv);
        mlSigner.BlockUpdate(msg, 0, msg.Length);
        var mlSig = mlSigner.GenerateSignature();

        return (edSig, mlSig);
    }
}

/// <summary>
/// Immutable board-level PQ trust anchor holding Hybrid Ed25519 + ML-DSA-65 root public keys
/// and monotonic anti-rollback epoch register.
/// </summary>
public sealed record NativeBootTrustAnchor(
    ReadOnlyMemory<byte> Ed25519PublicKey,
    ReadOnlyMemory<byte> MlDsa65PublicKey,
    ulong LastSealedEpoch = 0)
{
    public byte[] EncodeForBootBuffer()
    {
        var total = 8 + Ed25519PublicKey.Length + MlDsa65PublicKey.Length;
        var aligned = (int)NativeBootImageCodec.AlignUp64((ulong)total);
        var buf = new byte[aligned];
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(0, 8), LastSealedEpoch);
        Ed25519PublicKey.Span.CopyTo(buf.AsSpan(8));
        MlDsa65PublicKey.Span.CopyTo(buf.AsSpan(8 + Ed25519PublicKey.Length));
        return buf;
    }

    public bool VerifyHybrid(
        ReadOnlySpan<byte> message,
        ReadOnlySpan<byte> ed25519Signature,
        ReadOnlySpan<byte> mlDsa65Signature)
    {
        if (Ed25519PublicKey.Length != NativeBootSigningKeyPair.Ed25519PublicKeyLength
            || MlDsa65PublicKey.Length != NativeBootSigningKeyPair.MlDsa65PublicKeyLength
            || ed25519Signature.Length != NativeBootSigningKeyPair.Ed25519SignatureLength
            || mlDsa65Signature.Length != NativeBootSigningKeyPair.MlDsa65SignatureLength)
        {
            return false;
        }

        try
        {
            var msg = message.ToArray();

            var edVerifier = new Ed25519Signer();
            edVerifier.Init(forSigning: false, new Ed25519PublicKeyParameters(Ed25519PublicKey.ToArray()));
            edVerifier.BlockUpdate(msg, 0, msg.Length);
            if (!edVerifier.VerifySignature(ed25519Signature.ToArray()))
            {
                return false;
            }

            var mlPub = MLDsaPublicKeyParameters.FromEncoding(MLDsaParameters.ml_dsa_65, MlDsa65PublicKey.ToArray());
            var mlVerifier = new MLDsaSigner(MLDsaParameters.ml_dsa_65, deterministic: true);
            mlVerifier.Init(forSigning: false, mlPub);
            mlVerifier.BlockUpdate(msg, 0, msg.Length);
            return mlVerifier.VerifySignature(mlDsa65Signature.ToArray());
        }
        catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException or InvalidOperationException)
        {
            return false;
        }
    }
}

public sealed record HnbiBundlePayload(
    HnbiBundleKind Kind,
    ReadOnlyMemory<byte> LbcBytes,
    ContentHash ContentHash,
    ushort Flags = 0);

public sealed record HnbiAssetPayload(
    string AssetId,
    ReadOnlyMemory<byte> Data,
    ContentHash ContentHash);

public sealed record ParsedHnbiImage(
    ushort Version,
    ushort Flags,
    ContentHash TcbBundleHash,
    HbmfBootManifest Manifest,
    ImmutableArray<HnbiBundlePayload> Bundles,
    ImmutableArray<HnbiAssetPayload> Assets);

public sealed record HnbiVerifyResult(
    bool Succeeded,
    ushort ErrorCode,
    string? ErrorReason,
    ParsedHnbiImage? Image)
{
    public static HnbiVerifyResult Ok(ParsedHnbiImage image) => new(true, 0, null, image);

    public static HnbiVerifyResult Fail(string reason) =>
        new(false, NativeKernelErrorCodes.BootVerificationFailed, reason, null);
}

/// <summary>
/// Strict fail-closed encoder and PQ verifier for <c>"HNBI"</c> v1 native boot images
/// and embedded <c>"HBMF"</c> v1 <see cref="HbmfBootManifest"/> records
/// (SPEC-OS-NATIVE-BOOT Section 2.1 + SPEC-HERMJOLLOS-MICROKERNEL-ABI Section 1.3).
/// </summary>
public static class NativeBootImageCodec
{
    public const uint HnbiMagic = 0x4942_4E48u; // "HNBI" LE
    public const uint HbmfMagic = 0x464D_4248u; // "HBMF" LE
    public const ushort FormatVersion = 1;
    public const int HnbiHeaderSize = 64;
    public const int BundleDirEntrySize = 48;
    public const int AssetDirEntrySize = 80;
    public const int MaxBundleCount = 256;
    public const int MaxServiceCount = 64;
    public const int AlignmentBytes = 64;
    public const int SignedEnvelopeHeaderSize = 12;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static ReadOnlySpan<byte> SigningDomainPrefix => "HERMJOLL-HNBI-HBMF-V1\0"u8;

    public static ulong AlignUp64(ulong value)
    {
        var rem = value & 63UL;
        return rem == 0 ? value : checked(value + (64UL - rem));
    }

    public static byte[] EncodeHbmfPayload(HbmfBootManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if (manifest.Services.IsDefaultOrEmpty || manifest.Services.Length > MaxServiceCount)
        {
            throw new ArgumentOutOfRangeException(nameof(manifest), $"HBMF requires 1..{MaxServiceCount} services.");
        }

        var totalBytes = 20 + (manifest.Services.Length * HbmfServiceEntry.ByteSize);
        var buf = new byte[totalBytes];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), HbmfMagic);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(4, 2), FormatVersion);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(6, 2), 0); // flags
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(8, 8), manifest.BootRollbackEpoch);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(16, 2), (ushort)manifest.Services.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(18, 2), 0); // reserved

        var off = 20;
        var seenServices = new HashSet<string>(StringComparer.Ordinal);
        foreach (var svc in manifest.Services)
        {
            if (string.IsNullOrWhiteSpace(svc.ServiceName) || !seenServices.Add(svc.ServiceName))
            {
                throw new ArgumentException($"HBMF service name '{svc.ServiceName}' is empty or duplicated.", nameof(manifest));
            }

            if (svc.PriorityClass != svc.InitialBudget.PriorityClass)
            {
                throw new ArgumentException($"HBMF service '{svc.ServiceName}' PriorityClass must match InitialBudget.PriorityClass.", nameof(manifest));
            }

            WriteFixedUtf8(buf.AsSpan(off, HbmfServiceEntry.NameBytes), svc.ServiceName);
            svc.CodeBundleHash.WriteTo(buf.AsSpan(off + 32, 32));
            svc.InitialBudget.WriteTo(buf.AsSpan(off + 64, HbmfBudgetSlice.ByteSize));
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(off + 104, 4), svc.DeviceGrantsMask);
            buf[off + 108] = svc.RestartPolicy;
            buf[off + 109] = svc.PriorityClass;
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(off + 110, 2), 0);
            off += HbmfServiceEntry.ByteSize;
        }

        return buf;
    }

    public static bool TryDecodeHbmfPayload(ReadOnlySpan<byte> data, out HbmfBootManifest? manifest, out string? error)
    {
        manifest = null;
        if (data.Length < 20)
        {
            error = "HBMF payload truncated (< 20 bytes).";
            return false;
        }

        if (BinaryPrimitives.ReadUInt32LittleEndian(data[0..4]) != HbmfMagic)
        {
            error = "Invalid HBMF magic.";
            return false;
        }

        if (BinaryPrimitives.ReadUInt16LittleEndian(data[4..6]) != FormatVersion)
        {
            error = "Unsupported HBMF version.";
            return false;
        }

        if (BinaryPrimitives.ReadUInt16LittleEndian(data[6..8]) != 0)
        {
            error = "Non-zero HBMF flags rejected (fail-closed).";
            return false;
        }

        var rollbackEpoch = BinaryPrimitives.ReadUInt64LittleEndian(data[8..16]);
        var serviceCount = BinaryPrimitives.ReadUInt16LittleEndian(data[16..18]);
        var reserved = BinaryPrimitives.ReadUInt16LittleEndian(data[18..20]);
        if (reserved != 0)
        {
            error = "Non-zero HBMF reserved header field rejected.";
            return false;
        }

        if (serviceCount == 0 || serviceCount > MaxServiceCount)
        {
            error = $"Invalid HBMF service_count {serviceCount}; expected 1..{MaxServiceCount}.";
            return false;
        }

        var expectedLen = 20 + (serviceCount * HbmfServiceEntry.ByteSize);
        if (data.Length != expectedLen)
        {
            error = $"HBMF payload length {data.Length} does not match expected {expectedLen}.";
            return false;
        }

        var builder = ImmutableArray.CreateBuilder<HbmfServiceEntry>(serviceCount);
        var seenServices = new HashSet<string>(StringComparer.Ordinal);
        var off = 20;
        for (var i = 0; i < serviceCount; i++)
        {
            var entrySpan = data.Slice(off, HbmfServiceEntry.ByteSize);
            if (!TryReadFixedUtf8(entrySpan[..32], out var name) || string.IsNullOrWhiteSpace(name))
            {
                error = $"HBMF service entry {i} has invalid, non-zero-padded, or empty service name.";
                return false;
            }

            if (!seenServices.Add(name))
            {
                error = $"HBMF service entry '{name}' is duplicated.";
                return false;
            }

            var hash = ContentHash.FromBytes(entrySpan.Slice(32, 32));
            if (!HbmfBudgetSlice.TryReadFrom(entrySpan.Slice(64, HbmfBudgetSlice.ByteSize), out var budget))
            {
                error = $"HBMF service entry '{name}' has invalid BudgetSlice.";
                return false;
            }

            var deviceMask = BinaryPrimitives.ReadUInt32LittleEndian(entrySpan.Slice(104, 4));
            var restartPolicy = entrySpan[108];
            var priorityClass = entrySpan[109];
            var entryReserved = BinaryPrimitives.ReadUInt16LittleEndian(entrySpan.Slice(110, 2));
            if (entryReserved != 0 || restartPolicy > 3 || priorityClass > 2 || priorityClass != budget.PriorityClass)
            {
                error = $"HBMF service entry '{name}' has invalid or inconsistent policy/priority/reserved field.";
                return false;
            }

            builder.Add(new HbmfServiceEntry(name, hash, budget, deviceMask, restartPolicy, priorityClass));
            off += HbmfServiceEntry.ByteSize;
        }

        manifest = new HbmfBootManifest(rollbackEpoch, builder.MoveToImmutable());
        error = null;
        return true;
    }

    /// <summary>
    /// Builds a 64-byte-aligned, PQ-signed <c>"HNBI"</c> v1 native boot image embedding the Tier-0 TCB,
    /// all Verdandi OS service/app <c>.lbc</c> bundles, named immutable assets, and the signed <c>"HBMF"</c> manifest.
    /// </summary>
    public static byte[] BuildSignedBootImage(
        HbmfBootManifest manifest,
        IReadOnlyList<HnbiBundlePayload> bundles,
        IReadOnlyList<HnbiAssetPayload> assets,
        NativeBootSigningKeyPair signingKey)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(bundles);
        ArgumentNullException.ThrowIfNull(assets);
        ArgumentNullException.ThrowIfNull(signingKey);

        if (bundles.Count == 0 || bundles.Count > MaxBundleCount)
        {
            throw new ArgumentOutOfRangeException(nameof(bundles), $"HNBI requires 1..{MaxBundleCount} bundles.");
        }

        if (bundles[0].Kind != HnbiBundleKind.TcbLasm)
        {
            throw new ArgumentException("Bundle 0 must be the Tier-0 TcbLasm bundle.", nameof(bundles));
        }

        var tcbHash = bundles[0].ContentHash;
        var hbmfPayload = EncodeHbmfPayload(manifest);
        var signingInput = ComputeSigningDigest(hbmfPayload, tcbHash, bundles, assets);
        var (edSig, mlSig) = signingKey.SignHybrid(signingInput);

        var signedManifestLen = SignedEnvelopeHeaderSize + hbmfPayload.Length + edSig.Length + mlSig.Length;
        var signedManifest = new byte[signedManifestLen];
        BinaryPrimitives.WriteUInt32LittleEndian(signedManifest.AsSpan(0, 4), (uint)hbmfPayload.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(signedManifest.AsSpan(4, 2), NativeBootSigningKeyPair.HybridSigAlgId);
        BinaryPrimitives.WriteUInt16LittleEndian(signedManifest.AsSpan(6, 2), (ushort)edSig.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(signedManifest.AsSpan(8, 2), (ushort)mlSig.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(signedManifest.AsSpan(10, 2), 0);
        hbmfPayload.CopyTo(signedManifest, SignedEnvelopeHeaderSize);
        edSig.CopyTo(signedManifest, SignedEnvelopeHeaderSize + hbmfPayload.Length);
        mlSig.CopyTo(signedManifest, SignedEnvelopeHeaderSize + hbmfPayload.Length + edSig.Length);

        var dirEnd = (ulong)(HnbiHeaderSize + (bundles.Count * BundleDirEntrySize) + (assets.Count * AssetDirEntrySize));
        var manifestOffset = AlignUp64(dirEnd);
        var cursor = AlignUp64(manifestOffset + (ulong)signedManifest.Length);

        var bundleOffsets = new ulong[bundles.Count];
        for (var i = 0; i < bundles.Count; i++)
        {
            bundleOffsets[i] = cursor;
            cursor = AlignUp64(cursor + (ulong)bundles[i].LbcBytes.Length);
        }

        var assetOffsets = new ulong[assets.Count];
        for (var i = 0; i < assets.Count; i++)
        {
            assetOffsets[i] = cursor;
            cursor = AlignUp64(cursor + (ulong)assets[i].Data.Length);
        }

        var image = new byte[checked((int)cursor)];

        // Header (64 bytes).
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(0, 4), HnbiMagic);
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(4, 2), FormatVersion);
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(6, 2), 0);
        BinaryPrimitives.WriteUInt64LittleEndian(image.AsSpan(8, 8), manifestOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(16, 4), (uint)signedManifest.Length);
        tcbHash.WriteTo(image.AsSpan(20, 32));
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(52, 4), (uint)bundles.Count);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(56, 4), (uint)assets.Count);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(60, 4), 0);

        // Bundle directory.
        var dirCursor = HnbiHeaderSize;
        for (var i = 0; i < bundles.Count; i++)
        {
            var b = bundles[i];
            b.ContentHash.WriteTo(image.AsSpan(dirCursor, 32));
            BinaryPrimitives.WriteUInt64LittleEndian(image.AsSpan(dirCursor + 32, 8), bundleOffsets[i]);
            BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(dirCursor + 40, 4), (uint)b.LbcBytes.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(dirCursor + 44, 2), (ushort)b.Kind);
            BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(dirCursor + 46, 2), b.Flags);
            dirCursor += BundleDirEntrySize;
        }

        // Asset directory.
        for (var i = 0; i < assets.Count; i++)
        {
            var a = assets[i];
            WriteFixedUtf8(image.AsSpan(dirCursor, 32), a.AssetId);
            a.ContentHash.WriteTo(image.AsSpan(dirCursor + 32, 32));
            BinaryPrimitives.WriteUInt64LittleEndian(image.AsSpan(dirCursor + 64, 8), assetOffsets[i]);
            BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(dirCursor + 72, 4), (uint)a.Data.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(dirCursor + 76, 4), 0);
            dirCursor += AssetDirEntrySize;
        }

        // 64-byte-aligned payloads.
        signedManifest.CopyTo(image, (int)manifestOffset);
        for (var i = 0; i < bundles.Count; i++)
        {
            bundles[i].LbcBytes.Span.CopyTo(image.AsSpan((int)bundleOffsets[i]));
        }

        for (var i = 0; i < assets.Count; i++)
        {
            assets[i].Data.Span.CopyTo(image.AsSpan((int)assetOffsets[i]));
        }

        return image;
    }

    /// <summary>
    /// Fail-closed verification of <c>"HNBI"</c> framing, SHA-256 hashes of every bundle and asset,
    /// <c>"HBMF"</c> manifest integrity, monotonic anti-rollback epoch, and Hybrid Ed25519 + ML-DSA-65 signature.
    /// </summary>
    public static HnbiVerifyResult VerifyAndParse(ReadOnlySpan<byte> imageBytes, NativeBootTrustAnchor trustAnchor)
    {
        ArgumentNullException.ThrowIfNull(trustAnchor);

        if (imageBytes.Length < HnbiHeaderSize)
        {
            return HnbiVerifyResult.Fail("HNBI image truncated (< 64 bytes).");
        }

        var magic = BinaryPrimitives.ReadUInt32LittleEndian(imageBytes[0..4]);
        if (magic != HnbiMagic)
        {
            return HnbiVerifyResult.Fail($"Invalid HNBI magic 0x{magic:X8}.");
        }

        var version = BinaryPrimitives.ReadUInt16LittleEndian(imageBytes[4..6]);
        if (version != FormatVersion)
        {
            return HnbiVerifyResult.Fail($"Unsupported HNBI version {version}; expected {FormatVersion}.");
        }

        var flags = BinaryPrimitives.ReadUInt16LittleEndian(imageBytes[6..8]);
        if (flags != 0)
        {
            return HnbiVerifyResult.Fail($"Non-zero HNBI flags 0x{flags:X4} rejected (fail-closed).");
        }

        var manifestOffset = BinaryPrimitives.ReadUInt64LittleEndian(imageBytes[8..16]);
        var manifestLength = BinaryPrimitives.ReadUInt32LittleEndian(imageBytes[16..20]);
        var tcbBundleHash = ContentHash.FromBytes(imageBytes.Slice(20, 32));
        var bundleCount = BinaryPrimitives.ReadUInt32LittleEndian(imageBytes[52..56]);
        var assetCount = BinaryPrimitives.ReadUInt32LittleEndian(imageBytes[56..60]);
        var reserved = BinaryPrimitives.ReadUInt32LittleEndian(imageBytes[60..64]);

        if (reserved != 0)
        {
            return HnbiVerifyResult.Fail("Non-zero HNBI reserved header field rejected.");
        }

        if (bundleCount == 0 || bundleCount > MaxBundleCount)
        {
            return HnbiVerifyResult.Fail($"Invalid HNBI bundle_count {bundleCount}; expected 1..{MaxBundleCount}.");
        }

        if (assetCount > 1024)
        {
            return HnbiVerifyResult.Fail($"Excessive HNBI asset_count {assetCount}.");
        }

        var imageLen = (ulong)imageBytes.Length;
        var dirEnd = (ulong)HnbiHeaderSize + ((ulong)bundleCount * BundleDirEntrySize) + ((ulong)assetCount * AssetDirEntrySize);
        if (dirEnd > imageLen)
        {
            return HnbiVerifyResult.Fail("HNBI directory extends beyond image bounds.");
        }

        if ((manifestOffset & 63UL) != 0
            || manifestOffset < dirEnd
            || manifestLength < SignedEnvelopeHeaderSize
            || manifestOffset > imageLen
            || manifestLength > imageLen - manifestOffset)
        {
            return HnbiVerifyResult.Fail("HNBI boot_manifest_offset/length invalid or unaligned.");
        }

        var payloadRanges = new List<(ulong Start, ulong End)>(1 + (int)bundleCount + (int)assetCount)
        {
            (manifestOffset, manifestOffset + manifestLength),
        };

        // Parse & SHA-256 verify bundle directory.
        var bundles = ImmutableArray.CreateBuilder<HnbiBundlePayload>((int)bundleCount);
        var serviceBundleHashes = new HashSet<ContentHash>();
        var cursor = HnbiHeaderSize;
        for (var i = 0; i < (int)bundleCount; i++)
        {
            var entry = imageBytes.Slice(cursor, BundleDirEntrySize);
            var expectedHash = ContentHash.FromBytes(entry[..32]);
            var offset = BinaryPrimitives.ReadUInt64LittleEndian(entry[32..40]);
            var length = BinaryPrimitives.ReadUInt32LittleEndian(entry[40..44]);
            var rawKind = BinaryPrimitives.ReadUInt16LittleEndian(entry[44..46]);
            var entryFlags = BinaryPrimitives.ReadUInt16LittleEndian(entry[46..48]);

            if (entryFlags != 0)
            {
                return HnbiVerifyResult.Fail($"Bundle {i} has non-zero flags 0x{entryFlags:X4}.");
            }

            if (rawKind > (ushort)HnbiBundleKind.App)
            {
                return HnbiVerifyResult.Fail($"Bundle {i} has unknown kind {rawKind}.");
            }

            if ((offset & 63UL) != 0
                || offset < dirEnd
                || length == 0
                || offset > imageLen
                || length > imageLen - offset)
            {
                return HnbiVerifyResult.Fail($"Bundle {i} offset/length invalid or not 64-byte aligned.");
            }

            var blob = imageBytes.Slice((int)offset, (int)length);
            var actualHash = LbcCodec.ComputeContainerHash(blob);
            if (actualHash != expectedHash)
            {
                return HnbiVerifyResult.Fail($"Bundle {i} SHA-256 mismatch: expected {expectedHash}, actual {actualHash}.");
            }

            var kind = (HnbiBundleKind)rawKind;
            bundles.Add(new HnbiBundlePayload(kind, blob.ToArray(), actualHash, entryFlags));
            if (i > 0 && kind != HnbiBundleKind.TcbLasm)
            {
                serviceBundleHashes.Add(actualHash);
            }

            payloadRanges.Add((offset, offset + length));
            cursor += BundleDirEntrySize;
        }

        if (bundles[0].Kind != HnbiBundleKind.TcbLasm || bundles[0].ContentHash != tcbBundleHash)
        {
            return HnbiVerifyResult.Fail("Bundle 0 does not match header tcb_bundle_hash or TcbLasm kind.");
        }

        for (var i = 1; i < bundles.Count; i++)
        {
            if (bundles[i].Kind == HnbiBundleKind.TcbLasm)
            {
                return HnbiVerifyResult.Fail($"Bundle {i} illegally claims privileged TcbLasm kind.");
            }
        }

        // Parse & SHA-256 verify asset directory.
        var assets = ImmutableArray.CreateBuilder<HnbiAssetPayload>((int)assetCount);
        var seenAssetIds = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < (int)assetCount; i++)
        {
            var entry = imageBytes.Slice(cursor, AssetDirEntrySize);
            if (!TryReadFixedUtf8(entry[..32], out var assetId) || string.IsNullOrWhiteSpace(assetId))
            {
                return HnbiVerifyResult.Fail($"Asset {i} has invalid, non-zero-padded, or empty ID.");
            }

            if (!seenAssetIds.Add(assetId))
            {
                return HnbiVerifyResult.Fail($"Asset '{assetId}' is duplicated.");
            }

            var expectedHash = ContentHash.FromBytes(entry[32..64]);
            var offset = BinaryPrimitives.ReadUInt64LittleEndian(entry[64..72]);
            var length = BinaryPrimitives.ReadUInt32LittleEndian(entry[72..76]);
            var entryRes = BinaryPrimitives.ReadUInt32LittleEndian(entry[76..80]);

            if (entryRes != 0)
            {
                return HnbiVerifyResult.Fail($"Asset {i} has non-zero reserved field.");
            }

            if ((offset & 63UL) != 0
                || offset < dirEnd
                || offset > imageLen
                || length > imageLen - offset)
            {
                return HnbiVerifyResult.Fail($"Asset {i} offset/length invalid or not 64-byte aligned.");
            }

            var blob = imageBytes.Slice((int)offset, (int)length);
            var actualHash = ContentHash.ComputeSha256(blob);
            if (actualHash != expectedHash)
            {
                return HnbiVerifyResult.Fail($"Asset '{assetId}' SHA-256 mismatch.");
            }

            assets.Add(new HnbiAssetPayload(assetId, blob.ToArray(), actualHash));
            payloadRanges.Add((offset, offset + length));
            cursor += AssetDirEntrySize;
        }

        // Verify strictly non-overlapping payload ranges, zero-valued 64-byte alignment padding, and zero unverified trailing bytes.
        payloadRanges.Sort(static (a, b) => a.Start.CompareTo(b.Start));
        var prevEnd = dirEnd;
        for (var i = 0; i < payloadRanges.Count; i++)
        {
            var (start, end) = payloadRanges[i];
            if (start < prevEnd)
            {
                return HnbiVerifyResult.Fail("HNBI contains overlapping payload ranges.");
            }

            var expectedStart = AlignUp64(prevEnd);
            if (start != expectedStart)
            {
                return HnbiVerifyResult.Fail("HNBI contains unverified gap between payloads.");
            }

            if (!IsAllZero(imageBytes.Slice((int)prevEnd, (int)(start - prevEnd))))
            {
                return HnbiVerifyResult.Fail("HNBI contains non-zero alignment padding bytes.");
            }

            prevEnd = end;
        }

        var expectedTotalLength = AlignUp64(prevEnd);
        if (imageLen != expectedTotalLength)
        {
            return HnbiVerifyResult.Fail("HNBI contains unverified trailing bytes.");
        }

        if (!IsAllZero(imageBytes.Slice((int)prevEnd, (int)(expectedTotalLength - prevEnd))))
        {
            return HnbiVerifyResult.Fail("HNBI contains non-zero trailing alignment padding bytes.");
        }

        // Parse signed HBMF envelope.
        var env = imageBytes.Slice((int)manifestOffset, (int)manifestLength);
        var payloadLen = BinaryPrimitives.ReadUInt32LittleEndian(env[0..4]);
        var sigAlg = BinaryPrimitives.ReadUInt16LittleEndian(env[4..6]);
        var edLen = BinaryPrimitives.ReadUInt16LittleEndian(env[6..8]);
        var mlLen = BinaryPrimitives.ReadUInt16LittleEndian(env[8..10]);
        var envRes = BinaryPrimitives.ReadUInt16LittleEndian(env[10..12]);

        if (envRes != 0
            || sigAlg != NativeBootSigningKeyPair.HybridSigAlgId
            || edLen != NativeBootSigningKeyPair.Ed25519SignatureLength
            || mlLen != NativeBootSigningKeyPair.MlDsa65SignatureLength)
        {
            return HnbiVerifyResult.Fail("HBMF signed envelope has unsupported signature algorithm or invalid lengths.");
        }

        if ((ulong)SignedEnvelopeHeaderSize + payloadLen + edLen + mlLen != (ulong)env.Length)
        {
            return HnbiVerifyResult.Fail("HBMF signed envelope length mismatch.");
        }

        var hbmfPayload = env.Slice(SignedEnvelopeHeaderSize, (int)payloadLen);
        var edSig = env.Slice(SignedEnvelopeHeaderSize + (int)payloadLen, edLen);
        var mlSig = env.Slice(SignedEnvelopeHeaderSize + (int)payloadLen + edLen, mlLen);

        if (!TryDecodeHbmfPayload(hbmfPayload, out var manifest, out var hbmfErr) || manifest is null)
        {
            return HnbiVerifyResult.Fail(hbmfErr ?? "Invalid HBMF payload.");
        }

        // Anti-rollback monotonic check.
        if (manifest.BootRollbackEpoch < trustAnchor.LastSealedEpoch)
        {
            return HnbiVerifyResult.Fail(
                $"Anti-rollback violation: manifest epoch {manifest.BootRollbackEpoch} < trust anchor epoch {trustAnchor.LastSealedEpoch}.");
        }

        // Verify Hybrid Ed25519 + ML-DSA-65 signature covering HBMF + TCB hash + all bundle & asset hashes.
        var builtBundles = bundles.MoveToImmutable();
        var builtAssets = assets.MoveToImmutable();
        var signingDigest = ComputeSigningDigest(hbmfPayload, tcbBundleHash, builtBundles, builtAssets);
        if (!trustAnchor.VerifyHybrid(signingDigest, edSig, mlSig))
        {
            return HnbiVerifyResult.Fail("Hybrid Ed25519 + ML-DSA-65 BootManifest signature verification failed.");
        }

        // Ensure every service in HBMF maps strictly to a verified non-TCB bundle in HNBI (never Bundle 0 TcbLasm!).
        foreach (var svc in manifest.Services)
        {
            if (!serviceBundleHashes.Contains(svc.CodeBundleHash))
            {
                return HnbiVerifyResult.Fail($"HBMF service '{svc.ServiceName}' references bundle {svc.CodeBundleHash} absent from verified non-TCB HNBI bundles.");
            }
        }

        return HnbiVerifyResult.Ok(new ParsedHnbiImage(
            version,
            flags,
            tcbBundleHash,
            manifest,
            builtBundles,
            builtAssets));
    }

    private static byte[] ComputeSigningDigest(
        ReadOnlySpan<byte> hbmfPayload,
        ContentHash tcbBundleHash,
        IReadOnlyList<HnbiBundlePayload> bundles,
        IReadOnlyList<HnbiAssetPayload> assets)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> scratch = stackalloc byte[36];

        hasher.AppendData(SigningDomainPrefix);
        BinaryPrimitives.WriteUInt32LittleEndian(scratch[..4], (uint)hbmfPayload.Length);
        hasher.AppendData(scratch[..4]);
        hasher.AppendData(hbmfPayload);

        tcbBundleHash.WriteTo(scratch[..32]);
        hasher.AppendData(scratch[..32]);

        BinaryPrimitives.WriteUInt32LittleEndian(scratch[..4], (uint)bundles.Count);
        hasher.AppendData(scratch[..4]);
        for (var i = 0; i < bundles.Count; i++)
        {
            bundles[i].ContentHash.WriteTo(scratch[..32]);
            BinaryPrimitives.WriteUInt16LittleEndian(scratch.Slice(32, 2), (ushort)bundles[i].Kind);
            hasher.AppendData(scratch[..34]);
        }

        BinaryPrimitives.WriteUInt32LittleEndian(scratch[..4], (uint)assets.Count);
        hasher.AppendData(scratch[..4]);
        for (var i = 0; i < assets.Count; i++)
        {
            scratch[..32].Clear();
            WriteFixedUtf8(scratch[..32], assets[i].AssetId);
            hasher.AppendData(scratch[..32]);
            assets[i].ContentHash.WriteTo(scratch[..32]);
            hasher.AppendData(scratch[..32]);
        }

        return hasher.GetHashAndReset();
    }

    private static void WriteFixedUtf8(Span<byte> dest, string value)
    {
        dest.Clear();
        var bytes = Encoding.UTF8.GetBytes(value);
        var len = Math.Min(bytes.Length, dest.Length);
        bytes.AsSpan(0, len).CopyTo(dest);
    }

    private static bool TryReadFixedUtf8(ReadOnlySpan<byte> src, out string value)
    {
        var end = src.IndexOf((byte)0);
        if (end >= 0)
        {
            if (!IsAllZero(src[(end + 1)..]))
            {
                value = string.Empty;
                return false;
            }
        }

        var slice = end >= 0 ? src[..end] : src;
        try
        {
            value = StrictUtf8.GetString(slice);
            return true;
        }
        catch (DecoderFallbackException)
        {
            value = string.Empty;
            return false;
        }
    }

    private static bool IsAllZero(ReadOnlySpan<byte> span)
    {
        for (var i = 0; i < span.Length; i++)
        {
            if (span[i] != 0)
            {
                return false;
            }
        }

        return true;
    }
}
