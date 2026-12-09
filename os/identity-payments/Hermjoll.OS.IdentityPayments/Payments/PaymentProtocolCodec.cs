using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using Hermjoll.Network.CacheEngine.Store;
using Hermjoll.OS.IdentityPayments.Identity;
using Laeradr.Isa.Model;

namespace Hermjoll.OS.IdentityPayments.Payments;

/// <summary>
/// Deterministic 32-byte Payment Channel identifier:
/// SHA-256("hermjoll:chan:v1\0" || payer[32] || payee[32] || currency_u32_le || nonce).
/// </summary>
public readonly record struct ChannelId(ContentHash Value)
{
    public const int ByteLength = ContentHash.ByteLength;
    private static ReadOnlySpan<byte> ChannelDomain => "hermjoll:chan:v1\0"u8;

    public static ChannelId Zero => default;

    public bool IsZero => Value == ContentHash.Zero;

    public static ChannelId Derive(PrincipalId payer, PrincipalId payee, uint currencyId, ReadOnlySpan<byte> nonce)
    {
        Span<byte> fixedPrefix = stackalloc byte[PrincipalId.ByteLength + PrincipalId.ByteLength + 4];
        payer.WriteTo(fixedPrefix[0..32]);
        payee.WriteTo(fixedPrefix[32..64]);
        BinaryPrimitives.WriteUInt32LittleEndian(fixedPrefix[64..68], currencyId);

        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hasher.AppendData(ChannelDomain);
        hasher.AppendData(fixedPrefix);
        hasher.AppendData(nonce);

        Span<byte> digest = stackalloc byte[ByteLength];
        hasher.GetHashAndReset(digest);
        return new ChannelId(ContentHash.FromBytes(digest));
    }

    public static ChannelId FromBytes(ReadOnlySpan<byte> bytes) => new(ContentHash.FromBytes(bytes));

    public void WriteTo(Span<byte> destination) => Value.WriteTo(destination);

    public override string ToString() => Value.ToHexString();
}

/// <summary>
/// Canonical little-endian "HQUO" PriceQuote published by a provider before metered work begins
/// (SPEC-HERMJOLLOS-MICROPAYMENTS Section 2.1).
/// </summary>
public sealed class PriceQuote
{
    public const ushort CurrentVersion = 1;
    public const int UnsignedByteLength = 64;
    public const int FixedPrefixByteLength = 67;

    private static ReadOnlySpan<byte> Magic => "HQUO"u8;
    private static ReadOnlySpan<byte> QuoteSignDomain => "hermjoll:quote:v1\0"u8;

    public PriceQuote(
        MeteredResourceKind resourceKind,
        PrincipalId providerPrincipalId,
        uint currencyId,
        uint unitSize,
        ulong pricePerUnitMicrounits,
        ulong validUntilTicks,
        SigAlg sigAlg,
        ReadOnlyMemory<byte> signature)
    {
        ResourceKind = resourceKind;
        ProviderPrincipalId = providerPrincipalId;
        CurrencyId = currencyId;
        UnitSize = unitSize;
        PricePerUnitMicrounits = pricePerUnitMicrounits;
        ValidUntilTicks = validUntilTicks;
        SigAlg = sigAlg;
        Signature = signature;
    }

    public MeteredResourceKind ResourceKind { get; }

    public PrincipalId ProviderPrincipalId { get; }

    public uint CurrencyId { get; }

    public uint UnitSize { get; }

    public ulong PricePerUnitMicrounits { get; }

    public ulong ValidUntilTicks { get; }

    public SigAlg SigAlg { get; }

    public ReadOnlyMemory<byte> Signature { get; }

    /// <summary>
    /// Computes the exact integer microunit cost for a given unit count with checked overflow protection.
    /// </summary>
    public bool TryComputeCost(ulong units, out ulong totalMicrounits)
    {
        try
        {
            totalMicrounits = checked(units * PricePerUnitMicrounits);
            return true;
        }
        catch (OverflowException)
        {
            totalMicrounits = 0;
            return false;
        }
    }

