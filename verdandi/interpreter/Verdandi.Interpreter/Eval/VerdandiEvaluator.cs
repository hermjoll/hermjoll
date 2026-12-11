using System.Globalization;
using System.Text;
using Verdandi.Frontend.Lexer;
using Verdandi.Frontend.Parser;
using Verdandi.Frontend.TypeCheck;
using Verdandi.Interpreter.Ir;
using Verdandi.Interpreter.Trace;

namespace Verdandi.Interpreter.Eval;

/// <summary>
/// Deterministic reference evaluator for lowered Verdandi IR programs.
/// </summary>
public sealed class VerdandiEvaluator
{
    private readonly IrProgram _program;
    private readonly InterpreterOptions _options;
    private readonly ExecutionTrace? _trace;
    private readonly ActorRuntime _actorRuntime = new();
    private readonly Dictionary<string, SingletonValue> _singletons = new(StringComparer.Ordinal);
    private long _steps;
    private int _callDepth;

    private VerdandiEvaluator(IrProgram program, InterpreterOptions options)
    {
        _program = program;
        _options = options;
        _trace = options.EnableTracing ? new ExecutionTrace() : null;
    }

    public static EvalResult Evaluate(
        IrProgram program,
        string entryFunction = "Main",
        IReadOnlyDictionary<string, VerdandiValue>? arguments = null,
        InterpreterOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(program);
        ArgumentNullException.ThrowIfNull(entryFunction);

        var opts = options ?? new InterpreterOptions();
        var evaluator = new VerdandiEvaluator(program, opts);
        return evaluator.RunEntry(entryFunction, arguments);
    }

    private EvalResult RunEntry(string entryFunction, IReadOnlyDictionary<string, VerdandiValue>? arguments)
    {
        if (!_program.Namespaces.TryGetValue(_program.EntryNamespace, out var entryNs))
        {
            return new EvalResult(null, null, $"Entry namespace '{_program.EntryNamespace}' not found.", _steps, _trace);
        }

        if (!entryNs.Functions.TryGetValue(entryFunction, out var fn))
        {
            return new EvalResult(null, null, $"Entry function '{entryFunction}' not found in namespace '{_program.EntryNamespace}'.", _steps, _trace);
        }

        var argDict = arguments is not null
            ? new Dictionary<string, VerdandiValue>(arguments, StringComparer.Ordinal)
            : new Dictionary<string, VerdandiValue>(StringComparer.Ordinal);

        var sig = InvokeFunction(fn, receiver: null, argDict, skipNeedsChecks: false, fn.Body is { Count: > 0 } ? fn.Body[0].Span : default);
        if (sig.Kind == SignalKind.Error)
        {
            return new EvalResult(null, null, sig.Error, _steps, _trace);
        }

        if (sig.Kind == SignalKind.Effect)
        {
            return new EvalResult(null, sig.Effect, null, _steps, _trace);
        }

        // Drain any remaining actor messages deterministically before finishing.
        var drainSig = DrainActors(default);
        if (drainSig.Kind == SignalKind.Error)
        {
            return new EvalResult(null, null, drainSig.Error, _steps, _trace);
        }

        if (drainSig.Kind == SignalKind.Effect)
        {
            return new EvalResult(null, drainSig.Effect, null, _steps, _trace);
        }

        return new EvalResult(sig.Value ?? NoneValue.Instance, null, null, _steps, _trace);
    }

    private enum SignalKind
    {
        Normal,
        Return,
        Effect,
        Error,
    }

    private readonly record struct Signal(
        SignalKind Kind,
        VerdandiValue? Value,
        RuntimeEffect? Effect,
        string? Error)
    {
        public static Signal Normal(VerdandiValue? value = null) => new(SignalKind.Normal, value, null, null);

        public static Signal Return(VerdandiValue value) => new(SignalKind.Return, value, null, null);

        public static Signal Abort(RuntimeEffect effect) => new(SignalKind.Effect, null, effect, null);

        public static Signal Fail(string error) => new(SignalKind.Error, null, null, error);

        public bool IsAbrupt => Kind != SignalKind.Normal;
    }

    private sealed class VarSlot
    {
        public VarSlot(VerdandiValue value, bool isVar)
        {
            Value = value;
            IsVar = isVar;
        }

        public VerdandiValue Value { get; set; }

        public bool IsVar { get; }

        public bool IsConsumed { get; set; }
    }

    private sealed class EvalScope
    {
        public EvalScope(EvalScope? parent)
        {
            Parent = parent;
        }

        public EvalScope? Parent { get; }

        public Dictionary<string, VarSlot> Slots { get; } = new(StringComparer.Ordinal);

        public List<(bool IsErrDefer, IReadOnlyList<IrStmt> Body)>? Defers { get; private set; }

        public void RegisterDefer(bool isErrDefer, IReadOnlyList<IrStmt> body)
        {
            Defers ??= [];
            Defers.Add((isErrDefer, body));
        }

        public void Reset()
        {
            Slots.Clear();
            Defers?.Clear();
        }

        public bool TryLookup(string name, out VarSlot? slot)
        {
            for (var cur = this; cur is not null; cur = cur.Parent)
            {
                if (cur.Slots.TryGetValue(name, out slot))
                {
                    return true;
                }
            }

            slot = null;
            return false;
        }
    }

    private sealed class FrameContext
    {
        public FrameContext(
            IrNamespace currentNamespace,
            VerdandiValue? receiver,
            bool skipNeedsChecks)
        {
            CurrentNamespace = currentNamespace;
            Receiver = receiver;
            SkipNeedsChecks = skipNeedsChecks;
        }

        public IrNamespace CurrentNamespace { get; }

        public VerdandiValue? Receiver { get; }

        public bool SkipNeedsChecks { get; }
    }

    private bool TryConsumeStep(out Signal errorSignal)
    {
        _steps++;
        if (_steps > _options.MaxSteps)
        {
            errorSignal = Signal.Fail(
                string.Format(CultureInfo.InvariantCulture, "Step budget exceeded ({0} steps).", _options.MaxSteps));
            return false;
        }

        errorSignal = default;
        return true;
    }

    private Signal InvokeFunction(
        IrFunction fn,
        VerdandiValue? receiver,
        Dictionary<string, VerdandiValue> args,
        bool skipNeedsChecks,
        TextSpan callSpan)
    {
        if (!TryConsumeStep(out var stepErr))
        {
            return stepErr;
        }

        _callDepth++;
        if (_callDepth > _options.MaxCallDepth)
        {
            _callDepth--;
            return Signal.Fail(
                string.Format(CultureInfo.InvariantCulture, "Maximum call depth exceeded ({0}).", _options.MaxCallDepth));
        }

        _trace?.Record(_steps, TraceEventKind.FuncEnter, fn.OwnerType is not null ? $"{fn.OwnerType}.{fn.Name}" : fn.Name);

        try
        {
            if (fn.Body is null)
            {
                return Signal.Fail($"Cannot invoke abstract function '{fn.Name}' with no body.");
            }

            if (!_program.Namespaces.TryGetValue(fn.OwnerNamespace, out var fnNs))
            {
                return Signal.Fail($"Namespace '{fn.OwnerNamespace}' not found for function '{fn.Name}'.");
            }

            var scope = new EvalScope(parent: null);
            var unwrappedReceiver = UnwrapBorrow(receiver);
            if (unwrappedReceiver is not null)
            {
                scope.Slots["self"] = new VarSlot(unwrappedReceiver, isVar: false);
            }

            // Bind parameters (coercing numeric literals to declared parameter types) and infer dependent `where` value params.
            foreach (var p in fn.Parameters)
            {
                if (!args.TryGetValue(p.Name, out var rawVal))
                {
                    return Signal.Fail($"Missing argument '{p.Name}' in call to '{fn.Name}'.");
                }

                var coerced = CheckedArithmetic.CoerceToType(rawVal, p.Type, callSpan, out var coerceEff);
                if (coerceEff is not null)
                {
                    return Signal.Abort(coerceEff);
                }

                var boundVal = p.Type is BorrowType ? coerced! : coerced!.CloneForValueCopy();
                scope.Slots[p.Name] = new VarSlot(boundVal, isVar: false);

                // Bind dependent array length parameter if parameter is `Array[n, T]`.
                if (p.Type is NominalType { Kind: NominalKind.Array, Args.Count: >= 1 } arrType
                    && arrType.Args[0].ParamName is { } lenParamName
                    && UnwrapBorrow(coerced) is ArrayValue av)
                {
                    scope.Slots[lenParamName] = new VarSlot(new IntValue(av.Length, PrimitiveType.I32), isVar: false);
                }
            }

            var ctx = new FrameContext(fnNs, unwrappedReceiver, skipNeedsChecks || _options.ElideNeedsChecks);
            var bodySig = ExecStmtBlock(fn.Body, scope, ctx);

            if (bodySig.Kind == SignalKind.Return)
            {
                var retVal = bodySig.Value ?? NoneValue.Instance;
                var coercedRet = CheckedArithmetic.CoerceToType(retVal, fn.ReturnType, callSpan, out var retEff);
                if (retEff is not null)
                {
                    return Signal.Abort(retEff);
                }

                _trace?.Record(_steps, TraceEventKind.FuncExit, fn.Name);
                return Signal.Normal(coercedRet);
            }

            if (bodySig.Kind == SignalKind.Normal)
            {
                _trace?.Record(_steps, TraceEventKind.FuncExit, fn.Name);
                return Signal.Normal(NoneValue.Instance);
            }

            return bodySig;
        }
        finally
        {
            _callDepth--;
        }
    }

