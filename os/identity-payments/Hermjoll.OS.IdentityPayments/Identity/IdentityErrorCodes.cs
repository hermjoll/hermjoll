using System.Diagnostics.CodeAnalysis;

namespace Hermjoll.OS.IdentityPayments.Identity;

/// <summary>
/// Standardized identity service error codes per SPEC-HERMJOLLOS-IDENTITY Section 5 (0x8280..0x82BF).
/// </summary>
public static class IdentityErrorCodes
{
    public const ushort None = 0x0000;

    public const ushort UnknownPrincipal = 0x8280;
    public const ushort InvalidCertChain = 0x8281;
    public const ushort DeviceRevoked = 0x8282;
    public const ushort InvalidTransfer = 0x8283;
    public const ushort DomainCycle = 0x8284;
    public const ushort IntroductionRequired = 0x8285;
    public const ushort RecoveryThresholdNotMet = 0x8286;
    public const ushort KeyIsolationViolation = 0x8287;
    public const ushort VaultLocked = 0x8288;
}

/// <summary>
/// Standardized IdentityService actor ABI command opcodes per SPEC-HERMJOLLOS-IDENTITY Section 5.
/// </summary>
public static class IdentityOpcodes
{
    public const ulong CreateDomain = 0x0200;
    public const ulong CreatePersona = 0x0201;
    public const ulong TransferPersonaOwnership = 0x0202;
    public const ulong IssueMembershipCert = 0x0203;
    public const ulong RevokeMembership = 0x0203;
    public const ulong EnrollDevice = 0x0204;
    public const ulong RevokeDevice = 0x0204;
    public const ulong SignObject = 0x0205;
    public const ulong MintCapToken = 0x0205;
    public const ulong RequestIntroduction = 0x0206;
    public const ulong VouchIntroduction = 0x0206;
    public const ulong AcceptIntroduction = 0x0206;
    public const ulong ResolveDisplayIdentity = 0x0207;
    public const ulong SetPetname = 0x0207;
    public const ulong SwitchActivePersona = 0x0208;
    public const ulong UnlockDeviceVault = 0x0209;
    public const ulong LockDeviceVault = 0x0209;
    public const ulong ResetOwnedPersonaKey = 0x020A;
}

/// <summary>
/// Discriminator for canonical self-certifying PrincipalIds (SPEC-HERMJOLLOS-IDENTITY Section 1.1).
/// </summary>
public enum PrincipalKind
{
    None = 0x00,
    Domain = 0x01,
    Persona = 0x02,
}

/// <summary>
/// Pluggable authentication factor kinds for local machine vault unlocking (SPEC-HERMJOLLOS-IDENTITY Section 2.2).
/// </summary>
public enum AuthFactorKind
{
    None = 0x00,
    Passphrase = 0x01,
    HardwareToken = 0x02,
    BiometricGate = 0x03,
}

/// <summary>
/// Domain-level automatic introduction policy for members sharing a Domain.
/// </summary>
public enum AutoIntroPolicy
{
    Deny = 0x00,
    AllowMembersToContact = 0x01,
    AllowMembersToContactAndComment = 0x02,
}

/// <summary>
/// Persona-level contact policy controlling how external principals may obtain ContactCap/CommentCap.
/// </summary>
public enum ContactPolicy
{
    RequireIntroduction = 0x00,
    AllowSharedDomainAutoIntro = 0x01,
    AllowDirectAndSharedDomain = 0x02,
}

/// <summary>
/// Requested or granted communication capability classes in the Introduction Protocol.
/// </summary>
[Flags]
[SuppressMessage("Naming", "CA1711:Identifiers should not have incorrect suffix", Justification = "Represents bitwise combination of ContactCap and CommentCap per SPEC-HERMJOLLOS-IDENTITY Section 3.")]
public enum IntroductionCapKind
{
    None = 0,
    ContactCap = 1 << 0,
    CommentCap = 1 << 1,
    Both = ContactCap | CommentCap,
}

/// <summary>
/// Trust layer used to render a Zooko-safe DisplayIdentity (SPEC-HERMJOLLOS-IDENTITY Section 4).
/// </summary>
public enum DisplayIdentityLayer
{
    None = 0,
    LocalPetname = 1,
    DomainDirectory = 2,
    IntroductionProvenance = 3,
    UnverifiedSelfClaim = 4,
}

/// <summary>
/// Local machine vault lock state (SPEC-HERMJOLLOS-IDENTITY Section 2.2).
/// </summary>
public enum VaultLockState
{
    Locked = 0,
    Unlocked = 1,
}

/// <summary>
/// Allocation-free result for identity operations returning no payload.
/// </summary>
public readonly record struct IdentityResult(bool Succeeded, ushort ErrorCode)
{
    public static IdentityResult Ok() => new(true, IdentityErrorCodes.None);

    public static IdentityResult Fail(ushort errorCode) => new(false, errorCode);

    public static IdentityResult<T> Ok<T>(T value) => new(true, IdentityErrorCodes.None, value);

    public static IdentityResult<T> Fail<T>(ushort errorCode) => new(false, errorCode, default);
}

/// <summary>
/// Allocation-free result for identity operations returning a typed value.
/// </summary>
public readonly record struct IdentityResult<T>(bool Succeeded, ushort ErrorCode, T? Value);
