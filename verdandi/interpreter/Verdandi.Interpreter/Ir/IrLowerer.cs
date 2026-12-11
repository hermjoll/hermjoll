using Verdandi.Frontend;
using Verdandi.Frontend.Lexer;
using Verdandi.Frontend.Linearity;
using Verdandi.Frontend.Parser;
using Verdandi.Frontend.Resolver;
using Verdandi.Frontend.TypeCheck;

namespace Verdandi.Interpreter.Ir;

/// <summary>
/// Lowers a checked <see cref="CompilationResult"/> (AST + symbol table + DNF types +
/// needs-check annotations + linearity dup/era plan) into the executable semantic IR.
/// </summary>
public sealed class IrLowerer
{
    private readonly CompilationResult _compilation;
    private readonly IrLoweringOptions _options;
    private readonly ResolveResult _resolved;
    private readonly TypeCheckResult _typed;
    private readonly LinearityResult _linearity;
    private readonly Dictionary<string, List<LoweringOp>> _opsByFunction;
    private readonly Dictionary<TextSpan, List<NeedsCheckAnnotation>> _needsBySpan;
    private readonly Dictionary<string, TypeSymbol> _effectsByName;
    private readonly HashSet<TextSpan> _checkedArithSpans;

    private IrLowerer(CompilationResult compilation, IrLoweringOptions options)
    {
        _compilation = compilation;
        _options = options;
        _resolved = compilation.Resolved ?? throw new InvalidOperationException("Compilation result has no resolved symbols.");
        _typed = compilation.TypeChecked ?? throw new InvalidOperationException("Compilation result has no type-check result.");
        _linearity = compilation.Linearity ?? throw new InvalidOperationException("Compilation result has no linearity result.");

        _opsByFunction = new Dictionary<string, List<LoweringOp>>(
            Math.Max(4, _linearity.LoweringPlan.Operations.Count / 2),
            StringComparer.Ordinal);
        foreach (var op in _linearity.LoweringPlan.Operations)
        {
            if (!_opsByFunction.TryGetValue(op.FunctionName, out var list))
            {
                list = [];
                _opsByFunction[op.FunctionName] = list;
            }

            list.Add(op);
        }

        _needsBySpan = new Dictionary<TextSpan, List<NeedsCheckAnnotation>>(_typed.NeedsChecks.Count);
        foreach (var check in _typed.NeedsChecks)
        {
            if (!_needsBySpan.TryGetValue(check.CallSiteSpan, out var list))
            {
                list = [];
                _needsBySpan[check.CallSiteSpan] = list;
            }

            list.Add(check);
        }

        _checkedArithSpans = new HashSet<TextSpan>(_typed.CheckedArithmeticOps.Count);
        foreach (var arithOp in _typed.CheckedArithmeticOps)
        {
            _checkedArithSpans.Add(arithOp.Span);
        }

        _effectsByName = new Dictionary<string, TypeSymbol>(StringComparer.Ordinal);
        foreach (var sym in _resolved.TypesByQualifiedName.Values)
        {
            if (sym.Kind == SymbolKind.Effect)
            {
                _effectsByName.TryAdd(sym.Name, sym);
            }
        }
    }

    public static IrProgram Lower(CompilationResult compilation, IrLoweringOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(compilation);
        if (compilation.HasErrors)
        {
            var first = compilation.Diagnostics.First(static d => d.Severity == DiagnosticSeverity.Error);
            throw new InvalidOperationException($"Cannot lower compilation unit with frontend errors: [{first.Code}] {first.Message}");
        }

        var lowerer = new IrLowerer(compilation, options ?? new IrLoweringOptions());
        return lowerer.LowerProgram();
    }

