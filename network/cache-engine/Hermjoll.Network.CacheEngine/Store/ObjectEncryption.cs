using System.Buffers.Binary;
using System.Security.Cryptography;
using Laeradr.Isa.Model;

namespace Hermjoll.Network.CacheEngine.Store;

/// <summary>
/// Unforgeable 68-byte read capability for ciphertext-addressed private HermjollObjects:
/// (ciphertext_hash [32 B], key [32 B], cipher_id [1 B], key_mode [1 B], flags [2 B]).
/// </summary>
public readonly record struct ReadCap(
    ContentHash Hash,
    ulong Key0,
    ulong Key1,
    ulong Key2,
    ulong Key3,
    CipherId CipherId,
    KeyMode KeyMode,
    ushort Flags)
{
    public const int ByteLength = 68;
    public const int KeyByteLength = 32;

    public static ReadCap FromKeyBytes(
        ContentHash hash,
        ReadOnlySpan<byte> key,
        CipherId cipherId,
        KeyMode keyMode,
        ushort flags = 0)
    {
        if (key.Length != KeyByteLength)
        {
            throw new ArgumentException($"AEAD key must be exactly {KeyByteLength} bytes.", nameof(key));
        }

        return new ReadCap(
            hash,
            BinaryPrimitives.ReadUInt64LittleEndian(key[0..8]),
            BinaryPrimitives.ReadUInt64LittleEndian(key[8..16]),
            BinaryPrimitives.ReadUInt64LittleEndian(key[16..24]),
            BinaryPrimitives.ReadUInt64LittleEndian(key[24..32]),
            cipherId,
            keyMode,
            flags);
    }

    public void WriteKeyTo(Span<byte> destination)
    {
        if (destination.Length < KeyByteLength)
        {
            throw new ArgumentException($"Destination must be at least {KeyByteLength} bytes.", nameof(destination));
        }

        BinaryPrimitives.WriteUInt64LittleEndian(destination[0..8], Key0);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[8..16], Key1);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[16..24], Key2);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[24..32], Key3);
    }

    public void WriteTo(Span<byte> destination)
    {
        if (destination.Length < ByteLength)
        {
            throw new ArgumentException($"Destination must be at least {ByteLength} bytes.", nameof(destination));
        }

        Hash.WriteTo(destination[0..32]);
        WriteKeyTo(destination[32..64]);
        destination[64] = (byte)CipherId;
        destination[65] = (byte)KeyMode;
        BinaryPrimitives.WriteUInt16LittleEndian(destination[66..68], Flags);
    }

    public static ReadCap FromBytes(ReadOnlySpan<byte> source)
    {
        if (source.Length != ByteLength)
        {
            throw new ArgumentException($"ReadCap requires exactly {ByteLength} bytes.", nameof(source));
        }

        return FromKeyBytes(
            ContentHash.FromBytes(source[0..32]),
            source[32..64],
            (CipherId)source[64],
            (KeyMode)source[65],
            BinaryPrimitives.ReadUInt16LittleEndian(source[66..68]));
    }
}

/// <summary>
/// Ciphertext-addressed AEAD encryption and decryption for private HermjollObjects.
/// Binds the outer 32-byte HermjollObject header as Associated Data (AAD).
/// </summary>
public static class ObjectEncryption
{
    public const int NonceLength = 12;
    public const int TagLength = 16;
    public const int EncryptedBodyHeaderLength = 4;
    public const int MaxInnerEnvelopeSize = HermjollObjectCodec.MaxBodySize - EncryptedBodyHeaderLength - NonceLength - TagLength;

    private static ReadOnlySpan<byte> ConvergentKeyDomain => "HERMJOLL-CONV-KEY-V1\0"u8;
    private static ReadOnlySpan<byte> ConvergentNonceDomain => "HERMJOLL-CONV-NONCE-V1\0"u8;

