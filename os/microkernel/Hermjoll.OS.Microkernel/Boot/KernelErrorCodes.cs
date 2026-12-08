namespace Hermjoll.OS.Microkernel.Boot;

/// <summary>
/// Standardized microkernel error codes per SPEC-HERMJOLLOS-MICROKERNEL-ABI Section 5 (0x8240..0x827F).
/// </summary>
public static class KernelErrorCodes
{
    public const ushort None = 0x0000;

    public const ushort BootVerificationFailed = 0x8240;
    public const ushort QuotaExceeded = 0x8241;
    public const ushort InvalidBudget = 0x8242;
    public const ushort CompartmentNotFound = 0x8243;
    public const ushort CompartmentFrozen = 0x8244;
    public const ushort MailboxFull = 0x8245;
    public const ushort InvalidCodeBundle = 0x8246;
    public const ushort RestartLimitExceeded = 0x8247;
}

/// <summary>
/// Deterministic fault-injection hooks for verified boot, quota exhaustion, and compartment trap testing
/// (SPEC-HERMJOLLOS-MICROKERNEL-ABI Section 6).
/// </summary>
public interface IKernelFaultInjector
{
    /// <summary>
    /// Optionally tampers with boot manifest or CodeBundle bytes during Stage 1 verification.
    /// Returns true if bytes were modified.
    /// </summary>
    bool InjectBootTamper(Span<byte> payload, bool isCodeBundle);

    /// <summary>
    /// Returns true to force a deterministic quota exhaustion hit for the target compartment.
    /// </summary>
    bool InjectQuotaExhaustion(ulong compartmentId, ulong currentStep);

    /// <summary>
    /// Optionally triggers a synthetic compartment trap / FaultReport to exercise supervision policies.
    /// </summary>
    bool InjectCompartmentTrap(
        ulong compartmentId,
        ulong currentStep,
        out ushort faultCode,
        out string diagnostic);
}

/// <summary>
/// No-op default kernel fault injector.
/// </summary>
public sealed class NullKernelFaultInjector : IKernelFaultInjector
{
    public static NullKernelFaultInjector Instance { get; } = new();

    public bool InjectBootTamper(Span<byte> payload, bool isCodeBundle) => false;

    public bool InjectQuotaExhaustion(ulong compartmentId, ulong currentStep) => false;

    public bool InjectCompartmentTrap(
        ulong compartmentId,
        ulong currentStep,
        out ushort faultCode,
        out string diagnostic)
    {
        faultCode = KernelErrorCodes.None;
        diagnostic = string.Empty;
        return false;
    }
}

/// <summary>
/// Deterministic scripted fault injector supporting one-shot or conditional boot tamper,
/// quota exhaustion, and compartment trap triggers for verification tests.
/// </summary>
public sealed class ScriptedKernelFaultInjector : IKernelFaultInjector
{
    public bool TamperBootManifest { get; set; }

    public int TamperByteOffset { get; set; } = -1;

    public bool TamperCodeBundle { get; set; }

    public ulong? QuotaExhaustionCompartmentId { get; set; }

    public ulong? QuotaExhaustionAtStep { get; set; }

    public ulong? TrapCompartmentId { get; set; }

    public ulong? TrapAtStep { get; set; }

    public ushort TrapFaultCode { get; set; } = KernelErrorCodes.QuotaExceeded;

    public string TrapDiagnostic { get; set; } = "Injected synthetic compartment trap";

    public int RemainingTraps { get; set; } = 1;

    public bool InjectBootTamper(Span<byte> payload, bool isCodeBundle)
    {
        if (payload.IsEmpty)
        {
            return false;
        }

        if ((!isCodeBundle && TamperBootManifest) || (isCodeBundle && TamperCodeBundle))
        {
            var idx = TamperByteOffset >= 0 && TamperByteOffset < payload.Length
                ? TamperByteOffset
                : payload.Length - 1;
            payload[idx] ^= 0x01;
            return true;
        }

        return false;
    }

    public bool InjectQuotaExhaustion(ulong compartmentId, ulong currentStep)
    {
        if (QuotaExhaustionCompartmentId is ulong target && target != compartmentId)
        {
            return false;
        }

        if (QuotaExhaustionAtStep is ulong step)
        {
            return currentStep >= step;
        }

        return QuotaExhaustionCompartmentId.HasValue;
    }

    public bool InjectCompartmentTrap(
        ulong compartmentId,
        ulong currentStep,
        out ushort faultCode,
        out string diagnostic)
    {
        if (RemainingTraps <= 0 || TrapCompartmentId is not ulong target || target != compartmentId)
        {
            faultCode = KernelErrorCodes.None;
            diagnostic = string.Empty;
            return false;
        }

        if (TrapAtStep is ulong atStep && currentStep < atStep)
        {
            faultCode = KernelErrorCodes.None;
            diagnostic = string.Empty;
            return false;
        }

        RemainingTraps--;
        faultCode = TrapFaultCode;
        diagnostic = TrapDiagnostic;
        return true;
    }
}

/// <summary>
/// Allocation-free result for microkernel ABI operations returning no payload.
/// </summary>
public readonly record struct KernelResult(bool Succeeded, ushort ErrorCode)
{
    public static KernelResult Ok() => new(true, KernelErrorCodes.None);

    public static KernelResult Fail(ushort errorCode) => new(false, errorCode);

    public static KernelResult<T> Ok<T>(T value) => new(true, KernelErrorCodes.None, value);

    public static KernelResult<T> Fail<T>(ushort errorCode) => new(false, errorCode, default);
}

/// <summary>
/// Allocation-free result for microkernel ABI operations returning a typed value.
/// </summary>
public readonly record struct KernelResult<T>(bool Succeeded, ushort ErrorCode, T? Value);
