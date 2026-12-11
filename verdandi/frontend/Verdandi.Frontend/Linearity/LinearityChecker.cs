using System.Globalization;
using Verdandi.Frontend.Lexer;
using Verdandi.Frontend.Parser;
using Verdandi.Frontend.Resolver;
using Verdandi.Frontend.TypeCheck;

namespace Verdandi.Frontend.Linearity;

public enum LoweringOpKind
{
    Dup,
    Era,
}

public sealed record LoweringOp(
    LoweringOpKind Kind,
    string FunctionName,
    string VariableName,
    int CopyCount,
    TextSpan Span);

public sealed record LoweringPlan(IReadOnlyList<LoweringOp> Operations);

public sealed record LinearityResult(
    LoweringPlan LoweringPlan,
    IReadOnlyList<Diagnostic> Diagnostics)
{
    public bool HasErrors => Diagnostics.Any(static d => d.Severity == DiagnosticSeverity.Error);
}

/// <summary>
/// Verifies Verdandi's 2-universe linearity model (Free, Linear, polymorphic Type),
/// orthogonal binding/data mutability, method receiver modes, lexical borrow non-escape
/// and disjoint-field exclusivity, branch-consistent exact-once linear consumption,
/// `defer`/`errdefer` abort-path cleanup, and emits explicit `dup`/`era` lowering metadata.
/// </summary>
public sealed class LinearityChecker
{
    private readonly ResolveResult _resolved;
    private readonly TypeCheckResult _typed;
    private readonly List<Diagnostic> _diagnostics = [];
    private readonly List<LoweringOp> _loweringOps = [];
    private readonly IReadOnlyDictionary<string, TypeSymbol> _typeByQualifiedName;
    private readonly bool _allowExternLasm;
    private readonly IReadOnlySet<string>? _externLasmAllowedNamespaces;

    private LinearityChecker(
        ResolveResult resolved,
        TypeCheckResult typed,
        bool allowExternLasm,
        IReadOnlySet<string>? externLasmAllowedNamespaces)
    {
        _resolved = resolved;
        _typed = typed;
        _typeByQualifiedName = resolved.TypesByQualifiedName;
        _allowExternLasm = allowExternLasm;
        _externLasmAllowedNamespaces = externLasmAllowedNamespaces;
    }

    public static LinearityResult Check(ResolveResult resolved, TypeCheckResult typed, params CompilationUnit[] units) =>
        Check(resolved, typed, (IEnumerable<CompilationUnit>)units, allowExternLasm: false, externLasmAllowedNamespaces: null);

    public static LinearityResult Check(
        ResolveResult resolved,
        TypeCheckResult typed,
        IEnumerable<CompilationUnit> units,
        bool allowExternLasm = false,
        IReadOnlySet<string>? externLasmAllowedNamespaces = null)
    {
        ArgumentNullException.ThrowIfNull(resolved);
        ArgumentNullException.ThrowIfNull(typed);
        ArgumentNullException.ThrowIfNull(units);
        var checker = new LinearityChecker(resolved, typed, allowExternLasm, externLasmAllowedNamespaces);
        foreach (var unit in units)
        {
            checker.CheckUnit(unit);
        }

        return new LinearityResult(new LoweringPlan(checker._loweringOps), checker._diagnostics);
    }

    private bool IsExternLasmAllowedForNamespace(string namespaceName) =>
        _allowExternLasm || (_externLasmAllowedNamespaces is not null && _externLasmAllowedNamespaces.Contains(namespaceName));

    public TypeUniverse ComputeUniverse(VerdandiType type)
    {
        ArgumentNullException.ThrowIfNull(type);
        return ComputeUniverse(type, _typeByQualifiedName);
    }

    public static TypeUniverse ComputeUniverse(
        VerdandiType type,
        IReadOnlyDictionary<string, TypeSymbol> typesByQualifiedName)
    {
        ArgumentNullException.ThrowIfNull(type);
        ArgumentNullException.ThrowIfNull(typesByQualifiedName);
        return ComputeUniverseCore(type, typesByQualifiedName, []);
    }

    private static TypeUniverse ComputeUniverseCore(
        VerdandiType type,
        IReadOnlyDictionary<string, TypeSymbol> typesByQualifiedName,
        HashSet<string> visiting)
    {
        switch (type)
        {
            case PrimitiveType or NoneType or NeverType or AnyType:
                return TypeUniverse.Free;
            case BorrowType:
                return TypeUniverse.Free;
            case MutType m:
                return ComputeUniverseCore(m.Inner, typesByQualifiedName, visiting);
            case TypeVarType tv:
                return tv.Universe == TypeUniverse.Free ? TypeUniverse.Free : TypeUniverse.Linear;
            case TupleType t:
                return t.Elements.Any(e => ComputeUniverseCore(e, typesByQualifiedName, visiting) != TypeUniverse.Free)
                    ? TypeUniverse.Linear
                    : TypeUniverse.Free;
            case UnionType u:
                return u.Clauses.Any(c => ComputeUniverseCore(c, typesByQualifiedName, visiting) != TypeUniverse.Free)
                    ? TypeUniverse.Linear
                    : TypeUniverse.Free;
            case IntersectionType i:
                return i.Atoms.Any(a => ComputeUniverseCore(a, typesByQualifiedName, visiting) != TypeUniverse.Free)
                    ? TypeUniverse.Linear
                    : TypeUniverse.Free;
            case NominalType nom:
                {
                    if (nom.Kind == NominalKind.Later || nom.IsDeclaredLinear)
                    {
                        return TypeUniverse.Linear;
                    }

                    foreach (var arg in nom.Args)
                    {
                        if (arg.TypeValue is not null && ComputeUniverseCore(arg.TypeValue, typesByQualifiedName, visiting) != TypeUniverse.Free)
                        {
                            return TypeUniverse.Linear;
                        }
                    }

                    if (nom.Kind == NominalKind.Array)
                    {
                        return TypeUniverse.Free;
                    }

                    if (typesByQualifiedName.TryGetValue(nom.QualifiedName, out var sym))
                    {
                        if (sym.IsLinear)
                        {
                            return TypeUniverse.Linear;
                        }

                        if (!visiting.Add(nom.QualifiedName))
                        {
                            return TypeUniverse.Free;
                        }

                        foreach (var f in sym.Fields.Values)
                        {
                            if (ComputeUniverseCore(f.ResolvedType, typesByQualifiedName, visiting) != TypeUniverse.Free)
                            {
                                visiting.Remove(nom.QualifiedName);
                                return TypeUniverse.Linear;
                            }
                        }

                        visiting.Remove(nom.QualifiedName);
                    }

                    return TypeUniverse.Free;
                }

            default:
                return TypeUniverse.Free;
        }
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
                case FuncDecl fn:
                    if (fn.ExternLasmTarget is not null && !IsExternLasmAllowedForNamespace(unit.NamespaceName))
                    {
                        ReportError(
                            "VRD4020",
                            string.Format(
                                CultureInfo.InvariantCulture,
                                "'extern lasm' declaration '{0}' (target '{1}') is forbidden in unprivileged modules; compile with AllowExternLasm = true only for @tcb or stdlib intrinsics.",
                                fn.Name,
                                fn.ExternLasmTarget),
                            fn.Span,
                            unit.SourcePath);
                    }

                    CheckFunction(ns, null, fn, ns.Functions[fn.Name], unit.SourcePath);
                    break;
                case StructDecl s:
                    {
                        var sym = ns.Types[s.Name];
                        foreach (var m in s.Methods)
                        {
                            CheckFunction(ns, sym, m, sym.Methods[m.Name], unit.SourcePath);
                        }

                        foreach (var impl in s.ImplementsBlocks)
                        {
                            foreach (var m in impl.Methods)
                            {
                                CheckFunction(ns, sym, m, sym.Methods[m.Name], unit.SourcePath);
                            }
                        }

                        break;
                    }

                case SingletonDecl sg:
                    {
                        var sym = ns.Types[sg.Name];
                        foreach (var m in sg.Methods)
                        {
                            CheckFunction(ns, sym, m, sym.Methods[m.Name], unit.SourcePath);
                        }

                        foreach (var impl in sg.ImplementsBlocks)
                        {
                            foreach (var m in impl.Methods)
                            {
                                CheckFunction(ns, sym, m, sym.Methods[m.Name], unit.SourcePath);
                            }
                        }

                        break;
                    }

                case ActorDecl act:
                    {
                        var sym = ns.Types[act.Name];
                        foreach (var m in act.Methods)
                        {
                            CheckFunction(ns, sym, m, sym.Methods[m.Name], unit.SourcePath);
                        }

                        break;
                    }
            }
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

