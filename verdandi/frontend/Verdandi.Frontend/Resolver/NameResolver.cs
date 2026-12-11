using System.Globalization;
using Verdandi.Frontend.Lexer;
using Verdandi.Frontend.Parser;
using Verdandi.Frontend.TypeCheck;

namespace Verdandi.Frontend.Resolver;

/// <summary>
/// Resolves namespaces, imports, `_` namespace-private visibility, `typealias` expansion
/// and cycle detection, nominal `implements` dispatch tables, and named-argument punning.
/// </summary>
public sealed class NameResolver
{
    private readonly Dictionary<string, NamespaceSymbol> _namespaces = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TypeSymbol> _typesByQualifiedName = new(StringComparer.Ordinal);
    private readonly ImplementsTable _implements = new();
    private readonly TypeAlgebra _algebra;
    private readonly List<Diagnostic> _diagnostics = [];
    private readonly Dictionary<string, TypeSymbol> _builtins = new(StringComparer.Ordinal);

    private NameResolver()
    {
        _algebra = new TypeAlgebra(_implements);
        RegisterBuiltins();
    }

    public static ResolveResult Resolve(params CompilationUnit[] units) =>
        Resolve((IEnumerable<CompilationUnit>)units);

    public static ResolveResult Resolve(IEnumerable<CompilationUnit> units)
    {
        ArgumentNullException.ThrowIfNull(units);
        var resolver = new NameResolver();
        return resolver.Run(units.ToList());
    }

    private void RegisterBuiltins()
    {
        var errorEffect = new TypeSymbol("Error", string.Empty, SymbolKind.Effect, isLinear: false, declaration: null);
        var throwOpDecl = new EffectOpDecl(
            "Throw",
            [new ParamDecl("err", new NamedTypeExpr(["e"], [], TextSpan.Empty), TextSpan.Empty)],
            new NamedTypeExpr(["Never"], [], TextSpan.Empty),
            TextSpan.Empty);
        var throwOp = new EffectOpSymbol("Throw", throwOpDecl)
        {
            ReturnType = NeverType.Instance,
        };
        throwOp.ParameterTypes.Add(("err", new TypeVarType("e", TypeUniverse.Polymorphic)));
        errorEffect.Operations["Throw"] = throwOp;
        _builtins["Error"] = errorEffect;

        var arraySym = new TypeSymbol("Array", string.Empty, SymbolKind.Struct, isLinear: false, declaration: null);
        _builtins["Array"] = arraySym;

        var laterSym = new TypeSymbol("Later", string.Empty, SymbolKind.Struct, isLinear: true, declaration: null);
        _builtins["Later"] = laterSym;
    }

    private ResolveResult Run(List<CompilationUnit> units)
    {
        // Pass 1: Collect all top-level declarations per namespace.
        foreach (var unit in units)
        {
            var ns = GetOrCreateNamespace(unit.NamespaceName);
            CollectDeclarations(ns, unit);
        }

        // Pass 2: Bind imports per namespace.
        foreach (var unit in units)
        {
            var ns = _namespaces[unit.NamespaceName];
            BindImports(ns, unit);
        }

        // Pass 3: Expand typealiases with cycle detection.
        foreach (var ns in _namespaces.Values)
        {
            foreach (var sym in ns.Types.Values)
            {
                if (sym.Kind == SymbolKind.TypeAlias && sym.Declaration is TypeAliasDecl alias)
                {
                    var visiting = new HashSet<string>(StringComparer.Ordinal);
                    sym.ExpandedAliasType = ExpandTypeAlias(ns, sym, alias, visiting);
                }
            }
        }

        // Pass 4: Resolve field types, function signatures, effect operations, and nominal implements blocks.
        foreach (var unit in units)
        {
            var ns = _namespaces[unit.NamespaceName];
            ResolveUnitSignatures(ns, unit);
        }

        // Pass 5: Validate named-argument calls & cross-namespace visibility in bodies.
        foreach (var unit in units)
        {
            var ns = _namespaces[unit.NamespaceName];
            ValidateUnitBodies(ns, unit);
        }

        return new ResolveResult(_namespaces, _typesByQualifiedName, _implements, _algebra, _diagnostics);
    }

    private NamespaceSymbol GetOrCreateNamespace(string name)
    {
        if (!_namespaces.TryGetValue(name, out var ns))
        {
            ns = new NamespaceSymbol(name);
            _namespaces[name] = ns;
        }

        return ns;
    }