    private Signal ExecStmtBlock(IReadOnlyList<IrStmt> stmts, EvalScope scope, FrameContext ctx)
    {
        var result = Signal.Normal();
        for (var i = 0; i < stmts.Count; i++)
        {
            result = ExecStmt(stmts[i], scope, ctx);
            if (result.IsAbrupt)
            {
                break;
            }
        }

        if (scope.Defers is { Count: > 0 })
        {
            var isAbort = result.Kind == SignalKind.Effect;
            var deferSig = RunScopeDefers(scope, isAbort, ctx);
            if (deferSig.Kind is SignalKind.Error or SignalKind.Effect)
            {
                return deferSig;
            }
        }

        return result;
    }

    private Signal RunScopeDefers(EvalScope scope, bool isAbort, FrameContext ctx)
    {
        if (scope.Defers is null)
        {
            return Signal.Normal();
        }

        // Strict LIFO execution order.
        for (var i = scope.Defers.Count - 1; i >= 0; i--)
        {
            var (isErrDefer, body) = scope.Defers[i];
            if (isErrDefer && !isAbort)
            {
                continue;
            }

            _trace?.Record(_steps, TraceEventKind.DeferRun, isErrDefer ? "errdefer" : "defer");
            var deferScope = new EvalScope(scope);
            var sig = ExecStmtBlock(body, deferScope, ctx);
            if (sig.Kind is SignalKind.Error or SignalKind.Effect)
            {
                return sig;
            }
        }

        return Signal.Normal();
    }

    private Signal ExecStmt(IrStmt stmt, EvalScope scope, FrameContext ctx)
    {
        if (!TryConsumeStep(out var stepErr))
        {
            return stepErr;
        }

        switch (stmt)
        {
            case IrNeedsCheckStmt needs:
                {
                    if (ctx.SkipNeedsChecks || needs.Check.WasStaticallyDischarged)
                    {
                        return Signal.Normal();
                    }

                    var predSig = EvalExpr(needs.Check.Predicate, scope, ctx);
                    if (predSig.IsAbrupt)
                    {
                        return predSig;
                    }

                    var ok = predSig.Value is BoolValue { Value: true };
                    _trace?.Record(_steps, TraceEventKind.NeedsCheck, $"{needs.Check.TargetName}:{(ok ? "pass" : "fail")}");
                    if (!ok)
                    {
                        return Signal.Abort(RuntimeEffect.ContractViolation(
                            needs.Check.TargetName,
                            "Precondition 'needs' check failed.",
                            needs.Span));
                    }

                    return Signal.Normal();
                }

            case IrDupEraMarkerStmt marker:
                _trace?.Record(_steps, TraceEventKind.DupEraMarker, $"{marker.Operation.Kind}:{marker.Operation.VariableName}");
                return Signal.Normal();

            case IrDeferFrameStmt defer:
                scope.RegisterDefer(defer.IsErrDefer, defer.Body);
                return Signal.Normal();

            case IrLetStmt letStmt:
                {
                    var valSig = EvalExpr(letStmt.Initializer, scope, ctx);
                    if (valSig.IsAbrupt)
                    {
                        return valSig;
                    }

                    var val = valSig.Value ?? NoneValue.Instance;
                    if (letStmt.DeclaredType is not null)
                    {
                        var coerced = CheckedArithmetic.CoerceToType(val, letStmt.DeclaredType, letStmt.Span, out var eff);
                        if (eff is not null)
                        {
                            return Signal.Abort(eff);
                        }

                        val = coerced!;
                    }

                    // Clone copied Free mutable structs/arrays so bindings never silently alias.
                    if (letStmt.Initializer is not IrStructConstruct
                        and not IrArrayLiteral
                        and not IrArrayRepeat
                        and not IrCall { Callee: IrIdent { Name: "Array" or "freeze" } })
                    {
                        val = val.CloneForValueCopy();
                    }

                    return BindLetPattern(letStmt.Pattern, val, letStmt.IsVar, scope);
                }

            case IrAssignStmt assign:
                return ExecAssign(assign, scope, ctx);

            case IrRetStmt ret:
                {
                    if (ret.Value is null)
                    {
                        return Signal.Return(NoneValue.Instance);
                    }

                    var valSig = EvalExpr(ret.Value, scope, ctx);
                    if (valSig.IsAbrupt)
                    {
                        return valSig;
                    }

                    return Signal.Return(valSig.Value ?? NoneValue.Instance);
                }

            case IrExprStmt es:
                {
                    var valSig = EvalExpr(es.Expression, scope, ctx);
                    return valSig.IsAbrupt ? valSig : Signal.Normal(valSig.Value);
                }

            case IrIfStmt ifs:
                return ExecIf(ifs, scope, ctx);

            case IrMatchStmt ms:
                return ExecMatch(ms, scope, ctx);

            case IrForStmt fs:
                return ExecFor(fs, scope, ctx);

            case IrWhileStmt ws:
                return ExecWhile(ws, scope, ctx);

            case IrBorrowStmt bs:
                return ExecBorrow(bs, scope, ctx);

            default:
                return Signal.Fail($"Unsupported IR statement '{stmt.GetType().Name}'.");
        }
    }

    private static Signal BindLetPattern(Pattern pattern, VerdandiValue value, bool isVar, EvalScope scope)
    {
        switch (pattern)
        {
            case IdentPattern ip:
                scope.Slots[ip.Name] = new VarSlot(value, isVar);
                return Signal.Normal();

            case WildcardPattern:
                return Signal.Normal();

            case TuplePattern tp:
                if (UnwrapBorrow(value) is TupleValue tv && tv.Elements.Count == tp.Elements.Count)
                {
                    for (var i = 0; i < tp.Elements.Count; i++)
                    {
                        var s = BindLetPattern(tp.Elements[i], tv.Elements[i], isVar, scope);
                        if (s.IsAbrupt)
                        {
                            return s;
                        }
                    }

                    return Signal.Normal();
                }

                return Signal.Fail($"Cannot destructure '{value.RuntimeType.CanonicalKey}' into {tp.Elements.Count}-tuple pattern.");

            default:
                return Signal.Fail($"Unsupported let pattern '{pattern.GetType().Name}'.");
        }
    }

    private Signal ExecAssign(IrAssignStmt assign, EvalScope scope, FrameContext ctx)
    {
        var valSig = EvalExpr(assign.Value, scope, ctx);
        if (valSig.IsAbrupt)
        {
            return valSig;
        }

        var newVal = (valSig.Value ?? NoneValue.Instance).CloneForValueCopy();

        switch (assign.Target)
        {
            case IrIdent id:
                {
                    if (scope.TryLookup(id.Name, out var slot) && slot is not null)
                    {
                        if (slot.Value is BorrowRefValue br)
                        {
                            if (!br.TryWriteValue(newVal))
                            {
                                return Signal.Fail($"Cannot write through immutable borrow '{id.Name}'.");
                            }

                            return Signal.Normal();
                        }

                        if (!slot.IsVar)
                        {
                            return Signal.Fail($"Cannot reassign immutable 'let' binding '{id.Name}'.");
                        }

                        var coerced = CheckedArithmetic.CoerceToType(newVal, slot.Value.RuntimeType, assign.Span, out var eff);
                        if (eff is not null)
                        {
                            return Signal.Abort(eff);
                        }

                        slot.Value = coerced!;
                        return Signal.Normal();
                    }

                    // Bare field assignment on `self` inside a `mut func` or actor method.
                    if (ctx.Receiver is StructValue selfStruct && selfStruct.TryGetField(id.Name, out _))
                    {
                        if (!selfStruct.TrySetField(id.Name, newVal))
                        {
                            return Signal.Fail($"Cannot mutate field '{id.Name}' on '{selfStruct.QualifiedName}'.");
                        }

                        return Signal.Normal();
                    }

                    if (ctx.Receiver is ActorHandleValue selfActor && selfActor.Instance.TryGetField(id.Name, out _))
                    {
                        if (!selfActor.Instance.TrySetField(id.Name, newVal))
                        {
                            return Signal.Fail($"Cannot mutate actor field '{id.Name}'.");
                        }

                        return Signal.Normal();
                    }

                    return Signal.Fail($"Undefined assignment target '{id.Name}'.");
                }

            case IrMemberAccess ma:
                {
                    var targetSig = EvalExpr(ma.Target, scope, ctx);
                    if (targetSig.IsAbrupt)
                    {
                        return targetSig;
                    }

                    var rawTarget = targetSig.Value;
                    if (rawTarget is BorrowRefValue br && !br.IsMutable)
                    {
                        return Signal.Fail($"Cannot mutate field '{ma.Member}' through immutable borrow.");
                    }

                    var unwrapped = UnwrapBorrow(rawTarget);
                    if (unwrapped is StructValue sv)
                    {
                        if (sv.TryGetField(ma.Member, out var existingField) && existingField is not null)
                        {
                            var coercedField = CheckedArithmetic.CoerceToType(newVal, existingField.RuntimeType, assign.Span, out var coerceEff);
                            if (coerceEff is not null)
                            {
                                return Signal.Abort(coerceEff);
                            }

                            newVal = coercedField!;
                        }

                        if (!sv.TrySetField(ma.Member, newVal))
                        {
                            return Signal.Fail($"Cannot mutate field '{ma.Member}' on '{sv.QualifiedName}'.");
                        }

                        return Signal.Normal();
                    }

                    if (unwrapped is ActorHandleValue ah)
                    {
                        if (!ah.Instance.TrySetField(ma.Member, newVal))
                        {
                            return Signal.Fail($"Cannot mutate field '{ma.Member}' on actor '{ah.Instance.QualifiedName}'.");
                        }

                        return Signal.Normal();
                    }

                    return Signal.Fail($"Cannot assign field '{ma.Member}' on '{unwrapped?.RuntimeType.CanonicalKey}'.");
                }

            case IrIndex idx:
                {
                    var targetSig = EvalExpr(idx.Target, scope, ctx);
                    if (targetSig.IsAbrupt)
                    {
                        return targetSig;
                    }

                    var indexSig = EvalExpr(idx.Index, scope, ctx);
                    if (indexSig.IsAbrupt)
                    {
                        return indexSig;
                    }

                    if (!TryAsInt64(UnwrapBorrow(indexSig.Value), out var index))
                    {
                        return Signal.Fail("Array index must be an integer.");
                    }

                    var rawTarget = targetSig.Value;
                    if (rawTarget is BorrowRefValue br && !br.IsMutable)
                    {
                        return Signal.Fail("Cannot mutate array element through immutable borrow.");
                    }

                    var unwrapped = UnwrapBorrow(rawTarget);
                    if (unwrapped is not ArrayValue av)
                    {
                        return Signal.Fail($"Cannot index-assign value of type '{unwrapped?.RuntimeType.CanonicalKey}'.");
                    }

                    var canMutate = av.IsMutable;
                    if (!canMutate && idx.Target is IrIdent targetId && scope.TryLookup(targetId.Name, out var targetSlot) && targetSlot is not null && targetSlot.IsVar)
                    {
                        canMutate = true;
                    }
                    else if (!canMutate && idx.Target is IrMemberAccess)
                    {
                        // Field inside a mutable struct/self is already validated by LinearityChecker.
                        canMutate = true;
                    }

                    if (!canMutate)
                    {
                        return Signal.Fail("Cannot mutate element of an immutable array.");
                    }

                    if (index < 0 || index >= av.Length)
                    {
                        return Signal.Abort(RuntimeEffect.ContractViolation(
                            "Array.IndexAssign",
                            string.Format(CultureInfo.InvariantCulture, "Index {0} out of bounds for length {1}.", index, av.Length),
                            assign.Span));
                    }

                    var coercedElem = CheckedArithmetic.CoerceToType(newVal, av.ElementType, assign.Span, out var elemEff);
                    if (elemEff is not null)
                    {
                        return Signal.Abort(elemEff);
                    }

                    av.SetAt((int)index, coercedElem!);
                    return Signal.Normal();
                }

            default:
                return Signal.Fail($"Unsupported assignment target '{assign.Target.GetType().Name}'.");
        }
    }

