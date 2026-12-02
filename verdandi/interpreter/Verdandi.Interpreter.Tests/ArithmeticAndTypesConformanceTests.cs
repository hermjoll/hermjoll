using Verdandi.Frontend.TypeCheck;
using Verdandi.Interpreter.Eval;
using Verdandi.Interpreter.Ir;
using Xunit;

namespace Verdandi.Interpreter.Tests;

public sealed class ArithmeticAndTypesConformanceTests
{
    [Fact]
    public void Primitives_AllIntegerFloatBoolStringCharNone_EvaluateCorrectly()
    {
        const string source = """
            func EvalAll
                a : i8
                a2 : i8
                b : i16
                b2 : i16
                c : i32
                d : i64
                d2 : i64
                e : u8
                e2 : u8
                f : u16
                f2 : u16
                g : u32
                g2 : u32
                h : u64
                h2 : u64
                x : f32
                x2 : f32
                y : f64
            yields (i8, i16, i32, i64, u8, u16, u32, u64, f32, f64, bool, string, None)
                let flag : bool = not false
                let msg : string = "hello!"
                ret (a + a2, b - b2, c * 2, d / d2, e + e2, f - f2, g % g2, h * h2, x + x2, y * 2.0, flag, msg, None)
            end
            """;

        var args = new Dictionary<string, VerdandiValue>(StringComparer.Ordinal)
        {
            ["a"] = new IntValue(100, PrimitiveType.I8),
            ["a2"] = new IntValue(20, PrimitiveType.I8),
            ["b"] = new IntValue(1000, PrimitiveType.I16),
            ["b2"] = new IntValue(100, PrimitiveType.I16),
            ["c"] = new IntValue(100000, PrimitiveType.I32),
            ["d"] = new IntValue(1000000, PrimitiveType.I64),
            ["d2"] = new IntValue(10, PrimitiveType.I64),
            ["e"] = new UIntValue(200, PrimitiveType.U8),
            ["e2"] = new UIntValue(50, PrimitiveType.U8),
            ["f"] = new UIntValue(50000, PrimitiveType.U16),
            ["f2"] = new UIntValue(1000, PrimitiveType.U16),
            ["g"] = new UIntValue(100000, PrimitiveType.U32),
            ["g2"] = new UIntValue(97, PrimitiveType.U32),
            ["h"] = new UIntValue(1000000, PrimitiveType.U64),
            ["h2"] = new UIntValue(3, PrimitiveType.U64),
            ["x"] = new FloatValue(1.5, PrimitiveType.F32),
            ["x2"] = new FloatValue(0.5, PrimitiveType.F32),
            ["y"] = new FloatValue(2.25, PrimitiveType.F64),
        };

        var result = VerdandiInterpreter.CompileAndRun(source, entryFunction: "EvalAll", arguments: args);
        Assert.True(result.Succeeded, result.ToCanonicalOutcome());
        var tup = Assert.IsType<TupleValue>(result.Value);
        Assert.Equal(13, tup.Elements.Count);
        Assert.Equal(120, Assert.IsType<IntValue>(tup.Elements[0]).Value);
        Assert.Equal(PrimitiveType.I8, Assert.IsType<IntValue>(tup.Elements[0]).IntType);
        Assert.Equal(900, Assert.IsType<IntValue>(tup.Elements[1]).Value);
        Assert.Equal(200000, Assert.IsType<IntValue>(tup.Elements[2]).Value);
        Assert.Equal(100000, Assert.IsType<IntValue>(tup.Elements[3]).Value);
        Assert.Equal(250UL, Assert.IsType<UIntValue>(tup.Elements[4]).Value);
        Assert.Equal(PrimitiveType.U8, Assert.IsType<UIntValue>(tup.Elements[4]).IntType);
        Assert.Equal(49000UL, Assert.IsType<UIntValue>(tup.Elements[5]).Value);
        Assert.Equal(100000UL % 97UL, Assert.IsType<UIntValue>(tup.Elements[6]).Value);
        Assert.Equal(3000000UL, Assert.IsType<UIntValue>(tup.Elements[7]).Value);
        Assert.Equal(2.0, Assert.IsType<FloatValue>(tup.Elements[8]).Value);
        Assert.Equal(PrimitiveType.F32, Assert.IsType<FloatValue>(tup.Elements[8]).FloatType);
        Assert.Equal(4.5, Assert.IsType<FloatValue>(tup.Elements[9]).Value);
        Assert.True(Assert.IsType<BoolValue>(tup.Elements[10]).Value);
        Assert.Equal("hello!", Assert.IsType<StringValue>(tup.Elements[11]).Value);
        Assert.IsType<NoneValue>(tup.Elements[12]);
    }