    private void CollectDeclarations(NamespaceSymbol ns, CompilationUnit unit)
    {
        foreach (var decl in unit.Declarations)
        {
            switch (decl)
            {
                case StructDecl s:
                    {
                        var sym = new TypeSymbol(s.Name, ns.Name, SymbolKind.Struct, s.IsLinear, s);
                        foreach (var f in s.Fields)
                        {
                            sym.Fields[f.Name] = new FieldSymbol(f.Name, ns.Name, f.IsImmutable, f);
                        }

                        foreach (var a in s.TypeAliases)
                        {
                            sym.NestedAliases[a.Name] = a;
                        }

                        foreach (var m in s.Methods)
                        {
                            sym.Methods[m.Name] = new FuncSymbol(m.Name, ns.Name, sym.QualifiedName, m.Receiver, isInterfaceImplementation: false, m);
                        }

                        foreach (var impl in s.ImplementsBlocks)
                        {
                            foreach (var m in impl.Methods)
                            {
                                sym.Methods[m.Name] = new FuncSymbol(m.Name, ns.Name, sym.QualifiedName, m.Receiver, isInterfaceImplementation: true, m);
                            }
                        }

                        RegisterType(ns, sym, s.Span, unit.SourcePath);
                        break;
                    }

                case SingletonDecl sg:
                    {
                        var sym = new TypeSymbol(sg.Name, ns.Name, SymbolKind.Singleton, sg.IsLinear, sg);
                        foreach (var f in sg.Fields)
                        {
                            sym.Fields[f.Name] = new FieldSymbol(f.Name, ns.Name, f.IsImmutable, f);
                        }

                        foreach (var a in sg.TypeAliases)
                        {
                            sym.NestedAliases[a.Name] = a;
                        }

                        foreach (var m in sg.Methods)
                        {
                            sym.Methods[m.Name] = new FuncSymbol(m.Name, ns.Name, sym.QualifiedName, m.Receiver, isInterfaceImplementation: false, m);
                        }

                        foreach (var impl in sg.ImplementsBlocks)
                        {
                            foreach (var m in impl.Methods)
                            {
                                sym.Methods[m.Name] = new FuncSymbol(m.Name, ns.Name, sym.QualifiedName, m.Receiver, isInterfaceImplementation: true, m);
                            }
                        }

                        RegisterType(ns, sym, sg.Span, unit.SourcePath);
                        break;
                    }

                case InterfaceDecl iface:
                    {
                        var sym = new TypeSymbol(iface.Name, ns.Name, SymbolKind.Interface, isLinear: false, iface);
                        foreach (var a in iface.TypeAliases)
                        {
                            sym.NestedAliases[a.Name] = a;
                        }

                        foreach (var m in iface.Methods)
                        {
                            sym.Methods[m.Name] = new FuncSymbol(m.Name, ns.Name, sym.QualifiedName, m.Receiver, isInterfaceImplementation: false, m);
                        }

                        RegisterType(ns, sym, iface.Span, unit.SourcePath);
                        break;
                    }

                case EffectDecl eff:
                    {
                        var sym = new TypeSymbol(eff.Name, ns.Name, SymbolKind.Effect, isLinear: false, eff);
                        foreach (var op in eff.Operations)
                        {
                            sym.Operations[op.Name] = new EffectOpSymbol(op.Name, op);
                        }

                        RegisterType(ns, sym, eff.Span, unit.SourcePath);
                        break;
                    }

                case ActorDecl act:
                    {
                        var sym = new TypeSymbol(act.Name, ns.Name, SymbolKind.Actor, isLinear: true, act);
                        foreach (var f in act.Fields)
                        {
                            sym.Fields[f.Name] = new FieldSymbol(f.Name, ns.Name, f.IsImmutable, f);
                        }

                        foreach (var m in act.Methods)
                        {
                            sym.Methods[m.Name] = new FuncSymbol(m.Name, ns.Name, sym.QualifiedName, m.Receiver, isInterfaceImplementation: false, m);
                        }

                        RegisterType(ns, sym, act.Span, unit.SourcePath);
                        break;
                    }

                case TypeAliasDecl alias:
                    {
                        var sym = new TypeSymbol(alias.Name, ns.Name, SymbolKind.TypeAlias, isLinear: false, alias);
                        RegisterType(ns, sym, alias.Span, unit.SourcePath);
                        break;
                    }

                case FuncDecl fn:
                    {
                        if (!ns.Functions.TryAdd(fn.Name, new FuncSymbol(fn.Name, ns.Name, null, fn.Receiver, isInterfaceImplementation: false, fn)))
                        {
                            ReportError(
                                "VRD2000",
                                string.Format(CultureInfo.InvariantCulture, "Duplicate function declaration '{0}'.", fn.Name),
                                fn.Span,
                                unit.SourcePath);
                        }

                        break;
                    }
            }
        }
    }

    private void RegisterType(NamespaceSymbol ns, TypeSymbol sym, TextSpan span, string? sourcePath)
    {
        if (!ns.Types.TryAdd(sym.Name, sym))
        {
            ReportError(
                "VRD2000",
                string.Format(CultureInfo.InvariantCulture, "Duplicate type declaration '{0}'.", sym.Name),
                span,
                sourcePath);
        }
        else
        {
            _typesByQualifiedName[sym.QualifiedName] = sym;
        }
    }

    private void BindImports(NamespaceSymbol ns, CompilationUnit unit)
    {
        foreach (var imp in unit.Imports)
        {
            var normalized = NormalizeImportPath(imp.Path);
            var qualifier = imp.Alias ?? ExtractLastSegment(normalized);

            if (_namespaces.TryGetValue(normalized, out var targetNs)
                || _namespaces.TryGetValue(imp.Path, out targetNs)
                || _namespaces.TryGetValue(ExtractLastSegment(normalized), out targetNs))
            {
                ns.Imports[qualifier] = targetNs;
            }
            else
            {
                ReportError(
                    "VRD2006",
                    string.Format(CultureInfo.InvariantCulture, "Unresolved import namespace '{0}'.", imp.Path),
                    imp.Span,
                    unit.SourcePath);
            }
        }
    }

