using System.Collections.Frozen;
using System.Globalization;

namespace Verdandi.Frontend.TypeCheck;

public enum TypeUniverse
{
    Free,
    Linear,
    Polymorphic,
}

public enum NominalKind
{
    Struct,
    Singleton,
    Interface,
    Effect,
    Actor,
    Array,
    Later,
}

public sealed record TypeArg(VerdandiType? TypeValue, long? IntValue, string? ParamName)
{
    public static TypeArg FromType(VerdandiType type) => new(type, null, null);

    public static TypeArg FromInt(long value) => new(null, value, null);

    public static TypeArg FromParam(string name) => new(null, null, name);

    public string CanonicalKey =>
        TypeValue is not null ? TypeValue.CanonicalKey
        : IntValue.HasValue ? IntValue.Value.ToString(CultureInfo.InvariantCulture)
        : ParamName ?? string.Empty;

    public override string ToString() => CanonicalKey;
}

public abstract record VerdandiType
{
    public abstract string CanonicalKey { get; }

    public sealed override string ToString() => CanonicalKey;
}

public sealed record PrimitiveType : VerdandiType
{
    public static readonly PrimitiveType I8 = new("i8", true, false, false);
    public static readonly PrimitiveType I16 = new("i16", true, false, false);
    public static readonly PrimitiveType I32 = new("i32", true, false, false);
    public static readonly PrimitiveType I64 = new("i64", true, false, false);
    public static readonly PrimitiveType U8 = new("u8", false, true, false);
    public static readonly PrimitiveType U16 = new("u16", false, true, false);
    public static readonly PrimitiveType U32 = new("u32", false, true, false);
    public static readonly PrimitiveType U64 = new("u64", false, true, false);
    public static readonly PrimitiveType F32 = new("f32", false, false, true);
    public static readonly PrimitiveType F64 = new("f64", false, false, true);
    public static readonly PrimitiveType Bool = new("bool", false, false, false);
    public static readonly PrimitiveType Str = new("string", false, false, false);
    public static readonly PrimitiveType Range = new("Range", false, false, false);

    private static readonly FrozenDictionary<string, PrimitiveType> ByName =
        new Dictionary<string, PrimitiveType>(StringComparer.Ordinal)
        {
            ["i8"] = I8,
            ["i16"] = I16,
            ["i32"] = I32,
            ["i64"] = I64,
            ["u8"] = U8,
            ["u16"] = U16,
            ["u32"] = U32,
            ["u64"] = U64,
            ["f32"] = F32,
            ["f64"] = F64,
            ["bool"] = Bool,
            ["string"] = Str,
            ["Range"] = Range,
        }.ToFrozenDictionary(StringComparer.Ordinal);

    private PrimitiveType(string name, bool isSignedInt, bool isUnsignedInt, bool isFloat)
    {
        Name = name;
        IsSignedInt = isSignedInt;
        IsUnsignedInt = isUnsignedInt;
        IsFloat = isFloat;
    }

    public string Name { get; }

    public bool IsSignedInt { get; }

    public bool IsUnsignedInt { get; }

    public bool IsInteger => IsSignedInt || IsUnsignedInt;

    public bool IsFloat { get; }

    public bool IsNumeric => IsInteger || IsFloat;

    public override string CanonicalKey => Name;

    public static bool TryFromName(string name, out PrimitiveType? result) =>
        ByName.TryGetValue(name, out result);
}

public sealed record NeverType : VerdandiType
{
    public static readonly NeverType Instance = new();

    private NeverType()
    {
    }

    public override string CanonicalKey => "Never";
}

public sealed record AnyType : VerdandiType
{
    public static readonly AnyType Instance = new();

    private AnyType()
    {
    }

    public override string CanonicalKey => "Any";
}

public sealed record NoneType : VerdandiType
{
    public static readonly NoneType Instance = new();

    private NoneType()
    {
    }

    public override string CanonicalKey => "None";
}

public sealed record NominalType : VerdandiType
{
    private readonly string _canonicalKey;