    /// <summary>
    /// Computes ceiling integer units required for a raw metered byte/step quantity (e.g., 65536 B blocks).
    /// </summary>
    public bool TryComputeCostForQuantity(ulong rawQuantity, out ulong totalMicrounits)
    {
        if (UnitSize == 0)
        {
            totalMicrounits = 0;
            return false;
        }

        if (rawQuantity == 0)
        {
            totalMicrounits = 0;
            return true;
        }

        try
        {
            var units = checked((rawQuantity - 1UL) / UnitSize + 1UL);
            totalMicrounits = checked(units * PricePerUnitMicrounits);
            return true;
        }
        catch (OverflowException)
        {
            totalMicrounits = 0;
            return false;
        }
    }

    /// <summary>
    /// Computes the domain-separated signing digest over canonical header bytes 0..64.
    /// </summary>
    public static byte[] ComputeSigningDigest(
        MeteredResourceKind resourceKind,
        PrincipalId providerPrincipalId,
        uint currencyId,
        uint unitSize,
        ulong pricePerUnitMicrounits,
        ulong validUntilTicks)
    {
        Span<byte> unsignedBytes = stackalloc byte[UnsignedByteLength];
        WriteUnsignedBytes(unsignedBytes, resourceKind, providerPrincipalId, currencyId, unitSize, pricePerUnitMicrounits, validUntilTicks);
        return HashQuoteSigningBytes(unsignedBytes);
    }

    public byte[] ComputeSigningDigest() =>
        ComputeSigningDigest(ResourceKind, ProviderPrincipalId, CurrencyId, UnitSize, PricePerUnitMicrounits, ValidUntilTicks);

    public ContentHash ComputeQuoteHash() => ContentHash.ComputeSha256(Encode());

    public byte[] Encode()
    {
        var sig = Signature.Span;
        var output = new byte[FixedPrefixByteLength + sig.Length];
        WriteUnsignedBytes(output.AsSpan(0, UnsignedByteLength), ResourceKind, ProviderPrincipalId, CurrencyId, UnitSize, PricePerUnitMicrounits, ValidUntilTicks);
        output[64] = (byte)SigAlg;
        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(65, 2), (ushort)sig.Length);
        sig.CopyTo(output.AsSpan(FixedPrefixByteLength));
        return output;
    }

    public static bool TryDecode(ReadOnlySpan<byte> source, [NotNullWhen(true)] out PriceQuote? quote)
    {
        quote = null;
        if (source.Length < FixedPrefixByteLength)
        {
            return false;
        }

        if (!source[0..4].SequenceEqual(Magic))
        {
            return false;
        }

        var version = BinaryPrimitives.ReadUInt16LittleEndian(source[4..6]);
        if (version != CurrentVersion)
        {
            return false;
        }

        var resourceKind = (MeteredResourceKind)BinaryPrimitives.ReadUInt16LittleEndian(source[6..8]);
        if (resourceKind is not (MeteredResourceKind.StoragePinEpoch or MeteredResourceKind.BandwidthBlock or MeteredResourceKind.ComputeSteps))
        {
            return false;
        }

        var providerId = PrincipalId.FromBytes(source[8..40]);
        var currencyId = BinaryPrimitives.ReadUInt32LittleEndian(source[40..44]);
        var unitSize = BinaryPrimitives.ReadUInt32LittleEndian(source[44..48]);
        var pricePerUnit = BinaryPrimitives.ReadUInt64LittleEndian(source[48..56]);
        var validUntil = BinaryPrimitives.ReadUInt64LittleEndian(source[56..64]);
        var sigAlg = (SigAlg)source[64];
        var sigLen = BinaryPrimitives.ReadUInt16LittleEndian(source[65..67]);

        if (unitSize == 0 || source.Length != FixedPrefixByteLength + sigLen)
        {
            return false;
        }

        if (!SigningKeyPair.TryGetExpectedLengths(sigAlg, out _, out var expectedSigLen) || sigLen != expectedSigLen)
        {
            return false;
        }

        var signature = source.Slice(FixedPrefixByteLength, sigLen).ToArray();
        quote = new PriceQuote(resourceKind, providerId, currencyId, unitSize, pricePerUnit, validUntil, sigAlg, signature);
        return true;
    }

    public bool VerifySignature(SigAlg expectedAlg, ReadOnlySpan<byte> providerPublicKey)
    {
        if (SigAlg != expectedAlg)
        {
            return false;
        }

        var digest = ComputeSigningDigest();
        return SigningKeyPair.Verify(SigAlg, providerPublicKey, digest, Signature.Span);
    }

    private static byte[] HashQuoteSigningBytes(ReadOnlySpan<byte> bytes0To64)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hasher.AppendData(QuoteSignDomain);
        hasher.AppendData(bytes0To64);
        return hasher.GetHashAndReset();
    }

    private static void WriteUnsignedBytes(
        Span<byte> dest,
        MeteredResourceKind resourceKind,
        PrincipalId providerId,
        uint currencyId,
        uint unitSize,
        ulong pricePerUnit,
        ulong validUntil)
    {
        Magic.CopyTo(dest[0..4]);
        BinaryPrimitives.WriteUInt16LittleEndian(dest[4..6], CurrentVersion);
        BinaryPrimitives.WriteUInt16LittleEndian(dest[6..8], (ushort)resourceKind);
        providerId.WriteTo(dest[8..40]);
        BinaryPrimitives.WriteUInt32LittleEndian(dest[40..44], currencyId);
        BinaryPrimitives.WriteUInt32LittleEndian(dest[44..48], unitSize);
        BinaryPrimitives.WriteUInt64LittleEndian(dest[48..56], pricePerUnit);
        BinaryPrimitives.WriteUInt64LittleEndian(dest[56..64], validUntil);
    }
}