    private IrProgram LowerProgram()
    {
        var namespaces = new Dictionary<string, IrNamespace>(_resolved.Namespaces.Count, StringComparer.Ordinal);
        var structs = new Dictionary<string, IrStruct>(_resolved.TypesByQualifiedName.Count, StringComparer.Ordinal);
        var singletons = new Dictionary<string, IrSingleton>(StringComparer.Ordinal);
        var actors = new Dictionary<string, IrActor>(StringComparer.Ordinal);

        foreach (var ns in _resolved.Namespaces.Values)
        {
            var funcs = new Dictionary<string, IrFunction>(ns.Functions.Count, StringComparer.Ordinal);
            foreach (var fnSym in ns.Functions.Values)
            {
                funcs[fnSym.Name] = LowerFunction(ns, ownerType: null, fnSym);
            }

            var imports = new Dictionary<string, string>(ns.Imports.Count, StringComparer.Ordinal);
            foreach (var imp in ns.Imports)
            {
                imports[imp.Key] = imp.Value.Name;
            }

            namespaces[ns.Name] = new IrNamespace(ns.Name, funcs, imports);

            foreach (var typeSym in ns.Types.Values)
            {
                switch (typeSym.Kind)
                {
                    case SymbolKind.Struct when typeSym.Declaration is StructDecl sd:
                        structs[typeSym.QualifiedName] = LowerStruct(ns, typeSym, sd);
                        break;
                    case SymbolKind.Singleton when typeSym.Declaration is SingletonDecl sgd:
                        singletons[typeSym.QualifiedName] = LowerSingleton(ns, typeSym, sgd);
                        break;
                    case SymbolKind.Actor when typeSym.Declaration is ActorDecl ad:
                        actors[typeSym.QualifiedName] = LowerActor(ns, typeSym, ad);
                        break;
                }
            }
        }

        return new IrProgram(
            _compilation.Ast.NamespaceName,
            _compilation.UnitHash,
            namespaces,
            structs,
            singletons,
            actors,
            _resolved.ImplementsTable,
            _resolved.TypeAlgebra,
            _typed.NeedsChecks,
            _linearity.LoweringPlan.Operations,
            _options.ElideNeedsChecks);
    }

    private IrStruct LowerStruct(NamespaceSymbol ns, TypeSymbol typeSym, StructDecl decl)
    {
        var fields = new List<IrField>(typeSym.Fields.Count);
        foreach (var f in typeSym.Fields.Values)
        {
            var defExpr = f.Declaration.DefaultValue is not null ? LowerExpr(ns, f.Declaration.DefaultValue) : null;
            fields.Add(new IrField(f.Name, f.IsImmutable, f.ResolvedType, defExpr));
        }

        var methods = new Dictionary<string, IrFunction>(typeSym.Methods.Count, StringComparer.Ordinal);
        foreach (var m in typeSym.Methods.Values)
        {
            methods[m.Name] = LowerFunction(ns, typeSym, m);
        }

        var needs = new List<IrNeedsCheck>(decl.NeedsClauses.Count);
        if (!_options.ElideNeedsChecks)
        {
            foreach (var pred in decl.NeedsClauses)
            {
                needs.Add(new IrNeedsCheck(decl.Name, LowerExpr(ns, pred), WasStaticallyDischarged: false, pred.Span));
            }
        }

        return new IrStruct(
            typeSym.Name,
            typeSym.QualifiedName,
            ns.Name,
            typeSym.IsLinear,
            decl.WhereParams,
            needs,
            fields,
            methods,
            typeSym.ImplementedInterfaces.ToList());
    }

    private IrSingleton LowerSingleton(NamespaceSymbol ns, TypeSymbol typeSym, SingletonDecl decl)
    {
        var fields = new List<IrField>(typeSym.Fields.Count);
        foreach (var f in typeSym.Fields.Values)
        {
            var defExpr = f.Declaration.DefaultValue is not null ? LowerExpr(ns, f.Declaration.DefaultValue) : null;
            fields.Add(new IrField(f.Name, f.IsImmutable, f.ResolvedType, defExpr));
        }

        var methods = new Dictionary<string, IrFunction>(typeSym.Methods.Count, StringComparer.Ordinal);
        foreach (var m in typeSym.Methods.Values)
        {
            methods[m.Name] = LowerFunction(ns, typeSym, m);
        }

        return new IrSingleton(
            typeSym.Name,
            typeSym.QualifiedName,
            ns.Name,
            typeSym.IsLinear,
            fields,
            methods,
            typeSym.ImplementedInterfaces.ToList());
    }

