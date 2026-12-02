using Verdandi.Frontend.Lexer;
using Verdandi.Frontend.TypeCheck;
using Verdandi.Interpreter.Eval;
using Verdandi.Interpreter.Ir;
using Verdandi.Interpreter.Trace;
using Xunit;

namespace Verdandi.Interpreter.Tests;

public sealed class InterpreterCoverageAndEdgeCasesTests
{
    [Fact]
    public void Evaluator_CharLiteralWildcardLocalTypeAliasAndNestedHandlers_WorkCorrectly()
    {
        const string source = """
            effect InnerErr
            has
                op Boom code : i32 yields Never
            end

            effect OuterErr
            has
                op Fail msg : string yields Never
            end

            func Trigger
                which : i32
            yields i32
            does InnerErr, OuterErr
                typealias Num = i32
                let _ : Num = 99
                if which == 1 then
                    perform InnerErr.Boom(code = 7)
                elsif which == 2 then
                    perform OuterErr.Fail(msg = "outer")
                end
                ret 10
            end

            func Main yields (u32, i32, i32, i32)
                let ch = 'A'
                let r1 = handle
                    let inner = handle
                        Trigger(which = 1)
                    on InnerErr.Boom(code) then
                        ret code + 100
                    end
                    inner
                on OuterErr.Fail(msg) then
                    ret -1
                end
                let r2 = handle
                    let inner = handle
                        Trigger(which = 2)
                    on InnerErr.Boom(code) then
                        ret 0
                    end
                    inner
                on OuterErr.Fail(msg) then
                    ret 200
                end
                let r3 = handle
                    defer
                        let x = 1
                    end
                    Trigger(which = 0)
                on InnerErr.Boom(code) then
                    ret -3
                on OuterErr.Fail(msg) then
                    ret -2
                end
                ret (ch, r1, r2, r3)
            end
            """;

        var result = VerdandiInterpreter.CompileAndRun(source);
        Assert.True(result.Succeeded, result.ToCanonicalOutcome());
        var tup = Assert.IsType<TupleValue>(result.Value);
        Assert.Equal((ulong)'A', Assert.IsType<UIntValue>(tup.Elements[0]).Value);
        Assert.Equal(107, Assert.IsType<IntValue>(tup.Elements[1]).Value);
        Assert.Equal(200, Assert.IsType<IntValue>(tup.Elements[2]).Value);
        Assert.Equal(10, Assert.IsType<IntValue>(tup.Elements[3]).Value);
    }

    [Fact]
    public void Evaluator_LoopEarlyReturnMatchIdentAndArrayErrorBounds_WorkCorrectly()
    {
        const string source = """
            func FindFirst
                limit : i32
            yields i32
                for i in 0..limit do
                    defer
                        let _ = i
                    end
                    if i == 3 then
                        ret i * 10
                    end
                end
                ret -1
            end

            func WhileReturn
                n : i32
            yields i32
                var i = 0
                while i < n do
                    if i == 4 then
                        ret 44
                    end
                    i = i + 1
                end
                ret 0
            end

            func MatchWildcard
                v : (i32 | string)
            yields Any
                match v
                    case _ then
                        ret v
                end
            end

            func ArrayBounds yields (Any, Any, Any)
                let neg = handle
                    Array(length = -1, fill = 0)
                on ContractViolation.Throw(err) then
                    ret 1
                end
                let arr = Array(length = 2, fill = 5)
                let badSet = handle
                    arr.set(index = 5, value = 1)
                on ContractViolation.Throw(err) then
                    ret 2
                end
                let badSlice = handle
                    arr.slice(start = 1, length = 5)
                on ContractViolation.Throw(err) then
                    ret 3
                end
                ret (neg, badSet, badSlice)
            end

            func Main yields (i32, i32, Any, (Any, Any, Any))
                ret (FindFirst(limit = 10), WhileReturn(n = 10), MatchWildcard(v = 7), ArrayBounds())
            end
            """;

        var result = VerdandiInterpreter.CompileAndRun(source);
        Assert.True(result.Succeeded, result.ToCanonicalOutcome());
        var tup = Assert.IsType<TupleValue>(result.Value);
        Assert.Equal(30, Assert.IsType<IntValue>(tup.Elements[0]).Value);
        Assert.Equal(44, Assert.IsType<IntValue>(tup.Elements[1]).Value);
        Assert.Equal(7, Assert.IsType<IntValue>(tup.Elements[2]).Value);
        var bounds = Assert.IsType<TupleValue>(tup.Elements[3]);
        Assert.Equal(1, Assert.IsType<IntValue>(bounds.Elements[0]).Value);
        Assert.Equal(2, Assert.IsType<IntValue>(bounds.Elements[1]).Value);
        Assert.Equal(3, Assert.IsType<IntValue>(bounds.Elements[2]).Value);
    }