    private static string NormalizeImportPath(string path)
    {
        var p = path.Trim();
        while (p.StartsWith("./", StringComparison.Ordinal))
        {
            p = p[2..];
        }

        while (p.StartsWith("../", StringComparison.Ordinal))
        {
            p = p[3..];
        }

        return p;
    }

    private static string ExtractLastSegment(string path)
    {
        var idx = path.AsSpan().LastIndexOf('/');
        return idx >= 0 ? path[(idx + 1)..] : path;
    }

    private VerdandiType ExpandTypeAlias(
        NamespaceSymbol ns,
        TypeSymbol sym,
        TypeAliasDecl alias,
        HashSet<string> visiting)
    {
        if (sym.ExpandedAliasType is not null)
        {
            return sym.ExpandedAliasType;
        }

        if (!visiting.Add(sym.QualifiedName))
        {
            ReportError(
                "VRD2002",
                string.Format(CultureInfo.InvariantCulture, "Cyclic typealias detected involving '{0}'.", sym.Name),
                alias.Span,
                null);
            return AnyType.Instance;
        }

        var typeParams = BuildWhereTypeParams(ns, alias.WhereParams, visiting);
        var resolved = ResolveTypeExpr(ns, alias.Target, typeParams, visiting, null);
        visiting.Remove(sym.QualifiedName);
        return resolved;
    }

    private void ResolveUnitSignatures(NamespaceSymbol ns, CompilationUnit unit)
    {
        foreach (var decl in unit.Declarations)
        {
            switch (decl)
            {
                case StructDecl s:
                    {
                        var sym = ns.Types[s.Name];
                        if (!ReferenceEquals(sym.Declaration, s))
                        {
                            break;
                        }

                        var typeParams = BuildWhereTypeParams(ns, s.WhereParams, []);
                        foreach (var f in s.Fields)
                        {
                            sym.Fields[f.Name].ResolvedType = ResolveTypeExpr(ns, f.Type, typeParams, [], unit.SourcePath);
                        }

                        foreach (var m in s.Methods)
                        {
                            ResolveFuncSignature(ns, sym.Methods[m.Name], typeParams, unit.SourcePath);
                        }

                        foreach (var impl in s.ImplementsBlocks)
                        {
                            ResolveImplementsBlock(ns, sym, impl, typeParams, unit.SourcePath);
                        }

                        break;
                    }

                case SingletonDecl sg:
                    {
                        var sym = ns.Types[sg.Name];
                        if (!ReferenceEquals(sym.Declaration, sg))
                        {
                            break;
                        }

                        var empty = new Dictionary<string, TypeVarType>(StringComparer.Ordinal);
                        foreach (var f in sg.Fields)
                        {
                            sym.Fields[f.Name].ResolvedType = ResolveTypeExpr(ns, f.Type, empty, [], unit.SourcePath);
                        }

                        foreach (var m in sg.Methods)
                        {
                            ResolveFuncSignature(ns, sym.Methods[m.Name], empty, unit.SourcePath);
                        }

                        foreach (var impl in sg.ImplementsBlocks)
                        {
                            ResolveImplementsBlock(ns, sym, impl, empty, unit.SourcePath);
                        }

                        break;
                    }

                case InterfaceDecl iface:
                    {
                        var sym = ns.Types[iface.Name];
                        var typeParams = BuildWhereTypeParams(ns, iface.WhereParams, []);
                        foreach (var m in iface.Methods)
                        {
                            ResolveFuncSignature(ns, sym.Methods[m.Name], typeParams, unit.SourcePath);
                        }

                        break;
                    }

                case EffectDecl eff:
                    {
                        var sym = ns.Types[eff.Name];
                        var typeParams = BuildWhereTypeParams(ns, eff.WhereParams, []);
                        foreach (var op in eff.Operations)
                        {
                            var opSym = sym.Operations[op.Name];
                            opSym.ParameterTypes.Clear();
                            foreach (var p in op.Parameters)
                            {
                                opSym.ParameterTypes.Add((p.Name, ResolveTypeExpr(ns, p.Type, typeParams, [], unit.SourcePath)));
                            }

                            opSym.ReturnType = ResolveTypeExpr(ns, op.ReturnType, typeParams, [], unit.SourcePath);
                        }

                        break;
                    }

                case ActorDecl act:
                    {
                        var sym = ns.Types[act.Name];
                        var typeParams = BuildWhereTypeParams(ns, act.WhereParams, []);
                        foreach (var f in act.Fields)
                        {
                            sym.Fields[f.Name].ResolvedType = ResolveTypeExpr(ns, f.Type, typeParams, [], unit.SourcePath);
                        }

                        foreach (var m in act.Methods)
                        {
                            ResolveFuncSignature(ns, sym.Methods[m.Name], typeParams, unit.SourcePath);
                        }

                        break;
                    }

                case FuncDecl fn:
                    {
                        var sym = ns.Functions[fn.Name];
                        if (!ReferenceEquals(sym.Declaration, fn))
                        {
                            break;
                        }

                        ResolveFuncSignature(ns, sym, new Dictionary<string, TypeVarType>(StringComparer.Ordinal), unit.SourcePath);
                        break;
                    }
            }
        }
    }