    [Fact]
    public void CheckedArithmetic_SignedAndUnsignedOverflow_ThrowsOverflowEffect()
    {
        const string source = """
            func AddI8
                a : i8
                b : i8
            yields i8
                ret a + b
            end

            func SubU8
                a : u8
                b : u8
            yields u8
                ret a - b
            end

            func NegI8
                a : i8
            yields i8
                ret -a
            end

            func DivI8
                a : i8
                b : i8
            yields i8
                ret a / b
            end

            func MulI64
                a : i64
                b : i64
            yields i64
                ret a * b
            end

            func AddU64
                a : u64
                b : u64
            yields u64
                ret a + b
            end
            """;

        var program = VerdandiInterpreter.CompileAndLower(source);

        var r1 = VerdandiInterpreter.Run(program, "AddI8", new Dictionary<string, VerdandiValue>(StringComparer.Ordinal)
        {
            ["a"] = new IntValue(120, PrimitiveType.I8),
            ["b"] = new IntValue(20, PrimitiveType.I8),
        });
        Assert.False(r1.Succeeded);
        Assert.Equal("Overflow", r1.UnhandledEffect?.EffectName);
        Assert.Equal("Throw", r1.UnhandledEffect?.OpName);

        var r2 = VerdandiInterpreter.Run(program, "SubU8", new Dictionary<string, VerdandiValue>(StringComparer.Ordinal)
        {
            ["a"] = new UIntValue(5, PrimitiveType.U8),
            ["b"] = new UIntValue(10, PrimitiveType.U8),
        });
        Assert.False(r2.Succeeded);
        Assert.Equal("Overflow", r2.UnhandledEffect?.EffectName);

        var r3 = VerdandiInterpreter.Run(program, "NegI8", new Dictionary<string, VerdandiValue>(StringComparer.Ordinal)
        {
            ["a"] = new IntValue(sbyte.MinValue, PrimitiveType.I8),
        });
        Assert.False(r3.Succeeded);
        Assert.Equal("Overflow", r3.UnhandledEffect?.EffectName);

        var r4 = VerdandiInterpreter.Run(program, "DivI8", new Dictionary<string, VerdandiValue>(StringComparer.Ordinal)
        {
            ["a"] = new IntValue(sbyte.MinValue, PrimitiveType.I8),
            ["b"] = new IntValue(-1, PrimitiveType.I8),
        });
        Assert.False(r4.Succeeded);
        Assert.Equal("Overflow", r4.UnhandledEffect?.EffectName);

        var r5 = VerdandiInterpreter.Run(program, "MulI64", new Dictionary<string, VerdandiValue>(StringComparer.Ordinal)
        {
            ["a"] = new IntValue(long.MaxValue, PrimitiveType.I64),
            ["b"] = new IntValue(2, PrimitiveType.I64),
        });
        Assert.False(r5.Succeeded);
        Assert.Equal("Overflow", r5.UnhandledEffect?.EffectName);

        var r6 = VerdandiInterpreter.Run(program, "AddU64", new Dictionary<string, VerdandiValue>(StringComparer.Ordinal)
        {
            ["a"] = new UIntValue(ulong.MaxValue, PrimitiveType.U64),
            ["b"] = new UIntValue(1, PrimitiveType.U64),
        });
        Assert.False(r6.Succeeded);
        Assert.Equal("Overflow", r6.UnhandledEffect?.EffectName);
    }

