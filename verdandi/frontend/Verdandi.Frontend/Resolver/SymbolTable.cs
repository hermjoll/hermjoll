using System.Collections.ObjectModel;
using Verdandi.Frontend.Lexer;
using Verdandi.Frontend.Parser;
using Verdandi.Frontend.TypeCheck;

namespace Verdandi.Frontend.Resolver;

public enum SymbolKind
{
    Struct,
    Singleton,
    Interface,
    Effect,
    Actor,
    TypeAlias,
    Function,
}

public sealed class FieldSymbol
{
    public FieldSymbol(string name, string ownerNamespace, bool isImmutable, FieldDecl declaration)
    {
        Name = name;
        OwnerNamespace = ownerNamespace;
        IsImmutable = isImmutable;
        Declaration = declaration;
    }

    public string Name { get; }

    public string OwnerNamespace { get; }

    public bool IsImmutable { get; }

    public bool IsPrivate => Name.Length > 0 && Name[0] == '_';

    public FieldDecl Declaration { get; }

    public VerdandiType ResolvedType { get; set; } = AnyType.Instance;
}

public sealed class FuncSymbol
{
    public FuncSymbol(
        string name,
        string ownerNamespace,
        string? ownerType,
        ReceiverMode receiver,
        bool isInterfaceImplementation,
        FuncDecl declaration)
    {
        Name = name;
        OwnerNamespace = ownerNamespace;
        OwnerType = ownerType;
        Receiver = receiver;
        IsInterfaceImplementation = isInterfaceImplementation;
        Declaration = declaration;
    }

    public string Name { get; }

    public string OwnerNamespace { get; }

    public string? OwnerType { get; }

    public ReceiverMode Receiver { get; }

    public bool IsInterfaceImplementation { get; }

    public bool IsPrivate => Name.Length > 0 && Name[0] == '_';

    public FuncDecl Declaration { get; }

    public Collection<(string Name, VerdandiType Type)> ParameterTypes { get; } = [];

    public VerdandiType ReturnType { get; set; } = NoneType.Instance;

    public Collection<VerdandiType> Effects { get; } = [];
}

public sealed class EffectOpSymbol
{
    public EffectOpSymbol(string name, EffectOpDecl declaration)
    {
        Name = name;
        Declaration = declaration;
    }

    public string Name { get; }

    public EffectOpDecl Declaration { get; }

    public Collection<(string Name, VerdandiType Type)> ParameterTypes { get; } = [];

    public VerdandiType ReturnType { get; set; } = NeverType.Instance;
}

public sealed class TypeSymbol
{
    public TypeSymbol(
        string name,
        string ownerNamespace,
        SymbolKind kind,
        bool isLinear,
        TopLevelDecl? declaration)
    {
        Name = name;
        OwnerNamespace = ownerNamespace;
        QualifiedName = string.IsNullOrEmpty(ownerNamespace) ? name : $"{ownerNamespace}.{name}";
        Kind = kind;
        IsLinear = isLinear;
        Declaration = declaration;
    }

    public string Name { get; }

    public string OwnerNamespace { get; }

    public string QualifiedName { get; }

    public SymbolKind Kind { get; }

    public bool IsLinear { get; }

    public bool IsPrivate => Name.Length > 0 && Name[0] == '_';

    public TopLevelDecl? Declaration { get; }

    public Dictionary<string, FieldSymbol> Fields { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, FuncSymbol> Methods { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, TypeAliasDecl> NestedAliases { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, EffectOpSymbol> Operations { get; } = new(StringComparer.Ordinal);

    public Collection<NominalType> ImplementedInterfaces { get; } = [];

    public VerdandiType? ExpandedAliasType { get; set; }
}

public sealed class NamespaceSymbol
{
    public NamespaceSymbol(string name)
    {
        Name = name;
    }

    public string Name { get; }

    public Dictionary<string, TypeSymbol> Types { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, FuncSymbol> Functions { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, NamespaceSymbol> Imports { get; } = new(StringComparer.Ordinal);
}

public sealed class ImplementsTable : INominalHierarchy
{
    private readonly Dictionary<(string Concrete, string Interface), IReadOnlyList<FuncSymbol>> _dispatch = new();
    private readonly Dictionary<string, List<NominalType>> _interfacesByConcrete = new(StringComparer.Ordinal);

    public void Register(string concreteQualifiedName, NominalType interfaceType, IReadOnlyList<FuncSymbol> methods)
    {
        ArgumentNullException.ThrowIfNull(concreteQualifiedName);
        ArgumentNullException.ThrowIfNull(interfaceType);
        ArgumentNullException.ThrowIfNull(methods);

        _dispatch[(concreteQualifiedName, interfaceType.QualifiedName)] = methods;
        if (!_interfacesByConcrete.TryGetValue(concreteQualifiedName, out var list))
        {
            list = [];
            _interfacesByConcrete[concreteQualifiedName] = list;
        }

        list.Add(interfaceType);
    }

    public bool IsImplementedBy(string concreteQualifiedName, string interfaceQualifiedName) =>
        _dispatch.ContainsKey((concreteQualifiedName, interfaceQualifiedName));

    public IReadOnlyList<NominalType> GetImplementedInterfaces(NominalType concreteType)
    {
        ArgumentNullException.ThrowIfNull(concreteType);
        return _interfacesByConcrete.TryGetValue(concreteType.QualifiedName, out var list) ? list : [];
    }

    public bool TryGetMethods(string concreteQualifiedName, string interfaceQualifiedName, out IReadOnlyList<FuncSymbol>? methods) =>
        _dispatch.TryGetValue((concreteQualifiedName, interfaceQualifiedName), out methods);
}

public sealed record ResolveResult(
    IReadOnlyDictionary<string, NamespaceSymbol> Namespaces,
    IReadOnlyDictionary<string, TypeSymbol> TypesByQualifiedName,
    ImplementsTable ImplementsTable,
    TypeAlgebra TypeAlgebra,
    IReadOnlyList<Diagnostic> Diagnostics)
{
    public bool HasErrors => Diagnostics.Any(static d => d.Severity == DiagnosticSeverity.Error);
}