    private void ResolveImplementsBlock(
        NamespaceSymbol ns,
        TypeSymbol concreteSym,
        ImplementsBlock impl,
        Dictionary<string, TypeVarType> ownerTypeParams,
        string? sourcePath)
    {
        var ifaceType = ResolveTypeExpr(ns, impl.InterfaceType, ownerTypeParams, [], sourcePath);
        if (ifaceType is not NominalType ifaceNom || ifaceNom.Kind != NominalKind.Interface)
        {
            ReportError(
                "VRD2003",
                string.Format(CultureInfo.InvariantCulture, "'{0}' is not an interface and cannot be implemented.", ifaceType.CanonicalKey),
                impl.InterfaceType.Span,
                sourcePath);
            return;
        }

        var implMethods = new List<FuncSymbol>();
        foreach (var m in impl.Methods)
        {
            var mSym = concreteSym.Methods[m.Name];
            ResolveFuncSignature(ns, mSym, ownerTypeParams, sourcePath);
            implMethods.Add(mSym);
        }

        // Verify all interface methods are implemented with matching names, receiver modes, and parameter names.
        var ifaceSym = FindTypeByQualifiedName(ifaceNom.QualifiedName);
        if (ifaceSym is not null)
        {
            foreach (var req in ifaceSym.Methods.Values)
            {
                var found = implMethods.FirstOrDefault(m => string.Equals(m.Name, req.Name, StringComparison.Ordinal));
                if (found is null)
                {
                    ReportError(
                        "VRD2004",
                        string.Format(
                            CultureInfo.InvariantCulture,
                            "Type '{0}' does not implement required method '{1}' of interface '{2}'.",
                            concreteSym.Name,
                            req.Name,
                            ifaceSym.Name),
                        impl.Span,
                        sourcePath);
                    continue;
                }

                if (found.Receiver != req.Receiver)
                {
                    ReportError(
                        "VRD2004",
                        string.Format(
                            CultureInfo.InvariantCulture,
                            "Method '{0}' in '{1}' has receiver mode '{2}', expected '{3}' from interface '{4}'.",
                            found.Name,
                            concreteSym.Name,
                            found.Receiver,
                            req.Receiver,
                            ifaceSym.Name),
                        found.Declaration.Span,
                        sourcePath);
                }

                if (found.ParameterTypes.Count != req.ParameterTypes.Count)
                {
                    ReportError(
                        "VRD2004",
                        string.Format(
                            CultureInfo.InvariantCulture,
                            "Method '{0}' in '{1}' has {2} parameter(s), expected {3} from interface '{4}'.",
                            found.Name,
                            concreteSym.Name,
                            found.ParameterTypes.Count,
                            req.ParameterTypes.Count,
                            ifaceSym.Name),
                        found.Declaration.Span,
                        sourcePath);
                }
                else
                {
                    for (var i = 0; i < req.ParameterTypes.Count; i++)
                    {
                        if (!string.Equals(found.ParameterTypes[i].Name, req.ParameterTypes[i].Name, StringComparison.Ordinal))
                        {
                            ReportError(
                                "VRD2004",
                                string.Format(
                                    CultureInfo.InvariantCulture,
                                    "Parameter '{0}' of method '{1}' in '{2}' must match interface parameter name '{3}'.",
                                    found.ParameterTypes[i].Name,
                                    found.Name,
                                    concreteSym.Name,
                                    req.ParameterTypes[i].Name),
                                found.Declaration.Span,
                                sourcePath);
                        }
                    }
                }
            }
        }

        concreteSym.ImplementedInterfaces.Add(ifaceNom);
        _implements.Register(concreteSym.QualifiedName, ifaceNom, implMethods);
    }

    private void ResolveFuncSignature(
        NamespaceSymbol ns,
        FuncSymbol sym,
        Dictionary<string, TypeVarType> inheritedTypeParams,
        string? sourcePath)
    {
        var typeParams = new Dictionary<string, TypeVarType>(inheritedTypeParams, StringComparer.Ordinal);
        foreach (var kv in BuildWhereTypeParams(ns, sym.Declaration.WhereParams, []))
        {
            typeParams[kv.Key] = kv.Value;
        }

        sym.ParameterTypes.Clear();
        foreach (var p in sym.Declaration.Parameters)
        {
            sym.ParameterTypes.Add((p.Name, ResolveTypeExpr(ns, p.Type, typeParams, [], sourcePath)));
        }

        sym.ReturnType = sym.Declaration.ReturnType is not null
            ? ResolveTypeExpr(ns, sym.Declaration.ReturnType, typeParams, [], sourcePath)
            : NoneType.Instance;

        sym.Effects.Clear();
        foreach (var eff in sym.Declaration.Effects)
        {
            sym.Effects.Add(ResolveTypeExpr(ns, eff, typeParams, [], sourcePath));
        }
    }

