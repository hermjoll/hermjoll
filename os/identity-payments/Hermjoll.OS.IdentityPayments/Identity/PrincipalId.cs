using System.Buffers;
using System.Security.Cryptography;
using Hermjoll.Network.CacheEngine.Store;
using Laeradr.Isa.Model;

namespace Hermjoll.OS.IdentityPayments.Identity;

/// <summary>
/// Immutable 32-byte canonical self-certifying identifier for every Domain and Persona:
/// SHA-256("hermjoll:principal:v1\0" || principal_kind_u8 || sig_alg_u8 || genesis_root_pubkey_bytes || creation_nonce_16B).
/// </summary>
public readonly record struct PrincipalId(ContentHash Value)
{
    public const int ByteLength = ContentHash.ByteLength;
    public const int CreationNonceLength = 16;

    // Human-friendly 32-character lowercase Crockford-style base32 alphabet (excludes i, l, o, u).
    private const string ShortBase32Alphabet = "0123456789abcdefghjkmnpqrstvwxyz";

    private static ReadOnlySpan<byte> PrincipalDomain => "hermjoll:principal:v1\0"u8;

    public static PrincipalId Zero => default;

    public bool IsZero => Value == ContentHash.Zero;

    /// <summary>
    /// Derives a permanent self-certifying PrincipalId from immutable genesis parameters.
    /// </summary>
    public static PrincipalId Derive(
        PrincipalKind kind,
        SigAlg sigAlg,
        ReadOnlySpan<byte> genesisRootPublicKey,
        ReadOnlySpan<byte> creationNonce16)
    {
        if (kind is not (PrincipalKind.Domain or PrincipalKind.Persona))
        {
            throw new ArgumentOutOfRangeException(nameof(kind), kind, "PrincipalKind must be Domain (0x01) or Persona (0x02).");
        }

        if (genesisRootPublicKey.IsEmpty)
        {
            throw new ArgumentException("Genesis root public key cannot be empty.", nameof(genesisRootPublicKey));
        }

        if (creationNonce16.Length != CreationNonceLength)
        {
            throw new ArgumentException($"Creation nonce must be exactly {CreationNonceLength} bytes.", nameof(creationNonce16));
        }

        var totalLen = PrincipalDomain.Length + 2 + genesisRootPublicKey.Length + CreationNonceLength;
        byte[]? rented = null;
        Span<byte> buffer = totalLen <= 512
            ? stackalloc byte[totalLen]
            : (rented = ArrayPool<byte>.Shared.Rent(totalLen)).AsSpan(0, totalLen);

        try
        {
            var cursor = 0;
            PrincipalDomain.CopyTo(buffer[cursor..]);
            cursor += PrincipalDomain.Length;
            buffer[cursor++] = (byte)kind;
            buffer[cursor++] = (byte)sigAlg;
            genesisRootPublicKey.CopyTo(buffer[cursor..]);
            cursor += genesisRootPublicKey.Length;
            creationNonce16.CopyTo(buffer[cursor..]);

            Span<byte> digest = stackalloc byte[ByteLength];
            SHA256.HashData(buffer, digest);
            return new PrincipalId(ContentHash.FromBytes(digest));
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    public static PrincipalId FromBytes(ReadOnlySpan<byte> bytes) => new(ContentHash.FromBytes(bytes));

    public void WriteTo(Span<byte> destination) => Value.WriteTo(destination);

    public string ToHexString() => Value.ToHexString();

    /// <summary>
    /// Formats a Zooko-safe 40-bit short base32 fingerprint in "xxxx-xxxx" form (e.g., "7k4m-9p2q").
    /// </summary>
    public string ToShortFingerprint()
    {
        Span<byte> bytes = stackalloc byte[ByteLength];
        Value.WriteTo(bytes);

        // Extract 40 bits (5 bytes) as 8 x 5-bit groups.
        ulong bits =
            ((ulong)bytes[0] << 32) |
            ((ulong)bytes[1] << 24) |
            ((ulong)bytes[2] << 16) |
            ((ulong)bytes[3] << 8) |
            bytes[4];

        return string.Create(9, bits, static (span, val) =>
        {
            span[0] = ShortBase32Alphabet[(int)((val >> 35) & 0x1F)];
            span[1] = ShortBase32Alphabet[(int)((val >> 30) & 0x1F)];
            span[2] = ShortBase32Alphabet[(int)((val >> 25) & 0x1F)];
            span[3] = ShortBase32Alphabet[(int)((val >> 20) & 0x1F)];
            span[4] = '-';
            span[5] = ShortBase32Alphabet[(int)((val >> 15) & 0x1F)];
            span[6] = ShortBase32Alphabet[(int)((val >> 10) & 0x1F)];
            span[7] = ShortBase32Alphabet[(int)((val >> 5) & 0x1F)];
            span[8] = ShortBase32Alphabet[(int)(val & 0x1F)];
        });
    }

    public override string ToString() => Value.ToHexString();
}