    [Fact]
    public void Evaluator_AllArithmeticOperatorsAndFloatAndUnsignedEdgeCases_WorkCorrectly()
    {
        const string source = """
            func FloatOps
                a : f64
                b : f64
                c : f32
            yields (f64, f64, f64, f64, f64, f64, bool, f32)
                ret (a + b, a - b, a * b, a / b, a % b, -a, a == b, -c)
            end

            func UnsignedOps
                a : u16
                b : u16
            yields (u16, u16, u16, u16, u16, bool, bool)
                ret (a + b, a - b, a * b, a / b, a % b, a <= b, a >= b)
            end

            func SignedModZero
                a : i32
                b : i32
            yields i32
                ret a % b
            end

            func UnsignedDivZero
                a : u16
                b : u16
            yields u16
                ret a / b
            end

            func SignedModMinNegOne
                a : i16
                b : i16
            yields i16
                ret a % b
            end
            """;

        var program = VerdandiInterpreter.CompileAndLower(source, loweringOptions: new IrLoweringOptions(EmitDupEraMarkers: false));

        var rFloat = VerdandiInterpreter.Run(program, "FloatOps", new Dictionary<string, VerdandiValue>(StringComparer.Ordinal)
        {
            ["a"] = new FloatValue(7.5, PrimitiveType.F64),
            ["b"] = new FloatValue(2.5, PrimitiveType.F64),
            ["c"] = new FloatValue(3.0, PrimitiveType.F32),
        });
        Assert.True(rFloat.Succeeded, rFloat.ToCanonicalOutcome());
        var ft = Assert.IsType<TupleValue>(rFloat.Value);
        Assert.Equal(10.0, Assert.IsType<FloatValue>(ft.Elements[0]).Value);
        Assert.Equal(5.0, Assert.IsType<FloatValue>(ft.Elements[1]).Value);
        Assert.Equal(18.75, Assert.IsType<FloatValue>(ft.Elements[2]).Value);
        Assert.Equal(3.0, Assert.IsType<FloatValue>(ft.Elements[3]).Value);
        Assert.Equal(0.0, Assert.IsType<FloatValue>(ft.Elements[4]).Value);
        Assert.Equal(-7.5, Assert.IsType<FloatValue>(ft.Elements[5]).Value);
        Assert.False(Assert.IsType<BoolValue>(ft.Elements[6]).Value);
        Assert.Equal(-3.0, Assert.IsType<FloatValue>(ft.Elements[7]).Value);

        var rUnsigned = VerdandiInterpreter.Run(program, "UnsignedOps", new Dictionary<string, VerdandiValue>(StringComparer.Ordinal)
        {
            ["a"] = new UIntValue(15, PrimitiveType.U16),
            ["b"] = new UIntValue(4, PrimitiveType.U16),
        });
        Assert.True(rUnsigned.Succeeded, rUnsigned.ToCanonicalOutcome());
        var ut = Assert.IsType<TupleValue>(rUnsigned.Value);
        Assert.Equal(19UL, Assert.IsType<UIntValue>(ut.Elements[0]).Value);
        Assert.Equal(11UL, Assert.IsType<UIntValue>(ut.Elements[1]).Value);
        Assert.Equal(60UL, Assert.IsType<UIntValue>(ut.Elements[2]).Value);
        Assert.Equal(3UL, Assert.IsType<UIntValue>(ut.Elements[3]).Value);
        Assert.Equal(3UL, Assert.IsType<UIntValue>(ut.Elements[4]).Value);
        Assert.False(Assert.IsType<BoolValue>(ut.Elements[5]).Value);
        Assert.True(Assert.IsType<BoolValue>(ut.Elements[6]).Value);

        var rMod0 = VerdandiInterpreter.Run(program, "SignedModZero", new Dictionary<string, VerdandiValue>(StringComparer.Ordinal)
        {
            ["a"] = new IntValue(10, PrimitiveType.I32),
            ["b"] = new IntValue(0, PrimitiveType.I32),
        });
        Assert.Equal("DivByZero", rMod0.UnhandledEffect?.EffectName);

        var rUDiv0 = VerdandiInterpreter.Run(program, "UnsignedDivZero", new Dictionary<string, VerdandiValue>(StringComparer.Ordinal)
        {
            ["a"] = new UIntValue(10, PrimitiveType.U16),
            ["b"] = new UIntValue(0, PrimitiveType.U16),
        });
        Assert.Equal("DivByZero", rUDiv0.UnhandledEffect?.EffectName);

        var rModOverflow = VerdandiInterpreter.Run(program, "SignedModMinNegOne", new Dictionary<string, VerdandiValue>(StringComparer.Ordinal)
        {
            ["a"] = new IntValue(short.MinValue, PrimitiveType.I16),
            ["b"] = new IntValue(-1, PrimitiveType.I16),
        });
        Assert.Equal("Overflow", rModOverflow.UnhandledEffect?.EffectName);
    }