    private Signal ExecIf(IrIfStmt ifs, EvalScope scope, FrameContext ctx)
    {
        var condSig = EvalExpr(ifs.Condition, scope, ctx);
        if (condSig.IsAbrupt)
        {
            return condSig;
        }

        if (condSig.Value is not BoolValue condBool)
        {
            return Signal.Fail($"'if' condition must evaluate to bool, got '{condSig.Value?.RuntimeType.CanonicalKey}'.");
        }

        if (condBool.Value)
        {
            return ExecStmtBlock(ifs.ThenBranch, new EvalScope(scope), ctx);
        }

        foreach (var eb in ifs.ElsifBranches)
        {
            var eCond = EvalExpr(eb.Condition, scope, ctx);
            if (eCond.IsAbrupt)
            {
                return eCond;
            }

            if (eCond.Value is not BoolValue ebBool)
            {
                return Signal.Fail("'elsif' condition must evaluate to bool.");
            }

            if (ebBool.Value)
            {
                return ExecStmtBlock(eb.Body, new EvalScope(scope), ctx);
            }
        }

        if (ifs.ElseBranch is not null)
        {
            return ExecStmtBlock(ifs.ElseBranch, new EvalScope(scope), ctx);
        }

        return Signal.Normal();
    }

    private Signal ExecMatch(IrMatchStmt ms, EvalScope scope, FrameContext ctx)
    {
        var scrutSig = EvalExpr(ms.Scrutinee, scope, ctx);
        if (scrutSig.IsAbrupt)
        {
            return scrutSig;
        }

        var scrutVal = UnwrapBorrow(scrutSig.Value) ?? NoneValue.Instance;

        foreach (var c in ms.Cases)
        {
            var caseScope = new EvalScope(scope);
            if (TryMatchPattern(c.Pattern, c.ResolvedPatternType, scrutVal, caseScope))
            {
                return ExecStmtBlock(c.Body, caseScope, ctx);
            }
        }

        return Signal.Fail($"Non-exhaustive match at runtime for value '{scrutVal.ToCanonicalString()}'.");
    }

    private bool TryMatchPattern(Pattern pattern, VerdandiType? resolvedType, VerdandiValue value, EvalScope scope)
    {
        switch (pattern)
        {
            case WildcardPattern:
                return true;

            case IdentPattern ip:
                scope.Slots[ip.Name] = new VarSlot(value, isVar: false);
                return true;

            case TypeOnlyPattern:
                return resolvedType is not null && RuntimeValueMatchesType(value, resolvedType);

            case TypedPattern tp:
                if (resolvedType is not null && RuntimeValueMatchesType(value, resolvedType))
                {
                    scope.Slots[tp.Name] = new VarSlot(value, isVar: false);
                    return true;
                }

                return false;

            case TuplePattern tupPat:
                if (value is not TupleValue tv || tv.Elements.Count != tupPat.Elements.Count)
                {
                    return false;
                }

                var elemTypes = resolvedType is TupleType tt ? tt.Elements : null;
                for (var i = 0; i < tupPat.Elements.Count; i++)
                {
                    var et = elemTypes is not null && i < elemTypes.Count ? elemTypes[i] : null;
                    if (!TryMatchPattern(tupPat.Elements[i], et, tv.Elements[i], scope))
                    {
                        return false;
                    }
                }

                return true;

            default:
                return false;
        }
    }

    private bool RuntimeValueMatchesType(VerdandiValue value, VerdandiType patternType)
    {
        var valType = value.RuntimeType;
        if (valType is MutType mt)
        {
            valType = mt.Inner;
        }

        var target = patternType is MutType pmt ? pmt.Inner : patternType;
        return _program.TypeAlgebra.IsSubtype(valType, target);
    }

    private Signal ExecFor(IrForStmt fs, EvalScope scope, FrameContext ctx)
    {
        var iterSig = EvalExpr(fs.Iterable, scope, ctx);
        if (iterSig.IsAbrupt)
        {
            return iterSig;
        }

        var iterable = UnwrapBorrow(iterSig.Value);
        if (iterable is RangeValue rv)
        {
            var iterScope = new EvalScope(scope);
            if (rv.IsUnsigned)
            {
                var uCur = rv.UnsignedStart;
                while (rv.IsInclusive ? uCur <= rv.UnsignedEnd : uCur < rv.UnsignedEnd)
                {
                    if (!TryConsumeStep(out var stepErr))
                    {
                        return stepErr;
                    }

                    iterScope.Reset();
                    iterScope.Slots[fs.Variable] = new VarSlot(new UIntValue(uCur, rv.ElementType), isVar: false);
                    var bodySig = ExecStmtBlock(fs.Body, iterScope, ctx);
                    if (bodySig.IsAbrupt)
                    {
                        return bodySig;
                    }

                    if (uCur == ulong.MaxValue)
                    {
                        break;
                    }

                    uCur++;
                }

                return Signal.Normal();
            }

            var cur = rv.Start;
            while (rv.IsInclusive ? cur <= rv.BoundEnd : cur < rv.BoundEnd)
            {
                if (!TryConsumeStep(out var stepErr))
                {
                    return stepErr;
                }

                iterScope.Reset();
                iterScope.Slots[fs.Variable] = new VarSlot(new IntValue(cur, rv.ElementType), isVar: false);
                var bodySig = ExecStmtBlock(fs.Body, iterScope, ctx);
                if (bodySig.IsAbrupt)
                {
                    return bodySig;
                }

                if (cur == long.MaxValue)
                {
                    break;
                }

                cur++;
            }

            return Signal.Normal();
        }

        if (iterable is ArrayValue av)
        {
            var iterScope = new EvalScope(scope);
            for (var i = 0; i < av.Length; i++)
            {
                if (!TryConsumeStep(out var stepErr))
                {
                    return stepErr;
                }

                iterScope.Reset();
                iterScope.Slots[fs.Variable] = new VarSlot(av.GetAt(i), isVar: false);
                var bodySig = ExecStmtBlock(fs.Body, iterScope, ctx);
                if (bodySig.IsAbrupt)
                {
                    return bodySig;
                }
            }

            return Signal.Normal();
        }

        return Signal.Fail($"Cannot iterate over value of type '{iterable?.RuntimeType.CanonicalKey}'.");
    }

    private Signal ExecWhile(IrWhileStmt ws, EvalScope scope, FrameContext ctx)
    {
        var bodyScope = new EvalScope(scope);
        while (true)
        {
            if (!TryConsumeStep(out var stepErr))
            {
                return stepErr;
            }

            var condSig = EvalExpr(ws.Condition, scope, ctx);
            if (condSig.IsAbrupt)
            {
                return condSig;
            }

            if (condSig.Value is not BoolValue bv)
            {
                return Signal.Fail("'while' condition must evaluate to bool.");
            }

            if (!bv.Value)
            {
                break;
            }

            bodyScope.Reset();
            var bodySig = ExecStmtBlock(ws.Body, bodyScope, ctx);
            if (bodySig.IsAbrupt)
            {
                return bodySig;
            }
        }

        return Signal.Normal();
    }

