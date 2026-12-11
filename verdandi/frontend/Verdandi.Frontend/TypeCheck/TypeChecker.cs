using System.Globalization;
using Verdandi.Frontend.Lexer;
using Verdandi.Frontend.Linearity;
using Verdandi.Frontend.Parser;
using Verdandi.Frontend.Resolver;

namespace Verdandi.Frontend.TypeCheck;

public sealed record CheckedArithmeticOp(
    BinaryOp Operator,
    PrimitiveType OperandType,
    TextSpan Span);

public sealed record TypeCheckResult(
    IReadOnlyDictionary<Expr, VerdandiType> ExpressionTypes,
    IReadOnlyDictionary<Pattern, VerdandiType> PatternTypes,
    IReadOnlyList<NeedsCheckAnnotation> NeedsChecks,
    IReadOnlyList<CheckedArithmeticOp> CheckedArithmeticOps,
    IReadOnlyList<Diagnostic> Diagnostics)
{
    public bool HasErrors => Diagnostics.Any(static d => d.Severity == DiagnosticSeverity.Error);
}

/// <summary>
/// Type checker for Verdandi: checks DNF types, subtyping, F-bounded polymorphism,
/// dependent `where` inference, `needs` static discharge / runtime-check annotation,
/// checked default integer arithmetic, explicit `ret`, and v1 abortive `does` effect soundness.
/// </summary>
public sealed class TypeChecker
{
    private readonly ResolveResult _resolved;
    private readonly TypeAlgebra _algebra;
    private readonly Dictionary<Expr, VerdandiType> _exprTypes = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<Pattern, VerdandiType> _patternTypes = new(ReferenceEqualityComparer.Instance);
    private readonly List<NeedsCheckAnnotation> _needsChecks = [];
    private readonly List<CheckedArithmeticOp> _checkedOps = [];
    private readonly List<Diagnostic> _diagnostics = [];

    private TypeChecker(ResolveResult resolved)
    {
        _resolved = resolved;
        _algebra = resolved.TypeAlgebra;
    }

    public static TypeCheckResult Check(ResolveResult resolved, params CompilationUnit[] units) =>
        Check(resolved, (IEnumerable<CompilationUnit>)units);

    public static TypeCheckResult Check(ResolveResult resolved, IEnumerable<CompilationUnit> units)
    {
        ArgumentNullException.ThrowIfNull(resolved);
        ArgumentNullException.ThrowIfNull(units);
        var checker = new TypeChecker(resolved);
        foreach (var unit in units)
        {
            checker.CheckUnit(unit);
        }

        return new TypeCheckResult(checker._exprTypes, checker._patternTypes, checker._needsChecks, checker._checkedOps, checker._diagnostics);
    }

    private void CheckUnit(CompilationUnit unit)
    {
        if (!_resolved.Namespaces.TryGetValue(unit.NamespaceName, out var ns))
        {
            return;
        }

        foreach (var decl in unit.Declarations)
        {
            switch (decl)
            {
                case EffectDecl eff:
                    CheckEffectDecl(ns, eff, unit.SourcePath);
                    break;
                case StructDecl s:
                    CheckStructDecl(ns, s, unit.SourcePath);
                    break;
                case SingletonDecl sg:
                    CheckSingletonDecl(ns, sg, unit.SourcePath);
                    break;
                case ActorDecl act:
                    CheckActorDecl(ns, act, unit.SourcePath);
                    break;
                case FuncDecl fn:
                    CheckFunction(ns, ownerType: null, fn, ns.Functions[fn.Name], unit.SourcePath);
                    break;
            }
        }
    }