    private Dictionary<string, TypeVarType> BuildWhereTypeParams(
        NamespaceSymbol ns,
        IReadOnlyList<WhereClauseItem> whereItems,
        HashSet<string> visiting)
    {
        var map = new Dictionary<string, TypeVarType>(StringComparer.Ordinal);

        // First register all type variable names so F-bounded references (e.g. `t <: IComparable[t]`) resolve.
        foreach (var item in whereItems)
        {
            if (item is TypeWhereParam tp)
            {
                var universe = tp.Kind switch
                {
                    TypeParamKind.Free => TypeUniverse.Free,
                    TypeParamKind.Linear => TypeUniverse.Linear,
                    _ => TypeUniverse.Polymorphic,
                };
                if (map.TryGetValue(tp.Name, out var existing))
                {
                    if (tp.Kind != TypeParamKind.Type)
                    {
                        map[tp.Name] = existing with { Universe = universe };
                    }
                }
                else
                {
                    map[tp.Name] = new TypeVarType(tp.Name, universe);
                }
            }
        }

        // Second pass: resolve upper bounds with all type variables in scope.
        foreach (var item in whereItems)
        {
            if (item is TypeWhereParam tp && tp.Bound is not null)
            {
                var bound = ResolveTypeExpr(ns, tp.Bound, map, visiting, null);
                map[tp.Name] = map[tp.Name] with { UpperBound = bound };
            }
        }

        return map;
    }

    public VerdandiType ResolveTypeExpr(
        NamespaceSymbol ns,
        TypeExpr expr,
        IReadOnlyDictionary<string, TypeVarType> typeParams,
        HashSet<string> visiting,
        string? sourcePath)
    {
        ArgumentNullException.ThrowIfNull(ns);
        ArgumentNullException.ThrowIfNull(expr);
        ArgumentNullException.ThrowIfNull(typeParams);
        ArgumentNullException.ThrowIfNull(visiting);

        switch (expr)
        {
            case UnionTypeExpr u:
                return _algebra.MakeUnion(u.Members.Select(m => ResolveTypeExpr(ns, m, typeParams, visiting, sourcePath)));
            case IntersectionTypeExpr i:
                return _algebra.MakeIntersection(i.Members.Select(m => ResolveTypeExpr(ns, m, typeParams, visiting, sourcePath)));
            case TupleTypeExpr t:
                return _algebra.MakeTuple(t.Elements.Select(e => ResolveTypeExpr(ns, e, typeParams, visiting, sourcePath)));
            case MutTypeExpr m:
                return new MutType(ResolveTypeExpr(ns, m.Inner, typeParams, visiting, sourcePath));
            case BorrowTypeExpr b:
                return new BorrowType(ResolveTypeExpr(ns, b.Inner, typeParams, visiting, sourcePath), b.IsMutable);
            case NamedTypeExpr named:
                return ResolveNamedType(ns, named, typeParams, visiting, sourcePath);
            default:
                return AnyType.Instance;
        }
    }

    private VerdandiType ResolveNamedType(
        NamespaceSymbol ns,
        NamedTypeExpr named,
        IReadOnlyDictionary<string, TypeVarType> typeParams,
        HashSet<string> visiting,
        string? sourcePath)
    {
        if (named.Path.Count == 1)
        {
            var name = named.Path[0];
            if (name == "None")
            {
                return NoneType.Instance;
            }

            if (name == "Never")
            {
                return NeverType.Instance;
            }

            if (name == "Any")
            {
                return AnyType.Instance;
            }

            if (PrimitiveType.TryFromName(name, out var prim) && prim is not null)
            {
                return prim;
            }

            if (typeParams.TryGetValue(name, out var tv))
            {
                return tv;
            }

            if (name is "Array" or "Later")
            {
                var args = ResolveTypeArgs(ns, named.TypeArgs, typeParams, visiting, sourcePath);
                var kind = name == "Array" ? NominalKind.Array : NominalKind.Later;
                return new NominalType(name, kind, isDeclaredLinear: name == "Later", args);
            }

            if (ns.Types.TryGetValue(name, out var localSym))
            {
                return InstantiateTypeSymbol(ns, localSym, named.TypeArgs, typeParams, visiting, sourcePath);
            }

            if (_builtins.TryGetValue(name, out var builtinSym))
            {
                return InstantiateTypeSymbol(ns, builtinSym, named.TypeArgs, typeParams, visiting, sourcePath);
            }

            ReportError(
                "VRD2007",
                string.Format(CultureInfo.InvariantCulture, "Unknown type '{0}'.", name),
                named.Span,
                sourcePath);
            return AnyType.Instance;
        }

        // Qualified path: `nsAlias.TypeName`
        var qualifier = named.Path[0];
        var typeName = named.Path[^1];
        if (ns.Imports.TryGetValue(qualifier, out var importedNs))
        {
            if (importedNs.Types.TryGetValue(typeName, out var importedSym))
            {
                if (importedSym.IsPrivate && !string.Equals(importedNs.Name, ns.Name, StringComparison.Ordinal))
                {
                    ReportError(
                        "VRD2001",
                        string.Format(
                            CultureInfo.InvariantCulture,
                            "Cannot access namespace-private type '{0}' in namespace '{1}'.",
                            typeName,
                            importedNs.Name),
                        named.Span,
                        sourcePath);
                }

                return InstantiateTypeSymbol(importedNs, importedSym, named.TypeArgs, typeParams, visiting, sourcePath);
            }

            ReportError(
                "VRD2007",
                string.Format(CultureInfo.InvariantCulture, "Type '{0}' not found in namespace '{1}'.", typeName, importedNs.Name),
                named.Span,
                sourcePath);
            return AnyType.Instance;
        }

        ReportError(
            "VRD2006",
            string.Format(CultureInfo.InvariantCulture, "Unknown namespace qualifier '{0}'.", qualifier),
            named.Span,
            sourcePath);
        return AnyType.Instance;
    }