    private Signal ExecBorrow(IrBorrowStmt bs, EvalScope scope, FrameContext ctx)
    {
        var lvalSig = ResolveBorrowRef(bs.Target, bs.IsMutable, scope, ctx);
        if (lvalSig.IsAbrupt)
        {
            return lvalSig;
        }

        var borrowScope = new EvalScope(scope);
        borrowScope.Slots[bs.Alias] = new VarSlot(lvalSig.Value!, isVar: false);
        return ExecStmtBlock(bs.Body, borrowScope, ctx);
    }

    private Signal ResolveBorrowRef(IrExpr target, bool isMutable, EvalScope scope, FrameContext ctx)
    {
        switch (target)
        {
            case IrIdent id:
                {
                    if (scope.TryLookup(id.Name, out var slot) && slot is not null)
                    {
                        if (slot.Value is BorrowRefValue existingBorrow)
                        {
                            if (isMutable && !existingBorrow.IsMutable)
                            {
                                return Signal.Fail($"Cannot mutably borrow through immutable borrow '{id.Name}'.");
                            }

                            Action<VerdandiValue>? forwardedWriter = isMutable ? (v => existingBorrow.TryWriteValue(v)) : null;
                            return Signal.Normal(new BorrowRefValue(
                                () => existingBorrow.ReadValue(),
                                forwardedWriter,
                                isMutable,
                                existingBorrow.TargetPath));
                        }

                        if (isMutable && slot.Value is StructValue { IsMutable: false })
                        {
                            return Signal.Fail($"Cannot mutably borrow immutable struct '{id.Name}'.");
                        }

                        if (isMutable && slot.Value is ArrayValue { IsMutable: false })
                        {
                            return Signal.Fail($"Cannot mutably borrow immutable array '{id.Name}'.");
                        }

                        Action<VerdandiValue>? writer = isMutable ? (v => slot.Value = v) : null;
                        return Signal.Normal(new BorrowRefValue(() => slot.Value, writer, isMutable, id.Name));
                    }

                    if (ctx.Receiver is StructValue selfStruct && selfStruct.TryGetField(id.Name, out _))
                    {
                        if (isMutable && (!selfStruct.IsMutable || selfStruct.IsFieldImmutable(id.Name)))
                        {
                            return Signal.Fail($"Cannot mutably borrow immutable field '{id.Name}'.");
                        }

                        Action<VerdandiValue>? writer = isMutable ? (v => selfStruct.TrySetField(id.Name, v)) : null;
                        return Signal.Normal(new BorrowRefValue(
                            () => selfStruct.TryGetField(id.Name, out var fv) ? fv! : NoneValue.Instance,
                            writer,
                            isMutable,
                            $"self.{id.Name}"));
                    }

                    return Signal.Fail($"Cannot borrow undefined identifier '{id.Name}'.");
                }

            case IrMemberAccess ma:
                {
                    var objSig = EvalExpr(ma.Target, scope, ctx);
                    if (objSig.IsAbrupt)
                    {
                        return objSig;
                    }

                    if (isMutable && objSig.Value is BorrowRefValue { IsMutable: false })
                    {
                        return Signal.Fail($"Cannot mutably borrow field '{ma.Member}' through immutable borrow.");
                    }

                    var unwrapped = UnwrapBorrow(objSig.Value);
                    if (unwrapped is StructValue sv && sv.TryGetField(ma.Member, out var fieldValue))
                    {
                        if (isMutable && (!sv.IsMutable || sv.IsFieldImmutable(ma.Member)))
                        {
                            return Signal.Fail($"Cannot mutably borrow field '{ma.Member}' on '{sv.QualifiedName}'.");
                        }

                        if (isMutable && fieldValue is ArrayValue { IsMutable: false })
                        {
                            return Signal.Fail($"Cannot mutably borrow immutable array field '{ma.Member}' on '{sv.QualifiedName}'.");
                        }

                        Action<VerdandiValue>? writer = isMutable ? (v => sv.TrySetField(ma.Member, v)) : null;
                        return Signal.Normal(new BorrowRefValue(
                            () => sv.TryGetField(ma.Member, out var fv) ? fv! : NoneValue.Instance,
                            writer,
                            isMutable,
                            $"{sv.QualifiedName}.{ma.Member}"));
                    }

                    return Signal.Fail($"Cannot borrow field '{ma.Member}'.");
                }

            default:
                {
                    var valSig = EvalExpr(target, scope, ctx);
                    if (valSig.IsAbrupt)
                    {
                        return valSig;
                    }

                    var captured = valSig.Value ?? NoneValue.Instance;
                    return Signal.Normal(new BorrowRefValue(() => captured, null, isMutable: false, "<expr>"));
                }
        }
    }

    private Signal EvalExpr(IrExpr expr, EvalScope scope, FrameContext ctx)
    {
        switch (expr)
        {
            case IrIntLiteral il:
                if (il.IntType.IsUnsignedInt)
                {
                    var uVal = il.UnsignedValue ?? unchecked((ulong)il.Value);
                    return Signal.Normal(new UIntValue(uVal, il.IntType));
                }

                return Signal.Normal(new IntValue(il.Value, il.IntType));

            case IrFloatLiteral fl:
                return Signal.Normal(new FloatValue(fl.Value, fl.FloatType));

            case IrStringLiteral sl:
                return Signal.Normal(new StringValue(sl.Value));

            case IrCharLiteral cl:
                return Signal.Normal(new UIntValue(cl.Value, PrimitiveType.U32));

            case IrBoolLiteral bl:
                return Signal.Normal(BoolValue.From(bl.Value));

            case IrIdent id:
                return EvalIdent(id, scope, ctx);

            case IrUnary u:
                {
                    if (u.Op == UnaryOp.Negate && u.Operand is IrIntLiteral negIl && negIl.IntType.IsSignedInt)
                    {
                        var negated = negIl.UnsignedValue == 9_223_372_036_854_775_808UL
                            ? long.MinValue
                            : unchecked(-negIl.Value);
                        if (IntValue.IsInRange(negated, negIl.IntType))
                        {
                            return Signal.Normal(new IntValue(negated, negIl.IntType));
                        }
                    }

                    var opSig = EvalExpr(u.Operand, scope, ctx);
                    if (opSig.IsAbrupt)
                    {
                        return opSig;
                    }

                    var res = CheckedArithmetic.EvaluateUnary(u.Op, UnwrapBorrow(opSig.Value)!, u.Span, out var eff, out var err);
                    if (eff is not null)
                    {
                        _trace?.Record(_steps, TraceEventKind.EffectPerform, eff.ToCanonicalString());
                        return Signal.Abort(eff);
                    }

                    if (err is not null)
                    {
                        return Signal.Fail(err);
                    }

                    return Signal.Normal(res);
                }

            case IrBinary bin:
                return EvalBinary(bin, scope, ctx);

            case IrRange rng:
                {
                    var startSig = EvalExpr(rng.Start, scope, ctx);
                    if (startSig.IsAbrupt)
                    {
                        return startSig;
                    }

                    var endSig = EvalExpr(rng.End, scope, ctx);
                    if (endSig.IsAbrupt)
                    {
                        return endSig;
                    }

                    var sVal = UnwrapBorrow(startSig.Value);
                    var eVal = UnwrapBorrow(endSig.Value);
                    if (sVal is IntValue siv && eVal is IntValue eiv)
                    {
                        return Signal.Normal(new RangeValue(siv.Value, eiv.Value, rng.IsInclusive, siv.IntType));
                    }

                    if (sVal is UIntValue suv && eVal is UIntValue euv)
                    {
                        return Signal.Normal(RangeValue.FromUnsigned(suv.Value, euv.Value, rng.IsInclusive, suv.IntType));
                    }

                    if (!TryAsInt64(sVal, out var startLong) || !TryAsInt64(eVal, out var endLong))
                    {
                        return Signal.Fail("Range bounds must be integers.");
                    }

                    return Signal.Normal(new RangeValue(startLong, endLong, rng.IsInclusive));
                }

            case IrTuple tup:
                {
                    var elems = new VerdandiValue[tup.Elements.Count];
                    for (var i = 0; i < tup.Elements.Count; i++)
                    {
                        var es = EvalExpr(tup.Elements[i], scope, ctx);
                        if (es.IsAbrupt)
                        {
                            return es;
                        }

                        elems[i] = es.Value ?? NoneValue.Instance;
                    }

                    return Signal.Normal(new TupleValue(elems));
                }

            case IrArrayLiteral arr:
                {
                    var elemType = (arr.ExprType is MutType am ? am.Inner : arr.ExprType) is NominalType { Kind: NominalKind.Array, Args.Count: >= 2 } an && an.Args[1].TypeValue is not null
                        ? an.Args[1].TypeValue!
                        : AnyType.Instance;
                    var elems = new VerdandiValue[arr.Elements.Count];
                    for (var i = 0; i < arr.Elements.Count; i++)
                    {
                        var es = EvalExpr(arr.Elements[i], scope, ctx);
                        if (es.IsAbrupt)
                        {
                            return es;
                        }

                        var rawElem = es.Value ?? NoneValue.Instance;
                        var coercedElem = CheckedArithmetic.CoerceToType(rawElem, elemType, arr.Span, out var elemEff);
                        if (elemEff is not null)
                        {
                            return Signal.Abort(elemEff);
                        }

                        elems[i] = coercedElem!.CloneForValueCopy();
                        if (i == 0 && elemType is AnyType)
                        {
                            elemType = elems[i].RuntimeType;
                        }
                    }

                    return Signal.Normal(new ArrayValue(elemType, elems, arr.IsMutable));
                }

            case IrArrayRepeat rep:
                {
                    var valSig = EvalExpr(rep.Value, scope, ctx);
                    if (valSig.IsAbrupt)
                    {
                        return valSig;
                    }

                    var cntSig = EvalExpr(rep.Count, scope, ctx);
                    if (cntSig.IsAbrupt)
                    {
                        return cntSig;
                    }

                    if (!TryAsInt64(UnwrapBorrow(cntSig.Value), out var count) || count < 0 || count > int.MaxValue)
                    {
                        return Signal.Abort(RuntimeEffect.ContractViolation("ArrayRepeat", "Array repeat count must be a non-negative integer.", rep.Span));
                    }

                    var fill = UnwrapBorrow(valSig.Value) ?? NoneValue.Instance;
                    var elems = new VerdandiValue[(int)count];
                    for (var i = 0; i < elems.Length; i++)
                    {
                        elems[i] = fill.CloneForValueCopy();
                    }

                    return Signal.Normal(new ArrayValue(fill.RuntimeType, elems, rep.IsMutable));
                }

            case IrIndex idx:
                {
                    var targetSig = EvalExpr(idx.Target, scope, ctx);
                    if (targetSig.IsAbrupt)
                    {
                        return targetSig;
                    }

                    var indexSig = EvalExpr(idx.Index, scope, ctx);
                    if (indexSig.IsAbrupt)
                    {
                        return indexSig;
                    }

                    if (!TryAsInt64(UnwrapBorrow(indexSig.Value), out var index))
                    {
                        return Signal.Fail("Array index must be an integer.");
                    }

                    if (UnwrapBorrow(targetSig.Value) is not ArrayValue av)
                    {
                        return Signal.Fail($"Cannot index value of type '{targetSig.Value?.RuntimeType.CanonicalKey}'.");
                    }

                    if (index < 0 || index >= av.Length)
                    {
                        return Signal.Abort(RuntimeEffect.ContractViolation(
                            "Array.Index",
                            string.Format(CultureInfo.InvariantCulture, "Index {0} out of bounds for length {1}.", index, av.Length),
                            idx.Span));
                    }

                    return Signal.Normal(av.GetAt((int)index));
                }

            case IrTupleIndex ti:
                {
                    var tSig = EvalExpr(ti.Target, scope, ctx);
                    if (tSig.IsAbrupt)
                    {
                        return tSig;
                    }

                    if (UnwrapBorrow(tSig.Value) is TupleValue tv && ti.Index >= 0 && ti.Index < tv.Elements.Count)
                    {
                        return Signal.Normal(tv.Elements[ti.Index]);
                    }

                    return Signal.Fail($"Tuple index {ti.Index} out of bounds.");
                }

            case IrBorrow br:
                return ResolveBorrowRef(br.Target, br.IsMutable, scope, ctx);

            case IrStructConstruct sc:
                return EvalStructConstruct(sc, scope, ctx);

            case IrMemberAccess ma:
                return EvalMemberAccess(ma, scope, ctx);

            case IrCall call:
                return EvalCall(call, scope, ctx);

            case IrPerform pf:
                return EvalPerform(pf, scope, ctx);

            case IrHandle h:
                return EvalHandle(h, scope, ctx);

            default:
                return Signal.Fail($"Unsupported IR expression '{expr.GetType().Name}'.");
        }
    }