        var state = new LinearityState(ns, ownerType, fn, sym, sourcePath);

        // Register parameters
        foreach (var (pName, pType) in sym.ParameterTypes)
        {
            var isLinear = ComputeUniverse(pType) != TypeUniverse.Free;
            var isDataMutable = pType is MutType or BorrowType { IsMutable: true };
            var isBorrow = pType is BorrowType;
            var pSpan = fn.Parameters.FirstOrDefault(p => p.Name == pName)?.Span ?? fn.Span;
            state.Declare(pName, pType, isVar: false, isDataMutable, isLinear, isBorrow, scopeDepth: 0, pSpan);
        }

        // Register self if method (entering `consume func` unpacks/consumes self)
        if (ownerType is not null)
        {
            var selfNom = new NominalType(ownerType.QualifiedName, NominalKind.Struct, ownerType.IsLinear);
            var selfIsMut = fn.Receiver is ReceiverMode.Mutable or ReceiverMode.Consume;
            var selfIsBorrow = fn.Receiver is ReceiverMode.ReadOnly or ReceiverMode.Mutable;
            state.Declare("self", selfNom, isVar: false, selfIsMut, isLinear: false, selfIsBorrow, scopeDepth: 0, fn.Span);
        }

        var exitedNormally = !CheckStmtList(fn.Body, state);
        if (exitedNormally)
        {
            VerifyExitLinearity(state, isAbort: false, fn.Span);
        }

        // Rule: `mut func` on non-interface concrete methods with a non-empty body must mutate `self`.
        if (fn.Receiver == ReceiverMode.Mutable
            && ownerType is not null
            && !sym.IsInterfaceImplementation
            && fn.Body.Count > 0
            && !state.MutatedSelf)
        {
            ReportError(
                "VRD4006",
                string.Format(
                    CultureInfo.InvariantCulture,
                    "'mut func {0}' does not mutate 'self'; declare it as 'func {0}' instead.",
                    fn.Name),
                fn.Span,
                sourcePath);
        }