    private IrActor LowerActor(NamespaceSymbol ns, TypeSymbol typeSym, ActorDecl decl)
    {
        var fields = new List<IrField>(typeSym.Fields.Count);
        foreach (var f in typeSym.Fields.Values)
        {
            var defExpr = f.Declaration.DefaultValue is not null ? LowerExpr(ns, f.Declaration.DefaultValue) : null;
            fields.Add(new IrField(f.Name, f.IsImmutable, f.ResolvedType, defExpr));
        }

        var methods = new Dictionary<string, IrFunction>(typeSym.Methods.Count, StringComparer.Ordinal);
        foreach (var m in typeSym.Methods.Values)
        {
            methods[m.Name] = LowerFunction(ns, typeSym, m);
        }

        return new IrActor(
            typeSym.Name,
            typeSym.QualifiedName,
            ns.Name,
            fields,
            methods);
    }

    private IrFunction LowerFunction(NamespaceSymbol ns, TypeSymbol? ownerType, FuncSymbol sym)
    {
        var parameters = new List<IrParam>(sym.ParameterTypes.Count);
        foreach (var (pName, pType) in sym.ParameterTypes)
        {
            parameters.Add(new IrParam(pName, pType));
        }

        var needs = new List<IrNeedsCheck>(sym.Declaration.NeedsClauses.Count);
        if (!_options.ElideNeedsChecks)
        {
            foreach (var pred in sym.Declaration.NeedsClauses)
            {
                needs.Add(new IrNeedsCheck(sym.Name, LowerExpr(ns, pred), WasStaticallyDischarged: false, pred.Span));
            }
        }

        var funcKey = ownerType is not null ? $"{ownerType.Name}.{sym.Name}" : sym.Name;
        var dupEraOps = _opsByFunction.TryGetValue(funcKey, out var ops)
            ? ops
            : [];

        List<IrStmt>? body = null;
        if (sym.Declaration.Body is not null)
        {
            body = new List<IrStmt>(sym.Declaration.Body.Count + needs.Count + (_options.EmitDupEraMarkers ? dupEraOps.Count : 0));

            if (!_options.ElideNeedsChecks)
            {
                foreach (var n in needs)
                {
                    body.Add(new IrNeedsCheckStmt(n, n.SourceSpan));
                }
            }

            if (_options.EmitDupEraMarkers && dupEraOps.Count > 0)
            {
                foreach (var op in dupEraOps)
                {
                    body.Add(new IrDupEraMarkerStmt(op, op.Span));
                }
            }

            foreach (var stmt in sym.Declaration.Body)
            {
                var lowered = LowerStmt(ns, stmt);
                if (lowered is not null)
                {
                    body.Add(lowered);
                }
            }
        }

        return new IrFunction(
            sym.Name,
            ns.Name,
            ownerType?.QualifiedName,
            sym.Receiver,
            parameters,
            sym.Declaration.WhereParams,
            needs,
            sym.ReturnType,
            sym.Effects.ToList(),
            body,
            dupEraOps,
            sym.Declaration.ExternLasmTarget);
    }

    private List<IrStmt> LowerStmtList(NamespaceSymbol ns, IReadOnlyList<Stmt> stmts)
    {
        var list = new List<IrStmt>(stmts.Count);
        foreach (var s in stmts)
        {
            var lowered = LowerStmt(ns, s);
            if (lowered is not null)
            {
                list.Add(lowered);
            }
        }

        return list;
    }