    private Signal EvalIdent(IrIdent id, EvalScope scope, FrameContext ctx)
    {
        if (id.Name == "None")
        {
            return Signal.Normal(NoneValue.Instance);
        }

        if (scope.TryLookup(id.Name, out var slot) && slot is not null)
        {
            if (slot.IsConsumed)
            {
                return Signal.Fail($"Use of consumed linear variable '{id.Name}'.");
            }

            return Signal.Normal(slot.Value);
        }

        if (ctx.Receiver is StructValue selfStruct && selfStruct.TryGetField(id.Name, out var sfv))
        {
            return Signal.Normal(sfv);
        }

        if (ctx.Receiver is SingletonValue selfSingleton && selfSingleton.TryGetField(id.Name, out var sgv))
        {
            return Signal.Normal(sgv);
        }

        if (ctx.Receiver is ActorHandleValue selfActor && selfActor.Instance.TryGetField(id.Name, out var afv))
        {
            return Signal.Normal(afv);
        }

        var qualified = $"{ctx.CurrentNamespace.Name}.{id.Name}";
        if (_program.SingletonsByQualifiedName.TryGetValue(qualified, out var sgDef))
        {
            return GetOrCreateSingleton(sgDef, ctx);
        }

        return Signal.Fail($"Undefined identifier '{id.Name}'.");
    }

    private Signal GetOrCreateSingleton(IrSingleton sgDef, FrameContext ctx)
    {
        if (_singletons.TryGetValue(sgDef.QualifiedName, out var existing))
        {
            return Signal.Normal(existing);
        }

        var fields = new Dictionary<string, VerdandiValue>(sgDef.Fields.Count, StringComparer.Ordinal);
        var ns = _program.Namespaces[sgDef.OwnerNamespace];
        var emptyCtx = new FrameContext(ns, null, ctx.SkipNeedsChecks);
        var emptyScope = new EvalScope(null);

        foreach (var f in sgDef.Fields)
        {
            if (f.DefaultValue is not null)
            {
                var dv = EvalExpr(f.DefaultValue, emptyScope, emptyCtx);
                if (dv.IsAbrupt)
                {
                    return dv;
                }

                fields[f.Name] = dv.Value ?? NoneValue.Instance;
            }
            else
            {
                fields[f.Name] = NoneValue.Instance;
            }
        }

        var instance = new SingletonValue(sgDef.QualifiedName, sgDef.IsLinear, fields);
        _singletons[sgDef.QualifiedName] = instance;
        return Signal.Normal(instance);
    }

    private Signal EvalBinary(IrBinary bin, EvalScope scope, FrameContext ctx)
    {
        // Short-circuit `and` / `or`
        if (bin.Op == BinaryOp.And)
        {
            var leftSig = EvalExpr(bin.Left, scope, ctx);
            if (leftSig.IsAbrupt)
            {
                return leftSig;
            }

            if (UnwrapBorrow(leftSig.Value) is not BoolValue lb)
            {
                return Signal.Fail("'and' requires bool left operand.");
            }

            if (!lb.Value)
            {
                return Signal.Normal(BoolValue.False);
            }

            var rightSig = EvalExpr(bin.Right, scope, ctx);
            if (rightSig.IsAbrupt)
            {
                return rightSig;
            }

            if (UnwrapBorrow(rightSig.Value) is not BoolValue rb)
            {
                return Signal.Fail("'and' requires bool right operand.");
            }

            return Signal.Normal(rb);
        }

        if (bin.Op == BinaryOp.Or)
        {
            var leftSig = EvalExpr(bin.Left, scope, ctx);
            if (leftSig.IsAbrupt)
            {
                return leftSig;
            }

            if (UnwrapBorrow(leftSig.Value) is not BoolValue lb)
            {
                return Signal.Fail("'or' requires bool left operand.");
            }

            if (lb.Value)
            {
                return Signal.Normal(BoolValue.True);
            }

            var rightSig = EvalExpr(bin.Right, scope, ctx);
            if (rightSig.IsAbrupt)
            {
                return rightSig;
            }

            if (UnwrapBorrow(rightSig.Value) is not BoolValue rb)
            {
                return Signal.Fail("'or' requires bool right operand.");
            }

            return Signal.Normal(rb);
        }

        var lSig = EvalExpr(bin.Left, scope, ctx);
        if (lSig.IsAbrupt)
        {
            return lSig;
        }

        var rSig = EvalExpr(bin.Right, scope, ctx);
        if (rSig.IsAbrupt)
        {
            return rSig;
        }

        var res = CheckedArithmetic.EvaluateBinary(
            bin.Op,
            UnwrapBorrow(lSig.Value)!,
            UnwrapBorrow(rSig.Value)!,
            bin.Span,
            out var eff,
            out var err);

        if (eff is not null)
        {
            _trace?.Record(_steps, TraceEventKind.EffectPerform, eff.ToCanonicalString());
            return Signal.Abort(eff);
        }

        if (err is not null)
        {
            return Signal.Fail(err);
        }

        return Signal.Normal(res);
    }