    public static (HermjollObject EncryptedObject, ReadCap Capability) Encrypt(
        HermjollObject plaintextObject,
        CipherId cipherId = CipherId.ChaCha20Poly1305,
        KeyMode keyMode = KeyMode.Random,
        ReadOnlySpan<byte> ownerDomainSalt = default,
        ReadOnlySpan<byte> explicitNonce = default)
    {
        ArgumentNullException.ThrowIfNull(plaintextObject);

        if (cipherId is not (CipherId.ChaCha20Poly1305 or CipherId.Aes256Gcm))
        {
            throw new StoreException(StoreErrorCode.UnsupportedAlgorithm, $"Unsupported AEAD cipher '{cipherId}'.");
        }

        var innerBytes = plaintextObject.RawEnvelope.Span;
        if (innerBytes.Length > MaxInnerEnvelopeSize)
        {
            throw new StoreException(StoreErrorCode.InvalidEnvelope, $"Inner envelope length {innerBytes.Length} exceeds encrypted maximum {MaxInnerEnvelopeSize} bytes.");
        }

        Span<byte> key = stackalloc byte[ReadCap.KeyByteLength];
        Span<byte> nonce = stackalloc byte[NonceLength];

        if (keyMode == KeyMode.Random)
        {
            RandomNumberGenerator.Fill(key);
            if (explicitNonce.IsEmpty)
            {
                RandomNumberGenerator.Fill(nonce);
            }
            else if (explicitNonce.Length == NonceLength)
            {
                explicitNonce.CopyTo(nonce);
            }
            else
            {
                throw new ArgumentException($"Explicit nonce must be {NonceLength} bytes.", nameof(explicitNonce));
            }
        }
        else if (keyMode == KeyMode.Convergent)
        {
            using (var keyHasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                keyHasher.AppendData(ConvergentKeyDomain);
                keyHasher.AppendData(ownerDomainSalt);
                keyHasher.AppendData(innerBytes);
                keyHasher.GetHashAndReset(key);
            }

            if (explicitNonce.IsEmpty)
            {
                Span<byte> nonceDigest = stackalloc byte[32];
                using var nonceHasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                nonceHasher.AppendData(ConvergentNonceDomain);
                nonceHasher.AppendData(key);
                nonceHasher.AppendData(innerBytes);
                nonceHasher.GetHashAndReset(nonceDigest);
                nonceDigest[..NonceLength].CopyTo(nonce);
            }
            else if (explicitNonce.Length == NonceLength)
            {
                explicitNonce.CopyTo(nonce);
            }
            else
            {
                throw new ArgumentException($"Explicit nonce must be {NonceLength} bytes.", nameof(explicitNonce));
            }
        }
        else
        {
            throw new StoreException(StoreErrorCode.InvalidEnvelope, $"Unsupported key_mode '{keyMode}'.");
        }

        var payloadLength = EncryptedBodyHeaderLength + NonceLength + innerBytes.Length + TagLength;
        var outerEnvelope = new byte[HermjollObjectCodec.HeaderSize + payloadLength];

        HermjollObjectCodec.WriteHeader(
            outerEnvelope,
            new HermjollObjectHeader(
                HermjollObjectHeader.CurrentVersion,
                HashAlg.Sha256,
                plaintextObject.Header.Kind,
                ObjectFlags.Encrypted,
                LinkCount: 0,
                PayloadLength: (uint)payloadLength,
                LogicalSize: plaintextObject.Header.LogicalSize,
                SchemaOrCodecTag: (uint)cipherId,
                Reserved: 0));

        var bodyOffset = HermjollObjectCodec.HeaderSize;
        outerEnvelope[bodyOffset] = (byte)cipherId;
        outerEnvelope[bodyOffset + 1] = (byte)keyMode;
        BinaryPrimitives.WriteUInt16LittleEndian(outerEnvelope.AsSpan(bodyOffset + 2, 2), 0);
        nonce.CopyTo(outerEnvelope.AsSpan(bodyOffset + 4, NonceLength));

        var ciphertextSpan = outerEnvelope.AsSpan(bodyOffset + 4 + NonceLength, innerBytes.Length);
        var tagSpan = outerEnvelope.AsSpan(bodyOffset + 4 + NonceLength + innerBytes.Length, TagLength);
        var aadSpan = outerEnvelope.AsSpan(0, HermjollObjectCodec.HeaderSize);

        EncryptAead(cipherId, key, nonce, innerBytes, ciphertextSpan, tagSpan, aadSpan);

        var encryptedObject = HermjollObjectCodec.WrapEncryptedEnvelope(outerEnvelope);
        var cap = ReadCap.FromKeyBytes(encryptedObject.Hash, key, cipherId, keyMode);
        return (encryptedObject, cap);
    }