    [Fact]
    public void Evaluator_DrainActorsAndLaterDoubleFillAndBorrowSelf_WorkCorrectly()
    {
        const string source = """
            struct Holder
            has
                val : i32 = 5

                func ReadViaBorrow yields i32
                    borrow val as r do
                        let _ = r
                    end
                    ret val
                end
            end

            func Main yields (i32, None)
                let h = Holder with val = 9 end
                let v = h.ReadViaBorrow()
                DrainActors()
                ret (v, None)
            end
            """;

        var res = VerdandiInterpreter.CompileAndRun(source);
        Assert.True(res.Succeeded, res.ToCanonicalOutcome());
        var tup = Assert.IsType<TupleValue>(res.Value);
        Assert.Equal(9, Assert.IsType<IntValue>(tup.Elements[0]).Value);

        const string doubleFill = """
            func Main yields None
                let p = Later()
                p.Fill(value = 1)
                p.Fill(value = 2)
                ret
            end
            """;
        var rDoubleFill = VerdandiInterpreter.CompileAndRun(doubleFill);
        Assert.False(rDoubleFill.Succeeded);
        Assert.Contains("already been fulfilled", rDoubleFill.RuntimeError, StringComparison.Ordinal);
    }

    [Fact]
    public void ValuesRuntimeEffectAndDeterminismCompare_CoverAllMethodsAndBranches()
    {
        // IntValue / UIntValue / FloatValue / BoolValue / StringValue / NoneValue / RangeValue
        Assert.Throws<ArgumentException>(() => new IntValue(1, PrimitiveType.U32));
        Assert.Throws<ArgumentException>(() => new UIntValue(1, PrimitiveType.I32));
        Assert.Throws<ArgumentException>(() => new FloatValue(1.0, PrimitiveType.I32));
        Assert.False(IntValue.IsInRange(200, PrimitiveType.I8));
        Assert.True(IntValue.IsInRange(100, PrimitiveType.I16));
        Assert.True(IntValue.IsInRange(100, PrimitiveType.I32));
        Assert.True(IntValue.IsInRange(100, PrimitiveType.I64));
        Assert.False(IntValue.IsInRange(0, PrimitiveType.Bool));
        Assert.Equal(sbyte.MinValue, IntValue.MinValueFor(PrimitiveType.I8));
        Assert.Equal(short.MinValue, IntValue.MinValueFor(PrimitiveType.I16));
        Assert.Equal(int.MinValue, IntValue.MinValueFor(PrimitiveType.I32));
        Assert.Equal(long.MinValue, IntValue.MinValueFor(PrimitiveType.I64));
        Assert.Throws<ArgumentException>(() => IntValue.MinValueFor(PrimitiveType.Bool));

        Assert.False(UIntValue.IsInRange(300, PrimitiveType.U8));
        Assert.True(UIntValue.IsInRange(300, PrimitiveType.U16));
        Assert.True(UIntValue.IsInRange(300, PrimitiveType.U32));
        Assert.True(UIntValue.IsInRange(300, PrimitiveType.U64));
        Assert.False(UIntValue.IsInRange(0, PrimitiveType.Bool));

        // TupleValue equality & canonical
        var t1 = new TupleValue([new IntValue(1, PrimitiveType.I32), new StringValue("a")]);
        var t2 = new TupleValue([new IntValue(1, PrimitiveType.I32), new StringValue("a")]);
        var t3 = new TupleValue([new IntValue(2, PrimitiveType.I32), new StringValue("a")]);
        Assert.True(t1.ValueEquals(t2));
        Assert.False(t1.ValueEquals(t3));
        Assert.False(t1.ValueEquals(NoneValue.Instance));
        Assert.Equal("(1:i32, \"a\")", t1.ToCanonicalString());

        // StructValue equality, canonical, freeze, immutable field protection
        var sv1 = new StructValue(
            "m.S",
            isMutable: true,
            isLinear: false,
            new Dictionary<string, VerdandiValue>(StringComparer.Ordinal)
            {
                ["a"] = new IntValue(1, PrimitiveType.I32),
                ["b"] = BoolValue.True,
            },
            new HashSet<string>(StringComparer.Ordinal) { "a" });
        var sv2 = new StructValue(
            "m.S",
            isMutable: false,
            isLinear: false,
            new Dictionary<string, VerdandiValue>(StringComparer.Ordinal)
            {
                ["a"] = new IntValue(1, PrimitiveType.I32),
                ["b"] = BoolValue.True,
            },
            new HashSet<string>(StringComparer.Ordinal));
        Assert.True(sv1.ValueEquals(sv2));
        Assert.False(sv1.ValueEquals(NoneValue.Instance));
        Assert.False(sv1.TrySetField("a", new IntValue(2, PrimitiveType.I32)));
        Assert.True(sv1.TrySetField("b", BoolValue.False));
        Assert.False(sv1.ValueEquals(sv2));
        Assert.Contains("mut m.S{", sv1.ToCanonicalString(), StringComparison.Ordinal);
        sv1.Freeze();
        Assert.False(sv1.TrySetField("b", BoolValue.True));
        Assert.StartsWith("m.S{", sv1.ToCanonicalString(), StringComparison.Ordinal);

        // SingletonValue equality & canonical
        var sg1 = new SingletonValue("m.Only", isLinear: false, new Dictionary<string, VerdandiValue>(StringComparer.Ordinal));
        var sg2 = new SingletonValue("m.Only", isLinear: false, new Dictionary<string, VerdandiValue>(StringComparer.Ordinal));
        Assert.True(sg1.ValueEquals(sg2));
        Assert.False(sg1.ValueEquals(NoneValue.Instance));
        Assert.Equal("m.Only", sg1.ToCanonicalString());

        // LaterValue equality, canonical, pending/fulfilled/consumed
        var lv1 = new LaterValue(1, PrimitiveType.I32);
        var lv2 = new LaterValue(2, PrimitiveType.I32);
        Assert.True(lv1.ValueEquals(lv1));
        Assert.False(lv1.ValueEquals(lv2));
        Assert.Contains("pending", lv1.ToCanonicalString(), StringComparison.Ordinal);
        Assert.False(lv1.TryConsume(out _));
        Assert.True(lv1.TryFill(new IntValue(9, PrimitiveType.I32)));
        Assert.False(lv1.TryFill(new IntValue(10, PrimitiveType.I32)));
        Assert.Contains("9:i32", lv1.ToCanonicalString(), StringComparison.Ordinal);
        Assert.True(lv1.TryConsume(out var consumed));
        Assert.Equal(9, Assert.IsType<IntValue>(consumed).Value);
        Assert.False(lv1.TryConsume(out _));

        // ActorInstance & ActorHandleValue
        var actorRt = new ActorRuntime();
        var ah1 = actorRt.CreateActor("m.Act", new Dictionary<string, VerdandiValue>(StringComparer.Ordinal) { ["x"] = new IntValue(1, PrimitiveType.I32) });
        var ah2 = actorRt.CreateActor("m.Act", new Dictionary<string, VerdandiValue>(StringComparer.Ordinal));
        Assert.Equal(2, actorRt.ActorCount);
        Assert.True(ah1.ValueEquals(ah1));
        Assert.False(ah1.ValueEquals(ah2));
        Assert.Contains("Actor<m.Act>#1", ah1.ToCanonicalString(), StringComparison.Ordinal);
        Assert.False(ah1.Instance.TrySetField("missing", NoneValue.Instance));

        // BorrowRefValue
        VerdandiValue slot = new IntValue(3, PrimitiveType.I32);
        var mutBorrow = new BorrowRefValue(() => slot, v => slot = v, isMutable: true, "slot");
        var immBorrow = new BorrowRefValue(() => slot, null, isMutable: false, "slot");
        Assert.Equal("3:i32", mutBorrow.ToCanonicalString());
        Assert.True(mutBorrow.ValueEquals(immBorrow));
        Assert.True(mutBorrow.ValueEquals(new IntValue(3, PrimitiveType.I32)));
        Assert.True(mutBorrow.TryWriteValue(new IntValue(4, PrimitiveType.I32)));
        Assert.False(immBorrow.TryWriteValue(new IntValue(5, PrimitiveType.I32)));
        Assert.Equal(4, Assert.IsType<IntValue>(immBorrow.ReadValue()).Value);

        // RuntimeEffect formatting
        var eff = new RuntimeEffect(
            "Net",
            "Timeout",
            [
                new KeyValuePair<string, VerdandiValue>("host", new StringValue("local")),
                new KeyValuePair<string, VerdandiValue>("ms", new IntValue(500, PrimitiveType.I32)),
            ],
            new TextSpan(0, 1, 1, 1));
        Assert.Equal("Net.Timeout(host=\"local\", ms=500:i32)", eff.ToCanonicalString());
        Assert.Contains("Net.Timeout", eff.ToString(), StringComparison.Ordinal);
        var errEff = RuntimeEffect.Error(new StringValue("bad"), default);
        Assert.Equal("Error.Throw(err=\"bad\")", errEff.ToCanonicalString());

        // DeterminismVerifier validation & CompareRun mismatch branches
        var prog = VerdandiInterpreter.CompileAndLower("func Main yields i32\n    ret 1\nend");
        Assert.Throws<ArgumentOutOfRangeException>(() => DeterminismVerifier.Verify(prog, runs: 1));

        var traceA = new ExecutionTrace();
        traceA.Record(1, TraceEventKind.FuncEnter, "Main");
        var traceB = new ExecutionTrace();
        traceB.Record(1, TraceEventKind.FuncEnter, "Other");

        var resOk = new EvalResult(new IntValue(1, PrimitiveType.I32), null, null, 5, traceA);
        var resDiffVal = new EvalResult(new IntValue(2, PrimitiveType.I32), null, null, 5, traceA);
        var resDiffSteps = new EvalResult(new IntValue(1, PrimitiveType.I32), null, null, 9, traceA);
        var resDiffTrace = new EvalResult(new IntValue(1, PrimitiveType.I32), null, null, 5, traceB);

        var hashA = traceA.ComputeSha256Hex();
        Assert.Null(DeterminismVerifier.CompareRun("OK:1:i32", 5, hashA, resOk, 2));
        Assert.Contains("outcome", DeterminismVerifier.CompareRun("OK:1:i32", 5, hashA, resDiffVal, 2), StringComparison.Ordinal);
        Assert.Contains("step count", DeterminismVerifier.CompareRun("OK:1:i32", 5, hashA, resDiffSteps, 2), StringComparison.Ordinal);
        Assert.Contains("trace hash", DeterminismVerifier.CompareRun("OK:1:i32", 5, hashA, resDiffTrace, 2), StringComparison.Ordinal);
    }