/// <summary>
/// Canonical little-endian "HVCH" monotonic cumulative PaymentVoucher
/// (SPEC-HERMJOLLOS-MICROPAYMENTS Section 2.2).
/// </summary>
public sealed class PaymentVoucher
{
    public const ushort CurrentVersion = 1;
    public const int UnsignedByteLength = 128;
    public const int FixedPrefixByteLength = 131;

    private const ushort AllowedFlagsMask = (ushort)PaymentVoucherFlags.IsFinalClose;
    private static ReadOnlySpan<byte> Magic => "HVCH"u8;
    private static ReadOnlySpan<byte> VoucherSignDomain => "hermjoll:voucher:v1\0"u8;

    public PaymentVoucher(
        PaymentVoucherFlags flags,
        ChannelId channelId,
        ulong seq,
        ulong cumulativeMicrounits,
        ContentHash quoteHash,
        ContentHash receiptHash,
        ulong issuedTicks,
        SigAlg sigAlg,
        ReadOnlyMemory<byte> signature)
    {
        Flags = flags;
        ChannelId = channelId;
        Seq = seq;
        CumulativeMicrounits = cumulativeMicrounits;
        QuoteHash = quoteHash;
        ReceiptHash = receiptHash;
        IssuedTicks = issuedTicks;
        SigAlg = sigAlg;
        Signature = signature;
    }

    public PaymentVoucherFlags Flags { get; }

    public ChannelId ChannelId { get; }

    public ulong Seq { get; }

    public ulong CumulativeMicrounits { get; }

    public ContentHash QuoteHash { get; }

    public ContentHash ReceiptHash { get; }

    public ulong IssuedTicks { get; }

    public SigAlg SigAlg { get; }

    public ReadOnlyMemory<byte> Signature { get; }

    public bool IsFinalClose => (Flags & PaymentVoucherFlags.IsFinalClose) != 0;

    /// <summary>
    /// Computes the domain-separated signing digest over "hermjoll:voucher:v1\0" || bytes[0..128].
    /// </summary>
    public static byte[] ComputeSigningDigest(
        PaymentVoucherFlags flags,
        ChannelId channelId,
        ulong seq,
        ulong cumulativeMicrounits,
        ContentHash quoteHash,
        ContentHash receiptHash,
        ulong issuedTicks)
    {
        Span<byte> unsignedBytes = stackalloc byte[UnsignedByteLength];
        WriteUnsignedBytes(unsignedBytes, flags, channelId, seq, cumulativeMicrounits, quoteHash, receiptHash, issuedTicks);
        return HashVoucherSigningBytes(unsignedBytes);
    }

    public byte[] ComputeSigningDigest() =>
        ComputeSigningDigest(Flags, ChannelId, Seq, CumulativeMicrounits, QuoteHash, ReceiptHash, IssuedTicks);