    private IrStmt? LowerStmt(NamespaceSymbol ns, Stmt stmt)
    {
        switch (stmt)
        {
            case LetStmt ls:
                {
                    VerdandiType? declared = null;
                    if (ls.TypeAnnotation is not null)
                    {
                        declared = ResolveTypeExprSimple(ns, ls.TypeAnnotation);
                    }

                    return new IrLetStmt(ls.Pattern, ls.IsVar, declared, LowerExpr(ns, ls.Initializer), ls.Span);
                }

            case AssignStmt assign:
                return new IrAssignStmt(LowerExpr(ns, assign.Target), LowerExpr(ns, assign.Value), assign.Span);

            case RetStmt ret:
                return new IrRetStmt(ret.Value is not null ? LowerExpr(ns, ret.Value) : null, ret.Span);

            case ExprStmt es:
                return new IrExprStmt(LowerExpr(ns, es.Expression), es.Span);

            case IfStmt ifs:
                {
                    var elsifs = new List<IrElsifBranch>(ifs.ElsifBranches.Count);
                    foreach (var eb in ifs.ElsifBranches)
                    {
                        elsifs.Add(new IrElsifBranch(LowerExpr(ns, eb.Condition), LowerStmtList(ns, eb.Body), eb.Span));
                    }

                    return new IrIfStmt(
                        LowerExpr(ns, ifs.Condition),
                        LowerStmtList(ns, ifs.ThenBranch),
                        elsifs,
                        ifs.ElseBranch is not null ? LowerStmtList(ns, ifs.ElseBranch) : null,
                        ifs.Span);
                }

            case MatchStmt ms:
                {
                    var cases = new List<IrMatchCase>(ms.Cases.Count);
                    foreach (var c in ms.Cases)
                    {
                        _typed.PatternTypes.TryGetValue(c.Pattern, out var patType);
                        cases.Add(new IrMatchCase(c.Pattern, patType, LowerStmtList(ns, c.Body), c.Span));
                    }

                    return new IrMatchStmt(LowerExpr(ns, ms.Scrutinee), cases, ms.Span);
                }

            case ForStmt fs:
                return new IrForStmt(fs.Variable, LowerExpr(ns, fs.Iterable), LowerStmtList(ns, fs.Body), fs.Span);

            case WhileStmt ws:
                return new IrWhileStmt(LowerExpr(ns, ws.Condition), LowerStmtList(ns, ws.Body), ws.Span);

            case BorrowStmt bs:
                return new IrBorrowStmt(LowerExpr(ns, bs.Target), bs.Alias, bs.IsMutable, LowerStmtList(ns, bs.Body), bs.Span);

            case DeferStmt ds:
                return new IrDeferFrameStmt(ds.IsErrDefer, LowerStmtList(ns, ds.Body), ds.Span);

            case LocalTypeAliasStmt:
                return null;

            default:
                return null;
        }
    }

