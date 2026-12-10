using System.Buffers.Binary;
using System.Security.Cryptography;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;

namespace Hermjoll.Network.CacheEngine.Store;

/// <summary>
/// Post-quantum agile signing and verification supporting Ed25519, FIPS 204 ML-DSA-65,
/// and Hybrid Ed25519 + ML-DSA-65 via BouncyCastle.Cryptography.
/// </summary>
public sealed class SigningKeyPair
{
    public const int Ed25519PublicKeyLength = 32;
    public const int Ed25519PrivateKeyLength = 32;
    public const int Ed25519SignatureLength = 64;

    public const int MlDsa65PublicKeyLength = 1952;
    public const int MlDsa65SignatureLength = 3309;

    public const int HybridPublicKeyLength = Ed25519PublicKeyLength + MlDsa65PublicKeyLength;
    public const int HybridSignatureLength = Ed25519SignatureLength + MlDsa65SignatureLength;

    public const int SlhDsaSha2128sPublicKeyLength = 32;
    public const int SlhDsaSha2128sSignatureLength = 7856;

    private static ReadOnlySpan<byte> SignerIdHintDomain => "HERMJOLL-SIGNER-ID-V1\0"u8;

    private readonly byte[] _publicKey;
    private readonly byte[] _privateKey;

    private SigningKeyPair(SigAlg algorithm, byte[] publicKey, byte[] privateKey)
    {
        Algorithm = algorithm;
        _publicKey = publicKey;
        _privateKey = privateKey;
        SignerIdHint = ComputeSignerIdHint(algorithm, publicKey);
    }

    public SigAlg Algorithm { get; }

    public ReadOnlyMemory<byte> PublicKey => _publicKey;

    public ulong SignerIdHint { get; }

    public byte[] GetPublicKeyCopy() => (byte[])_publicKey.Clone();

    public byte[] GetPrivateKeyCopy() => (byte[])_privateKey.Clone();

    public static bool TryGetExpectedLengths(SigAlg algorithm, out int publicKeyLength, out int signatureLength)
    {
        switch (algorithm)
        {
            case SigAlg.Ed25519:
                publicKeyLength = Ed25519PublicKeyLength;
                signatureLength = Ed25519SignatureLength;
                return true;
            case SigAlg.MlDsa65:
                publicKeyLength = MlDsa65PublicKeyLength;
                signatureLength = MlDsa65SignatureLength;
                return true;
            case SigAlg.HybridEd25519MlDsa65:
                publicKeyLength = HybridPublicKeyLength;
                signatureLength = HybridSignatureLength;
                return true;
            case SigAlg.SlhDsaSha2128s:
                publicKeyLength = SlhDsaSha2128sPublicKeyLength;
                signatureLength = SlhDsaSha2128sSignatureLength;
                return true;
            default:
                publicKeyLength = 0;
                signatureLength = 0;
                return false;
        }
    }

    public static ulong ComputeSignerIdHint(SigAlg algorithm, ReadOnlySpan<byte> publicKey)
    {
        Span<byte> algBytes = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(algBytes, (ushort)algorithm);

        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hasher.AppendData(SignerIdHintDomain);
        hasher.AppendData(algBytes);
        hasher.AppendData(publicKey);

        Span<byte> digest = stackalloc byte[32];
        hasher.GetHashAndReset(digest);
        return BinaryPrimitives.ReadUInt64LittleEndian(digest[..8]);
    }

    public static SigningKeyPair Generate(SigAlg algorithm, SecureRandom? random = null)
    {
        var rng = random ?? new SecureRandom();
        return algorithm switch
        {
            SigAlg.Ed25519 => GenerateEd25519(rng),
            SigAlg.MlDsa65 => GenerateMlDsa65(rng),
            SigAlg.HybridEd25519MlDsa65 => GenerateHybrid(rng),
            _ => throw new StoreException(StoreErrorCode.UnsupportedAlgorithm, $"Signature algorithm '{algorithm}' is not supported for key generation."),
        };
    }

