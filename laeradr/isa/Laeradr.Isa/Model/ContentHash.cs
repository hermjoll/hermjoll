using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Laeradr.Isa.Model;

/// <summary>
/// Immutable 32-byte SHA-256 content hash stored inline as four 64-bit little-endian words.
/// </summary>
public readonly record struct ContentHash(ulong Word0, ulong Word1, ulong Word2, ulong Word3)
{
    public const int ByteLength = 32;
    public const int HexLength = 64;

    public static ContentHash Zero => default;

    public static ContentHash FromBytes(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length != ByteLength)
        {
            throw new ArgumentException($"Content hash requires exactly {ByteLength} bytes.", nameof(bytes));
        }

        return new ContentHash(
            BinaryPrimitives.ReadUInt64LittleEndian(bytes[0..8]),
            BinaryPrimitives.ReadUInt64LittleEndian(bytes[8..16]),
            BinaryPrimitives.ReadUInt64LittleEndian(bytes[16..24]),
            BinaryPrimitives.ReadUInt64LittleEndian(bytes[24..32]));
    }

    public static ContentHash ComputeSha256(ReadOnlySpan<byte> data)
    {
        Span<byte> hash = stackalloc byte[ByteLength];
        SHA256.HashData(data, hash);
        return FromBytes(hash);
    }

    public void WriteTo(Span<byte> destination)
    {
        if (destination.Length < ByteLength)
        {
            throw new ArgumentException($"Destination span must be at least {ByteLength} bytes.", nameof(destination));
        }

        BinaryPrimitives.WriteUInt64LittleEndian(destination[0..8], Word0);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[8..16], Word1);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[16..24], Word2);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[24..32], Word3);
    }

    public string ToHexString()
    {
        Span<byte> bytes = stackalloc byte[ByteLength];
        WriteTo(bytes);
        return Convert.ToHexStringLower(bytes);
    }

    public static bool TryParseHex(ReadOnlySpan<char> hex, out ContentHash hash)
    {
        if (hex.Length != HexLength)
        {
            hash = default;
            return false;
        }

        Span<byte> bytes = stackalloc byte[ByteLength];
        for (var i = 0; i < ByteLength; i++)
        {
            var hi = ParseHexNibble(hex[i * 2]);
            var lo = ParseHexNibble(hex[(i * 2) + 1]);
            if (hi < 0 || lo < 0)
            {
                hash = default;
                return false;
            }

            bytes[i] = (byte)((hi << 4) | lo);
        }

        hash = FromBytes(bytes);
        return true;
    }

    public override string ToString() => ToHexString();

    private static int ParseHexNibble(char c) => c switch
    {
        >= '0' and <= '9' => c - '0',
        >= 'a' and <= 'f' => c - 'a' + 10,
        >= 'A' and <= 'F' => c - 'A' + 10,
        _ => -1,
    };
}
