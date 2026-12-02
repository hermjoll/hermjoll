namespace Laeradr.Isa.Validator;

public sealed record ValidationOptions(
    bool AllowPrivilegedCapConstruction = false,
    bool VerifyContentHashes = true,
    bool RequireZeroFeatureFlags = true)
{
    public static ValidationOptions Default { get; } = new();

    public static ValidationOptions PrivilegedBootImage { get; } = new(AllowPrivilegedCapConstruction: true);
}