    /// <summary>
    /// Reconstructs a <see cref="SigningKeyPair"/> from persisted raw public and private key bytes,
    /// validating key lengths and performing a sign/verify consistency self-check before returning.
    /// </summary>
    public static SigningKeyPair FromKeyBytes(
        SigAlg algorithm,
        ReadOnlySpan<byte> publicKey,
        ReadOnlySpan<byte> privateKey)
    {
        if (!TryGetExpectedLengths(algorithm, out var expectedPubLen, out _) ||
            algorithm is not (SigAlg.Ed25519 or SigAlg.MlDsa65 or SigAlg.HybridEd25519MlDsa65))
        {
            throw new StoreException(StoreErrorCode.UnsupportedAlgorithm, $"Signature algorithm '{algorithm}' is not supported.");
        }

        if (publicKey.Length != expectedPubLen || privateKey.IsEmpty)
        {
            throw new StoreException(StoreErrorCode.InvalidSignature, $"Invalid persisted key lengths for '{algorithm}'.");
        }

        if (algorithm == SigAlg.Ed25519 && privateKey.Length != Ed25519PrivateKeyLength)
        {
            throw new StoreException(StoreErrorCode.InvalidSignature, "Invalid Ed25519 private key length.");
        }

        if (algorithm == SigAlg.HybridEd25519MlDsa65 && privateKey.Length <= Ed25519PrivateKeyLength)
        {
            throw new StoreException(StoreErrorCode.InvalidSignature, "Invalid hybrid private key length.");
        }

        var candidate = new SigningKeyPair(algorithm, publicKey.ToArray(), privateKey.ToArray());
        ReadOnlySpan<byte> probe = "HERMJOLL-KEY-SELFCHECK-V1\0"u8;
        byte[] sig;
        try
        {
            sig = candidate.Sign(probe);
        }
        catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException)
        {
            throw new StoreException(StoreErrorCode.InvalidSignature, $"Persisted '{algorithm}' private key failed self-check.", ex);
        }

        if (!Verify(algorithm, candidate.PublicKey.Span, probe, sig))
        {
            throw new StoreException(StoreErrorCode.InvalidSignature, $"Persisted '{algorithm}' public/private key pair mismatch.");
        }