    public static HermjollObject Decrypt(HermjollObject encryptedObject, ReadCap capability)
    {
        ArgumentNullException.ThrowIfNull(encryptedObject);

        if (!encryptedObject.IsEncrypted)
        {
            throw new StoreException(StoreErrorCode.DecryptionFailed, "Object is not marked ENCRYPTED.");
        }

        if (encryptedObject.Hash != capability.Hash)
        {
            throw new StoreException(StoreErrorCode.DecryptionFailed, "ReadCap hash does not match encrypted object hash.");
        }

        var payload = encryptedObject.Payload.Span;
        if (payload.Length < EncryptedBodyHeaderLength + NonceLength + TagLength)
        {
            throw new StoreException(StoreErrorCode.DecryptionFailed, "Encrypted payload is truncated.");
        }

        var cipherId = (CipherId)payload[0];
        var keyMode = (KeyMode)payload[1];
        var reserved = BinaryPrimitives.ReadUInt16LittleEndian(payload[2..4]);
        if (reserved != 0 || cipherId != capability.CipherId || keyMode != capability.KeyMode)
        {
            throw new StoreException(StoreErrorCode.DecryptionFailed, "Encrypted body header metadata mismatch.");
        }

        var nonce = payload.Slice(4, NonceLength);
        var ciphertextLen = payload.Length - EncryptedBodyHeaderLength - NonceLength - TagLength;
        var ciphertext = payload.Slice(4 + NonceLength, ciphertextLen);
        var tag = payload.Slice(4 + NonceLength + ciphertextLen, TagLength);
        var aad = encryptedObject.RawEnvelope.Span[..HermjollObjectCodec.HeaderSize];

        Span<byte> key = stackalloc byte[ReadCap.KeyByteLength];
        capability.WriteKeyTo(key);

        var plaintext = new byte[ciphertextLen];
        try
        {
            DecryptAead(cipherId, key, nonce, ciphertext, tag, plaintext, aad);
        }
        catch (CryptographicException ex)
        {
            throw new StoreException(StoreErrorCode.DecryptionFailed, "AEAD authentication failed during decryption.", ex);
        }

        return HermjollObjectCodec.Decode(plaintext);
    }

    internal static void EncryptAead(
        CipherId cipherId,
        ReadOnlySpan<byte> key,
        ReadOnlySpan<byte> nonce,
        ReadOnlySpan<byte> plaintext,
        Span<byte> ciphertext,
        Span<byte> tag,
        ReadOnlySpan<byte> aad)
    {
        switch (cipherId)
        {
            case CipherId.ChaCha20Poly1305:
                using (var aead = new ChaCha20Poly1305(key))
                {
                    aead.Encrypt(nonce, plaintext, ciphertext, tag, aad);
                }

                break;
            case CipherId.Aes256Gcm:
                using (var aead = new AesGcm(key, TagLength))
                {
                    aead.Encrypt(nonce, plaintext, ciphertext, tag, aad);
                }

                break;
            default:
                throw new StoreException(StoreErrorCode.UnsupportedAlgorithm, $"Unsupported AEAD cipher '{cipherId}'.");
        }
    }

    internal static void DecryptAead(
        CipherId cipherId,
        ReadOnlySpan<byte> key,
        ReadOnlySpan<byte> nonce,
        ReadOnlySpan<byte> ciphertext,
        ReadOnlySpan<byte> tag,
        Span<byte> plaintext,
        ReadOnlySpan<byte> aad)
    {
        switch (cipherId)
        {
            case CipherId.ChaCha20Poly1305:
                using (var aead = new ChaCha20Poly1305(key))
                {
                    aead.Decrypt(nonce, ciphertext, tag, plaintext, aad);
                }

                break;
            case CipherId.Aes256Gcm:
                using (var aead = new AesGcm(key, TagLength))
                {
                    aead.Decrypt(nonce, ciphertext, tag, plaintext, aad);
                }

                break;
            default:
                throw new StoreException(StoreErrorCode.UnsupportedAlgorithm, $"Unsupported AEAD cipher '{cipherId}'.");
        }
    }
}