    private void CheckEffectDecl(NamespaceSymbol ns, EffectDecl eff, string? sourcePath)
    {
        var sym = ns.Types[eff.Name];
        foreach (var op in eff.Operations)
        {
            var opSym = sym.Operations[op.Name];
            if (opSym.ReturnType is not NeverType)
            {
                ReportError(
                    "VRD3020",
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "Effect operation '{0}.{1}' yields '{2}', but Verdandi v1 only supports abortive effects ('yields Never').",
                        eff.Name,
                        op.Name,
                        opSym.ReturnType.CanonicalKey),
                    op.Span,
                    sourcePath);
            }
        }
    }

    private void CheckStructDecl(NamespaceSymbol ns, StructDecl s, string? sourcePath)
    {
        var sym = ns.Types[s.Name];
        if (!ReferenceEquals(sym.Declaration, s))
        {
            return;
        }

        var selfType = new NominalType(sym.QualifiedName, NominalKind.Struct, sym.IsLinear);
        var emptyCtx = new CheckContext(ns, selfType, sym, NoneType.Instance, [], [], sourcePath);

        foreach (var f in s.Fields)
        {
            if (f.DefaultValue is not null)
            {
                var fieldType = sym.Fields[f.Name].ResolvedType;
                var defType = CheckExpr(f.DefaultValue, emptyCtx, fieldType);
                if (!_algebra.IsSubtype(defType, fieldType))
                {
                    ReportError(
                        "VRD3003",
                        string.Format(
                            CultureInfo.InvariantCulture,
                            "Default value of type '{0}' is not assignable to field '{1}' of type '{2}'.",
                            defType.CanonicalKey,
                            f.Name,
                            fieldType.CanonicalKey),
                        f.DefaultValue.Span,
                        sourcePath);
                }
            }
        }

        foreach (var m in s.Methods)
        {
            CheckFunction(ns, sym, m, sym.Methods[m.Name], sourcePath);
        }

        foreach (var impl in s.ImplementsBlocks)
        {
            foreach (var m in impl.Methods)
            {
                CheckFunction(ns, sym, m, sym.Methods[m.Name], sourcePath);
            }
        }
    }

    private void CheckSingletonDecl(NamespaceSymbol ns, SingletonDecl sg, string? sourcePath)
    {
        var sym = ns.Types[sg.Name];
        foreach (var m in sg.Methods)
        {
            CheckFunction(ns, sym, m, sym.Methods[m.Name], sourcePath);
        }

        foreach (var impl in sg.ImplementsBlocks)
        {
            foreach (var m in impl.Methods)
            {
                CheckFunction(ns, sym, m, sym.Methods[m.Name], sourcePath);
            }
        }
    }

    private void CheckActorDecl(NamespaceSymbol ns, ActorDecl act, string? sourcePath)
    {
        var sym = ns.Types[act.Name];
        foreach (var m in act.Methods)
        {
            CheckFunction(ns, sym, m, sym.Methods[m.Name], sourcePath);
        }
    }

    private void CheckFunction(
        NamespaceSymbol ns,
        TypeSymbol? ownerType,
        FuncDecl fn,
        FuncSymbol sym,
        string? sourcePath)
    {
        if (fn.Body is null)
        {
            return;
        }

        NominalType? selfNominal = ownerType is not null
            ? new NominalType(ownerType.QualifiedName, ownerType.Kind switch
            {
                SymbolKind.Singleton => NominalKind.Singleton,
                SymbolKind.Actor => NominalKind.Actor,
                _ => NominalKind.Struct,
            }, ownerType.IsLinear)
            : null;

        var ctx = new CheckContext(
            ns,
            selfNominal,
            ownerType,
            sym.ReturnType,
            sym.Effects,
            [],
            sourcePath);

        ctx.PushScope();

        // Bind self and owner fields if method
        if (ownerType is not null && selfNominal is not null)
        {
            VerdandiType selfType = fn.Receiver switch
            {
                ReceiverMode.Mutable => new BorrowType(selfNominal, IsMutable: true),
                ReceiverMode.ReadOnly => new BorrowType(selfNominal, IsMutable: false),
                _ => selfNominal,
            };
            ctx.Bind("self", selfType);

            foreach (var f in ownerType.Fields.Values)
            {
                ctx.Bind(f.Name, f.ResolvedType);
            }
        }

        // Bind where value params & type params
        foreach (var w in fn.WhereParams)
        {
            if (w is ValueWhereParam vp)
            {
                var vt = ResolveLocalType(ns, vp.ValueType, ctx);
                ctx.Bind(vp.Name, vt);
            }
            else if (w is TypeWhereParam tp)
            {
                var univ = tp.Kind switch
                {
                    TypeParamKind.Free => TypeUniverse.Free,
                    TypeParamKind.Linear => TypeUniverse.Linear,
                    _ => TypeUniverse.Polymorphic,
                };
                if (ctx.TypeParams.TryGetValue(tp.Name, out var existing))
                {
                    if (tp.Kind != TypeParamKind.Type)
                    {
                        ctx.TypeParams[tp.Name] = existing with { Universe = univ };
                    }
                }
                else
                {
                    ctx.TypeParams[tp.Name] = new TypeVarType(tp.Name, univ);
                }
            }
        }

        foreach (var w in fn.WhereParams)
        {
            if (w is TypeWhereParam { Bound: not null } tp)
            {
                var bound = ResolveLocalType(ns, tp.Bound, ctx);
                ctx.TypeParams[tp.Name] = ctx.TypeParams[tp.Name] with { UpperBound = bound };
            }
        }

        // Bind parameters and assume Array length >= 0
        foreach (var (pName, pType) in sym.ParameterTypes)
        {
            ctx.Bind(pName, pType);
            if (pType is NominalType { Kind: NominalKind.Array, Args.Count: >= 1 } arr && arr.Args[0].ParamName is { } lenParam)
            {
                ctx.Constraints.AssumeLowerBound(lenParam, 0);
            }
        }

        // Assume `needs` preconditions inside function body
        foreach (var need in fn.NeedsClauses)
        {
            var nt = CheckExpr(need, ctx);
            if (nt is not PrimitiveType { Name: "bool" } && nt is not AnyType)
            {
                ReportError("VRD3008", "A 'needs' precondition must evaluate to 'bool'.", need.Span, sourcePath);
            }

            ctx.Constraints.Assume(need);
        }

        var alwaysReturns = CheckStmtList(fn.Body, ctx);

        if (sym.ReturnType is not NoneType and not NeverType && !alwaysReturns)
        {
            ReportError(
                "VRD3001",
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Function '{0}' yields '{1}' and must return via explicit 'ret' on every exit path.",
                    fn.Name,
                    sym.ReturnType.CanonicalKey),
                fn.Span,
                sourcePath);
        }

        ctx.PopScope();
    }

    private bool CheckStmtList(IReadOnlyList<Stmt> stmts, CheckContext ctx)
    {
        var returned = false;
        foreach (var stmt in stmts)
        {
            if (CheckStmt(stmt, ctx))
            {
                returned = true;
            }
        }

        return returned;
    }

    private bool CheckStmt(Stmt stmt, CheckContext ctx)
    {
        switch (stmt)
        {
            case LetStmt let:
                {
                    VerdandiType? declared = let.TypeAnnotation is not null
                        ? ResolveLocalType(ctx.Namespace, let.TypeAnnotation, ctx)
                        : null;
                    var initType = CheckExpr(let.Initializer, ctx, declared);
                    var boundType = initType;
                    if (declared is not null)
                    {
                        if (!_algebra.IsSubtype(initType, declared))
                        {
                            ReportError(
                                "VRD3003",
                                string.Format(
                                    CultureInfo.InvariantCulture,
                                    "Cannot assign value of type '{0}' to binding of type '{1}'.",
                                    initType.CanonicalKey,
                                    declared.CanonicalKey),
                                let.Span,
                                ctx.SourcePath);
                        }

                        boundType = declared;
                    }

                    BindPattern(let.Pattern, boundType, ctx);
                    if (let.Pattern is IdentPattern ip && let.Initializer is IntLiteralExpr il)
                    {
                        ctx.Constraints.AssumeEqualConst(ip.Name, il.Value);
                    }

                    return false;
                }

            case AssignStmt assign:
                {
                    var targetType = CheckExpr(assign.Target, ctx);
                    var unwrappedTarget = UnwrapMut(targetType);
                    var valType = CheckExpr(assign.Value, ctx, unwrappedTarget);
                    if (!_algebra.IsSubtype(valType, unwrappedTarget))
                    {
                        ReportError(
                            "VRD3003",
                            string.Format(
                                CultureInfo.InvariantCulture,
                                "Cannot assign value of type '{0}' to target of type '{1}'.",
                                valType.CanonicalKey,
                                targetType.CanonicalKey),
                            assign.Span,
                            ctx.SourcePath);
                    }

                    return false;
                }

            case RetStmt ret:
                {
                    if (ret.Value is null)
                    {
                        if (ctx.ExpectedReturnType is not NoneType)
                        {
                            ReportError(
                                "VRD3002",
                                string.Format(
                                    CultureInfo.InvariantCulture,
                                    "Bare 'ret' is only allowed when returning 'None', expected '{0}'.",
                                    ctx.ExpectedReturnType.CanonicalKey),
                                ret.Span,
                                ctx.SourcePath);
                        }
                    }
                    else
                    {
                        var valType = CheckExpr(ret.Value, ctx, ctx.ExpectedReturnType);
                        if (!_algebra.IsSubtype(valType, ctx.ExpectedReturnType))
                        {
                            ReportError(
                                "VRD3002",
                                string.Format(
                                    CultureInfo.InvariantCulture,
                                    "Return value of type '{0}' is not a subtype of declared return type '{1}'.",
                                    valType.CanonicalKey,
                                    ctx.ExpectedReturnType.CanonicalKey),
                                ret.Span,
                                ctx.SourcePath);
                        }
                    }

                    return true;
                }

            case ExprStmt es:
                {
                    var t = CheckExpr(es.Expression, ctx);
                    return t is NeverType;
                }

            case IfStmt ifs:
                {
                    var condType = CheckExpr(ifs.Condition, ctx);
                    if (condType is not PrimitiveType { Name: "bool" } && condType is not AnyType)
                    {
                        ReportError("VRD3008", "'if' condition must be of type 'bool'.", ifs.Condition.Span, ctx.SourcePath);
                    }

                    var thenCtx = ctx.ForkWithConstraints();
                    thenCtx.Constraints.Assume(ifs.Condition);
                    thenCtx.PushScope();
                    var thenRet = CheckStmtList(ifs.ThenBranch, thenCtx);
                    thenCtx.PopScope();

                    var allBranchesReturn = thenRet;
                    var negConstraints = ctx.Constraints.Clone();
                    negConstraints.AssumeNegated(ifs.Condition);

                    foreach (var ei in ifs.ElsifBranches)
                    {
                        var eiCond = CheckExpr(ei.Condition, ctx);
                        if (eiCond is not PrimitiveType { Name: "bool" } && eiCond is not AnyType)
                        {
                            ReportError("VRD3008", "'elsif' condition must be of type 'bool'.", ei.Condition.Span, ctx.SourcePath);
                        }

                        var eiCtx = ctx.ForkWithConstraints(negConstraints.Clone());
                        eiCtx.Constraints.Assume(ei.Condition);
                        eiCtx.PushScope();
                        var eiRet = CheckStmtList(ei.Body, eiCtx);
                        eiCtx.PopScope();
                        allBranchesReturn &= eiRet;
                        negConstraints.AssumeNegated(ei.Condition);
                    }

                    if (ifs.ElseBranch is not null)
                    {
                        var elseCtx = ctx.ForkWithConstraints(negConstraints);
                        elseCtx.PushScope();
                        var elseRet = CheckStmtList(ifs.ElseBranch, elseCtx);
                        elseCtx.PopScope();
                        allBranchesReturn &= elseRet;
                        return allBranchesReturn;
                    }

                    return false;
                }

            case MatchStmt match:
                return CheckMatchStmt(match, ctx);

            case ForStmt f:
                {
                    var iterType = CheckExpr(f.Iterable, ctx);
                    VerdandiType elemType = iterType switch
                    {
                        PrimitiveType { Name: "Range" } => PrimitiveType.I32,
                        NominalType { Kind: NominalKind.Array, Args.Count: >= 2 } arr when arr.Args[1].TypeValue is not null => arr.Args[1].TypeValue!,
                        _ => AnyType.Instance,
                    };
                    ctx.PushScope();
                    ctx.Bind(f.Variable, elemType);
                    CheckStmtList(f.Body, ctx);
                    ctx.PopScope();
                    return false;
                }

            case WhileStmt w:
                {
                    var condType = CheckExpr(w.Condition, ctx);
                    if (condType is not PrimitiveType { Name: "bool" } && condType is not AnyType)
                    {
                        ReportError("VRD3008", "'while' condition must be of type 'bool'.", w.Condition.Span, ctx.SourcePath);
                    }

                    var loopCtx = ctx.ForkWithConstraints();
                    loopCtx.Constraints.Assume(w.Condition);
                    loopCtx.PushScope();
                    CheckStmtList(w.Body, loopCtx);
                    loopCtx.PopScope();
                    return false;
                }

            case BorrowStmt b:
                {
                    var targetType = CheckExpr(b.Target, ctx);
                    var inner = UnwrapMutAndBorrow(targetType);
                    ctx.PushScope();
                    ctx.Bind(b.Alias, new BorrowType(inner, b.IsMutable));
                    var ret = CheckStmtList(b.Body, ctx);
                    ctx.PopScope();
                    return ret;
                }

            case DeferStmt d:
                {
                    ctx.PushScope();
                    CheckStmtList(d.Body, ctx);
                    ctx.PopScope();
                    return false;
                }

            case LocalTypeAliasStmt la:
                {
                    ctx.LocalAliases[la.Alias.Name] = ResolveLocalType(ctx.Namespace, la.Alias.Target, ctx);
                    return false;
                }

            default:
                return false;
        }
    }

    private bool CheckMatchStmt(MatchStmt match, CheckContext ctx)
    {
        var scrutType = CheckExpr(match.Scrutinee, ctx);
        var coveredTypes = new List<VerdandiType>();
        var hasWildcard = false;
        var allReturn = match.Cases.Count > 0;

        foreach (var c in match.Cases)
        {
            ctx.PushScope();
            switch (c.Pattern)
            {
                case WildcardPattern wp:
                    hasWildcard = true;
                    _patternTypes[wp] = scrutType;
                    break;
                case TypedPattern tp:
                    {
                        var patType = ResolveLocalType(ctx.Namespace, tp.Type, ctx);
                        _patternTypes[tp] = patType;
                        coveredTypes.Add(patType);
                        ctx.Bind(tp.Name, patType);
                        break;
                    }

                case TypeOnlyPattern top:
                    {
                        var patType = ResolveLocalType(ctx.Namespace, top.Type, ctx);
                        _patternTypes[top] = patType;
                        coveredTypes.Add(patType);
                        break;
                    }

                case TuplePattern tupPat:
                    {
                        var patType = BindMatchTuplePattern(tupPat, scrutType, ctx);
                        _patternTypes[tupPat] = patType;
                        coveredTypes.Add(patType);
                        break;
                    }

                case IdentPattern ip:
                    hasWildcard = true;
                    _patternTypes[ip] = scrutType;
                    ctx.Bind(ip.Name, scrutType);
                    break;
            }

            var caseRet = CheckStmtList(c.Body, ctx);
            allReturn &= caseRet;
            ctx.PopScope();
        }

        if (!hasWildcard)
        {
            var coveredUnion = _algebra.MakeUnion(coveredTypes);
            if (!_algebra.IsSubtype(scrutType, coveredUnion))
            {
                ReportError(
                    "VRD3010",
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "Non-exhaustive 'match' on type '{0}'; covered cases only match '{1}'.",
                        scrutType.CanonicalKey,
                        coveredUnion.CanonicalKey),
                    match.Span,
                    ctx.SourcePath);
            }
        }

        return allReturn;
    }

    private VerdandiType BindMatchTuplePattern(TuplePattern pat, VerdandiType scrutType, CheckContext ctx)
    {
        var elemTypes = new List<VerdandiType>(pat.Elements.Count);
        for (var i = 0; i < pat.Elements.Count; i++)
        {
            var expectedElem = scrutType is TupleType tt && i < tt.Elements.Count ? tt.Elements[i] : AnyType.Instance;
            switch (pat.Elements[i])
            {
                case TypedPattern tp:
                    var pt = ResolveLocalType(ctx.Namespace, tp.Type, ctx);
                    _patternTypes[tp] = pt;
                    ctx.Bind(tp.Name, pt);
                    elemTypes.Add(pt);
                    break;
                case TypeOnlyPattern top:
                    var topt = ResolveLocalType(ctx.Namespace, top.Type, ctx);
                    _patternTypes[top] = topt;
                    elemTypes.Add(topt);
                    break;
                case IdentPattern ip:
                    _patternTypes[ip] = expectedElem;
                    ctx.Bind(ip.Name, expectedElem);
                    elemTypes.Add(expectedElem);
                    break;
                case WildcardPattern wp:
                    _patternTypes[wp] = expectedElem;
                    elemTypes.Add(expectedElem);
                    break;
                case TuplePattern nested:
                    var nt = BindMatchTuplePattern(nested, expectedElem, ctx);
                    _patternTypes[nested] = nt;
                    elemTypes.Add(nt);
                    break;
            }
        }

        return _algebra.MakeTuple(elemTypes);
    }

    private void BindPattern(Pattern pattern, VerdandiType type, CheckContext ctx)
    {
        switch (pattern)
        {
            case IdentPattern ip:
                ctx.Bind(ip.Name, type);
                break;
            case WildcardPattern:
                break;
            case TuplePattern tp:
                if (type is TupleType tt && tt.Elements.Count == tp.Elements.Count)
                {
                    for (var i = 0; i < tp.Elements.Count; i++)
                    {
                        BindPattern(tp.Elements[i], tt.Elements[i], ctx);
                    }
                }
                else
                {
                    ReportError(
                        "VRD3003",
                        string.Format(
                            CultureInfo.InvariantCulture,
                            "Cannot destructure type '{0}' into a {1}-element tuple pattern.",
                            type.CanonicalKey,
                            tp.Elements.Count),
                        tp.Span,
                        ctx.SourcePath);
                    foreach (var elem in tp.Elements)
                    {
                        BindPattern(elem, AnyType.Instance, ctx);
                    }
                }

                break;
        }
    }

    private VerdandiType CheckExpr(Expr expr, CheckContext ctx, VerdandiType? expectedType = null)
    {
        var result = CheckExprCore(expr, ctx, expectedType);
        _exprTypes[expr] = result;
        return result;
    }

    private VerdandiType CheckExprCore(Expr expr, CheckContext ctx, VerdandiType? expectedType)
    {
        switch (expr)
        {
            case IntLiteralExpr il:
                return CheckIntLiteral(il, expectedType, isNegated: false, ctx);
            case FloatLiteralExpr fl:
                return CheckFloatLiteral(fl, expectedType);
            case StringLiteralExpr:
                return PrimitiveType.Str;
            case CharLiteralExpr:
                return PrimitiveType.U32;
            case BoolLiteralExpr:
                return PrimitiveType.Bool;

            case IdentExpr id:
                {
                    if (id.Name == "None")
                    {
                        return NoneType.Instance;
                    }

                    if (ctx.TryLookup(id.Name, out var localType) && localType is not null)
                    {
                        return localType;
                    }

                    if (ctx.Namespace.Types.TryGetValue(id.Name, out var typeSym) && typeSym.Kind == SymbolKind.Singleton)
                    {
                        return new NominalType(typeSym.QualifiedName, NominalKind.Singleton, typeSym.IsLinear);
                    }

                    if (ctx.Namespace.Functions.ContainsKey(id.Name) || ctx.Namespace.Imports.ContainsKey(id.Name))
                    {
                        return AnyType.Instance;
                    }

                    ReportError(
                        "VRD3009",
                        string.Format(CultureInfo.InvariantCulture, "Undefined identifier '{0}'.", id.Name),
                        id.Span,
                        ctx.SourcePath);
                    return AnyType.Instance;
                }

            case UnaryExpr u:
                {
                    if (u.Op == UnaryOp.Negate && u.Operand is IntLiteralExpr negLit)
                    {
                        var litType = CheckIntLiteral(negLit, expectedType, isNegated: true, ctx);
                        _exprTypes[negLit] = litType;
                        return litType;
                    }

                    var operand = CheckExpr(u.Operand, ctx, u.Op == UnaryOp.Negate ? expectedType : null);
                    if (u.Op == UnaryOp.Not)
                    {
                        if (operand is not PrimitiveType { Name: "bool" } && operand is not AnyType)
                        {
                            ReportError("VRD3004", "Unary 'not' requires a 'bool' operand.", u.Span, ctx.SourcePath);
                        }

                        return PrimitiveType.Bool;
                    }

                    if (operand is PrimitiveType pt && pt.IsNumeric)
                    {
                        return pt;
                    }

                    if (operand is not AnyType)
                    {
                        ReportError("VRD3004", "Unary '-' requires a numeric operand.", u.Span, ctx.SourcePath);
                    }

                    return operand;
                }

            case BinaryExpr bin:
                return CheckBinaryExpr(bin, ctx, expectedType);

            case RangeExpr rng:
                {
                    var startT = CheckExpr(rng.Start, ctx);
                    var endT = CheckExpr(rng.End, ctx, startT is PrimitiveType { IsInteger: true } ? startT : null);
                    if (startT is not PrimitiveType { IsInteger: true } && startT is not AnyType)
                    {
                        ReportError("VRD3004", "Range start must be an integer.", rng.Start.Span, ctx.SourcePath);
                    }

                    if (endT is not PrimitiveType { IsInteger: true } && endT is not AnyType)
                    {
                        ReportError("VRD3004", "Range end must be an integer.", rng.End.Span, ctx.SourcePath);
                    }

                    return PrimitiveType.Range;
                }

            case TupleExpr tup:
                {
                    var expectedTuple = expectedType is not null ? UnwrapMutAndBorrow(expectedType) as TupleType : null;
                    var elemTypes = new List<VerdandiType>(tup.Elements.Count);
                    for (var i = 0; i < tup.Elements.Count; i++)
                    {
                        var expElem = expectedTuple is not null && i < expectedTuple.Elements.Count
                            ? expectedTuple.Elements[i]
                            : null;
                        elemTypes.Add(CheckExpr(tup.Elements[i], ctx, expElem));
                    }

                    return _algebra.MakeTuple(elemTypes);
                }

            case ArrayLiteralExpr arr:
                return CheckArrayLiteral(arr, ctx, expectedType);

            case ArrayRepeatExpr rep:
                return CheckArrayRepeat(rep, ctx, expectedType);

            case IndexExpr idx:
                return CheckIndexExpr(idx, ctx);

            case TupleIndexExpr ti:
                {
                    var target = UnwrapMutAndBorrow(CheckExpr(ti.Target, ctx));
                    if (target is TupleType tt)
                    {
                        if (ti.Index >= 0 && ti.Index < tt.Elements.Count)
                        {
                            return tt.Elements[ti.Index];
                        }

                        ReportError(
                            "VRD3004",
                            string.Format(
                                CultureInfo.InvariantCulture,
                                "Tuple index {0} is out of bounds for tuple of arity {1}.",
                                ti.Index,
                                tt.Elements.Count),
                            ti.Span,
                            ctx.SourcePath);
                        return AnyType.Instance;
                    }

                    ReportError("VRD3004", "Tuple indexing requires a tuple value.", ti.Span, ctx.SourcePath);
                    return AnyType.Instance;
                }

            case BorrowExpr be:
                {
                    var target = CheckExpr(be.Target, ctx);
                    return new BorrowType(UnwrapMutAndBorrow(target), be.IsMutable);
                }

            case StructConstructExpr sc:
                return CheckStructConstruct(sc, ctx);

            case MemberAccessExpr ma:
                return CheckMemberAccess(ma, ctx);

            case CallExpr call:
                return CheckCallExpr(call, ctx);

            case PerformExpr pf:
                return CheckPerformExpr(pf, ctx);

            case HandleExpr h:
                return CheckHandleExpr(h, ctx);

            default:
                return AnyType.Instance;
        }
    }

    private PrimitiveType CheckIntLiteral(IntLiteralExpr il, VerdandiType? expectedType, bool isNegated, CheckContext ctx)
    {
        PrimitiveType targetType;
        if (il.TypeSuffix is not null)
        {
            if (PrimitiveType.TryFromName(il.TypeSuffix, out var suffixed) && suffixed is not null && suffixed.IsInteger)
            {
                targetType = suffixed;
            }
            else
            {
                ReportError("VRD3012", $"Unknown integer literal suffix '{il.TypeSuffix}'.", il.Span, ctx.SourcePath);
                return PrimitiveType.I32;
            }
        }
        else if (expectedType is not null && UnwrapMutAndBorrow(expectedType) is PrimitiveType { IsInteger: true } expectedInt)
        {
            targetType = expectedInt;
        }
        else
        {
            var fitsI32 = il.UnsignedValue is null or <= 2_147_483_648UL
                && ((!isNegated && il.Value is >= int.MinValue and <= int.MaxValue)
                    || (isNegated && il.Value is >= 0 and <= 2_147_483_648L));
            targetType = fitsI32 ? PrimitiveType.I32 : PrimitiveType.I64;
        }

        if (!IsIntLiteralInRange(il, targetType, isNegated))
        {
            ReportError(
                "VRD3012",
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Integer literal is out of range for type '{0}'.",
                    targetType.Name),
                il.Span,
                ctx.SourcePath);
        }

        return targetType;
    }

    private static bool IsIntLiteralInRange(IntLiteralExpr il, PrimitiveType target, bool isNegated)
    {
        if (target.IsUnsignedInt)
        {
            if (isNegated)
            {
                return il.Value == 0 && (!il.UnsignedValue.HasValue || il.UnsignedValue.Value == 0);
            }

            var uVal = il.UnsignedValue ?? (il.Value >= 0 ? (ulong)il.Value : ulong.MaxValue);
            if (!il.UnsignedValue.HasValue && il.Value < 0)
            {
                return false;
            }

            return target.Name switch
            {
                "u8" => uVal <= byte.MaxValue,
                "u16" => uVal <= ushort.MaxValue,
                "u32" => uVal <= uint.MaxValue,
                "u64" => true,
                _ => false,
            };
        }

        if (il.UnsignedValue.HasValue && il.UnsignedValue.Value > (ulong)long.MaxValue)
        {
            return isNegated && target == PrimitiveType.I64 && il.UnsignedValue.Value == 9_223_372_036_854_775_808UL;
        }

        var v = il.Value;
        return target.Name switch
        {
            "i8" => isNegated ? v <= 128L : v is >= sbyte.MinValue and <= sbyte.MaxValue,
            "i16" => isNegated ? v <= 32768L : v is >= short.MinValue and <= short.MaxValue,
            "i32" => isNegated ? v <= 2_147_483_648L : v is >= int.MinValue and <= int.MaxValue,
            "i64" => true,
            _ => false,
        };
    }

    private static PrimitiveType CheckFloatLiteral(FloatLiteralExpr fl, VerdandiType? expectedType)
    {
        if (fl.TypeSuffix is not null && PrimitiveType.TryFromName(fl.TypeSuffix, out var suffixed) && suffixed is not null && suffixed.IsFloat)
        {
            return suffixed;
        }

        if (expectedType is not null && UnwrapMutAndBorrow(expectedType) is PrimitiveType { IsFloat: true } expectedFloat)
        {
            return expectedFloat;
        }

        return PrimitiveType.F64;
    }

    private static bool IsUnsuffixedNumericLiteral(Expr expr) =>
        expr switch
        {
            IntLiteralExpr { TypeSuffix: null } => true,
            FloatLiteralExpr { TypeSuffix: null } => true,
            UnaryExpr { Op: UnaryOp.Negate, Operand: IntLiteralExpr { TypeSuffix: null } or FloatLiteralExpr { TypeSuffix: null } } => true,
            _ => false,
        };

    private VerdandiType CheckArrayLiteral(ArrayLiteralExpr arr, CheckContext ctx, VerdandiType? expectedType)
    {
        VerdandiType? expectedElem = null;
        if (expectedType is not null
            && UnwrapMutAndBorrow(expectedType) is NominalType { Kind: NominalKind.Array, Args.Count: >= 2 } expectedArr
            && expectedArr.Args[1].TypeValue is not null)
        {
            expectedElem = expectedArr.Args[1].TypeValue;
        }

        VerdandiType elemType = expectedElem ?? AnyType.Instance;
        for (var i = 0; i < arr.Elements.Count; i++)
        {
            var t = CheckExpr(arr.Elements[i], ctx, expectedElem ?? (i > 0 && elemType is not AnyType ? elemType : null));
            if (i == 0 && expectedElem is null)
            {
                elemType = UnwrapMut(t);
            }
            else if (!_algebra.IsSubtype(t, elemType) && elemType is not AnyType)
            {
                ReportError(
                    "VRD3003",
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "Array element of type '{0}' does not match array element type '{1}'.",
                        t.CanonicalKey,
                        elemType.CanonicalKey),
                    arr.Elements[i].Span,
                    ctx.SourcePath);
            }
        }

        var nom = new NominalType(
            "Array",
            NominalKind.Array,
            isDeclaredLinear: false,
            [TypeArg.FromInt(arr.Elements.Count), TypeArg.FromType(elemType)]);
        return arr.IsMutable ? new MutType(nom) : nom;
    }

    private VerdandiType CheckArrayRepeat(ArrayRepeatExpr rep, CheckContext ctx, VerdandiType? expectedType)
    {
        VerdandiType? expectedElem = null;
        if (expectedType is not null
            && UnwrapMutAndBorrow(expectedType) is NominalType { Kind: NominalKind.Array, Args.Count: >= 2 } expectedArr
            && expectedArr.Args[1].TypeValue is not null)
        {
            expectedElem = expectedArr.Args[1].TypeValue;
        }

        var valType = UnwrapMut(CheckExpr(rep.Value, ctx, expectedElem));
        if (expectedElem is not null && !_algebra.IsSubtype(valType, expectedElem))
        {
            ReportError(
                "VRD3003",
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Array repeat element of type '{0}' does not match expected element type '{1}'.",
                    valType.CanonicalKey,
                    expectedElem.CanonicalKey),
                rep.Value.Span,
                ctx.SourcePath);
        }

        var countType = CheckExpr(rep.Count, ctx, PrimitiveType.I32);
        if (countType is not PrimitiveType { IsInteger: true } && countType is not AnyType)
        {
            ReportError("VRD3004", "Array repeat count must be a non-negative integer.", rep.Count.Span, ctx.SourcePath);
        }

        TypeArg lenArg;
        if (rep.Count is IntLiteralExpr il)
        {
            if (il.Value < 0)
            {
                ReportError("VRD3004", "Array repeat count cannot be negative.", rep.Count.Span, ctx.SourcePath);
            }

            lenArg = TypeArg.FromInt(Math.Max(0, il.Value));
        }
        else if (rep.Count is IdentExpr id)
        {
            lenArg = TypeArg.FromParam(id.Name);
        }
        else
        {
            lenArg = TypeArg.FromParam("_len");
        }

        var nom = new NominalType(
            "Array",
            NominalKind.Array,
            isDeclaredLinear: false,
            [lenArg, TypeArg.FromType(expectedElem ?? valType)]);
        return rep.IsMutable ? new MutType(nom) : nom;
    }

    private VerdandiType CheckIndexExpr(IndexExpr idx, CheckContext ctx)
    {
        var rawTarget = CheckExpr(idx.Target, ctx);
        var targetType = UnwrapMutAndBorrow(rawTarget);
        var indexType = CheckExpr(idx.Index, ctx, PrimitiveType.I32);

        if (indexType is not PrimitiveType { IsInteger: true } && indexType is not AnyType)
        {
            ReportError("VRD3004", "Array index must be an integer.", idx.Index.Span, ctx.SourcePath);
        }

        if (targetType is NominalType { Kind: NominalKind.Array, Args.Count: >= 2 } arr && arr.Args[1].TypeValue is not null)
        {
            return arr.Args[1].TypeValue!;
        }

        if (targetType is AnyType)
        {
            return AnyType.Instance;
        }

        ReportError(
            "VRD3004",
            string.Format(CultureInfo.InvariantCulture, "Cannot index value of type '{0}'; expected Array.", targetType.CanonicalKey),
            idx.Span,
            ctx.SourcePath);
        return AnyType.Instance;
    }

    private VerdandiType CheckBinaryExpr(BinaryExpr bin, CheckContext ctx, VerdandiType? expectedType)
    {
        var arithExpected = bin.Op is BinaryOp.Add or BinaryOp.Subtract or BinaryOp.Multiply or BinaryOp.Divide or BinaryOp.Modulo
            && expectedType is not null
            && UnwrapMutAndBorrow(expectedType) is PrimitiveType { IsNumeric: true } expPrim
                ? expPrim
                : null;

        VerdandiType left;
        VerdandiType right;
        var leftUnsuffixed = IsUnsuffixedNumericLiteral(bin.Left);
        var rightUnsuffixed = IsUnsuffixedNumericLiteral(bin.Right);

        if (leftUnsuffixed && !rightUnsuffixed)
        {
            right = CheckExpr(bin.Right, ctx, arithExpected);
            left = CheckExpr(bin.Left, ctx, right is PrimitiveType { IsNumeric: true } ? right : arithExpected);
        }
        else if (!leftUnsuffixed && rightUnsuffixed)
        {
            left = CheckExpr(bin.Left, ctx, arithExpected);
            right = CheckExpr(bin.Right, ctx, left is PrimitiveType { IsNumeric: true } ? left : arithExpected);
        }
        else
        {
            left = CheckExpr(bin.Left, ctx, arithExpected);
            right = CheckExpr(bin.Right, ctx, arithExpected);
        }

        switch (bin.Op)
        {
            case BinaryOp.Add:
            case BinaryOp.Subtract:
            case BinaryOp.Multiply:
            case BinaryOp.Divide:
            case BinaryOp.Modulo:
                {
                    if (left is PrimitiveType lp && right is PrimitiveType rp && lp.IsNumeric && lp.Equals(rp))
                    {
                        if (lp.IsInteger)
                        {
                            _checkedOps.Add(new CheckedArithmeticOp(bin.Op, lp, bin.Span));
                        }

                        return lp;
                    }

                    if (left is AnyType || right is AnyType)
                    {
                        return left is AnyType ? right : left;
                    }

                    ReportError(
                        "VRD3004",
                        string.Format(
                            CultureInfo.InvariantCulture,
                            "Arithmetic operator '{0}' cannot be applied to '{1}' and '{2}'.",
                            bin.Op,
                            left.CanonicalKey,
                            right.CanonicalKey),
                        bin.Span,
                        ctx.SourcePath);
                    return AnyType.Instance;
                }

            case BinaryOp.And:
            case BinaryOp.Or:
                {
                    if (left is not PrimitiveType { Name: "bool" } and not AnyType
                        || right is not PrimitiveType { Name: "bool" } and not AnyType)
                    {
                        ReportError("VRD3004", "Logical operators 'and'/'or' require 'bool' operands.", bin.Span, ctx.SourcePath);
                    }

                    return PrimitiveType.Bool;
                }

            case BinaryOp.Equal:
            case BinaryOp.NotEqual:
            case BinaryOp.Less:
            case BinaryOp.LessEqual:
            case BinaryOp.Greater:
            case BinaryOp.GreaterEqual:
                {
                    if (bin.Op is not BinaryOp.Equal and not BinaryOp.NotEqual)
                    {
                        if (left is not PrimitiveType { IsNumeric: true } and not AnyType
                            || right is not PrimitiveType { IsNumeric: true } and not AnyType)
                        {
                            ReportError("VRD3004", "Relational comparison requires numeric operands.", bin.Span, ctx.SourcePath);
                        }
                    }

                    return PrimitiveType.Bool;
                }

            default:
                return AnyType.Instance;
        }
    }

    private VerdandiType CheckStructConstruct(StructConstructExpr sc, CheckContext ctx)
    {
        var resolvedType = ResolveLocalType(ctx.Namespace, sc.StructType, ctx);
        if (resolvedType is not NominalType nom)
        {
            return sc.IsMutable ? new MutType(resolvedType) : resolvedType;
        }

        var sym = FindTypeSymbol(nom.QualifiedName);
        if (sym is not null)
        {
            var structTypeSubst = BuildStructTypeParamMap(sym, nom);
            var fieldSubst = new Dictionary<string, Expr>(StringComparer.Ordinal);
            var provided = new HashSet<string>(StringComparer.Ordinal);
            foreach (var init in sc.Fields)
            {
                VerdandiType? expectedFieldType = null;
                if (sym.Fields.TryGetValue(init.Name, out var preFieldSym))
                {
                    expectedFieldType = SubstituteType(preFieldSym.ResolvedType, structTypeSubst);
                }

                var valType = CheckExpr(init.Value, ctx, expectedFieldType);
                provided.Add(init.Name);
                fieldSubst[init.Name] = init.Value;

                if (sym.Fields.TryGetValue(init.Name, out var fieldSym))
                {
                    if (fieldSym.IsPrivate && !string.Equals(fieldSym.OwnerNamespace, ctx.Namespace.Name, StringComparison.Ordinal))
                    {
                        ReportError(
                            "VRD2001",
                            string.Format(CultureInfo.InvariantCulture, "Cannot initialize namespace-private field '{0}'.", init.Name),
                            init.Span,
                            ctx.SourcePath);
                    }

                    InferFromParam(fieldSym.ResolvedType, valType, structTypeSubst, new Dictionary<string, Expr>(StringComparer.Ordinal), init.Span);
                    var concreteFieldType = SubstituteType(fieldSym.ResolvedType, structTypeSubst);
                    if (!_algebra.IsSubtype(valType, concreteFieldType) && concreteFieldType is not TypeVarType)
                    {
                        ReportError(
                            "VRD3007",
                            string.Format(
                                CultureInfo.InvariantCulture,
                                "Field '{0}' expects '{1}', got '{2}'.",
                                init.Name,
                                concreteFieldType.CanonicalKey,
                                valType.CanonicalKey),
                            init.Span,
                            ctx.SourcePath);
                    }
                }
                else
                {
                    ReportError(
                        "VRD3007",
                        string.Format(CultureInfo.InvariantCulture, "Struct '{0}' has no field named '{1}'.", sym.Name, init.Name),
                        init.Span,
                        ctx.SourcePath);
                }
            }

            foreach (var f in sym.Fields.Values)
            {
                if (!provided.Contains(f.Name) && f.Declaration.DefaultValue is null)
                {
                    ReportError(
                        "VRD3007",
                        string.Format(CultureInfo.InvariantCulture, "Missing required field '{0}' when constructing '{1}'.", f.Name, sym.Name),
                        sc.Span,
                        ctx.SourcePath);
                }
            }

            if (sym.Declaration is StructDecl sDecl && sDecl.NeedsClauses.Count > 0)
            {
                // Map explicit type args to where value params if present
                for (var i = 0; i < Math.Min(sDecl.WhereParams.Count, nom.Args.Count); i++)
                {
                    if (sDecl.WhereParams[i] is ValueWhereParam vp && nom.Args[i].IntValue.HasValue)
                    {
                        fieldSubst[vp.Name] = new IntLiteralExpr(nom.Args[i].IntValue!.Value, sc.Span);
                    }
                }

                CheckNeedsClauses(sym.Name, sDecl.NeedsClauses, fieldSubst, sc.Span, ctx);
            }

            // If generic struct had inferred type args not explicitly written, attach them to the resulting NominalType.
            if (nom.Args.Count == 0 && sym.Declaration is StructDecl genDecl && genDecl.WhereParams.Count > 0 && structTypeSubst.Count > 0)
            {
                var inferredArgs = new List<TypeArg>(genDecl.WhereParams.Count);
                foreach (var wp in genDecl.WhereParams)
                {
                    if (wp is TypeWhereParam tp && structTypeSubst.TryGetValue(tp.Name, out var inferredT))
                    {
                        inferredArgs.Add(TypeArg.FromType(inferredT));
                    }
                }

                if (inferredArgs.Count == genDecl.WhereParams.Count)
                {
                    nom = new NominalType(nom.QualifiedName, nom.Kind, nom.IsDeclaredLinear, inferredArgs);
                }
            }
        }

        return sc.IsMutable ? new MutType(nom) : nom;
    }

    private static Dictionary<string, VerdandiType> BuildStructTypeParamMap(TypeSymbol sym, NominalType nom)
    {
        var map = new Dictionary<string, VerdandiType>(StringComparer.Ordinal);
        if (sym.Declaration is StructDecl sd && sd.WhereParams.Count > 0 && nom.Args.Count > 0)
        {
            for (var i = 0; i < Math.Min(sd.WhereParams.Count, nom.Args.Count); i++)
            {
                if (sd.WhereParams[i] is TypeWhereParam tp && nom.Args[i].TypeValue is not null)
                {
                    map[tp.Name] = nom.Args[i].TypeValue!;
                }
            }
        }

        return map;
    }

    private VerdandiType CheckMemberAccess(MemberAccessExpr ma, CheckContext ctx)
    {
        if (ma.Target is IdentExpr id && ctx.Namespace.Imports.TryGetValue(id.Name, out var importedNs))
        {
            if (importedNs.Types.TryGetValue(ma.Member, out var singletonSym) && singletonSym.Kind == SymbolKind.Singleton)
            {
                return new NominalType(singletonSym.QualifiedName, NominalKind.Singleton, singletonSym.IsLinear);
            }

            return AnyType.Instance;
        }

        var targetType = UnwrapMutAndBorrow(CheckExpr(ma.Target, ctx));
        if (targetType is NominalType nom)
        {
            var sym = FindTypeSymbol(nom.QualifiedName);
            if (sym is not null && sym.Fields.TryGetValue(ma.Member, out var field))
            {
                if (field.IsPrivate && !string.Equals(field.OwnerNamespace, ctx.Namespace.Name, StringComparison.Ordinal))
                {
                    ReportError(
                        "VRD2001",
                        string.Format(CultureInfo.InvariantCulture, "Cannot access namespace-private field '{0}'.", ma.Member),
                        ma.Span,
                        ctx.SourcePath);
                }

                if (nom.Args.Count > 0)
                {
                    var subst = BuildStructTypeParamMap(sym, nom);
                    if (subst.Count > 0)
                    {
                        return SubstituteType(field.ResolvedType, subst);
                    }
                }

                return field.ResolvedType;
            }
        }

        return AnyType.Instance;
    }

    private VerdandiType CheckCallExpr(CallExpr call, CheckContext ctx)
    {
        FuncSymbol? callee = null;
        var isMethodCall = false;
        Dictionary<string, VerdandiType>? ownerSubst = null;

        if (call.Callee is IdentExpr id)
        {
            ctx.Namespace.Functions.TryGetValue(id.Name, out callee);
        }
        else if (call.Callee is MemberAccessExpr ma)
        {
            if (ma.Target is IdentExpr qual && ctx.Namespace.Imports.TryGetValue(qual.Name, out var importedNs))
            {
                importedNs.Functions.TryGetValue(ma.Member, out callee);
            }
            else
            {
                var recvType = UnwrapMutAndBorrow(CheckExpr(ma.Target, ctx));
                if (VerdandiIntrinsics.TryResolve(recvType, ma.Member, out var intrinsic) && intrinsic is not null)
                {
                    return CheckIntrinsicCall(intrinsic, call, ctx);
                }

                callee = LookupMethod(recvType, ma.Member, ctx, ma.Span);
                isMethodCall = true;
                if (recvType is NominalType recvNom && recvNom.Args.Count > 0)
                {
                    var recvSym = FindTypeSymbol(recvNom.QualifiedName);
                    if (recvSym is not null)
                    {
                        ownerSubst = BuildStructTypeParamMap(recvSym, recvNom);
                    }
                }
            }
        }

        // Map expected parameter types so unsuffixed numeric literals get contextual typing at call sites.
        Dictionary<string, VerdandiType>? expectedParamTypes = null;
        if (callee is not null && callee.ParameterTypes.Count > 0)
        {
            expectedParamTypes = new Dictionary<string, VerdandiType>(callee.ParameterTypes.Count, StringComparer.Ordinal);
            foreach (var (pName, pType) in callee.ParameterTypes)
            {
                expectedParamTypes[pName] = ownerSubst is not null && ownerSubst.Count > 0
                    ? SubstituteType(pType, ownerSubst)
                    : pType;
            }
        }

        var argTypes = new Dictionary<string, VerdandiType>(StringComparer.Ordinal);
        var argExprs = new Dictionary<string, Expr>(StringComparer.Ordinal);
        foreach (var arg in call.Arguments)
        {
            VerdandiType? expectedArg = null;
            if (arg.Name is not null && expectedParamTypes is not null && expectedParamTypes.TryGetValue(arg.Name, out var expT))
            {
                expectedArg = expT;
            }

            var t = CheckExpr(arg.Value, ctx, expectedArg);
            if (arg.Name is not null)
            {
                argTypes[arg.Name] = t;
                argExprs[arg.Name] = arg.Value;
            }
        }

        if (callee is null)
        {
            return AnyType.Instance;
        }

        // Method calls cannot be resolved before type checking, so validate named-argument discipline here.
        if (isMethodCall)
        {
            ValidateMethodCallArguments(callee, call.Arguments, call.Span, ctx.SourcePath);
        }

        // Infer type & value parameters from arguments (including Array[n, t]).
        var inferredTypes = ownerSubst is not null
            ? new Dictionary<string, VerdandiType>(ownerSubst, StringComparer.Ordinal)
            : new Dictionary<string, VerdandiType>(StringComparer.Ordinal);
        var inferredValues = new Dictionary<string, Expr>(StringComparer.Ordinal);

        foreach (var (pName, pType) in callee.ParameterTypes)
        {
            if (!argTypes.TryGetValue(pName, out var actualType))
            {
                continue;
            }

            InferFromParam(pType, actualType, inferredTypes, inferredValues, call.Span);
            var instantiatedParam = SubstituteType(pType, inferredTypes, inferredValues);

            if (!_algebra.IsSubtype(actualType, instantiatedParam))
            {
                ReportError(
                    "VRD3005",
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "Argument '{0}' of type '{1}' is not a subtype of parameter type '{2}' in call to '{3}'.",
                        pName,
                        actualType.CanonicalKey,
                        instantiatedParam.CanonicalKey,
                        callee.Name),
                    argExprs[pName].Span,
                    ctx.SourcePath);
            }
        }

        // Check `where` type parameter universe constraints (`: Free`) and upper bounds
        // (resolved in the callee's owning namespace; F-bounded supported via coinductive IsSubtype).
        var calleeNs = _resolved.Namespaces.TryGetValue(callee.OwnerNamespace, out var ownerNs)
            ? ownerNs
            : ctx.Namespace;
        foreach (var w in callee.Declaration.WhereParams)
        {
            if (w is TypeWhereParam tp && inferredTypes.TryGetValue(tp.Name, out var inferred))
            {
                if (tp.Kind == TypeParamKind.Free
                    && LinearityChecker.ComputeUniverse(inferred, _resolved.TypesByQualifiedName) != TypeUniverse.Free)
                {
                    ReportError(
                        "VRD3006",
                        string.Format(
                            CultureInfo.InvariantCulture,
                            "Inferred type '{0}' for type parameter '{1}' is Linear and does not satisfy 'where {1} : Free'.",
                            inferred.CanonicalKey,
                            tp.Name),
                        call.Span,
                        ctx.SourcePath);
                }

                if (tp.Bound is not null)
                {
                    var rawBound = ResolveLocalType(calleeNs, tp.Bound, ctx);
                    var bound = SubstituteType(rawBound, inferredTypes);
                    if (!_algebra.IsSubtype(inferred, bound))
                    {
                        ReportError(
                            "VRD3006",
                            string.Format(
                                CultureInfo.InvariantCulture,
                                "Inferred type '{0}' for type parameter '{1}' does not satisfy bound '{2}'.",
                                inferred.CanonicalKey,
                                tp.Name,
                                bound.CanonicalKey),
                            call.Span,
                            ctx.SourcePath);
                    }
                }
            }
        }

        // Discharge `needs` preconditions statically or annotate runtime check required.
        if (callee.Declaration.NeedsClauses.Count > 0)
        {
            var subst = new Dictionary<string, Expr>(argExprs, StringComparer.Ordinal);
            foreach (var kv in inferredValues)
            {
                subst.TryAdd(kv.Key, kv.Value);
            }

            CheckNeedsClauses(callee.Name, callee.Declaration.NeedsClauses, subst, call.Span, ctx);
        }

        // Effect soundness: every effect in callee.Effects must be handled or declared in caller's `does`.
        foreach (var eff in callee.Effects)
        {
            var instEff = SubstituteType(eff, inferredTypes);
            CheckEffectAllowed(instEff, call.Span, ctx);
        }

        return SubstituteType(callee.ReturnType, inferredTypes);
    }

    private VerdandiType CheckIntrinsicCall(IntrinsicSignature intrinsic, CallExpr call, CheckContext ctx)
    {
        if (intrinsic.Parameters.Count == 0)
        {
            if (call.Arguments.Count > 0)
            {
                ReportError(
                    "VRD2005",
                    string.Format(CultureInfo.InvariantCulture, "Intrinsic '{0}' takes 0 arguments, got {1}.", intrinsic.MethodName, call.Arguments.Count),
                    call.Span,
                    ctx.SourcePath);
            }

            foreach (var arg in call.Arguments)
            {
                CheckExpr(arg.Value, ctx);
            }

            return intrinsic.ReturnType;
        }

        // Ergonomic single-arg intrinsic handling: accept either explicit `param = expr` or single-identifier punning.
        if (intrinsic.Parameters.Count == 1 && intrinsic.AllowsSingleArgPunning && call.Arguments.Count == 1)
        {
            var arg = call.Arguments[0];
            var param = intrinsic.Parameters[0];
            if (arg.IsPunning || string.Equals(arg.Name, param.Name, StringComparison.Ordinal))
            {
                var actualType = CheckExpr(arg.Value, ctx, param.ExpectedType);
                ValidateIntrinsicArgType(intrinsic.MethodName, param, actualType, arg.Value.Span, ctx);
                return intrinsic.ReturnType;
            }
        }

        var paramByName = new Dictionary<string, IntrinsicParam>(intrinsic.Parameters.Count, StringComparer.Ordinal);
        foreach (var p in intrinsic.Parameters)
        {
            paramByName[p.Name] = p;
        }

        var provided = new HashSet<string>(StringComparer.Ordinal);
        foreach (var arg in call.Arguments)
        {
            if (arg.Name is not null && paramByName.TryGetValue(arg.Name, out var param))
            {
                if (!provided.Add(arg.Name))
                {
                    ReportError(
                        "VRD2005",
                        string.Format(CultureInfo.InvariantCulture, "Duplicate argument '{0}' in call to '{1}'.", arg.Name, intrinsic.MethodName),
                        arg.Span,
                        ctx.SourcePath);
                }

                var actualType = CheckExpr(arg.Value, ctx, param.ExpectedType);
                ValidateIntrinsicArgType(intrinsic.MethodName, param, actualType, arg.Value.Span, ctx);
            }
            else
            {
                CheckExpr(arg.Value, ctx);
                if (arg.Name is not null)
                {
                    var suggestion = intrinsic.Parameters.Count == 1
                        ? string.Format(CultureInfo.InvariantCulture, " Did you mean '{0} = {1}'?", intrinsic.Parameters[0].Name, arg.Name)
                        : string.Empty;
                    ReportError(
                        "VRD2005",
                        string.Format(CultureInfo.InvariantCulture, "Unknown named argument '{0}' for '{1}'.{2}", arg.Name, intrinsic.MethodName, suggestion),
                        arg.Span,
                        ctx.SourcePath);
                }
            }
        }

        foreach (var p in intrinsic.Parameters)
        {
            if (!provided.Contains(p.Name))
            {
                ReportError(
                    "VRD2005",
                    string.Format(CultureInfo.InvariantCulture, "Missing required argument '{0}' in call to '{1}'.", p.Name, intrinsic.MethodName),
                    call.Span,
                    ctx.SourcePath);
            }
        }

        return intrinsic.ReturnType;
    }

    private void ValidateIntrinsicArgType(
        string methodName,
        IntrinsicParam param,
        VerdandiType actualType,
        TextSpan span,
        CheckContext ctx)
    {
        var unwrapped = UnwrapMutAndBorrow(actualType);
        if (unwrapped is AnyType)
        {
            return;
        }

        if (param.AllowAnyInteger)
        {
            if (unwrapped is not PrimitiveType { IsInteger: true })
            {
                ReportError(
                    "VRD3005",
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "Argument '{0}' of type '{1}' must be an integer in call to '{2}'.",
                        param.Name,
                        actualType.CanonicalKey,
                        methodName),
                    span,
                    ctx.SourcePath);
            }

            return;
        }

        if (!_algebra.IsSubtype(unwrapped, param.ExpectedType))
        {
            ReportError(
                "VRD3005",
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Argument '{0}' of type '{1}' is not a subtype of parameter type '{2}' in call to '{3}'.",
                    param.Name,
                    actualType.CanonicalKey,
                    param.ExpectedType.CanonicalKey,
                    methodName),
                span,
                ctx.SourcePath);
        }
    }

    private void ValidateMethodCallArguments(
        FuncSymbol callee,
        IReadOnlyList<CallArg> arguments,
        TextSpan callSpan,
        string? sourcePath)
    {
        var expectedNames = new HashSet<string>(callee.ParameterTypes.Select(static p => p.Name), StringComparer.Ordinal);
        var providedNames = new HashSet<string>(StringComparer.Ordinal);

        foreach (var arg in arguments)
        {
            if (arg.Name is null)
            {
                continue;
            }

            if (!expectedNames.Contains(arg.Name))
            {
                var suggestion = callee.ParameterTypes.Count == 1
                    ? string.Format(CultureInfo.InvariantCulture, " Did you mean '{0} = {1}'?", callee.ParameterTypes[0].Name, arg.Name)
                    : string.Empty;
                ReportError(
                    "VRD2005",
                    string.Format(
                        CultureInfo.InvariantCulture,
                        arg.IsPunning
                            ? "Punning argument '{0}' does not match any parameter of '{1}'.{2}"
                            : "Unknown named argument '{0}' for '{1}'.{2}",
                        arg.Name,
                        callee.Name,
                        suggestion),
                    arg.Span,
                    sourcePath);
            }
            else if (!providedNames.Add(arg.Name))
            {
                ReportError(
                    "VRD2005",
                    string.Format(CultureInfo.InvariantCulture, "Duplicate argument '{0}' in call to '{1}'.", arg.Name, callee.Name),
                    arg.Span,
                    sourcePath);
            }
        }

        foreach (var p in callee.ParameterTypes)
        {
            if (!providedNames.Contains(p.Name))
            {
                ReportError(
                    "VRD2005",
                    string.Format(CultureInfo.InvariantCulture, "Missing required argument '{0}' in call to '{1}'.", p.Name, callee.Name),
                    callSpan,
                    sourcePath);
            }
        }
    }

    private FuncSymbol? LookupMethod(VerdandiType receiverType, string methodName, CheckContext ctx, TextSpan span)
    {
        if (receiverType is TypeVarType { UpperBound: not null } tv)
        {
            return LookupMethod(tv.UpperBound, methodName, ctx, span);
        }

        if (receiverType is IntersectionType inter)
        {
            foreach (var atom in inter.Atoms)
            {
                var found = LookupMethod(atom, methodName, ctx, span);
                if (found is not null)
                {
                    return found;
                }
            }

            return null;
        }

        if (receiverType is NominalType nom)
        {
            var sym = FindTypeSymbol(nom.QualifiedName);
            if (sym is not null && sym.Methods.TryGetValue(methodName, out var method))
            {
                if (method.IsPrivate && !string.Equals(method.OwnerNamespace, ctx.Namespace.Name, StringComparison.Ordinal))
                {
                    ReportError(
                        "VRD2001",
                        string.Format(CultureInfo.InvariantCulture, "Cannot call namespace-private method '{0}'.", methodName),
                        span,
                        ctx.SourcePath);
                }

                return method;
            }
        }

        return null;
    }

    private NeverType CheckPerformExpr(PerformExpr pf, CheckContext ctx)
    {
        foreach (var arg in pf.Arguments)
        {
            CheckExpr(arg.Value, ctx);
        }

        var effType = new NominalType(pf.EffectName, NominalKind.Effect, isDeclaredLinear: false);
        CheckEffectAllowed(effType, pf.Span, ctx);
        return NeverType.Instance;
    }

    private VerdandiType CheckHandleExpr(HandleExpr h, CheckContext ctx)
    {
        var handledEffects = new HashSet<string>(ctx.HandledEffects, StringComparer.Ordinal);
        foreach (var clause in h.Clauses)
        {
            handledEffects.Add(clause.EffectName);
        }

        var bodyCtx = ctx.WithHandledEffects(handledEffects);
        bodyCtx.PushScope();
        VerdandiType bodyType = NoneType.Instance;
        foreach (var stmt in h.Body)
        {
            if (stmt is ExprStmt es)
            {
                bodyType = CheckExpr(es.Expression, bodyCtx);
            }
            else
            {
                CheckStmt(stmt, bodyCtx);
            }
        }

        bodyCtx.PopScope();

        var resultTypes = new List<VerdandiType> { bodyType };
        foreach (var clause in h.Clauses)
        {
            ctx.PushScope();
            foreach (var p in clause.ParamNames)
            {
                ctx.Bind(p, AnyType.Instance);
            }

            foreach (var stmt in clause.Body)
            {
                if (stmt is RetStmt { Value: not null } rs)
                {
                    resultTypes.Add(CheckExpr(rs.Value, ctx));
                }
                else
                {
                    CheckStmt(stmt, ctx);
                }
            }

            ctx.PopScope();
        }

        return _algebra.MakeUnion(resultTypes);
    }

    private void CheckEffectAllowed(VerdandiType effectType, TextSpan span, CheckContext ctx)
    {
        var baseName = ExtractEffectBaseName(effectType);
        if (ctx.HandledEffects.Contains(baseName))
        {
            return;
        }

        foreach (var declared in ctx.DeclaredEffects)
        {
            if (_algebra.IsSubtype(effectType, declared)
                || string.Equals(ExtractEffectBaseName(declared), baseName, StringComparison.Ordinal))
            {
                return;
            }
        }

        ReportError(
            "VRD3021",
            string.Format(
                CultureInfo.InvariantCulture,
                "Unhandled effect '{0}'; handle it locally or declare 'does {0}' on the enclosing function.",
                effectType.CanonicalKey),
            span,
            ctx.SourcePath);
    }

    private static string ExtractEffectBaseName(VerdandiType t)
    {
        if (t is NominalType nom)
        {
            var dot = nom.QualifiedName.AsSpan().LastIndexOf('.');
            return dot >= 0 ? nom.QualifiedName[(dot + 1)..] : nom.QualifiedName;
        }

        return t.CanonicalKey;
    }

    private void CheckNeedsClauses(
        string targetName,
        IReadOnlyList<Expr> needsClauses,
        IReadOnlyDictionary<string, Expr> substitutions,
        TextSpan callSiteSpan,
        CheckContext ctx)
    {
        foreach (var pred in needsClauses)
        {
            var discharged = ctx.Constraints.TryProve(pred, substitutions);
            _needsChecks.Add(new NeedsCheckAnnotation(
                targetName,
                pred,
                discharged ? NeedsCheckStatus.StaticallyDischarged : NeedsCheckStatus.RuntimeCheckRequired,
                callSiteSpan));
        }
    }

    private static void InferFromParam(
        VerdandiType paramType,
        VerdandiType actualType,
        Dictionary<string, VerdandiType> inferredTypes,
        Dictionary<string, Expr> inferredValues,
        TextSpan span)
    {
        switch (paramType)
        {
            case TypeVarType tv:
                inferredTypes.TryAdd(tv.Name, UnwrapMut(actualType));
                break;
            case BorrowType pb when actualType is BorrowType ab:
                InferFromParam(pb.Inner, ab.Inner, inferredTypes, inferredValues, span);
                break;
            case MutType pm when actualType is MutType am:
                InferFromParam(pm.Inner, am.Inner, inferredTypes, inferredValues, span);
                break;
            case TupleType pt when actualType is TupleType at && pt.Elements.Count == at.Elements.Count:
                for (var i = 0; i < pt.Elements.Count; i++)
                {
                    InferFromParam(pt.Elements[i], at.Elements[i], inferredTypes, inferredValues, span);
                }

                break;
            case NominalType pn when actualType is NominalType an && pn.Args.Count == an.Args.Count:
                for (var i = 0; i < pn.Args.Count; i++)
                {
                    var pa = pn.Args[i];
                    var aa = an.Args[i];
                    if (pa.ParamName is not null && aa.IntValue.HasValue)
                    {
                        inferredValues[pa.ParamName] = new IntLiteralExpr(aa.IntValue.Value, span);
                    }
                    else if (pa.ParamName is not null && aa.ParamName is not null)
                    {
                        inferredValues[pa.ParamName] = new IdentExpr(aa.ParamName, span);
                    }
                    else if (pa.TypeValue is not null && aa.TypeValue is not null)
                    {
                        InferFromParam(pa.TypeValue, aa.TypeValue, inferredTypes, inferredValues, span);
                    }
                }

                break;
        }
    }

    private VerdandiType SubstituteType(
        VerdandiType type,
        IReadOnlyDictionary<string, VerdandiType> subst,
        IReadOnlyDictionary<string, Expr>? valueSubst = null)
    {
        if (subst.Count == 0 && (valueSubst is null || valueSubst.Count == 0))
        {
            return type;
        }

        return type switch
        {
            TypeVarType tv when subst.TryGetValue(tv.Name, out var rep) => rep,
            UnionType u => _algebra.MakeUnion(u.Clauses.Select(c => SubstituteType(c, subst, valueSubst))),
            IntersectionType i => _algebra.MakeIntersection(i.Atoms.Select(a => SubstituteType(a, subst, valueSubst))),
            TupleType t => _algebra.MakeTuple(t.Elements.Select(e => SubstituteType(e, subst, valueSubst))),
            MutType m => new MutType(SubstituteType(m.Inner, subst, valueSubst)),
            BorrowType b => new BorrowType(SubstituteType(b.Inner, subst, valueSubst), b.IsMutable),
            NominalType n when n.Args.Count > 0 => new NominalType(
                n.QualifiedName,
                n.Kind,
                n.IsDeclaredLinear,
                n.Args.Select(a =>
                    a.TypeValue is not null
                        ? TypeArg.FromType(SubstituteType(a.TypeValue, subst, valueSubst))
                        : a.ParamName is not null && subst.TryGetValue(a.ParamName, out var paramRep)
                            ? TypeArg.FromType(paramRep)
                            : a.ParamName is not null && valueSubst is not null && valueSubst.TryGetValue(a.ParamName, out var valExpr) && valExpr is IntLiteralExpr il
                                ? TypeArg.FromInt(il.Value)
                                : a).ToList()),
            _ => type,
        };
    }

    private VerdandiType ResolveLocalType(NamespaceSymbol ns, TypeExpr typeExpr, CheckContext ctx)
    {
        if (typeExpr is NamedTypeExpr { Path.Count: 1, TypeArgs.Count: 0 } named
            && ctx.LocalAliases.TryGetValue(named.Path[0], out var aliased))
        {
            return aliased;
        }

        switch (typeExpr)
        {
            case UnionTypeExpr u:
                return _algebra.MakeUnion(u.Members.Select(m => ResolveLocalType(ns, m, ctx)));
            case IntersectionTypeExpr i:
                return _algebra.MakeIntersection(i.Members.Select(m => ResolveLocalType(ns, m, ctx)));
            case TupleTypeExpr t:
                return _algebra.MakeTuple(t.Elements.Select(e => ResolveLocalType(ns, e, ctx)));
            case MutTypeExpr m:
                return new MutType(ResolveLocalType(ns, m.Inner, ctx));
            case BorrowTypeExpr b:
                return new BorrowType(ResolveLocalType(ns, b.Inner, ctx), b.IsMutable);
            case NamedTypeExpr n:
                return ResolveNamedLocal(ns, n, ctx);
            default:
                return AnyType.Instance;
        }
    }

    private VerdandiType ResolveNamedLocal(NamespaceSymbol ns, NamedTypeExpr named, CheckContext ctx)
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

            if (ctx.TypeParams.TryGetValue(name, out var tv))
            {
                return tv;
            }

            if (ctx.LocalAliases.TryGetValue(name, out var localAlias))
            {
                return localAlias;
            }

            if (name is "Array" or "Later")
            {
                var args = ResolveLocalArgs(ns, named.TypeArgs, ctx);
                return new NominalType(name, name == "Array" ? NominalKind.Array : NominalKind.Later, name == "Later", args);
            }

            if (ns.Types.TryGetValue(name, out var sym))
            {
                if (sym.Kind == SymbolKind.TypeAlias && sym.ExpandedAliasType is not null)
                {
                    return sym.ExpandedAliasType;
                }

                var args = ResolveLocalArgs(ns, named.TypeArgs, ctx);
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

            if (name == "Error")
            {
                var args = ResolveLocalArgs(ns, named.TypeArgs, ctx);
                return new NominalType("Error", NominalKind.Effect, isDeclaredLinear: false, args);
            }
        }
        else if (ns.Imports.TryGetValue(named.Path[0], out var importedNs)
            && importedNs.Types.TryGetValue(named.Path[^1], out var impSym))
        {
            if (impSym.Kind == SymbolKind.TypeAlias && impSym.ExpandedAliasType is not null)
            {
                return impSym.ExpandedAliasType;
            }

            var args = ResolveLocalArgs(ns, named.TypeArgs, ctx);
            var kind = impSym.Kind switch
            {
                SymbolKind.Struct => NominalKind.Struct,
                SymbolKind.Singleton => NominalKind.Singleton,
                SymbolKind.Interface => NominalKind.Interface,
                SymbolKind.Effect => NominalKind.Effect,
                SymbolKind.Actor => NominalKind.Actor,
                _ => NominalKind.Struct,
            };
            return new NominalType(impSym.QualifiedName, kind, impSym.IsLinear, args);
        }

        return AnyType.Instance;
    }

    private List<TypeArg> ResolveLocalArgs(NamespaceSymbol ns, IReadOnlyList<TypeArgExpr> argExprs, CheckContext ctx)
    {
        var args = new List<TypeArg>(argExprs.Count);
        foreach (var a in argExprs)
        {
            if (a.ValueExpr is IntLiteralExpr il)
            {
                args.Add(TypeArg.FromInt(il.Value));
            }
            else if (a.TypeValue is NamedTypeExpr { Path.Count: 1, TypeArgs.Count: 0 } maybeParam
                && !PrimitiveType.TryFromName(maybeParam.Path[0], out _)
                && maybeParam.Path[0] is not "None" and not "Never" and not "Any"
                && !ctx.TypeParams.ContainsKey(maybeParam.Path[0])
                && !ns.Types.ContainsKey(maybeParam.Path[0]))
            {
                args.Add(TypeArg.FromParam(maybeParam.Path[0]));
            }
            else if (a.TypeValue is not null)
            {
                args.Add(TypeArg.FromType(ResolveLocalType(ns, a.TypeValue, ctx)));
            }
        }

        return args;
    }

    private TypeSymbol? FindTypeSymbol(string qualifiedName) =>
        _resolved.TypesByQualifiedName.TryGetValue(qualifiedName, out var sym) ? sym : null;

    private static VerdandiType UnwrapMut(VerdandiType t) => t is MutType m ? m.Inner : t;

    private static VerdandiType UnwrapMutAndBorrow(VerdandiType t) =>
        t switch
        {
            BorrowType b => UnwrapMutAndBorrow(b.Inner),
            MutType m => UnwrapMutAndBorrow(m.Inner),
            _ => t,
        };

    private void ReportError(string code, string message, TextSpan span, string? sourcePath)
    {
        _diagnostics.Add(new Diagnostic(code, DiagnosticSeverity.Error, message, span, sourcePath));
    }

    private sealed class CheckContext
    {
        private readonly List<Dictionary<string, VerdandiType>> _scopes = [];

        public CheckContext(
            NamespaceSymbol ns,
            NominalType? selfType,
            TypeSymbol? ownerType,
            VerdandiType expectedReturnType,
            IReadOnlyList<VerdandiType> declaredEffects,
            HashSet<string> handledEffects,
            string? sourcePath,
            ConstraintEnvironment? constraints = null)
        {
            Namespace = ns;
            SelfType = selfType;
            OwnerType = ownerType;
            ExpectedReturnType = expectedReturnType;
            DeclaredEffects = declaredEffects;
            HandledEffects = handledEffects;
            SourcePath = sourcePath;
            Constraints = constraints ?? new ConstraintEnvironment();
        }

        public NamespaceSymbol Namespace { get; }

        public NominalType? SelfType { get; }

        public TypeSymbol? OwnerType { get; }

        public VerdandiType ExpectedReturnType { get; }

        public IReadOnlyList<VerdandiType> DeclaredEffects { get; }

        public HashSet<string> HandledEffects { get; }

        public string? SourcePath { get; }

        public ConstraintEnvironment Constraints { get; }

        public Dictionary<string, TypeVarType> TypeParams { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, VerdandiType> LocalAliases { get; } = new(StringComparer.Ordinal);

        public void PushScope() => _scopes.Add(new Dictionary<string, VerdandiType>(StringComparer.Ordinal));

        public void PopScope()
        {
            if (_scopes.Count > 0)
            {
                _scopes.RemoveAt(_scopes.Count - 1);
            }
        }

        public void Bind(string name, VerdandiType type)
        {
            if (_scopes.Count == 0)
            {
                PushScope();
            }

            _scopes[^1][name] = type;
        }

        public bool TryLookup(string name, out VerdandiType? type)
        {
            for (var i = _scopes.Count - 1; i >= 0; i--)
            {
                if (_scopes[i].TryGetValue(name, out type))
                {
                    return true;
                }
            }

            type = null;
            return false;
        }

        public CheckContext ForkWithConstraints(ConstraintEnvironment? customConstraints = null)
        {
            var fork = new CheckContext(
                Namespace,
                SelfType,
                OwnerType,
                ExpectedReturnType,
                DeclaredEffects,
                HandledEffects,
                SourcePath,
                customConstraints ?? Constraints.Clone());
            foreach (var scope in _scopes)
            {
                fork._scopes.Add(new Dictionary<string, VerdandiType>(scope, StringComparer.Ordinal));
            }

            foreach (var kv in TypeParams)
            {
                fork.TypeParams[kv.Key] = kv.Value;
            }

            foreach (var kv in LocalAliases)
            {
                fork.LocalAliases[kv.Key] = kv.Value;
            }

            return fork;
        }

        public CheckContext WithHandledEffects(HashSet<string> newHandled)
        {
            var fork = new CheckContext(
                Namespace,
                SelfType,
                OwnerType,
                ExpectedReturnType,
                DeclaredEffects,
                newHandled,
                SourcePath,
                Constraints.Clone());
            foreach (var scope in _scopes)
            {
                fork._scopes.Add(new Dictionary<string, VerdandiType>(scope, StringComparer.Ordinal));
            }

            foreach (var kv in TypeParams)
            {
                fork.TypeParams[kv.Key] = kv.Value;
            }

            foreach (var kv in LocalAliases)
            {
                fork.LocalAliases[kv.Key] = kv.Value;
            }

            return fork;
        }
    }
}