        // Emit explicit `dup` / `era` lowering metadata for all Free bindings.
        foreach (var v in state.AllDeclaredVariables)
        {
            if (v.IsLinear || v.IsBorrow || string.Equals(v.Name, "self", StringComparison.Ordinal))
            {
                continue;
            }

            if (v.UseCount == 0)
            {
                _loweringOps.Add(new LoweringOp(LoweringOpKind.Era, fn.Name, v.Name, 0, v.Span));
            }
            else if (v.UseCount > 1)
            {
                _loweringOps.Add(new LoweringOp(LoweringOpKind.Dup, fn.Name, v.Name, v.UseCount - 1, v.Span));
            }
        }
    }

    private bool CheckStmtList(IReadOnlyList<Stmt> stmts, LinearityState state)
    {
        var terminated = false;
        foreach (var stmt in stmts)
        {
            if (CheckStmt(stmt, state))
            {
                terminated = true;
            }
        }

        return terminated;
    }

    private bool CheckStmt(Stmt stmt, LinearityState state)
    {
        switch (stmt)
        {
            case LetStmt let:
                {
                    CheckExpr(let.Initializer, state, isBorrowContext: false);
                    var initType = GetExprType(let.Initializer);
                    var isLinear = ComputeUniverse(initType) != TypeUniverse.Free;
                    var isDataMutable = initType is MutType or BorrowType { IsMutable: true };
                    var isBorrow = initType is BorrowType;

                    if (isBorrow)
                    {
                        // Borrowing into a local binding is allowed only if it does not escape,
                        // but returning or storing in outer var is checked on ret/assign.
                    }

                    DeclarePattern(let.Pattern, initType, let.IsVar, isDataMutable, isLinear, isBorrow, state, let.Span);
                    return false;
                }

            case AssignStmt assign:
                {
                    CheckExpr(assign.Value, state, isBorrowContext: false);
                    CheckAssignmentTarget(assign.Target, assign.Value, state, assign.Span);
                    return false;
                }

            case RetStmt ret:
                {
                    if (ret.Value is not null)
                    {
                        CheckExpr(ret.Value, state, isBorrowContext: false);
                        CheckBorrowNonEscape(ret.Value, state, ret.Span);
                    }

                    VerifyExitLinearity(state, isAbort: false, ret.Span);
                    return true;
                }

            case ExprStmt es:
                {
                    CheckExpr(es.Expression, state, isBorrowContext: false);
                    if (ComputeUniverse(GetExprType(es.Expression)) != TypeUniverse.Free)
                    {
                        ReportError(
                            "VRD4011",
                            "Linear expression result must be bound or consumed; cannot be discarded.",
                            es.Span,
                            state.SourcePath);
                    }

                    return es.Expression is PerformExpr;
                }

            case IfStmt ifs:
                return CheckIfStmt(ifs, state);

            case MatchStmt m:
                return CheckMatchStmt(m, state);

            case ForStmt f:
                {
                    CheckExpr(f.Iterable, state, isBorrowContext: false);
                    var outerLinearIndices = state.GetLiveLinearIndices();
                    var loopState = state.Fork();
                    loopState.ScopeDepth++;
                    var loopScopeDepth = loopState.ScopeDepth;

                    var iterType = GetExprType(f.Iterable);
                    VerdandiType elemType = iterType switch
                    {
                        PrimitiveType { Name: "Range" } => PrimitiveType.I32,
                        NominalType { Kind: NominalKind.Array, Args.Count: >= 2 } arr when arr.Args[1].TypeValue is not null => arr.Args[1].TypeValue!,
                        _ => AnyType.Instance,
                    };
                    var elemIsLinear = ComputeUniverse(elemType) != TypeUniverse.Free;
                    loopState.Declare(f.Variable, elemType, isVar: false, isDataMutable: false, isLinear: elemIsLinear, isBorrow: false, loopScopeDepth, f.Span);

                    var loopTerm = CheckStmtList(f.Body, loopState);
                    var consumedOuter = loopState.GetConsumedFrom(outerLinearIndices);
                    if (consumedOuter.Count > 0)
                    {
                        ReportError(
                            "VRD4012",
                            string.Format(
                                CultureInfo.InvariantCulture,
                                "Cannot consume outer linear variable(s) [{0}] inside a 'for' loop body.",
                                state.FormatVariableNames(consumedOuter)),
                            f.Span,
                            state.SourcePath);
                    }

                    if (!loopTerm)
                    {
                        VerifyScopeExitLinearity(loopState, loopScopeDepth);
                    }

                    loopState.ScopeDepth--;
                    state.MergeUseCountsAndMutatedSelf(loopState);
                    return false;
                }

            case WhileStmt w:
                {
                    CheckExpr(w.Condition, state, isBorrowContext: false);
                    var outerLinearIndices = state.GetLiveLinearIndices();
                    var loopState = state.Fork();
                    loopState.ScopeDepth++;
                    var loopScopeDepth = loopState.ScopeDepth;

                    var loopTerm = CheckStmtList(w.Body, loopState);
                    var consumedOuter = loopState.GetConsumedFrom(outerLinearIndices);
                    if (consumedOuter.Count > 0)
                    {
                        ReportError(
                            "VRD4012",
                            string.Format(
                                CultureInfo.InvariantCulture,
                                "Cannot consume outer linear variable(s) [{0}] inside a 'while' loop body.",
                                state.FormatVariableNames(consumedOuter)),
                            w.Span,
                            state.SourcePath);
                    }

                    if (!loopTerm)
                    {
                        VerifyScopeExitLinearity(loopState, loopScopeDepth);
                    }

                    loopState.ScopeDepth--;
                    state.MergeUseCountsAndMutatedSelf(loopState);
                    return false;
                }

            case BorrowStmt b:
                {
                    var path = ExtractBorrowPath(b.Target);
                    CheckBorrowTargetEligibility(b.Target, b.IsMutable, state, b.Span);
                    CheckBorrowConflict(path, b.IsMutable, state, b.Span);
                    CheckExpr(b.Target, state, isBorrowContext: true);

                    if (b.IsMutable && IsSelfPath(path, state))
                    {
                        state.MutatedSelf = true;
                    }

                    var activeBorrow = new ActiveBorrow(path, b.IsMutable);
                    state.ActiveBorrows.Add(activeBorrow);
                    state.ScopeDepth++;
                    var borrowScopeDepth = state.ScopeDepth;
                    var targetType = GetExprType(b.Target);
                    var aliasType = new BorrowType(targetType, b.IsMutable);
                    state.Declare(b.Alias, aliasType, isVar: false, isDataMutable: b.IsMutable, isLinear: false, isBorrow: true, borrowScopeDepth, b.Span);

                    var returned = CheckStmtList(b.Body, state);
                    if (!returned)
                    {
                        VerifyScopeExitLinearity(state, borrowScopeDepth);
                    }

                    state.ScopeDepth--;
                    state.ActiveBorrows.Remove(activeBorrow);
                    return returned;
                }

            case DeferStmt d:
                {
                    state.ActiveDefers.Add(new ActiveDefer(d.IsErrDefer, d.Body, state.ScopeDepth));
                    return false;
                }

            default:
                return false;
        }
    }

    private bool CheckIfStmt(IfStmt ifs, LinearityState state)
    {
        CheckExpr(ifs.Condition, state, isBorrowContext: false);

        var outerLinearIndices = state.GetLiveLinearIndices();
        var branchResults = new List<(bool Terminated, HashSet<int> Consumed)>();

        var thenState = state.Fork();
        thenState.ScopeDepth++;
        var thenScopeDepth = thenState.ScopeDepth;
        var thenTerm = CheckStmtList(ifs.ThenBranch, thenState);
        if (!thenTerm)
        {
            VerifyScopeExitLinearity(thenState, thenScopeDepth);
        }

        thenState.ScopeDepth--;
        state.MergeUseCountsAndMutatedSelf(thenState);
        branchResults.Add((thenTerm, thenState.GetConsumedFrom(outerLinearIndices)));

        foreach (var ei in ifs.ElsifBranches)
        {
            CheckExpr(ei.Condition, state, isBorrowContext: false);
            var eiState = state.Fork();
            eiState.ScopeDepth++;
            var eiScopeDepth = eiState.ScopeDepth;
            var eiTerm = CheckStmtList(ei.Body, eiState);
            if (!eiTerm)
            {
                VerifyScopeExitLinearity(eiState, eiScopeDepth);
            }

            eiState.ScopeDepth--;
            state.MergeUseCountsAndMutatedSelf(eiState);
            branchResults.Add((eiTerm, eiState.GetConsumedFrom(outerLinearIndices)));
        }

        if (ifs.ElseBranch is not null)
        {
            var elseState = state.Fork();
            elseState.ScopeDepth++;
            var elseScopeDepth = elseState.ScopeDepth;
            var elseTerm = CheckStmtList(ifs.ElseBranch, elseState);
            if (!elseTerm)
            {
                VerifyScopeExitLinearity(elseState, elseScopeDepth);
            }

            elseState.ScopeDepth--;
            state.MergeUseCountsAndMutatedSelf(elseState);
            branchResults.Add((elseTerm, elseState.GetConsumedFrom(outerLinearIndices)));
        }
        else
        {
            // Implicit empty else branch consumes nothing and does not terminate.
            branchResults.Add((false, []));
        }

        // All non-terminating branches must consume the exact same set of outer linear variables.
        var nonTerminating = branchResults.Where(static b => !b.Terminated).ToList();
        if (nonTerminating.Count > 0)
        {
            var baseline = nonTerminating[0].Consumed;
            for (var i = 1; i < nonTerminating.Count; i++)
            {
                if (!baseline.SetEquals(nonTerminating[i].Consumed))
                {
                    var diff = new HashSet<int>(baseline);
                    diff.SymmetricExceptWith(nonTerminating[i].Consumed);
                    ReportError(
                        "VRD4012",
                        string.Format(
                            CultureInfo.InvariantCulture,
                            "Inconsistent consumption of linear variable(s) [{0}] across 'if'/'else' branches.",
                            state.FormatVariableNames(diff)),
                        ifs.Span,
                        state.SourcePath);
                    break;
                }
            }

            foreach (var index in baseline)
            {
                state.MarkConsumed(index);
            }

            return false;
        }

        return true;
    }

    private bool CheckMatchStmt(MatchStmt match, LinearityState state)
    {
        CheckExpr(match.Scrutinee, state, isBorrowContext: false);
        var scrutType = GetExprType(match.Scrutinee);
        var outerLinearIndices = state.GetLiveLinearIndices();
        var branchResults = new List<(bool Terminated, HashSet<int> Consumed)>();

        foreach (var c in match.Cases)
        {
            var caseState = state.Fork();
            caseState.ScopeDepth++;
            var caseScopeDepth = caseState.ScopeDepth;
            DeclareMatchPattern(c.Pattern, scrutType, caseState);

            var term = CheckStmtList(c.Body, caseState);
            if (!term)
            {
                VerifyScopeExitLinearity(caseState, caseScopeDepth);
            }

            caseState.ScopeDepth--;
            state.MergeUseCountsAndMutatedSelf(caseState);
            branchResults.Add((term, caseState.GetConsumedFrom(outerLinearIndices)));
        }

        var nonTerminating = branchResults.Where(static b => !b.Terminated).ToList();
        if (nonTerminating.Count > 0)
        {
            var baseline = nonTerminating[0].Consumed;
            for (var i = 1; i < nonTerminating.Count; i++)
            {
                if (!baseline.SetEquals(nonTerminating[i].Consumed))
                {
                    var diff = new HashSet<int>(baseline);
                    diff.SymmetricExceptWith(nonTerminating[i].Consumed);
                    ReportError(
                        "VRD4012",
                        string.Format(
                            CultureInfo.InvariantCulture,
                            "Inconsistent consumption of linear variable(s) [{0}] across 'match' cases.",
                            state.FormatVariableNames(diff)),
                        match.Span,
                        state.SourcePath);
                    break;
                }
            }

            foreach (var index in baseline)
            {
                state.MarkConsumed(index);
            }

            return false;
        }

        return match.Cases.Count > 0;
    }

    private void CheckAssignmentTarget(Expr target, Expr value, LinearityState state, TextSpan span)
    {
        var targetPath = ExtractBorrowPath(target);
        CheckActiveBorrowForMutationOrMove(targetPath, state, span, isMove: false);

        if (target is IdentExpr id)
        {
            // Owner field assignment inside a method: `f = 123`
            if (state.OwnerType is not null && state.OwnerType.Fields.TryGetValue(id.Name, out var ownerField))
            {
                if (state.FuncDecl.Receiver == ReceiverMode.ReadOnly)
                {
                    ReportError(
                        "VRD4004",
                        string.Format(CultureInfo.InvariantCulture, "Cannot mutate field '{0}' in read-only 'func {1}'; use 'mut func'.", id.Name, state.FuncDecl.Name),
                        span,
                        state.SourcePath);
                }
                else if (ownerField.IsImmutable)
                {
                    ReportError(
                        "VRD4003",
                        string.Format(CultureInfo.InvariantCulture, "Cannot mutate 'let' field '{0}'.", id.Name),
                        span,
                        state.SourcePath);
                }
                else
                {
                    state.MutatedSelf = true;
                }

                return;
            }

            if (state.TryLookup(id.Name, out var varInfo) && varInfo is not null)
            {
                if (!varInfo.IsVar)
                {
                    ReportError(
                        "VRD4001",
                        string.Format(CultureInfo.InvariantCulture, "Cannot reassign immutable 'let' binding '{0}'; declare it with 'var'.", id.Name),
                        span,
                        state.SourcePath);
                }
                else if (varInfo.IsLinear)
                {
                    if (!varInfo.IsConsumed)
                    {
                        ReportError(
                            "VRD4011",
                            string.Format(CultureInfo.InvariantCulture, "Cannot overwrite unconsumed linear variable '{0}'.", id.Name),
                            span,
                            state.SourcePath);
                    }

                    varInfo.IsConsumed = false;
                }

                // Prevent borrow escape into outer-scope var
                if (IsBorrowValue(value, state) && varInfo.ScopeDepth < state.ScopeDepth)
                {
                    ReportError(
                        "VRD4008",
                        string.Format(CultureInfo.InvariantCulture, "Lexical borrow cannot escape into outer variable '{0}'.", id.Name),
                        span,
                        state.SourcePath);
                }
            }

            return;
        }

        if (target is MemberAccessExpr or IndexExpr)
        {
            CheckTargetIndexExpressions(target, state);

            var root = ExtractRootIdent(target);
            if (root is not null)
            {
                if (string.Equals(root, "self", StringComparison.Ordinal)
                    || (state.OwnerType is not null && !state.TryLookup(root, out _) && state.OwnerType.Fields.ContainsKey(root)))
                {
                    if (state.FuncDecl.Receiver == ReceiverMode.ReadOnly)
                    {
                        ReportError(
                            "VRD4004",
                            string.Format(CultureInfo.InvariantCulture, "Cannot mutate 'self' inside read-only 'func {0}'; use 'mut func'.", state.FuncDecl.Name),
                            span,
                            state.SourcePath);
                    }
                    else
                    {
                        CheckImmutableFieldsInChain(target, state, span);
                        state.MutatedSelf = true;
                    }

                    if (target is IndexExpr)
                    {
                        var selfElemType = UnwrapMutAndBorrow(GetExprType(target));
                        if (ComputeUniverse(selfElemType) != TypeUniverse.Free)
                        {
                            ReportError(
                                "VRD4022",
                                "Cannot overwrite linear array element by index without consuming the previous element.",
                                span,
                                state.SourcePath);
                        }
                    }

                    if (IsBorrowValue(value, state))
                    {
                        ReportError("VRD4008", "Lexical borrow cannot be stored in a struct field or array element.", span, state.SourcePath);
                    }

                    return;
                }

                if (state.TryLookup(root, out var varInfo) && varInfo is not null)
                {
                    var isArrayTarget = target is IndexExpr;
                    var canMutate = varInfo.IsDataMutable || (isArrayTarget && varInfo.IsVar);
                    if (!canMutate)
                    {
                        var desc = target is MemberAccessExpr maDesc ? $"field '{maDesc.Member}'" : "element";
                        ReportError(
                            "VRD4002",
                            string.Format(CultureInfo.InvariantCulture, "Cannot mutate {0} on immutable value '{1}'; type must be 'mut' or 'borrow!'.", desc, root),
                            span,
                            state.SourcePath);
                    }

                    CheckImmutableFieldsInChain(target, state, span);
                }
            }

            if (target is IndexExpr)
            {
                var elemType = UnwrapMutAndBorrow(GetExprType(target));
                if (ComputeUniverse(elemType) != TypeUniverse.Free)
                {
                    ReportError(
                        "VRD4022",
                        "Cannot overwrite linear array element by index without consuming the previous element.",
                        span,
                        state.SourcePath);
                }
            }

            if (IsBorrowValue(value, state))
            {
                ReportError("VRD4008", "Lexical borrow cannot be stored in a struct field or array element.", span, state.SourcePath);
            }
        }
    }

    private void CheckTargetIndexExpressions(Expr target, LinearityState state)
    {
        switch (target)
        {
            case IndexExpr idx:
                CheckTargetIndexExpressions(idx.Target, state);
                CheckExpr(idx.Index, state, isBorrowContext: false);
                break;
            case MemberAccessExpr ma:
                CheckTargetIndexExpressions(ma.Target, state);
                break;
        }
    }

    private void CheckImmutableFieldsInChain(Expr target, LinearityState state, TextSpan span)
    {
        switch (target)
        {
            case MemberAccessExpr ma:
                CheckImmutableFieldsInChain(ma.Target, state, span);
                if (ma.Target is IdentExpr { Name: "self" })
                {
                    if (state.OwnerType is not null && state.OwnerType.Fields.TryGetValue(ma.Member, out var sf) && sf.IsImmutable)
                    {
                        ReportError("VRD4003", string.Format(CultureInfo.InvariantCulture, "Cannot mutate 'let' field '{0}'.", ma.Member), span, state.SourcePath);
                    }
                }
                else
                {
                    var ownerType = UnwrapMutAndBorrow(GetExprType(ma.Target));
                    if (ownerType is NominalType nom
                        && _typeByQualifiedName.TryGetValue(nom.QualifiedName, out var sym)
                        && sym.Fields.TryGetValue(ma.Member, out var fieldSym)
                        && fieldSym.IsImmutable)
                    {
                        ReportError(
                            "VRD4003",
                            string.Format(CultureInfo.InvariantCulture, "Cannot mutate 'let' field '{0}' of '{1}'.", ma.Member, sym.Name),
                            span,
                            state.SourcePath);
                    }
                }

                break;

            case IndexExpr idx:
                CheckImmutableFieldsInChain(idx.Target, state, span);
                break;

            case IdentExpr id when state.OwnerType is not null
                && !state.TryLookup(id.Name, out _)
                && state.OwnerType.Fields.TryGetValue(id.Name, out var ownerField)
                && ownerField.IsImmutable:
                ReportError("VRD4003", string.Format(CultureInfo.InvariantCulture, "Cannot mutate 'let' field '{0}'.", id.Name), span, state.SourcePath);
                break;
        }
    }

    private void CheckExpr(Expr expr, LinearityState state, bool isBorrowContext)
    {
        switch (expr)
        {
            case IdentExpr id:
                {
                    if (state.TryLookup(id.Name, out var info) && info is not null)
                    {
                        info.UseCount++;
                        if (info.IsLinear)
                        {
                            if (info.IsConsumed)
                            {
                                ReportError(
                                    "VRD4010",
                                    string.Format(CultureInfo.InvariantCulture, "Use of already-consumed linear value '{0}'.", id.Name),
                                    id.Span,
                                    state.SourcePath);
                            }
                            else if (!isBorrowContext)
                            {
                                CheckActiveBorrowForMutationOrMove([id.Name], state, id.Span, isMove: true);
                                info.IsConsumed = true;
                            }
                        }
                    }

                    break;
                }

            case UnaryExpr u:
                CheckExpr(u.Operand, state, isBorrowContext);
                break;

            case BinaryExpr b:
                CheckExpr(b.Left, state, isBorrowContext: false);
                CheckExpr(b.Right, state, isBorrowContext: false);
                break;

            case RangeExpr r:
                CheckExpr(r.Start, state, isBorrowContext: false);
                CheckExpr(r.End, state, isBorrowContext: false);
                break;

            case TupleExpr tup:
                foreach (var e in tup.Elements)
                {
                    CheckExpr(e, state, isBorrowContext: false);
                }

                break;

            case TupleIndexExpr ti:
                CheckExpr(ti.Target, state, isBorrowContext);
                break;

            case ArrayLiteralExpr arr:
                foreach (var e in arr.Elements)
                {
                    CheckExpr(e, state, isBorrowContext: false);
                    if (IsBorrowValue(e, state))
                    {
                        ReportError("VRD4008", "Lexical borrow cannot escape into an array literal.", e.Span, state.SourcePath);
                    }
                }

                break;

            case ArrayRepeatExpr rep:
                {
                    CheckExpr(rep.Value, state, isBorrowContext: false);
                    CheckExpr(rep.Count, state, isBorrowContext: false);
                    if (IsBorrowValue(rep.Value, state))
                    {
                        ReportError("VRD4008", "Lexical borrow cannot escape into an array repeat literal.", rep.Value.Span, state.SourcePath);
                    }

                    var repeatElemType = UnwrapMutAndBorrow(GetExprType(rep.Value));
                    if (ComputeUniverse(repeatElemType) != TypeUniverse.Free)
                    {
                        ReportError(
                            "VRD4021",
                            string.Format(CultureInfo.InvariantCulture, "Cannot repeat linear value of type '{0}' in array repeat literal; linear values cannot be duplicated.", repeatElemType.CanonicalKey),
                            rep.Span,
                            state.SourcePath);
                    }

                    break;
                }

            case IndexExpr idx:
                {
                    CheckExpr(idx.Target, state, isBorrowContext: true);
                    CheckExpr(idx.Index, state, isBorrowContext: false);
                    var indexedElemType = UnwrapMutAndBorrow(GetExprType(idx));
                    if (!isBorrowContext && ComputeUniverse(indexedElemType) != TypeUniverse.Free)
                    {
                        ReportError(
                            "VRD4022",
                            string.Format(CultureInfo.InvariantCulture, "Cannot copy owned linear element of type '{0}' out of indexed array.", indexedElemType.CanonicalKey),
                            idx.Span,
                            state.SourcePath);
                    }

                    break;
                }

            case MemberAccessExpr ma:
                CheckExpr(ma.Target, state, isBorrowContext: true);
                break;

            case BorrowExpr be:
                {
                    var path = ExtractBorrowPath(be.Target);
                    CheckBorrowTargetEligibility(be.Target, be.IsMutable, state, be.Span);
                    CheckBorrowConflict(path, be.IsMutable, state, be.Span);
                    if (be.IsMutable && IsSelfPath(path, state))
                    {
                        state.MutatedSelf = true;
                    }

                    CheckExpr(be.Target, state, isBorrowContext: true);
                    break;
                }

            case StructConstructExpr sc:
                foreach (var f in sc.Fields)
                {
                    CheckExpr(f.Value, state, isBorrowContext: false);
                    if (IsBorrowValue(f.Value, state))
                    {
                        ReportError("VRD4008", "Lexical borrow cannot escape into a constructed struct field.", f.Span, state.SourcePath);
                    }
                }

                break;

            case CallExpr call:
                CheckCallExpr(call, state);
                break;

            case PerformExpr pf:
                foreach (var arg in pf.Arguments)
                {
                    CheckExpr(arg.Value, state, isBorrowContext: false);
                }

                // Abort point: if not locally handled, verify defer/errdefer consumes all live linear values.
                if (!state.HandledEffects.Contains(pf.EffectName))
                {
                    VerifyExitLinearity(state, isAbort: true, pf.Span);
                }

                break;

            case HandleExpr h:
                {
                    var prevHandled = new HashSet<string>(state.HandledEffects, StringComparer.Ordinal);
                    foreach (var c in h.Clauses)
                    {
                        state.HandledEffects.Add(c.EffectName);
                    }

                    CheckStmtList(h.Body, state);
                    state.HandledEffects.Clear();
                    foreach (var e in prevHandled)
                    {
                        state.HandledEffects.Add(e);
                    }

                    foreach (var c in h.Clauses)
                    {
                        var clauseState = state.Fork();
                        clauseState.ScopeDepth++;
                        var clauseScopeDepth = clauseState.ScopeDepth;
                        foreach (var p in c.ParamNames)
                        {
                            clauseState.Declare(p, AnyType.Instance, isVar: false, isDataMutable: false, isLinear: false, isBorrow: false, clauseScopeDepth, c.Span);
                        }

                        var clauseTerm = CheckStmtList(c.Body, clauseState);
                        if (!clauseTerm)
                        {
                            VerifyScopeExitLinearity(clauseState, clauseScopeDepth);
                        }

                        clauseState.ScopeDepth--;
                    }

                    break;
                }
        }
    }

    private void CheckCallExpr(CallExpr call, LinearityState state)
    {
        // Track call-site temporary borrows to detect aliasing within the same call (e.g., `Foo(a = borrow! x, b = borrow! x)`).
        var callBorrows = new List<ActiveBorrow>();
        foreach (var arg in call.Arguments)
        {
            if (arg.Value is BorrowExpr be)
            {
                var path = ExtractBorrowPath(be.Target);
                CheckBorrowTargetEligibility(be.Target, be.IsMutable, state, be.Span);
                CheckBorrowConflict(path, be.IsMutable, state, be.Span);
                if (be.IsMutable && IsSelfPath(path, state))
                {
                    state.MutatedSelf = true;
                }

                var ab = new ActiveBorrow(path, be.IsMutable);
                state.ActiveBorrows.Add(ab);
                callBorrows.Add(ab);
                CheckExpr(be.Target, state, isBorrowContext: true);
            }
            else
            {
                CheckExpr(arg.Value, state, isBorrowContext: false);
            }
        }

        FuncSymbol? callee = null;
        if (call.Callee is IdentExpr id)
        {
            state.Namespace.Functions.TryGetValue(id.Name, out callee);
        }
        else if (call.Callee is MemberAccessExpr ma)
        {
            if (ma.Target is IdentExpr qual && state.Namespace.Imports.TryGetValue(qual.Name, out var importedNs))
            {
                importedNs.Functions.TryGetValue(ma.Member, out callee);
            }
            else
            {
                var recvType = GetExprType(ma.Target);
                var baseType = UnwrapMutAndBorrow(recvType);
                if (baseType is NominalType nom && _typeByQualifiedName.TryGetValue(nom.QualifiedName, out var ownerSym))
                {
                    ownerSym.Methods.TryGetValue(ma.Member, out callee);
                }

                if (callee is not null)
                {
                    CheckMethodReceiverCall(ma.Target, callee, state, call.Span);
                }
                else
                {
                    CheckExpr(ma.Target, state, isBorrowContext: true);
                }
            }
        }

        foreach (var ab in callBorrows)
        {
            state.ActiveBorrows.Remove(ab);
        }

        if (callee is not null
            && callee.Declaration.ExternLasmTarget is not null
            && !IsExternLasmAllowedForNamespace(state.Namespace.Name))
        {
            ReportError(
                "VRD4020",
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Direct call to restricted 'extern lasm' function '{0}' is only permitted in privileged modules compiled with AllowExternLasm = true.",
                    callee.Name),
                call.Span,
                state.SourcePath);
        }

        // If callee has any unhandled effect, this call is a potential abort point!
        if (callee is not null && callee.Effects.Count > 0)
        {
            var canAbort = callee.Effects.Any(e => !state.HandledEffects.Contains(ExtractEffectBaseName(e)));
            if (canAbort)
            {
                VerifyExitLinearity(state, isAbort: true, call.Span);
            }
        }
    }

    private void CheckMethodReceiverCall(Expr receiver, FuncSymbol method, LinearityState state, TextSpan callSpan)
    {
        var root = ExtractRootIdent(receiver);
        var recvType = GetExprType(receiver);
        var isRecvBorrow = recvType is BorrowType;
        var isRecvMut = recvType is MutType or BorrowType { IsMutable: true };

        if (root is not null && state.TryLookup(root, out var varInfo) && varInfo is not null)
        {
            isRecvMut = isRecvMut || varInfo.IsDataMutable;
            isRecvBorrow = isRecvBorrow || varInfo.IsBorrow;
        }

        switch (method.Receiver)
        {
            case ReceiverMode.ReadOnly:
                CheckExpr(receiver, state, isBorrowContext: true);
                break;

            case ReceiverMode.Mutable:
                CheckActiveBorrowForMutationOrMove(ExtractBorrowPath(receiver), state, callSpan, isMove: false);
                if (string.Equals(root, "self", StringComparison.Ordinal))
                {
                    if (state.FuncDecl.Receiver == ReceiverMode.ReadOnly)
                    {
                        ReportError(
                            "VRD4004",
                            string.Format(CultureInfo.InvariantCulture, "Cannot call 'mut func {0}' on 'self' inside read-only 'func {1}'.", method.Name, state.FuncDecl.Name),
                            callSpan,
                            state.SourcePath);
                    }
                    else
                    {
                        state.MutatedSelf = true;
                    }
                }
                else if (!isRecvMut)
                {
                    ReportError(
                        "VRD4005",
                        string.Format(CultureInfo.InvariantCulture, "Cannot call 'mut func {0}' on immutable receiver '{1}'; receiver must be 'mut' or 'borrow!'.", method.Name, root ?? "<expr>"),
                        callSpan,
                        state.SourcePath);
                }

                CheckExpr(receiver, state, isBorrowContext: true);
                break;

            case ReceiverMode.Consume:
                if (isRecvBorrow)
                {
                    ReportError(
                        "VRD4007",
                        string.Format(CultureInfo.InvariantCulture, "Cannot call 'consume func {0}' on borrowed receiver '{1}'.", method.Name, root ?? "<expr>"),
                        callSpan,
                        state.SourcePath);
                }

                CheckExpr(receiver, state, isBorrowContext: false);
                break;
        }
    }

    private void VerifyExitLinearity(LinearityState state, bool isAbort, TextSpan exitSpan)
    {
        var sim = state.Fork();

        // Run active defers in LIFO order:
        // - normal exit: run `defer` (!IsErrDefer)
        // - abort exit: run both `defer` and `errdefer`
        for (var i = sim.ActiveDefers.Count - 1; i >= 0; i--)
        {
            var defer = sim.ActiveDefers[i];
            if (!isAbort && defer.IsErrDefer)
            {
                continue;
            }

            CheckStmtList(defer.Body, sim);
        }

        foreach (var v in sim.AllDeclaredVariables)
        {
            if (v.IsLinear && !v.IsConsumed)
            {
                if (isAbort)
                {
                    ReportError(
                        "VRD4013",
                        string.Format(
                            CultureInfo.InvariantCulture,
                            "Linear variable '{0}' is not consumed on abort exit path; add 'defer' or 'errdefer' cleanup.",
                            v.Name),
                        exitSpan,
                        state.SourcePath);
                }
                else
                {
                    ReportError(
                        "VRD4011",
                        string.Format(
                            CultureInfo.InvariantCulture,
                            "Linear variable '{0}' must be consumed exactly once before scope exit.",
                            v.Name),
                        v.Span,
                        state.SourcePath);
                }
            }
        }
    }

    private void CheckBorrowTargetEligibility(Expr target, bool isMutable, LinearityState state, TextSpan span)
    {
        if (!isMutable)
        {
            return;
        }

        var root = ExtractRootIdent(target);
        if (root is null)
        {
            return;
        }

        if (string.Equals(root, "self", StringComparison.Ordinal))
        {
            if (state.FuncDecl.Receiver == ReceiverMode.ReadOnly)
            {
                ReportError("VRD4004", "Cannot take 'borrow! self' inside a read-only 'func'.", span, state.SourcePath);
            }

            return;
        }

        if (state.TryLookup(root, out var varInfo) && varInfo is not null && !varInfo.IsDataMutable)
        {
            ReportError(
                "VRD4002",
                string.Format(CultureInfo.InvariantCulture, "Cannot take 'borrow!' of immutable value '{0}'; value must be 'mut'.", root),
                span,
                state.SourcePath);
        }
    }

    private void CheckBorrowConflict(List<string> path, bool isMutable, LinearityState state, TextSpan span)
    {
        if (path.Count == 0)
        {
            return;
        }

        foreach (var active in state.ActiveBorrows)
        {
            if (!PathsOverlap(path, active.Path))
            {
                continue;
            }

            if (isMutable || active.IsMutable)
            {
                ReportError(
                    "VRD4009",
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "Conflicting borrow of '{0}'; overlaps active {1} borrow of '{2}'.",
                        string.Join('.', path),
                        active.IsMutable ? "'borrow!'" : "'borrow'",
                        string.Join('.', active.Path)),
                    span,
                    state.SourcePath);
                return;
            }
        }
    }

    private void CheckBorrowNonEscape(Expr expr, LinearityState state, TextSpan span)
    {
        if (IsBorrowValue(expr, state))
        {
            ReportError("VRD4008", "Lexical borrow value cannot escape its scope via 'ret'.", span, state.SourcePath);
        }
    }

    private bool IsBorrowValue(Expr expr, LinearityState state)
    {
        if (expr is BorrowExpr)
        {
            return true;
        }

        if (expr is IdentExpr id && state.TryLookup(id.Name, out var info) && info is not null && info.IsBorrow)
        {
            return true;
        }

        return GetExprType(expr) is BorrowType;
    }

    private void DeclarePattern(
        Pattern pattern,
        VerdandiType type,
        bool isVar,
        bool isDataMutable,
        bool isLinear,
        bool isBorrow,
        LinearityState state,
        TextSpan span)
    {
        switch (pattern)
        {
            case IdentPattern ip:
                state.Declare(ip.Name, type, isVar, isDataMutable, isLinear, isBorrow, state.ScopeDepth, ip.Span);
                break;
            case WildcardPattern wp:
                if (isLinear)
                {
                    ReportError(
                        "VRD4011",
                        "Cannot discard linear value with wildcard pattern '_'.",
                        wp.Span,
                        state.SourcePath);
                }

                break;
            case TuplePattern tp when type is TupleType tt && tt.Elements.Count == tp.Elements.Count:
                for (var i = 0; i < tp.Elements.Count; i++)
                {
                    var elemType = tt.Elements[i];
                    DeclarePattern(
                        tp.Elements[i],
                        elemType,
                        isVar,
                        elemType is MutType or BorrowType { IsMutable: true },
                        ComputeUniverse(elemType) != TypeUniverse.Free,
                        elemType is BorrowType,
                        state,
                        span);
                }

                break;
        }
    }

    private void DeclareMatchPattern(Pattern pattern, VerdandiType fallbackType, LinearityState state)
    {
        var patType = _typed.PatternTypes.TryGetValue(pattern, out var resolved) ? resolved : fallbackType;
        var isLinear = ComputeUniverse(patType) != TypeUniverse.Free;
        var isDataMutable = patType is MutType or BorrowType { IsMutable: true };
        var isBorrow = patType is BorrowType;

        switch (pattern)
        {
            case TypedPattern tp:
                state.Declare(tp.Name, patType, isVar: false, isDataMutable, isLinear, isBorrow, state.ScopeDepth, tp.Span);
                break;
            case IdentPattern ip:
                state.Declare(ip.Name, patType, isVar: false, isDataMutable, isLinear, isBorrow, state.ScopeDepth, ip.Span);
                break;
            case WildcardPattern wp:
                if (isLinear)
                {
                    ReportError(
                        "VRD4011",
                        "Cannot discard linear value with wildcard pattern '_'.",
                        wp.Span,
                        state.SourcePath);
                }

                break;
            case TypeOnlyPattern top:
                if (isLinear)
                {
                    ReportError(
                        "VRD4011",
                        "Cannot discard linear value with type-only match pattern.",
                        top.Span,
                        state.SourcePath);
                }

                break;
            case TuplePattern tup:
                for (var i = 0; i < tup.Elements.Count; i++)
                {
                    var elemFallback = patType is TupleType tt && i < tt.Elements.Count ? tt.Elements[i] : AnyType.Instance;
                    DeclareMatchPattern(tup.Elements[i], elemFallback, state);
                }

                break;
        }
    }

    private void VerifyScopeExitLinearity(LinearityState scopeState, int minScopeDepth)
    {
        for (var i = scopeState.ActiveDefers.Count - 1; i >= 0; i--)
        {
            var defer = scopeState.ActiveDefers[i];
            if (defer.ScopeDepth < minScopeDepth)
            {
                continue;
            }

            scopeState.ActiveDefers.RemoveAt(i);
            if (!defer.IsErrDefer)
            {
                CheckStmtList(defer.Body, scopeState);
            }
        }

        foreach (var v in scopeState.AllDeclaredVariables)
        {
            if (v.ScopeDepth >= minScopeDepth && v.IsLinear && !v.IsConsumed)
            {
                ReportError(
                    "VRD4011",
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "Linear variable '{0}' must be consumed exactly once before scope exit.",
                        v.Name),
                    v.Span,
                    scopeState.SourcePath);
            }
        }
    }

    private void CheckActiveBorrowForMutationOrMove(List<string> path, LinearityState state, TextSpan span, bool isMove)
    {
        if (path.Count == 0)
        {
            return;
        }

        foreach (var active in state.ActiveBorrows)
        {
            if (PathsOverlap(path, active.Path))
            {
                ReportError(
                    "VRD4009",
                    string.Format(
                        CultureInfo.InvariantCulture,
                        isMove
                            ? "Cannot move '{0}' while it is actively borrowed as '{1}'."
                            : "Cannot mutate '{0}' while it is actively borrowed as '{1}'.",
                        string.Join('.', path),
                        string.Join('.', active.Path)),
                    span,
                    state.SourcePath);
                return;
            }
        }
    }

    private VerdandiType GetExprType(Expr expr) =>
        _typed.ExpressionTypes.TryGetValue(expr, out var t) ? t : AnyType.Instance;

    private static List<string> ExtractBorrowPath(Expr expr)
    {
        var parts = new List<string>();
        var current = expr;
        while (true)
        {
            switch (current)
            {
                case IdentExpr id:
                    parts.Add(id.Name);
                    parts.Reverse();
                    return parts;
                case MemberAccessExpr ma:
                    parts.Add(ma.Member);
                    current = ma.Target;
                    break;
                case TupleIndexExpr ti:
                    parts.Add(ti.Index.ToString(CultureInfo.InvariantCulture));
                    current = ti.Target;
                    break;
                case IndexExpr idx:
                    parts.Add("[]");
                    current = idx.Target;
                    break;
                default:
                    parts.Reverse();
                    return parts;
            }
        }
    }

    private static string? ExtractRootIdent(Expr expr) =>
        expr switch
        {
            IdentExpr id => id.Name,
            MemberAccessExpr ma => ExtractRootIdent(ma.Target),
            TupleIndexExpr ti => ExtractRootIdent(ti.Target),
            IndexExpr idx => ExtractRootIdent(idx.Target),
            _ => null,
        };

    private static bool IsSelfPath(List<string> path, LinearityState state)
    {
        if (path.Count == 0)
        {
            return false;
        }

        if (string.Equals(path[0], "self", StringComparison.Ordinal))
        {
            return true;
        }

        return state.OwnerType is not null && state.OwnerType.Fields.ContainsKey(path[0]);
    }

    private static bool PathsOverlap(List<string> a, IReadOnlyList<string> b)
    {
        var min = Math.Min(a.Count, b.Count);
        for (var i = 0; i < min; i++)
        {
            if (!string.Equals(a[i], b[i], StringComparison.Ordinal))
            {
                return false;
            }
        }

        return min > 0;
    }

    private static VerdandiType UnwrapMutAndBorrow(VerdandiType t) =>
        t switch
        {
            BorrowType b => UnwrapMutAndBorrow(b.Inner),
            MutType m => UnwrapMutAndBorrow(m.Inner),
            _ => t,
        };

    private static string ExtractEffectBaseName(VerdandiType t)
    {
        if (t is NominalType nom)
        {
            var dot = nom.QualifiedName.AsSpan().LastIndexOf('.');
            return dot >= 0 ? nom.QualifiedName[(dot + 1)..] : nom.QualifiedName;
        }

        return t.CanonicalKey;
    }

    private void ReportError(string code, string message, TextSpan span, string? sourcePath)
    {
        _diagnostics.Add(new Diagnostic(code, DiagnosticSeverity.Error, message, span, sourcePath));
    }

    private sealed record ActiveBorrow(IReadOnlyList<string> Path, bool IsMutable);

    private sealed record ActiveDefer(bool IsErrDefer, IReadOnlyList<Stmt> Body, int ScopeDepth);

    private sealed class VarInfo
    {
        public VarInfo(
            string name,
            VerdandiType type,
            bool isVar,
            bool isDataMutable,
            bool isLinear,
            bool isBorrow,
            int scopeDepth,
            TextSpan span)
        {
            Name = name;
            Type = type;
            IsVar = isVar;
            IsDataMutable = isDataMutable;
            IsLinear = isLinear;
            IsBorrow = isBorrow;
            ScopeDepth = scopeDepth;
            Span = span;
        }

        public string Name { get; }

        public VerdandiType Type { get; }

        public bool IsVar { get; }

        public bool IsDataMutable { get; }

        public bool IsLinear { get; }

        public bool IsBorrow { get; }

        public int ScopeDepth { get; }

        public TextSpan Span { get; }

        public bool IsConsumed { get; set; }

        public int UseCount { get; set; }

        public VarInfo Clone() =>
            new(Name, Type, IsVar, IsDataMutable, IsLinear, IsBorrow, ScopeDepth, Span)
            {
                IsConsumed = IsConsumed,
                UseCount = UseCount,
            };
    }

    private sealed class LinearityState
    {
        private readonly Dictionary<string, VarInfo> _vars = new(StringComparer.Ordinal);
        private readonly List<VarInfo> _allDeclared = [];

        public LinearityState(
            NamespaceSymbol ns,
            TypeSymbol? ownerType,
            FuncDecl funcDecl,
            FuncSymbol funcSymbol,
            string? sourcePath)
        {
            Namespace = ns;
            OwnerType = ownerType;
            FuncDecl = funcDecl;
            FuncSymbol = funcSymbol;
            SourcePath = sourcePath;
        }

        public NamespaceSymbol Namespace { get; }

        public TypeSymbol? OwnerType { get; }

        public FuncDecl FuncDecl { get; }

        public FuncSymbol FuncSymbol { get; }

        public string? SourcePath { get; }

        public int ScopeDepth { get; set; }

        public bool MutatedSelf { get; set; }

        public List<ActiveBorrow> ActiveBorrows { get; } = [];

        public List<ActiveDefer> ActiveDefers { get; } = [];

        public HashSet<string> HandledEffects { get; } = new(StringComparer.Ordinal);

        public IReadOnlyList<VarInfo> AllDeclaredVariables => _allDeclared;

        public void Declare(
            string name,
            VerdandiType type,
            bool isVar,
            bool isDataMutable,
            bool isLinear,
            bool isBorrow,
            int scopeDepth,
            TextSpan span)
        {
            var info = new VarInfo(name, type, isVar, isDataMutable, isLinear, isBorrow, scopeDepth, span);
            _vars[name] = info;
            _allDeclared.Add(info);
        }

        public bool TryLookup(string name, out VarInfo? info) => _vars.TryGetValue(name, out info);

        public HashSet<int> GetLiveLinearIndices()
        {
            var set = new HashSet<int>();
            for (var i = 0; i < _allDeclared.Count; i++)
            {
                var v = _allDeclared[i];
                if (v.IsLinear && !v.IsConsumed)
                {
                    set.Add(i);
                }
            }

            return set;
        }

        public HashSet<int> GetConsumedFrom(HashSet<int> candidateIndices)
        {
            var consumed = new HashSet<int>();
            foreach (var idx in candidateIndices)
            {
                if (idx < _allDeclared.Count && _allDeclared[idx].IsConsumed)
                {
                    consumed.Add(idx);
                }
            }

            return consumed;
        }

        public void MarkConsumed(int index)
        {
            if (index >= 0 && index < _allDeclared.Count)
            {
                _allDeclared[index].IsConsumed = true;
            }
        }

        public string FormatVariableNames(IEnumerable<int> indices)
        {
            var names = new List<string>();
            foreach (var idx in indices)
            {
                if (idx >= 0 && idx < _allDeclared.Count)
                {
                    names.Add(_allDeclared[idx].Name);
                }
            }

            names.Sort(StringComparer.Ordinal);
            return string.Join(", ", names);
        }

        public void MergeUseCountsAndMutatedSelf(LinearityState branch)
        {
            MutatedSelf |= branch.MutatedSelf;
            var count = Math.Min(_allDeclared.Count, branch._allDeclared.Count);
            for (var i = 0; i < count; i++)
            {
                if (branch._allDeclared[i].UseCount > _allDeclared[i].UseCount)
                {
                    _allDeclared[i].UseCount = branch._allDeclared[i].UseCount;
                }
            }
        }

        public LinearityState Fork()
        {
            var copy = new LinearityState(Namespace, OwnerType, FuncDecl, FuncSymbol, SourcePath)
            {
                ScopeDepth = ScopeDepth,
                MutatedSelf = MutatedSelf,
            };

            foreach (var v in _allDeclared)
            {
                var cloned = v.Clone();
                copy._allDeclared.Add(cloned);
                if (_vars.TryGetValue(v.Name, out var current) && ReferenceEquals(current, v))
                {
                    copy._vars[v.Name] = cloned;
                }
            }

            copy.ActiveBorrows.AddRange(ActiveBorrows);
            copy.ActiveDefers.AddRange(ActiveDefers);
            foreach (var e in HandledEffects)
            {
                copy.HandledEffects.Add(e);
            }

            return copy;
        }
    }
}

internal static class HashSetExtensions
{
    public static List<string> SymmetricExceptWithCopy(this HashSet<string> left, HashSet<string> right)
    {
        var copy = new HashSet<string>(left, StringComparer.Ordinal);
        copy.SymmetricExceptWith(right);
        var list = copy.ToList();
        list.Sort(StringComparer.Ordinal);
        return list;
    }
}