    private IrExpr LowerExpr(NamespaceSymbol ns, Expr expr)
    {
        var exprType = _typed.ExpressionTypes.TryGetValue(expr, out var t) ? t : AnyType.Instance;

        switch (expr)
        {
            case IntLiteralExpr il:
                return new IrIntLiteral(
                    il.Value,
                    exprType is PrimitiveType { IsInteger: true } pt ? pt : PrimitiveType.I32,
                    il.Span,
                    il.UnsignedValue);

            case FloatLiteralExpr fl:
                return new IrFloatLiteral(fl.Value, exprType is PrimitiveType { IsFloat: true } fp ? fp : PrimitiveType.F64, fl.Span);

            case StringLiteralExpr sl:
                return new IrStringLiteral(sl.Value, sl.Span);

            case CharLiteralExpr cl:
                return new IrCharLiteral(cl.Value, cl.Span);

            case BoolLiteralExpr bl:
                return new IrBoolLiteral(bl.Value, bl.Span);

            case IdentExpr id:
                return new IrIdent(id.Name, exprType, id.Span);

            case UnaryExpr u:
                return new IrUnary(u.Op, LowerExpr(ns, u.Operand), exprType, u.Span);

            case BinaryExpr bin:
                {
                    var isChecked = _checkedArithSpans.Contains(bin.Span)
                        || (bin.Op is BinaryOp.Add or BinaryOp.Subtract or BinaryOp.Multiply or BinaryOp.Divide or BinaryOp.Modulo
                            && exprType is PrimitiveType { IsInteger: true });
                    return new IrBinary(bin.Op, LowerExpr(ns, bin.Left), LowerExpr(ns, bin.Right), exprType, isChecked, bin.Span);
                }

            case RangeExpr rng:
                return new IrRange(LowerExpr(ns, rng.Start), LowerExpr(ns, rng.End), rng.IsInclusive, rng.Span);

            case CallExpr call:
                {
                    var args = new List<IrCallArg>(call.Arguments.Count);
                    foreach (var a in call.Arguments)
                    {
                        args.Add(new IrCallArg(a.Name, LowerExpr(ns, a.Value), a.IsPunning, a.Span));
                    }

                    var allDischarged = false;
                    if (_needsBySpan.TryGetValue(call.Span, out var annotations) && annotations.Count > 0)
                    {
                        allDischarged = annotations.All(static a => a.Status == NeedsCheckStatus.StaticallyDischarged);
                    }

                    return new IrCall(LowerExpr(ns, call.Callee), args, exprType, allDischarged, call.Span);
                }

            case MemberAccessExpr ma:
                return new IrMemberAccess(LowerExpr(ns, ma.Target), ma.Member, exprType, ma.Span);

            case TupleIndexExpr ti:
                return new IrTupleIndex(LowerExpr(ns, ti.Target), ti.Index, exprType, ti.Span);

            case TupleExpr tup:
                {
                    var elems = new List<IrExpr>(tup.Elements.Count);
                    foreach (var e in tup.Elements)
                    {
                        elems.Add(LowerExpr(ns, e));
                    }

                    return new IrTuple(elems, exprType, tup.Span);
                }

            case ArrayLiteralExpr arr:
                {
                    var elems = new List<IrExpr>(arr.Elements.Count);
                    foreach (var e in arr.Elements)
                    {
                        elems.Add(LowerExpr(ns, e));
                    }

                    return new IrArrayLiteral(elems, arr.IsMutable, exprType, arr.Span);
                }

            case ArrayRepeatExpr rep:
                return new IrArrayRepeat(LowerExpr(ns, rep.Value), LowerExpr(ns, rep.Count), rep.IsMutable, exprType, rep.Span);

            case IndexExpr idx:
                return new IrIndex(LowerExpr(ns, idx.Target), LowerExpr(ns, idx.Index), exprType, idx.Span);

            case StructConstructExpr sc:
                {
                    var unwrapped = exprType is MutType mt ? mt.Inner : exprType;
                    string qualifiedName;
                    NominalKind kind;
                    IReadOnlyList<TypeArg> typeArgs;
                    if (unwrapped is NominalType nom)
                    {
                        qualifiedName = nom.QualifiedName;
                        kind = nom.Kind;
                        typeArgs = nom.Args;
                    }
                    else if (sc.StructType is NamedTypeExpr nte)
                    {
                        qualifiedName = nte.Path.Count == 1 ? $"{ns.Name}.{nte.Path[0]}" : string.Join('.', nte.Path);
                        kind = NominalKind.Struct;
                        typeArgs = [];
                    }
                    else
                    {
                        qualifiedName = unwrapped.CanonicalKey;
                        kind = NominalKind.Struct;
                        typeArgs = [];
                    }

                    var fields = new List<IrFieldInit>(sc.Fields.Count);
                    foreach (var f in sc.Fields)
                    {
                        fields.Add(new IrFieldInit(f.Name, LowerExpr(ns, f.Value), f.Span));
                    }

                    var needs = new List<IrNeedsCheck>();
                    if (!_options.ElideNeedsChecks && _needsBySpan.TryGetValue(sc.Span, out var structNeeds))
                    {
                        foreach (var ann in structNeeds)
                        {
                            if (ann.Status != NeedsCheckStatus.StaticallyDischarged)
                            {
                                needs.Add(new IrNeedsCheck(ann.TargetName, LowerExpr(ns, ann.Predicate), WasStaticallyDischarged: false, ann.CallSiteSpan));
                            }
                        }
                    }

                    return new IrStructConstruct(qualifiedName, kind, sc.IsMutable, typeArgs, fields, needs, exprType, sc.Span);
                }

            case BorrowExpr be:
                return new IrBorrow(LowerExpr(ns, be.Target), be.IsMutable, exprType, be.Span);

            case PerformExpr pf:
                {
                    var loweredByName = new Dictionary<string, IrCallArg>(pf.Arguments.Count, StringComparer.Ordinal);
                    var rawArgs = new List<IrCallArg>(pf.Arguments.Count);
                    foreach (var a in pf.Arguments)
                    {
                        var loweredArg = new IrCallArg(a.Name, LowerExpr(ns, a.Value), a.IsPunning, a.Span);
                        rawArgs.Add(loweredArg);
                        if (a.Name is not null)
                        {
                            loweredByName[a.Name] = loweredArg;
                        }
                    }

                    var opSym = FindEffectOp(ns, pf.EffectName, pf.OpName);
                    if (opSym is not null && opSym.ParameterTypes.Count > 0 && loweredByName.Count > 0)
                    {
                        var ordered = new List<IrCallArg>(rawArgs.Count);
                        var used = new HashSet<string>(StringComparer.Ordinal);
                        foreach (var (paramName, _) in opSym.ParameterTypes)
                        {
                            if (loweredByName.TryGetValue(paramName, out var matched))
                            {
                                ordered.Add(matched);
                                used.Add(paramName);
                            }
                        }

                        foreach (var a in rawArgs)
                        {
                            if (a.Name is null || !used.Contains(a.Name))
                            {
                                ordered.Add(a);
                            }
                        }

                        return new IrPerform(pf.EffectName, pf.OpName, ordered, pf.Span);
                    }

                    return new IrPerform(pf.EffectName, pf.OpName, rawArgs, pf.Span);
                }

            case HandleExpr h:
                {
                    var clauses = new List<IrHandleClause>(h.Clauses.Count);
                    foreach (var c in h.Clauses)
                    {
                        clauses.Add(new IrHandleClause(c.EffectName, c.OpName, c.ParamNames, LowerStmtList(ns, c.Body), c.Span));
                    }

                    return new IrHandle(LowerStmtList(ns, h.Body), clauses, exprType, h.Span);
                }

            default:
                return new IrIdent("<unknown>", exprType, expr.Span);
        }
    }