    private Signal EvalStructConstruct(IrStructConstruct sc, EvalScope scope, FrameContext ctx)
    {
        if (sc.Kind == NominalKind.Actor || _program.ActorsByQualifiedName.ContainsKey(sc.QualifiedTypeName))
        {
            if (!_program.ActorsByQualifiedName.TryGetValue(sc.QualifiedTypeName, out var actorDef))
            {
                return Signal.Fail($"Actor '{sc.QualifiedTypeName}' not found.");
            }

            var actorFields = new Dictionary<string, VerdandiValue>(actorDef.Fields.Count, StringComparer.Ordinal);
            var provided = new Dictionary<string, VerdandiValue>(sc.Fields.Count, StringComparer.Ordinal);
            foreach (var init in sc.Fields)
            {
                var vSig = EvalExpr(init.Value, scope, ctx);
                if (vSig.IsAbrupt)
                {
                    return vSig;
                }

                provided[init.Name] = vSig.Value ?? NoneValue.Instance;
            }

            var actorNs = _program.Namespaces[actorDef.OwnerNamespace];
            var defCtx = new FrameContext(actorNs, null, ctx.SkipNeedsChecks);
            var defScope = new EvalScope(null);

            foreach (var f in actorDef.Fields)
            {
                if (provided.TryGetValue(f.Name, out var pv))
                {
                    var coerced = CheckedArithmetic.CoerceToType(pv, f.Type, sc.Span, out var eff);
                    if (eff is not null)
                    {
                        return Signal.Abort(eff);
                    }

                    actorFields[f.Name] = coerced!.CloneForValueCopy();
                }
                else if (f.DefaultValue is not null)
                {
                    var dv = EvalExpr(f.DefaultValue, defScope, defCtx);
                    if (dv.IsAbrupt)
                    {
                        return dv;
                    }

                    actorFields[f.Name] = dv.Value ?? NoneValue.Instance;
                }
                else
                {
                    return Signal.Fail($"Missing required field '{f.Name}' for actor '{actorDef.Name}'.");
                }
            }

            return Signal.Normal(_actorRuntime.CreateActor(actorDef.QualifiedName, actorFields));
        }

        if (!_program.StructsByQualifiedName.TryGetValue(sc.QualifiedTypeName, out var structDef))
        {
            return Signal.Fail($"Struct '{sc.QualifiedTypeName}' not found.");
        }

        var fields = new Dictionary<string, VerdandiValue>(structDef.Fields.Count, StringComparer.Ordinal);
        var immutableFields = new HashSet<string>(StringComparer.Ordinal);
        var initValues = new Dictionary<string, VerdandiValue>(sc.Fields.Count, StringComparer.Ordinal);

        foreach (var init in sc.Fields)
        {
            var vSig = EvalExpr(init.Value, scope, ctx);
            if (vSig.IsAbrupt)
            {
                return vSig;
            }

            initValues[init.Name] = vSig.Value ?? NoneValue.Instance;
        }

        var structNs = _program.Namespaces[structDef.OwnerNamespace];
        var structDefCtx = new FrameContext(structNs, null, ctx.SkipNeedsChecks);
        var structDefScope = new EvalScope(null);

        foreach (var f in structDef.Fields)
        {
            if (f.IsImmutable)
            {
                immutableFields.Add(f.Name);
            }

            if (initValues.TryGetValue(f.Name, out var pv))
            {
                var coerced = CheckedArithmetic.CoerceToType(pv, f.Type, sc.Span, out var eff);
                if (eff is not null)
                {
                    return Signal.Abort(eff);
                }

                fields[f.Name] = coerced!.CloneForValueCopy();
            }
            else if (f.DefaultValue is not null)
            {
                var dv = EvalExpr(f.DefaultValue, structDefScope, structDefCtx);
                if (dv.IsAbrupt)
                {
                    return dv;
                }

                var coerced = CheckedArithmetic.CoerceToType(dv.Value ?? NoneValue.Instance, f.Type, sc.Span, out var eff);
                if (eff is not null)
                {
                    return Signal.Abort(eff);
                }

                fields[f.Name] = coerced!;
            }
            else
            {
                return Signal.Fail($"Missing required field '{f.Name}' for struct '{structDef.Name}'.");
            }
        }

        // Evaluate struct `needs` invariants unless elided or statically discharged.
        if (!_options.ElideNeedsChecks && sc.NeedsChecks.Count > 0)
        {
            var needsScope = new EvalScope(null);
            foreach (var kv in fields)
            {
                needsScope.Slots[kv.Key] = new VarSlot(kv.Value, isVar: false);
            }

            for (var i = 0; i < Math.Min(structDef.WhereParams.Count, sc.TypeArgs.Count); i++)
            {
                if (structDef.WhereParams[i] is ValueWhereParam vp && sc.TypeArgs[i].IntValue.HasValue)
                {
                    needsScope.Slots[vp.Name] = new VarSlot(new IntValue(sc.TypeArgs[i].IntValue!.Value, PrimitiveType.I32), isVar: false);
                }
            }

            foreach (var check in sc.NeedsChecks)
            {
                if (check.WasStaticallyDischarged)
                {
                    continue;
                }

                var predSig = EvalExpr(check.Predicate, needsScope, structDefCtx);
                if (predSig.IsAbrupt)
                {
                    return predSig;
                }

                var ok = predSig.Value is BoolValue { Value: true };
                _trace?.Record(_steps, TraceEventKind.NeedsCheck, $"{structDef.Name}:{(ok ? "pass" : "fail")}");
                if (!ok)
                {
                    return Signal.Abort(RuntimeEffect.ContractViolation(
                        structDef.Name,
                        "Struct 'needs' invariant failed.",
                        sc.Span));
                }
            }
        }

        return Signal.Normal(new StructValue(structDef.QualifiedName, sc.IsMutable, structDef.IsLinear, fields, immutableFields));
    }

    private Signal EvalMemberAccess(IrMemberAccess ma, EvalScope scope, FrameContext ctx)
    {
        // Imported namespace singleton access (e.g., `lib.NotFound`).
        if (ma.Target is IrIdent id && ctx.CurrentNamespace.ImportAliases.TryGetValue(id.Name, out var importedNsName))
        {
            var qualified = $"{importedNsName}.{ma.Member}";
            if (_program.SingletonsByQualifiedName.TryGetValue(qualified, out var sgDef))
            {
                return GetOrCreateSingleton(sgDef, ctx);
            }

            return Signal.Fail($"Symbol '{ma.Member}' not found in imported namespace '{id.Name}'.");
        }

        var targetSig = EvalExpr(ma.Target, scope, ctx);
        if (targetSig.IsAbrupt)
        {
            return targetSig;
        }

        var unwrapped = UnwrapBorrow(targetSig.Value);
        if (unwrapped is StructValue sv && sv.TryGetField(ma.Member, out var fieldVal))
        {
            return Signal.Normal(fieldVal);
        }

        if (unwrapped is SingletonValue sgv && sgv.TryGetField(ma.Member, out var sgFieldVal))
        {
            return Signal.Normal(sgFieldVal);
        }

        if (unwrapped is ActorHandleValue ah && ah.Instance.TryGetField(ma.Member, out var afVal))
        {
            return Signal.Normal(afVal);
        }

        return Signal.Fail($"Member '{ma.Member}' not found on '{unwrapped?.RuntimeType.CanonicalKey}'.");
    }

    private Signal EvalCall(IrCall call, EvalScope scope, FrameContext ctx)
    {
        var args = new Dictionary<string, VerdandiValue>(call.Arguments.Count, StringComparer.Ordinal);
        foreach (var arg in call.Arguments)
        {
            var vSig = EvalExpr(arg.Value, scope, ctx);
            if (vSig.IsAbrupt)
            {
                return vSig;
            }

            if (arg.Name is not null)
            {
                args[arg.Name] = vSig.Value ?? NoneValue.Instance;
            }
        }

        if (call.Callee is IrIdent id)
        {
            // Built-in functions: Array, Later, freeze, DrainActors
            if (TryEvalBuiltinFunction(id.Name, args, call.Span, out var builtinSig))
            {
                return builtinSig;
            }

            if (ctx.CurrentNamespace.Functions.TryGetValue(id.Name, out var fn))
            {
                return InvokeFunction(fn, receiver: null, args, call.AllNeedsStaticallyDischarged, call.Span);
            }

            return Signal.Fail($"Function '{id.Name}' not found in namespace '{ctx.CurrentNamespace.Name}'.");
        }

        if (call.Callee is IrMemberAccess ma)
        {
            // Qualified call into an imported namespace: `lib.Helper(...)`
            if (ma.Target is IrIdent qual && ctx.CurrentNamespace.ImportAliases.TryGetValue(qual.Name, out var importedNsName))
            {
                if (_program.Namespaces.TryGetValue(importedNsName, out var importedNs)
                    && importedNs.Functions.TryGetValue(ma.Member, out var impFn))
                {
                    return InvokeFunction(impFn, receiver: null, args, call.AllNeedsStaticallyDischarged, call.Span);
                }

                return Signal.Fail($"Function '{ma.Member}' not found in namespace '{qual.Name}'.");
            }

            // Method call on receiver
            var recvSig = EvalExpr(ma.Target, scope, ctx);
            if (recvSig.IsAbrupt)
            {
                return recvSig;
            }

            var rawReceiver = recvSig.Value;
            var receiver = UnwrapBorrow(rawReceiver);

            // Built-in typed systems intrinsics on integer & float primitives
            if (receiver is IntValue or UIntValue or FloatValue
                && VerdandiIntrinsics.TryResolve(receiver.RuntimeType, ma.Member, out var numIntrinsic)
                && numIntrinsic is not null)
            {
                VerdandiValue? arg0 = null;
                if (numIntrinsic.Parameters.Count == 1)
                {
                    var pName = numIntrinsic.Parameters[0].Name;
                    if (args.TryGetValue(pName, out var namedArg))
                    {
                        arg0 = UnwrapBorrow(namedArg);
                    }
                    else if (args.Count == 1)
                    {
                        arg0 = UnwrapBorrow(args.Values.First());
                    }
                }

                var intrinsicRes = CheckedArithmetic.EvaluateNumericIntrinsic(numIntrinsic.Kind, receiver, arg0, out var intrinsicErr);
                if (intrinsicErr is not null)
                {
                    return Signal.Fail(intrinsicErr);
                }

                return Signal.Normal(intrinsicRes ?? NoneValue.Instance);
            }

            // Built-in methods on ArrayValue, LaterValue, StringValue
            if (receiver is ArrayValue av)
            {
                return EvalArrayMethod(av, rawReceiver, ma.Member, args, call.Span);
            }

            if (receiver is LaterValue lv)
            {
                return EvalLaterMethod(lv, ma.Member, args, call.Span);
            }

            if (receiver is StringValue sv)
            {
                return EvalStringMethod(sv, ma.Member, args, call.Span);
            }

            if (receiver is StructValue structVal)
            {
                if (!_program.StructsByQualifiedName.TryGetValue(structVal.QualifiedName, out var structDef)
                    || !structDef.Methods.TryGetValue(ma.Member, out var method))
                {
                    return Signal.Fail($"Method '{ma.Member}' not found on struct '{structVal.QualifiedName}'.");
                }

                if (method.Receiver == ReceiverMode.Mutable)
                {
                    if (rawReceiver is BorrowRefValue { IsMutable: false } || !structVal.IsMutable)
                    {
                        return Signal.Fail($"Cannot invoke 'mut func {ma.Member}' on immutable receiver.");
                    }
                }

                if (method.Receiver == ReceiverMode.Consume && ma.Target is IrIdent recvIdent && scope.TryLookup(recvIdent.Name, out var recvSlot) && recvSlot is not null)
                {
                    if (structVal.IsLinear)
                    {
                        recvSlot.IsConsumed = true;
                    }
                }

                return InvokeFunction(method, structVal, args, call.AllNeedsStaticallyDischarged, call.Span);
            }

            if (receiver is SingletonValue sgVal)
            {
                if (!_program.SingletonsByQualifiedName.TryGetValue(sgVal.QualifiedName, out var sgDef)
                    || !sgDef.Methods.TryGetValue(ma.Member, out var method))
                {
                    return Signal.Fail($"Method '{ma.Member}' not found on singleton '{sgVal.QualifiedName}'.");
                }

                return InvokeFunction(method, sgVal, args, call.AllNeedsStaticallyDischarged, call.Span);
            }

            if (receiver is ActorHandleValue actorHandle)
            {
                return EvalActorMethodCall(actorHandle, ma.Member, args, call.Span);
            }

            return Signal.Fail($"Cannot invoke method '{ma.Member}' on '{receiver?.RuntimeType.CanonicalKey}'.");
        }

        return Signal.Fail("Unsupported call target.");
    }