    [Fact]
    public void CheckedArithmetic_DivAndModByZero_ThrowsDivByZeroEffectAndCanBeHandled()
    {
        const string unhandledDiv = """
            func Main yields i32
                let x = 42
                let z = 0
                ret x / z
            end
            """;

        var r1 = VerdandiInterpreter.CompileAndRun(unhandledDiv);
        Assert.False(r1.Succeeded);
        Assert.Equal("DivByZero", r1.UnhandledEffect?.EffectName);

        const string unhandledMod = """
            func ModU32
                x : u32
                z : u32
            yields u32
                ret x % z
            end
            """;

        var r2 = VerdandiInterpreter.CompileAndRun(
            unhandledMod,
            entryFunction: "ModU32",
            arguments: new Dictionary<string, VerdandiValue>(StringComparer.Ordinal)
            {
                ["x"] = new UIntValue(42, PrimitiveType.U32),
                ["z"] = new UIntValue(0, PrimitiveType.U32),
            });
        Assert.False(r2.Succeeded);
        Assert.Equal("DivByZero", r2.UnhandledEffect?.EffectName);

        const string handledDiv = """
            func Main yields i32
                let z = 0
                let v = handle
                    42 / z
                on DivByZero.Throw(err) then
                    ret -1
                end
                ret v
            end
            """;

        var r3 = VerdandiInterpreter.CompileAndRun(handledDiv);
        Assert.True(r3.Succeeded, r3.ToCanonicalOutcome());
        Assert.Equal(-1, Assert.IsType<IntValue>(r3.Value).Value);
    }

    [Fact]
    public void LogicalOperators_ShortCircuit_AvoidsEvaluatingRightOperand()
    {
        const string source = """
            func Main yields (bool, bool, bool, bool)
                let z = 0
                let a = (z != 0) and ((10 / z) > 1)
                let b = (z == 0) or ((10 / z) > 1)
                let c = (z == 0) and (5 > 2)
                let d = (z != 0) or (5 < 2)
                ret (a, b, c, d)
            end
            """;

        var result = VerdandiInterpreter.CompileAndRun(source);
        Assert.True(result.Succeeded, result.ToCanonicalOutcome());
        var tup = Assert.IsType<TupleValue>(result.Value);
        Assert.False(Assert.IsType<BoolValue>(tup.Elements[0]).Value);
        Assert.True(Assert.IsType<BoolValue>(tup.Elements[1]).Value);
        Assert.True(Assert.IsType<BoolValue>(tup.Elements[2]).Value);
        Assert.False(Assert.IsType<BoolValue>(tup.Elements[3]).Value);
    }

    [Fact]
    public void Tuples_DestructuringAndIndexingAndStringLen_WorkCorrectly()
    {
        const string source = """
            func Swap
                p : (i32, string)
            yields (string, i32)
                let (n, s) = p
                ret (s, n + s.len())
            end

            func Main yields i32
                let res = Swap(p = (10, "verdandi"))
                let (word, total) = res
                if (word == "verdandi") and (res.1 == 18) then
                    ret total
                end
                ret 0
            end
            """;

        var result = VerdandiInterpreter.CompileAndRun(source);
        Assert.True(result.Succeeded, result.ToCanonicalOutcome());
        Assert.Equal(18, Assert.IsType<IntValue>(result.Value).Value);
    }

    [Fact]
    public void Comparisons_FloatAndUnsignedAndEquality_WorkCorrectly()
    {
        const string source = """
            func CompareNums
                a : f64
                b : f64
                u1 : u16
                u2 : u16
            yields (bool, bool, bool, bool, bool, bool)
                ret (a < b, b >= a, a <= 1.5, u1 < u2, u2 > u1, u1 != u2)
            end
            """;

        var args = new Dictionary<string, VerdandiValue>(StringComparer.Ordinal)
        {
            ["a"] = new FloatValue(1.5, PrimitiveType.F64),
            ["b"] = new FloatValue(2.5, PrimitiveType.F64),
            ["u1"] = new UIntValue(10, PrimitiveType.U16),
            ["u2"] = new UIntValue(20, PrimitiveType.U16),
        };

        var result = VerdandiInterpreter.CompileAndRun(source, entryFunction: "CompareNums", arguments: args);
        Assert.True(result.Succeeded, result.ToCanonicalOutcome());
        var tup = Assert.IsType<TupleValue>(result.Value);
        for (var i = 0; i < 6; i++)
        {
            Assert.True(Assert.IsType<BoolValue>(tup.Elements[i]).Value);
        }
    }
}