    private EffectOpSymbol? FindEffectOp(NamespaceSymbol ns, string effectName, string opName)
    {
        if (ns.Types.TryGetValue(effectName, out var localEff)
            && localEff.Kind == SymbolKind.Effect
            && localEff.Operations.TryGetValue(opName, out var localOp))
        {
            return localOp;
        }

        if (_effectsByName.TryGetValue(effectName, out var effSym)
            && effSym.Operations.TryGetValue(opName, out var foundOp))
        {
            return foundOp;
        }

        return null;
    }

    private static VerdandiType? ResolveTypeExprSimple(NamespaceSymbol ns, TypeExpr typeExpr)
    {
        switch (typeExpr)
        {
            case MutTypeExpr m:
                {
                    var inner = ResolveTypeExprSimple(ns, m.Inner);
                    return inner is not null ? new MutType(inner) : null;
                }

            case BorrowTypeExpr b:
                {
                    var inner = ResolveTypeExprSimple(ns, b.Inner);
                    return inner is not null ? new BorrowType(inner, b.IsMutable) : null;
                }

            case NamedTypeExpr n when n.Path.Count == 1:
                {
                    var name = n.Path[0];
                    if (PrimitiveType.TryFromName(name, out var pt))
                    {
                        return pt;
                    }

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

                    if (ns.Types.TryGetValue(name, out var sym))
                    {
                        if (sym.ExpandedAliasType is not null)
                        {
                            return sym.ExpandedAliasType;
                        }

                        var kind = sym.Kind switch
                        {
                            SymbolKind.Singleton => NominalKind.Singleton,
                            SymbolKind.Interface => NominalKind.Interface,
                            SymbolKind.Effect => NominalKind.Effect,
                            SymbolKind.Actor => NominalKind.Actor,
                            _ => NominalKind.Struct,
                        };
                        return new NominalType(sym.QualifiedName, kind, sym.IsLinear);
                    }

                    return null;
                }

            default:
                return null;
        }
    }
}