    private bool TryEvalBuiltinFunction(
        string name,
        Dictionary<string, VerdandiValue> args,
        TextSpan span,
        out Signal signal)
    {
        switch (name)
        {
            case "Array":
                {
                    if (!args.TryGetValue("length", out var lenVal) || !TryAsInt64(UnwrapBorrow(lenVal), out var len) || len < 0 || len > int.MaxValue)
                    {
                        signal = Signal.Abort(RuntimeEffect.ContractViolation("Array", "Array length must be a non-negative i32.", span));
                        return true;
                    }

                    var fill = args.TryGetValue("fill", out var fv) ? UnwrapBorrow(fv)! : new IntValue(0, PrimitiveType.I32);
                    var arr = new VerdandiValue[(int)len];
                    for (var i = 0; i < arr.Length; i++)
                    {
                        arr[i] = fill.CloneForValueCopy();
                    }

                    signal = Signal.Normal(new ArrayValue(fill.RuntimeType, arr, isMutable: true));
                    return true;
                }

            case "Later":
                {
                    var promise = _actorRuntime.CreateLater(AnyType.Instance);
                    _trace?.Record(_steps, TraceEventKind.LaterCreate, $"Later#{promise.Id}");
                    signal = Signal.Normal(promise);
                    return true;
                }

            case "freeze":
                {
                    if (args.TryGetValue("value", out var fv) && UnwrapBorrow(fv) is StructValue sv)
                    {
                        var frozen = (StructValue)sv.CloneForValueCopy();
                        frozen.Freeze();
                        signal = Signal.Normal(frozen);
                        return true;
                    }

                    signal = Signal.Fail("freeze(value = ...) requires a struct value.");
                    return true;
                }

            case "DrainActors":
                signal = DrainActors(span);
                return true;

            default:
                signal = default;
                return false;
        }
    }

    private static Signal EvalArrayMethod(
        ArrayValue av,
        VerdandiValue? rawReceiver,
        string methodName,
        Dictionary<string, VerdandiValue> args,
        TextSpan span)
    {
        switch (methodName)
        {
            case "Len":
            case "len":
            case "length":
                return Signal.Normal(new IntValue(av.Length, PrimitiveType.I32));

            case "Get":
            case "get":
                {
                    var rawIdx = args.TryGetValue("index", out var idxVal) ? idxVal : (args.Count == 1 ? args.Values.First() : null);
                    if (rawIdx is null || !TryAsInt64(UnwrapBorrow(rawIdx), out var idx))
                    {
                        return Signal.Fail("Array.get requires integer 'index' argument.");
                    }

                    if (idx < 0 || idx >= av.Length)
                    {
                        return Signal.Abort(RuntimeEffect.ContractViolation(
                            "Array.get",
                            string.Format(CultureInfo.InvariantCulture, "Index {0} out of bounds for length {1}.", idx, av.Length),
                            span));
                    }

                    return Signal.Normal(av.GetAt((int)idx));
                }

            case "Set":
            case "set":
                {
                    if (!av.IsMutable || rawReceiver is BorrowRefValue { IsMutable: false })
                    {
                        return Signal.Fail("Cannot call 'Array.set' on an immutable array or immutable borrow.");
                    }

                    if (!args.TryGetValue("index", out var idxVal) || !TryAsInt64(UnwrapBorrow(idxVal), out var idx))
                    {
                        return Signal.Fail("Array.set requires integer 'index' argument.");
                    }

                    if (!args.TryGetValue("value", out var val))
                    {
                        return Signal.Fail("Array.set requires 'value' argument.");
                    }

                    if (idx < 0 || idx >= av.Length)
                    {
                        return Signal.Abort(RuntimeEffect.ContractViolation(
                            "Array.set",
                            string.Format(CultureInfo.InvariantCulture, "Index {0} out of bounds for length {1}.", idx, av.Length),
                            span));
                    }

                    av.SetAt((int)idx, UnwrapBorrow(val)!.CloneForValueCopy());
                    return Signal.Normal(NoneValue.Instance);
                }

            case "Slice":
            case "slice":
                {
                    if (!args.TryGetValue("start", out var startVal) || !TryAsInt64(UnwrapBorrow(startVal), out var start)
                        || !args.TryGetValue("length", out var lenVal) || !TryAsInt64(UnwrapBorrow(lenVal), out var len))
                    {
                        return Signal.Fail("Array.slice requires integer 'start' and 'length' arguments.");
                    }

                    if (start < 0 || len < 0 || start + len > av.Length)
                    {
                        return Signal.Abort(RuntimeEffect.ContractViolation(
                            "Array.slice",
                            string.Format(CultureInfo.InvariantCulture, "Slice [{0}..+{1}] out of bounds for length {2}.", start, len, av.Length),
                            span));
                    }

                    return Signal.Normal(av.Slice((int)start, (int)len));
                }

            default:
                return Signal.Fail($"Unknown method '{methodName}' on Array.");
        }
    }

    private static Signal EvalStringMethod(
        StringValue sv,
        string methodName,
        Dictionary<string, VerdandiValue> args,
        TextSpan span)
    {
        switch (methodName)
        {
            case "len":
            case "length":
            case "ByteLen":
                return Signal.Normal(new IntValue(Encoding.UTF8.GetByteCount(sv.Value), PrimitiveType.I32));

            case "ByteAt":
                {
                    var rawIdx = args.TryGetValue("index", out var idxVal) ? idxVal : (args.Count == 1 ? args.Values.First() : null);
                    if (rawIdx is null || !TryAsInt64(UnwrapBorrow(rawIdx), out var idx))
                    {
                        return Signal.Fail("string.ByteAt requires integer 'index' argument.");
                    }

                    var utf8 = Encoding.UTF8.GetBytes(sv.Value);
                    if (idx < 0 || idx >= utf8.Length)
                    {
                        return Signal.Abort(RuntimeEffect.ContractViolation(
                            "string.ByteAt",
                            string.Format(CultureInfo.InvariantCulture, "Byte index {0} out of bounds for byte length {1}.", idx, utf8.Length),
                            span));
                    }

                    return Signal.Normal(new UIntValue(utf8[(int)idx], PrimitiveType.U8));
                }

            case "Slice":
                {
                    if (!args.TryGetValue("start", out var startVal) || !TryAsInt64(UnwrapBorrow(startVal), out var start)
                        || !args.TryGetValue("length", out var lenVal) || !TryAsInt64(UnwrapBorrow(lenVal), out var len))
                    {
                        return Signal.Fail("string.Slice requires integer 'start' and 'length' arguments.");
                    }

                    var utf8 = Encoding.UTF8.GetBytes(sv.Value);
                    if (start < 0 || len < 0 || start + len > utf8.Length)
                    {
                        return Signal.Abort(RuntimeEffect.ContractViolation(
                            "string.Slice",
                            string.Format(CultureInfo.InvariantCulture, "Byte slice [{0}..+{1}] out of bounds for byte length {2}.", start, len, utf8.Length),
                            span));
                    }

                    return Signal.Normal(new StringValue(Encoding.UTF8.GetString(utf8, (int)start, (int)len)));
                }

            case "Concat":
                {
                    var rawOther = args.TryGetValue("other", out var oVal) ? oVal : (args.Count == 1 ? args.Values.First() : null);
                    if (UnwrapBorrow(rawOther) is not StringValue otherStr)
                    {
                        return Signal.Fail("string.Concat requires string 'other' argument.");
                    }

                    return Signal.Normal(new StringValue(string.Concat(sv.Value, otherStr.Value)));
                }

            default:
                return Signal.Fail($"Unknown method '{methodName}' on string.");
        }
    }