    private VerdandiType InstantiateTypeSymbol(
        NamespaceSymbol ownerNs,
        TypeSymbol sym,
        IReadOnlyList<TypeArgExpr> argExprs,
        IReadOnlyDictionary<string, TypeVarType> callerTypeParams,
        HashSet<string> visiting,
        string? sourcePath)
    {
        if (sym.Kind == SymbolKind.TypeAlias && sym.Declaration is TypeAliasDecl alias)
        {
            var expanded = ExpandTypeAlias(ownerNs, sym, alias, visiting);
            if (alias.WhereParams.Count > 0 && argExprs.Count > 0)
            {
                var subst = new Dictionary<string, VerdandiType>(StringComparer.Ordinal);
                for (var i = 0; i < Math.Min(alias.WhereParams.Count, argExprs.Count); i++)
                {
                    var paramName = argExprs[i].Name ?? alias.WhereParams[i].Name;
                    if (argExprs[i].TypeValue is not null)
                    {
                        subst[paramName] = ResolveTypeExpr(ownerNs, argExprs[i].TypeValue!, callerTypeParams, visiting, sourcePath);
                    }
                }

                return SubstituteTypeVars(expanded, subst);
            }

            return expanded;
        }

        var args = ResolveTypeArgs(ownerNs, argExprs, callerTypeParams, visiting, sourcePath);
        var kind = sym.Kind switch
        {
            SymbolKind.Struct => NominalKind.Struct,
            SymbolKind.Singleton => NominalKind.Singleton,
            SymbolKind.Interface => NominalKind.Interface,
            SymbolKind.Effect => NominalKind.Effect,
            SymbolKind.Actor => NominalKind.Actor,
            _ => NominalKind.Struct,
        };
        return new NominalType(sym.QualifiedName, kind, sym.IsLinear, args);
    }

    private List<TypeArg> ResolveTypeArgs(
        NamespaceSymbol ns,
        IReadOnlyList<TypeArgExpr> argExprs,
        IReadOnlyDictionary<string, TypeVarType> typeParams,
        HashSet<string> visiting,
        string? sourcePath)
    {
        var args = new List<TypeArg>(argExprs.Count);
        foreach (var a in argExprs)
        {
            if (a.ValueExpr is IntLiteralExpr intLit)
            {
                args.Add(TypeArg.FromInt(intLit.Value));
            }
            else if (a.TypeValue is NamedTypeExpr { Path.Count: 1, TypeArgs.Count: 0 } maybeParam
                && !PrimitiveType.TryFromName(maybeParam.Path[0], out _)
                && maybeParam.Path[0] is not "None" and not "Never" and not "Any"
                && !typeParams.ContainsKey(maybeParam.Path[0])
                && !ns.Types.ContainsKey(maybeParam.Path[0])
                && !_builtins.ContainsKey(maybeParam.Path[0]))
            {
                // Dependent value parameter name (e.g., `n` in `Array[n, i64]`)
                args.Add(TypeArg.FromParam(maybeParam.Path[0]));
            }
            else if (a.TypeValue is not null)
            {
                args.Add(TypeArg.FromType(ResolveTypeExpr(ns, a.TypeValue, typeParams, visiting, sourcePath)));
            }
        }

        return args;
    }

    private VerdandiType SubstituteTypeVars(VerdandiType type, IReadOnlyDictionary<string, VerdandiType> subst)
    {
        return type switch
        {
            TypeVarType tv when subst.TryGetValue(tv.Name, out var replacement) => replacement,
            UnionType u => _algebra.MakeUnion(u.Clauses.Select(c => SubstituteTypeVars(c, subst))),
            IntersectionType i => _algebra.MakeIntersection(i.Atoms.Select(a => SubstituteTypeVars(a, subst))),
            TupleType t => _algebra.MakeTuple(t.Elements.Select(e => SubstituteTypeVars(e, subst))),
            MutType m => new MutType(SubstituteTypeVars(m.Inner, subst)),
            BorrowType b => new BorrowType(SubstituteTypeVars(b.Inner, subst), b.IsMutable),
            NominalType n when n.Args.Count > 0 => new NominalType(
                n.QualifiedName,
                n.Kind,
                n.IsDeclaredLinear,
                n.Args.Select(a => a.TypeValue is not null ? TypeArg.FromType(SubstituteTypeVars(a.TypeValue, subst)) : a).ToList()),
            _ => type,
        };
    }