    public NominalType(
        string qualifiedName,
        NominalKind kind,
        bool isDeclaredLinear,
        IReadOnlyList<TypeArg>? args = null)
    {
        ArgumentNullException.ThrowIfNull(qualifiedName);
        QualifiedName = qualifiedName;
        Kind = kind;
        IsDeclaredLinear = isDeclaredLinear;
        Args = args ?? [];
        _canonicalKey = Args.Count == 0
            ? QualifiedName
            : string.Concat(QualifiedName, "[", string.Join(", ", Args.Select(static a => a.CanonicalKey)), "]");
    }

    public string QualifiedName { get; }

    public NominalKind Kind { get; }

    public bool IsDeclaredLinear { get; }

    public IReadOnlyList<TypeArg> Args { get; }

    public override string CanonicalKey => _canonicalKey;

    public bool Equals(NominalType? other)
    {
        if (other is null)
        {
            return false;
        }

        if (ReferenceEquals(this, other))
        {
            return true;
        }

        return Kind == other.Kind
            && IsDeclaredLinear == other.IsDeclaredLinear
            && string.Equals(_canonicalKey, other._canonicalKey, StringComparison.Ordinal);
    }

    public override int GetHashCode() => HashCode.Combine(Kind, IsDeclaredLinear, StringComparer.Ordinal.GetHashCode(_canonicalKey));
}

public sealed record TypeVarType(string Name, TypeUniverse Universe, VerdandiType? UpperBound = null) : VerdandiType
{
    public override string CanonicalKey => Name;

    public bool Equals(TypeVarType? other) =>
        other is not null && string.Equals(Name, other.Name, StringComparison.Ordinal);

    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Name);
}

public sealed record TupleType : VerdandiType
{
    private readonly string _canonicalKey;

    public TupleType(IReadOnlyList<VerdandiType> elements)
    {
        ArgumentNullException.ThrowIfNull(elements);
        Elements = elements;
        _canonicalKey = string.Concat("(", string.Join(", ", elements.Select(static e => e.CanonicalKey)), ")");
    }

    public IReadOnlyList<VerdandiType> Elements { get; }

    public override string CanonicalKey => _canonicalKey;

    public bool Equals(TupleType? other) =>
        other is not null && string.Equals(_canonicalKey, other._canonicalKey, StringComparison.Ordinal);

    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(_canonicalKey);
}

public sealed record MutType(VerdandiType Inner) : VerdandiType
{
    public override string CanonicalKey => string.Concat("mut ", Inner.CanonicalKey);
}

public sealed record BorrowType(VerdandiType Inner, bool IsMutable) : VerdandiType
{
    public override string CanonicalKey =>
        IsMutable
            ? string.Concat("borrow! ", Inner.CanonicalKey)
            : string.Concat("borrow ", Inner.CanonicalKey);
}

public sealed record IntersectionType : VerdandiType
{
    private readonly string _canonicalKey;

    public IntersectionType(IReadOnlyList<VerdandiType> atoms)
    {
        ArgumentNullException.ThrowIfNull(atoms);
        Atoms = atoms;
        _canonicalKey = string.Concat("(", string.Join(" & ", atoms.Select(static a => a.CanonicalKey)), ")");
    }

    public IReadOnlyList<VerdandiType> Atoms { get; }

    public override string CanonicalKey => _canonicalKey;

    public bool Equals(IntersectionType? other) =>
        other is not null && string.Equals(_canonicalKey, other._canonicalKey, StringComparison.Ordinal);

    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(_canonicalKey);
}

public sealed record UnionType : VerdandiType
{
    private readonly string _canonicalKey;

    public UnionType(IReadOnlyList<VerdandiType> clauses)
    {
        ArgumentNullException.ThrowIfNull(clauses);
        Clauses = clauses;
        _canonicalKey = string.Concat("(", string.Join(" | ", clauses.Select(static c => c.CanonicalKey)), ")");
    }

    public IReadOnlyList<VerdandiType> Clauses { get; }

    public override string CanonicalKey => _canonicalKey;

    public bool Equals(UnionType? other) =>
        other is not null && string.Equals(_canonicalKey, other._canonicalKey, StringComparison.Ordinal);

    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(_canonicalKey);
}