    private Signal EvalLaterMethod(
        LaterValue lv,
        string methodName,
        Dictionary<string, VerdandiValue> args,
        TextSpan span)
    {
        switch (methodName)
        {
            case "Fill":
            case "fill":
                {
                    if (!args.TryGetValue("value", out var val))
                    {
                        return Signal.Fail("Later.Fill requires 'value' argument.");
                    }

                    if (!lv.TryFill(UnwrapBorrow(val)!))
                    {
                        return Signal.Fail($"Later#{lv.Id} has already been fulfilled.");
                    }

                    _trace?.Record(_steps, TraceEventKind.LaterFill, $"Later#{lv.Id}");
                    return Signal.Normal(NoneValue.Instance);
                }

            case "Read":
            case "read":
            case "Await":
            case "await":
                {
                    if (!lv.IsFulfilled && _actorRuntime.HasPendingMessages)
                    {
                        var drain = DrainActorsUntil(lv, span);
                        if (drain.IsAbrupt)
                        {
                            return drain;
                        }
                    }

                    if (!lv.TryConsume(out var fulfilled))
                    {
                        return Signal.Fail($"Later#{lv.Id} cannot be read (unfulfilled deadlock or already consumed).");
                    }

                    _trace?.Record(_steps, TraceEventKind.LaterRead, $"Later#{lv.Id}");
                    return Signal.Normal(fulfilled);
                }

            case "IsReady":
            case "is_ready":
                return Signal.Normal(BoolValue.From(lv.IsFulfilled));

            default:
                return Signal.Fail($"Unknown method '{methodName}' on Later[T].");
        }
    }

    private Signal EvalActorMethodCall(
        ActorHandleValue actorHandle,
        string methodName,
        Dictionary<string, VerdandiValue> args,
        TextSpan span)
    {
        if (!_program.ActorsByQualifiedName.TryGetValue(actorHandle.Instance.QualifiedName, out var actorDef)
            || !actorDef.Methods.TryGetValue(methodName, out var method))
        {
            return Signal.Fail($"Method '{methodName}' not found on actor '{actorHandle.Instance.QualifiedName}'.");
        }

        // Fire-and-forget / async mailbox enqueue when method returns None.
        if (method.ReturnType is NoneType)
        {
            actorHandle.Instance.Enqueue(new ActorMessage(methodName, args, ReplyPromise: null));
            _trace?.Record(_steps, TraceEventKind.ActorEnqueue, $"{actorDef.Name}#{actorHandle.Instance.Id}.{methodName}");
            return Signal.Normal(NoneValue.Instance);
        }

        // Synchronous request/response via internal Later[T] promise + deterministic mailbox drain.
        var reply = _actorRuntime.CreateLater(method.ReturnType);
        actorHandle.Instance.Enqueue(new ActorMessage(methodName, args, reply));
        _trace?.Record(_steps, TraceEventKind.ActorEnqueue, $"{actorDef.Name}#{actorHandle.Instance.Id}.{methodName}");

        var drain = DrainActorsUntil(reply, span);
        if (drain.IsAbrupt)
        {
            return drain;
        }

        if (!reply.TryConsume(out var val))
        {
            return Signal.Fail($"Actor call '{actorDef.Name}.{methodName}' did not produce a reply.");
        }

        return Signal.Normal(val);
    }

    private Signal DrainActors(TextSpan span) => DrainActorsUntil(target: null, span);

    private Signal DrainActorsUntil(LaterValue? target, TextSpan span)
    {
        while ((target is null || !target.IsFulfilled) && _actorRuntime.TryDequeueNext(out var actor, out var msg))
        {
            if (actor is null || msg is null)
            {
                break;
            }

            if (!_program.ActorsByQualifiedName.TryGetValue(actor.QualifiedName, out var actorDef)
                || !actorDef.Methods.TryGetValue(msg.MethodName, out var method))
            {
                return Signal.Fail($"Actor method '{actor.QualifiedName}.{msg.MethodName}' not found during mailbox drain.");
            }

            _trace?.Record(_steps, TraceEventKind.ActorProcess, $"{actorDef.Name}#{actor.Id}.{msg.MethodName}");
            var handle = new ActorHandleValue(actor);
            var argCopy = new Dictionary<string, VerdandiValue>(msg.Arguments, StringComparer.Ordinal);
            var sig = InvokeFunction(method, handle, argCopy, skipNeedsChecks: false, span);
            if (sig.IsAbrupt)
            {
                return sig;
            }

            if (msg.ReplyPromise is not null)
            {
                msg.ReplyPromise.TryFill(sig.Value ?? NoneValue.Instance);
            }
        }

        return Signal.Normal(NoneValue.Instance);
    }

    private Signal EvalPerform(IrPerform pf, EvalScope scope, FrameContext ctx)
    {
        var evaluated = new List<KeyValuePair<string, VerdandiValue>>(pf.Arguments.Count);
        foreach (var arg in pf.Arguments)
        {
            var vSig = EvalExpr(arg.Value, scope, ctx);
            if (vSig.IsAbrupt)
            {
                return vSig;
            }

            evaluated.Add(new KeyValuePair<string, VerdandiValue>(arg.Name ?? "arg", vSig.Value ?? NoneValue.Instance));
        }

        var eff = new RuntimeEffect(pf.EffectName, pf.OpName, evaluated, pf.Span);
        _trace?.Record(_steps, TraceEventKind.EffectPerform, eff.ToCanonicalString());
        return Signal.Abort(eff);
    }

    private Signal EvalHandle(IrHandle handle, EvalScope scope, FrameContext ctx)
    {
        var bodyScope = new EvalScope(scope);
        VerdandiValue lastVal = NoneValue.Instance;
        var bodySig = Signal.Normal();

        for (var i = 0; i < handle.Body.Count; i++)
        {
            bodySig = ExecStmt(handle.Body[i], bodyScope, ctx);
            if (bodySig.IsAbrupt)
            {
                break;
            }

            if (bodySig.Value is not null)
            {
                lastVal = bodySig.Value;
            }
        }

        if (bodyScope.Defers is { Count: > 0 })
        {
            var deferSig = RunScopeDefers(bodyScope, isAbort: bodySig.Kind == SignalKind.Effect, ctx);
            if (deferSig.Kind is SignalKind.Error or SignalKind.Effect)
            {
                bodySig = deferSig;
            }
        }

        if (bodySig.Kind == SignalKind.Normal)
        {
            return Signal.Normal(lastVal);
        }

        if (bodySig.Kind != SignalKind.Effect || bodySig.Effect is null)
        {
            return bodySig;
        }

        var effect = bodySig.Effect;
        foreach (var clause in handle.Clauses)
        {
            if (string.Equals(clause.EffectName, effect.EffectName, StringComparison.Ordinal)
                && string.Equals(clause.OpName, effect.OpName, StringComparison.Ordinal))
            {
                _trace?.Record(_steps, TraceEventKind.EffectHandle, $"{clause.EffectName}.{clause.OpName}");
                var clauseScope = new EvalScope(scope);
                var usedArgs = new bool[effect.Arguments.Count];
                var boundParams = new bool[clause.ParamNames.Count];

                // First pass: bind handler parameters matching effect argument names.
                for (var i = 0; i < clause.ParamNames.Count; i++)
                {
                    var pName = clause.ParamNames[i];
                    for (var j = 0; j < effect.Arguments.Count; j++)
                    {
                        if (!usedArgs[j] && string.Equals(effect.Arguments[j].Key, pName, StringComparison.Ordinal))
                        {
                            clauseScope.Slots[pName] = new VarSlot(effect.Arguments[j].Value.CloneForValueCopy(), isVar: false);
                            usedArgs[j] = true;
                            boundParams[i] = true;
                            break;
                        }
                    }
                }

                // Second pass: fall back to declared-parameter order for renamed handler bindings.
                var nextArg = 0;
                for (var i = 0; i < clause.ParamNames.Count; i++)
                {
                    if (boundParams[i])
                    {
                        continue;
                    }

                    while (nextArg < usedArgs.Length && usedArgs[nextArg])
                    {
                        nextArg++;
                    }

                    var pVal = nextArg < effect.Arguments.Count
                        ? effect.Arguments[nextArg++].Value.CloneForValueCopy()
                        : NoneValue.Instance;
                    clauseScope.Slots[clause.ParamNames[i]] = new VarSlot(pVal, isVar: false);
                }

                var clauseSig = ExecStmtBlock(clause.Body, clauseScope, ctx);
                if (clauseSig.Kind == SignalKind.Return)
                {
                    return Signal.Normal(clauseSig.Value ?? NoneValue.Instance);
                }

                if (clauseSig.Kind == SignalKind.Normal)
                {
                    return Signal.Normal(clauseSig.Value ?? NoneValue.Instance);
                }

                return clauseSig;
            }
        }

        return bodySig;
    }

    private static VerdandiValue? UnwrapBorrow(VerdandiValue? value)
    {
        while (value is BorrowRefValue br)
        {
            value = br.ReadValue();
        }

        return value;
    }

    private static bool TryAsInt64(VerdandiValue? value, out long result)
    {
        switch (value)
        {
            case IntValue iv:
                result = iv.Value;
                return true;
            case UIntValue uv when uv.Value <= long.MaxValue:
                result = (long)uv.Value;
                return true;
            default:
                result = 0;
                return false;
        }
    }
}