    private void ValidateUnitBodies(NamespaceSymbol ns, CompilationUnit unit)
    {
        foreach (var decl in unit.Declarations)
        {
            switch (decl)
            {
                case FuncDecl fn when fn.Body is not null:
                    ValidateStmts(ns, fn.Body, unit.SourcePath);
                    break;
                case StructDecl s:
                    foreach (var m in s.Methods.Where(static x => x.Body is not null))
                    {
                        ValidateStmts(ns, m.Body!, unit.SourcePath);
                    }

                    foreach (var impl in s.ImplementsBlocks)
                    {
                        foreach (var m in impl.Methods.Where(static x => x.Body is not null))
                        {
                            ValidateStmts(ns, m.Body!, unit.SourcePath);
                        }
                    }

                    break;
                case SingletonDecl sg:
                    foreach (var m in sg.Methods.Where(static x => x.Body is not null))
                    {
                        ValidateStmts(ns, m.Body!, unit.SourcePath);
                    }

                    foreach (var impl in sg.ImplementsBlocks)
                    {
                        foreach (var m in impl.Methods.Where(static x => x.Body is not null))
                        {
                            ValidateStmts(ns, m.Body!, unit.SourcePath);
                        }
                    }

                    break;
                case ActorDecl act:
                    foreach (var m in act.Methods.Where(static x => x.Body is not null))
                    {
                        ValidateStmts(ns, m.Body!, unit.SourcePath);
                    }

                    break;
            }
        }
    }

    private void ValidateStmts(NamespaceSymbol ns, IReadOnlyList<Stmt> stmts, string? sourcePath)
    {
        foreach (var stmt in stmts)
        {
            switch (stmt)
            {
                case LetStmt let:
                    ValidateExpr(ns, let.Initializer, sourcePath);
                    break;
                case AssignStmt assign:
                    ValidateExpr(ns, assign.Target, sourcePath);
                    ValidateExpr(ns, assign.Value, sourcePath);
                    break;
                case RetStmt ret when ret.Value is not null:
                    ValidateExpr(ns, ret.Value, sourcePath);
                    break;
                case ExprStmt es:
                    ValidateExpr(ns, es.Expression, sourcePath);
                    break;
                case IfStmt ifs:
                    ValidateExpr(ns, ifs.Condition, sourcePath);
                    ValidateStmts(ns, ifs.ThenBranch, sourcePath);
                    foreach (var ei in ifs.ElsifBranches)
                    {
                        ValidateExpr(ns, ei.Condition, sourcePath);
                        ValidateStmts(ns, ei.Body, sourcePath);
                    }

                    if (ifs.ElseBranch is not null)
                    {
                        ValidateStmts(ns, ifs.ElseBranch, sourcePath);
                    }

                    break;
                case MatchStmt m:
                    ValidateExpr(ns, m.Scrutinee, sourcePath);
                    foreach (var c in m.Cases)
                    {
                        ValidateStmts(ns, c.Body, sourcePath);
                    }

                    break;
                case ForStmt f:
                    ValidateExpr(ns, f.Iterable, sourcePath);
                    ValidateStmts(ns, f.Body, sourcePath);
                    break;
                case WhileStmt w:
                    ValidateExpr(ns, w.Condition, sourcePath);
                    ValidateStmts(ns, w.Body, sourcePath);
                    break;
                case BorrowStmt b:
                    ValidateExpr(ns, b.Target, sourcePath);
                    ValidateStmts(ns, b.Body, sourcePath);
                    break;
                case DeferStmt d:
                    ValidateStmts(ns, d.Body, sourcePath);
                    break;
            }
        }
    }