        return candidate;
    }

    public byte[] Sign(ReadOnlySpan<byte> message)
    {
        return Algorithm switch
        {
            SigAlg.Ed25519 => SignEd25519(_privateKey, message),
            SigAlg.MlDsa65 => SignMlDsa65(_privateKey, message),
            SigAlg.HybridEd25519MlDsa65 => SignHybrid(_privateKey, message),
            _ => throw new StoreException(StoreErrorCode.UnsupportedAlgorithm, $"Signature algorithm '{Algorithm}' is not supported."),
        };
    }

    public static bool Verify(
        SigAlg algorithm,
        ReadOnlySpan<byte> publicKey,
        ReadOnlySpan<byte> message,
        ReadOnlySpan<byte> signature)
    {
        if (!TryGetExpectedLengths(algorithm, out var expectedPubLen, out var expectedSigLen))
        {
            return false;
        }

        if (publicKey.Length != expectedPubLen || signature.Length != expectedSigLen)
        {
            return false;
        }

        return algorithm switch
        {
            SigAlg.Ed25519 => VerifyEd25519(publicKey, message, signature),
            SigAlg.MlDsa65 => VerifyMlDsa65(publicKey, message, signature),
            SigAlg.HybridEd25519MlDsa65 =>
                VerifyEd25519(publicKey[..Ed25519PublicKeyLength], message, signature[..Ed25519SignatureLength]) &&
                VerifyMlDsa65(publicKey[Ed25519PublicKeyLength..], message, signature[Ed25519SignatureLength..]),
            _ => false,
        };
    }

    private static SigningKeyPair GenerateEd25519(SecureRandom rng)
    {
        var gen = new Ed25519KeyPairGenerator();
        gen.Init(new Ed25519KeyGenerationParameters(rng));
        var pair = gen.GenerateKeyPair();
        var pub = ((Ed25519PublicKeyParameters)pair.Public).GetEncoded();
        var priv = ((Ed25519PrivateKeyParameters)pair.Private).GetEncoded();
        return new SigningKeyPair(SigAlg.Ed25519, pub, priv);
    }

    private static SigningKeyPair GenerateMlDsa65(SecureRandom rng)
    {
        var gen = new MLDsaKeyPairGenerator();
        gen.Init(new MLDsaKeyGenerationParameters(rng, MLDsaParameters.ml_dsa_65));
        var pair = gen.GenerateKeyPair();
        var pub = ((MLDsaPublicKeyParameters)pair.Public).GetEncoded();
        var priv = ((MLDsaPrivateKeyParameters)pair.Private).GetEncoded();
        return new SigningKeyPair(SigAlg.MlDsa65, pub, priv);
    }

    private static SigningKeyPair GenerateHybrid(SecureRandom rng)
    {
        var ed = GenerateEd25519(rng);
        var ml = GenerateMlDsa65(rng);

        var pub = new byte[HybridPublicKeyLength];
        ed._publicKey.CopyTo(pub, 0);
        ml._publicKey.CopyTo(pub, Ed25519PublicKeyLength);

        var priv = new byte[Ed25519PrivateKeyLength + ml._privateKey.Length];
        ed._privateKey.CopyTo(priv, 0);
        ml._privateKey.CopyTo(priv, Ed25519PrivateKeyLength);

        return new SigningKeyPair(SigAlg.HybridEd25519MlDsa65, pub, priv);
    }

    private static byte[] SignEd25519(byte[] privateKeyBytes, ReadOnlySpan<byte> message)
    {
        var signer = new Ed25519Signer();
        signer.Init(forSigning: true, new Ed25519PrivateKeyParameters(privateKeyBytes));
        var msg = message.ToArray();
        signer.BlockUpdate(msg, 0, msg.Length);
        return signer.GenerateSignature();
    }

    private static bool VerifyEd25519(ReadOnlySpan<byte> publicKeyBytes, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature)
    {
        try
        {
            var signer = new Ed25519Signer();
            signer.Init(forSigning: false, new Ed25519PublicKeyParameters(publicKeyBytes.ToArray()));
            var msg = message.ToArray();
            signer.BlockUpdate(msg, 0, msg.Length);
            return signer.VerifySignature(signature.ToArray());
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static byte[] SignMlDsa65(byte[] privateKeyBytes, ReadOnlySpan<byte> message)
    {
        var privParams = MLDsaPrivateKeyParameters.FromEncoding(MLDsaParameters.ml_dsa_65, privateKeyBytes);
        var signer = new MLDsaSigner(MLDsaParameters.ml_dsa_65, deterministic: true);
        signer.Init(forSigning: true, privParams);
        var msg = message.ToArray();
        signer.BlockUpdate(msg, 0, msg.Length);
        return signer.GenerateSignature();
    }

    private static bool VerifyMlDsa65(ReadOnlySpan<byte> publicKeyBytes, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature)
    {
        try
        {
            var pubParams = MLDsaPublicKeyParameters.FromEncoding(MLDsaParameters.ml_dsa_65, publicKeyBytes.ToArray());
            var signer = new MLDsaSigner(MLDsaParameters.ml_dsa_65, deterministic: true);
            signer.Init(forSigning: false, pubParams);
            var msg = message.ToArray();
            signer.BlockUpdate(msg, 0, msg.Length);
            return signer.VerifySignature(signature.ToArray());
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static byte[] SignHybrid(byte[] privateKeyBytes, ReadOnlySpan<byte> message)
    {
        var edPriv = privateKeyBytes[..Ed25519PrivateKeyLength];
        var mlPriv = privateKeyBytes[Ed25519PrivateKeyLength..];
        var edSig = SignEd25519(edPriv, message);
        var mlSig = SignMlDsa65(mlPriv, message);

        var combined = new byte[HybridSignatureLength];
        edSig.CopyTo(combined, 0);
        mlSig.CopyTo(combined, Ed25519SignatureLength);
        return combined;
    }
}
