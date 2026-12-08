using Laeradr.Isa.Model;

namespace Hermjoll.OS.Microkernel.Capabilities;

/// <summary>
/// Standardized capability error codes per SPEC-HERMJOLLOS-CAPABILITY-MODEL (0x0004 and 0x8200..0x823F).
/// </summary>
public static class CapErrorCodes
{
    public const ushort None = 0x0000;
    public const ushort Revoked = ErrCodes.Revoked;

    public const ushort PermissionDenied = 0x8200;
    public const ushort Expired = 0x8201;
    public const ushort Exhausted = 0x8202;
    public const ushort RateLimited = 0x8203;
    public const ushort QuotaExceeded = 0x8204;
    public const ushort ScopeViolation = 0x8205;
    public const ushort InvalidToken = 0x8206;
    public const ushort UnsupportedCaveat = 0x8207;
    public const ushort NonDelegatable = 0x8208;

    /// <summary>
    /// Standard read-only capability introspection opcode (SPEC-HERMJOLLOS-CAPABILITY-MODEL Section 5).
    /// </summary>
    public const ulong InspectCapOpcode = 0x0008;
}

/// <summary>
/// Standardized OS resource classes carried in CapToken headers and CapDescriptor metadata.
/// </summary>
public enum OsResourceKind
{
    Unknown = 0x0000,
    Actor = 0x0001,
    DisplaySurface = 0x0002,
    StorageScope = 0x0003,
    SignedRoot = 0x0004,
    NetworkPeer = 0x0005,
    PaymentChannel = 0x0006,
    Device = 0x0007,
    CompartmentControl = 0x0008,
    LogStream = 0x0009,
    InspectPort = 0x000A,
    CodeUpgrade = 0x000B,
    Clock = 0x000C,
    ReadOnlyObject = 0x000D,
}

/// <summary>
/// Allocation-free result for capability operations returning no payload.
/// </summary>
public readonly record struct CapResult(bool Succeeded, ushort ErrorCode)
{
    public static CapResult Ok() => new(true, CapErrorCodes.None);

    public static CapResult Fail(ushort errorCode) => new(false, errorCode);

    public static CapResult<T> Ok<T>(T value) => new(true, CapErrorCodes.None, value);

    public static CapResult<T> Fail<T>(ushort errorCode) => new(false, errorCode, default);
}

/// <summary>
/// Allocation-free result for capability operations returning a typed value.
/// </summary>
public readonly record struct CapResult<T>(bool Succeeded, ushort ErrorCode, T? Value);
