using System.Diagnostics.CodeAnalysis;
using Hermjoll.OS.Microkernel.Capabilities;

namespace Hermjoll.OS.IdentityPayments.Payments;

/// <summary>
/// Standardized micropayment error codes per SPEC-HERMJOLLOS-MICROPAYMENTS Section 4 (0x8300..0x833F).
/// </summary>
public static class PaymentErrorCodes
{
    public const ushort None = 0x0000;
    public const ushort Revoked = CapErrorCodes.Revoked;

    public const ushort BudgetExhausted = 0x8300;
    public const ushort InsufficientChannelFunds = 0x8301;
    public const ushort VoucherReplay = 0x8302;
    public const ushort InvalidVoucherSig = 0x8303;
    public const ushort ChannelExpired = 0x8304;
    public const ushort QuoteExpiredOrInvalid = 0x8305;
    public const ushort ConfirmationRequired = 0x8306;
    public const ushort SettlementFailed = 0x8307;
}

/// <summary>
/// Standardized PaymentService actor ABI command opcodes per SPEC-HERMJOLLOS-MICROPAYMENTS Section 4.
/// </summary>
public static class PaymentOpcodes
{
    public const ulong MintPaymentCap = 0x0400;
    public const ulong OpenChannel = 0x0401;
    public const ulong TopUpChannel = 0x0401;
    public const ulong AuthorizeSpend = 0x0402;
    public const ulong AcceptVoucher = 0x0403;
    public const ulong SettleChannel = 0x0404;
    public const ulong DisputeChannel = 0x0404;
    public const ulong QueryLedgerAndBudget = 0x0405;
}

/// <summary>
/// Well-known CurrencyId constants per SPEC-HERMJOLLOS-MICROPAYMENTS Section 1.
/// </summary>
public static class CurrencyIds
{
    public const uint DomainCredit = 0x0000_0001u;
    public const uint MicroUsd = 0x0000_0002u;
    public const uint Millisat = 0x0000_0003u;
    public const uint CustomDomainScopedBase = 0x8000_0000u;
}

/// <summary>
/// Resource classes metered by PriceQuotes per SPEC-HERMJOLLOS-MICROPAYMENTS Section 2.1.
/// </summary>
public enum MeteredResourceKind
{
    None = 0,
    StoragePinEpoch = 1,
    BandwidthBlock = 2,
    ComputeSteps = 3,
}

/// <summary>
/// Peering fee policy between two Principals (SPEC-HERMJOLLOS-MICROPAYMENTS Section 1).
/// </summary>
public enum PeeringPolicy
{
    StandardPaid = 0,
    FreeWithinDomain = 1,
    DomainCreditAccount = 2,
}

/// <summary>
/// Flags field carried in canonical "HVCH" PaymentVouchers (unknown bits MUST fail closed).
/// </summary>
[Flags]
[SuppressMessage("Naming", "CA1711:Identifiers should not have incorrect suffix", Justification = "Matches normative SPEC-HERMJOLLOS-MICROPAYMENTS flags field.")]
public enum PaymentVoucherFlags
{
    None = 0,
    IsFinalClose = 1 << 0,
}

/// <summary>
/// Allocation-free result for micropayment operations returning no payload.
/// </summary>
public readonly record struct PaymentResult(bool Succeeded, ushort ErrorCode)
{
    public static PaymentResult Ok() => new(true, PaymentErrorCodes.None);

    public static PaymentResult Fail(ushort errorCode) => new(false, errorCode);

    public static PaymentResult<T> Ok<T>(T value) => new(true, PaymentErrorCodes.None, value);

    public static PaymentResult<T> Fail<T>(ushort errorCode) => new(false, errorCode, default);
}

/// <summary>
/// Allocation-free result for micropayment operations returning a typed value.
/// </summary>
public readonly record struct PaymentResult<T>(bool Succeeded, ushort ErrorCode, T? Value);