    [Fact]
    public void Evaluator_DependentWhereNeedsParameterCoercionAndAbortInHandleDefer_WorkCorrectly()
    {
        const string source = """
            struct Window
            where
                n : i32
            needs
                n >= 0
            has
                label : string = "win"
            end

            func EchoI8
                x : i8
            yields i8
                ret x
            end

            func EchoU8
                x : u8
            yields u8
                ret x
            end

            func EchoF32
                x : f32
            yields f32
                ret x
            end

            func MakeWindow yields string
                let w = Window[n = 4] with end
                ret w.label
            end

            func DeferAbortInHandle yields i32
                let r = handle
                    defer
                        let _ = 1
                    end
                    errdefer
                        let _ = 2
                    end
                    throw "fail"
                on Error.Throw(err) then
                    ret 55
                end
                ret r
            end

            func EmptyRangeAndArrayEarlyRet yields (i32, Any)
                var count = 0
                for i in 5..5 do
                    count = count + 1
                end
                let arr = Array(length = 3, fill = 9)
                for item in arr do
                    ret (count, item)
                end
                ret (count, 0)
            end
            """;

        var program = VerdandiInterpreter.CompileAndLower(source);

        // Coercion from i32 -> i8 (in range and overflow), i32 -> u8 (in range and overflow), f64 -> f32
        var rI8Ok = VerdandiInterpreter.Run(program, "EchoI8", new Dictionary<string, VerdandiValue>(StringComparer.Ordinal) { ["x"] = new IntValue(42, PrimitiveType.I32) });
        Assert.True(rI8Ok.Succeeded);
        Assert.Equal(PrimitiveType.I8, Assert.IsType<IntValue>(rI8Ok.Value).IntType);

        var rI8Ov = VerdandiInterpreter.Run(program, "EchoI8", new Dictionary<string, VerdandiValue>(StringComparer.Ordinal) { ["x"] = new IntValue(500, PrimitiveType.I32) });
        Assert.Equal("Overflow", rI8Ov.UnhandledEffect?.EffectName);

        var rU8Ok = VerdandiInterpreter.Run(program, "EchoU8", new Dictionary<string, VerdandiValue>(StringComparer.Ordinal) { ["x"] = new IntValue(200, PrimitiveType.I32) });
        Assert.True(rU8Ok.Succeeded);
        Assert.Equal(PrimitiveType.U8, Assert.IsType<UIntValue>(rU8Ok.Value).IntType);

        var rU8Ov = VerdandiInterpreter.Run(program, "EchoU8", new Dictionary<string, VerdandiValue>(StringComparer.Ordinal) { ["x"] = new IntValue(-1, PrimitiveType.I32) });
        Assert.Equal("Overflow", rU8Ov.UnhandledEffect?.EffectName);

        var rU8FromU32 = VerdandiInterpreter.Run(program, "EchoU8", new Dictionary<string, VerdandiValue>(StringComparer.Ordinal) { ["x"] = new UIntValue(12, PrimitiveType.U32) });
        Assert.True(rU8FromU32.Succeeded);

        var rU8FromU32Ov = VerdandiInterpreter.Run(program, "EchoU8", new Dictionary<string, VerdandiValue>(StringComparer.Ordinal) { ["x"] = new UIntValue(999, PrimitiveType.U32) });
        Assert.Equal("Overflow", rU8FromU32Ov.UnhandledEffect?.EffectName);

        var rF32 = VerdandiInterpreter.Run(program, "EchoF32", new Dictionary<string, VerdandiValue>(StringComparer.Ordinal) { ["x"] = new FloatValue(1.25, PrimitiveType.F64) });
        Assert.True(rF32.Succeeded);
        Assert.Equal(PrimitiveType.F32, Assert.IsType<FloatValue>(rF32.Value).FloatType);

        // Missing required argument error
        var rMissing = VerdandiInterpreter.Run(program, "EchoI8");
        Assert.False(rMissing.Succeeded);
        Assert.Contains("Missing argument", rMissing.RuntimeError, StringComparison.Ordinal);

        // Struct with where param & default field
        var rWin = VerdandiInterpreter.Run(program, "MakeWindow");
        Assert.True(rWin.Succeeded, rWin.ToCanonicalOutcome());
        Assert.Equal("win", Assert.IsType<StringValue>(rWin.Value).Value);

        // Defer + errdefer inside handle body on abort
        var rDef = VerdandiInterpreter.Run(program, "DeferAbortInHandle");
        Assert.True(rDef.Succeeded, rDef.ToCanonicalOutcome());
        Assert.Equal(55, Assert.IsType<IntValue>(rDef.Value).Value);

        // Empty range + early return from array for-loop
        var rLoop = VerdandiInterpreter.Run(program, "EmptyRangeAndArrayEarlyRet");
        Assert.True(rLoop.Succeeded, rLoop.ToCanonicalOutcome());
        var lt = Assert.IsType<TupleValue>(rLoop.Value);
        Assert.Equal(0, Assert.IsType<IntValue>(lt.Elements[0]).Value);
        Assert.Equal(9, Assert.IsType<IntValue>(lt.Elements[1]).Value);
    }
}
