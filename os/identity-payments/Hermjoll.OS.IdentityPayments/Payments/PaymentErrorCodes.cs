using System.Diagnostics.CodeAnalysis;
using System.Globalization;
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
    /// <summary>
    /// Default abstract/reciprocal energy credit (<c>1 microunit = 1 μJ</c>, SPEC-HERMJOLLOS-MICROPAYMENTS Section 1).
    /// </summary>
    public const uint EnergyCredit = 0x0000_0001u;
    public const uint DomainCredit = EnergyCredit;
    public const uint MicroUsd = 0x0000_0002u;
    public const uint Millisat = 0x0000_0003u;
    public const uint CustomDomainScopedBase = 0x8000_0000u;

    private static readonly (decimal Divisor, string Unit)[] EnergySiUnits =
    [
        (1_000m, "mJ"),
        (1_000_000m, "J"),
        (1_000_000_000m, "kJ"),
        (1_000_000_000_000m, "MJ"),
        (1_000_000_000_000_000m, "GJ"),
    ];

    /// <summary>
    /// Formats an exact unsigned integer <see cref="EnergyCredit"/> balance (<c>1 microunit = 1 μJ</c>)
    /// using SI prefixes (<c>μJ</c>, <c>mJ</c>, <c>J</c>, <c>kJ</c>, <c>MJ</c>, <c>GJ</c>)
    /// with automatic promotion across rounding boundaries (e.g., <c>999_995 μJ</c> -> <c>"1 J"</c>)
    /// per SPEC-HERMJOLLOS-MICROPAYMENTS Section 1.
    /// </summary>
    public static string FormatEnergyMicroJoules(ulong microJoules, bool includePositiveSign = false)
    {
        var prefix = includePositiveSign && microJoules > 0 ? "+" : string.Empty;
        if (microJoules < 1_000UL)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{prefix}{microJoules} μJ");
        }

        var idx = microJoules switch
        {
            < 1_000_000UL => 0,
            < 1_000_000_000UL => 1,
            < 1_000_000_000_000UL => 2,
            < 1_000_000_000_000_000UL => 3,
            _ => 4,
        };

        var scaled = Math.Round(microJoules / EnergySiUnits[idx].Divisor, 2, MidpointRounding.AwayFromZero);
        while (scaled >= 1_000m && idx + 1 < EnergySiUnits.Length)
        {
            idx++;
            scaled = Math.Round(microJoules / EnergySiUnits[idx].Divisor, 2, MidpointRounding.AwayFromZero);
        }

        return string.Create(CultureInfo.InvariantCulture, $"{prefix}{scaled:0.##} {EnergySiUnits[idx].Unit}");
    }

    /// <summary>
    /// Formats a signed integer <see cref="EnergyCredit"/> delta or balance (<c>1 microunit = 1 μJ</c>),
    /// handling negative values including <see cref="long.MinValue"/> without overflow.
    /// </summary>
    public static string FormatEnergyMicroJoules(long signedMicroJoules, bool includePositiveSign = false)
    {
        if (signedMicroJoules < 0)
        {
            var magnitude = unchecked((ulong)(-(signedMicroJoules + 1))) + 1UL;
            return "-" + FormatEnergyMicroJoules(magnitude, includePositiveSign: false);
        }

        return FormatEnergyMicroJoules((ulong)signedMicroJoules, includePositiveSign);
    }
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