    private void ValidateExpr(NamespaceSymbol ns, Expr expr, string? sourcePath)
    {
        switch (expr)
        {
            case UnaryExpr u:
                ValidateExpr(ns, u.Operand, sourcePath);
                break;
            case BinaryExpr b:
                ValidateExpr(ns, b.Left, sourcePath);
                ValidateExpr(ns, b.Right, sourcePath);
                break;
            case RangeExpr r:
                ValidateExpr(ns, r.Start, sourcePath);
                ValidateExpr(ns, r.End, sourcePath);
                break;
            case BorrowExpr be:
                ValidateExpr(ns, be.Target, sourcePath);
                break;
            case TupleExpr tup:
                foreach (var e in tup.Elements)
                {
                    ValidateExpr(ns, e, sourcePath);
                }

                break;
            case TupleIndexExpr ti:
                ValidateExpr(ns, ti.Target, sourcePath);
                break;
            case ArrayLiteralExpr arr:
                foreach (var e in arr.Elements)
                {
                    ValidateExpr(ns, e, sourcePath);
                }

                break;
            case ArrayRepeatExpr rep:
                ValidateExpr(ns, rep.Value, sourcePath);
                ValidateExpr(ns, rep.Count, sourcePath);
                break;
            case IndexExpr idx:
                ValidateExpr(ns, idx.Target, sourcePath);
                ValidateExpr(ns, idx.Index, sourcePath);
                break;
            case StructConstructExpr sc:
                foreach (var f in sc.Fields)
                {
                    ValidateExpr(ns, f.Value, sourcePath);
                }

                break;
            case MemberAccessExpr ma:
                ValidateExpr(ns, ma.Target, sourcePath);
                if (ma.Target is IdentExpr id && ns.Imports.TryGetValue(id.Name, out var targetNs))
                {
                    if (ma.Member.Length > 0 && ma.Member[0] == '_' && !string.Equals(targetNs.Name, ns.Name, StringComparison.Ordinal))
                    {
                        ReportError(
                            "VRD2001",
                            string.Format(
                                CultureInfo.InvariantCulture,
                                "Cannot access namespace-private symbol '{0}' in namespace '{1}'.",
                                ma.Member,
                                targetNs.Name),
                            ma.Span,
                            sourcePath);
                    }
                }

                break;
            case CallExpr call:
                ValidateExpr(ns, call.Callee, sourcePath);
                foreach (var arg in call.Arguments)
                {
                    ValidateExpr(ns, arg.Value, sourcePath);
                }

                ValidateCallNamedArgs(ns, call, sourcePath);
                break;
            case PerformExpr pf:
                foreach (var arg in pf.Arguments)
                {
                    ValidateExpr(ns, arg.Value, sourcePath);
                }

                break;
            case HandleExpr h:
                ValidateStmts(ns, h.Body, sourcePath);
                foreach (var c in h.Clauses)
                {
                    ValidateStmts(ns, c.Body, sourcePath);
                }

                break;
        }
    }

    private void ValidateCallNamedArgs(NamespaceSymbol ns, CallExpr call, string? sourcePath)
    {
        FuncSymbol? targetFunc = null;
        if (call.Callee is IdentExpr id)
        {
            ns.Functions.TryGetValue(id.Name, out targetFunc);
        }
        else if (call.Callee is MemberAccessExpr { Target: IdentExpr qual } ma
            && ns.Imports.TryGetValue(qual.Name, out var importedNs))
        {
            if (importedNs.Functions.TryGetValue(ma.Member, out var fn))
            {
                if (fn.IsPrivate && !string.Equals(importedNs.Name, ns.Name, StringComparison.Ordinal))
                {
                    ReportError(
                        "VRD2001",
                        string.Format(
                            CultureInfo.InvariantCulture,
                            "Cannot call namespace-private function '{0}' in namespace '{1}'.",
                            ma.Member,
                            importedNs.Name),
                        call.Span,
                        sourcePath);
                }

                targetFunc = fn;
            }
        }

        if (targetFunc is null)
        {
            return;
        }

        ValidateArgumentsAgainstSignature(targetFunc.Name, targetFunc.ParameterTypes, call.Arguments, call.Span, sourcePath);
    }

    public void ValidateArgumentsAgainstSignature(
        string calleeName,
        IReadOnlyList<(string Name, VerdandiType Type)> parameters,
        IReadOnlyList<CallArg> arguments,
        TextSpan callSpan,
        string? sourcePath)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(arguments);
        var expectedNames = new HashSet<string>(parameters.Select(static p => p.Name), StringComparer.Ordinal);
        var providedNames = new HashSet<string>(StringComparer.Ordinal);

        foreach (var arg in arguments)
        {
            if (arg.Name is null)
            {
                continue;
            }

            if (!expectedNames.Contains(arg.Name))
            {
                var suggestion = parameters.Count == 1
                    ? string.Format(CultureInfo.InvariantCulture, " Did you mean '{0} = {1}'?", parameters[0].Name, arg.Name)
                    : string.Empty;
                ReportError(
                    "VRD2005",
                    string.Format(
                        CultureInfo.InvariantCulture,
                        arg.IsPunning
                            ? "Punning argument '{0}' does not match any parameter of '{1}'.{2}"
                            : "Unknown named argument '{0}' for '{1}'.{2}",
                        arg.Name,
                        calleeName,
                        suggestion),
                    arg.Span,
                    sourcePath);
            }
            else if (!providedNames.Add(arg.Name))
            {
                ReportError(
                    "VRD2005",
                    string.Format(CultureInfo.InvariantCulture, "Duplicate argument '{0}' in call to '{1}'.", arg.Name, calleeName),
                    arg.Span,
                    sourcePath);
            }
        }

        foreach (var p in parameters)
        {
            if (!providedNames.Contains(p.Name))
            {
                ReportError(
                    "VRD2005",
                    string.Format(CultureInfo.InvariantCulture, "Missing required argument '{0}' in call to '{1}'.", p.Name, calleeName),
                    callSpan,
                    sourcePath);
            }
        }
    }

    private TypeSymbol? FindTypeByQualifiedName(string qualifiedName) =>
        _typesByQualifiedName.TryGetValue(qualifiedName, out var sym) ? sym : null;

    private void ReportError(string code, string message, TextSpan span, string? sourcePath)
    {
        _diagnostics.Add(new Diagnostic(code, DiagnosticSeverity.Error, message, span, sourcePath));
    }
}