    public byte[] Encode()
    {
        var sig = Signature.Span;
        var output = new byte[FixedPrefixByteLength + sig.Length];
        WriteUnsignedBytes(output.AsSpan(0, UnsignedByteLength), Flags, ChannelId, Seq, CumulativeMicrounits, QuoteHash, ReceiptHash, IssuedTicks);
        output[128] = (byte)SigAlg;
        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(129, 2), (ushort)sig.Length);
        sig.CopyTo(output.AsSpan(FixedPrefixByteLength));
        return output;
    }

    /// <summary>
    /// Decodes a canonical "HVCH" PaymentVoucher; unknown flags or structural corruption fail closed with ERR(InvalidVoucherSig).
    /// </summary>
    public static bool TryDecode(
        ReadOnlySpan<byte> source,
        [NotNullWhen(true)] out PaymentVoucher? voucher,
        out ushort errorCode)
    {
        voucher = null;
        if (source.Length < FixedPrefixByteLength)
        {
            errorCode = PaymentErrorCodes.InvalidVoucherSig;
            return false;
        }

        if (!source[0..4].SequenceEqual(Magic))
        {
            errorCode = PaymentErrorCodes.InvalidVoucherSig;
            return false;
        }

        var version = BinaryPrimitives.ReadUInt16LittleEndian(source[4..6]);
        if (version != CurrentVersion)
        {
            errorCode = PaymentErrorCodes.InvalidVoucherSig;
            return false;
        }

        var rawFlags = BinaryPrimitives.ReadUInt16LittleEndian(source[6..8]);
        if ((rawFlags & ~AllowedFlagsMask) != 0)
        {
            errorCode = PaymentErrorCodes.InvalidVoucherSig;
            return false;
        }

        var channelId = ChannelId.FromBytes(source[8..40]);
        var seq = BinaryPrimitives.ReadUInt64LittleEndian(source[40..48]);
        var cumulative = BinaryPrimitives.ReadUInt64LittleEndian(source[48..56]);
        var quoteHash = ContentHash.FromBytes(source[56..88]);
        var receiptHash = ContentHash.FromBytes(source[88..120]);
        var issuedTicks = BinaryPrimitives.ReadUInt64LittleEndian(source[120..128]);
        var sigAlg = (SigAlg)source[128];
        var sigLen = BinaryPrimitives.ReadUInt16LittleEndian(source[129..131]);

        if (source.Length != FixedPrefixByteLength + sigLen)
        {
            errorCode = PaymentErrorCodes.InvalidVoucherSig;
            return false;
        }

        if (!SigningKeyPair.TryGetExpectedLengths(sigAlg, out _, out var expectedSigLen) || sigLen != expectedSigLen)
        {
            errorCode = PaymentErrorCodes.InvalidVoucherSig;
            return false;
        }

        var signature = source.Slice(FixedPrefixByteLength, sigLen).ToArray();
        voucher = new PaymentVoucher(
            (PaymentVoucherFlags)rawFlags,
            channelId,
            seq,
            cumulative,
            quoteHash,
            receiptHash,
            issuedTicks,
            sigAlg,
            signature);
        errorCode = PaymentErrorCodes.None;
        return true;
    }

    public bool VerifySignature(SigAlg expectedAlg, ReadOnlySpan<byte> payerPublicKey)
    {
        if (SigAlg != expectedAlg)
        {
            return false;
        }

        var digest = ComputeSigningDigest();
        return SigningKeyPair.Verify(SigAlg, payerPublicKey, digest, Signature.Span);
    }

    private static byte[] HashVoucherSigningBytes(ReadOnlySpan<byte> bytes0To128)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hasher.AppendData(VoucherSignDomain);
        hasher.AppendData(bytes0To128);
        return hasher.GetHashAndReset();
    }

    private static void WriteUnsignedBytes(
        Span<byte> dest,
        PaymentVoucherFlags flags,
        ChannelId channelId,
        ulong seq,
        ulong cumulative,
        ContentHash quoteHash,
        ContentHash receiptHash,
        ulong issuedTicks)
    {
        Magic.CopyTo(dest[0..4]);
        BinaryPrimitives.WriteUInt16LittleEndian(dest[4..6], CurrentVersion);
        BinaryPrimitives.WriteUInt16LittleEndian(dest[6..8], (ushort)flags);
        channelId.WriteTo(dest[8..40]);
        BinaryPrimitives.WriteUInt64LittleEndian(dest[40..48], seq);
        BinaryPrimitives.WriteUInt64LittleEndian(dest[48..56], cumulative);
        quoteHash.WriteTo(dest[56..88]);
        receiptHash.WriteTo(dest[88..120]);
        BinaryPrimitives.WriteUInt64LittleEndian(dest[120..128], issuedTicks);
    }
}
