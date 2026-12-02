using Hermjoll.Differential.Tests.Harness;
using Xunit;

namespace Hermjoll.Differential.Tests.Corpus;

public sealed class ArithmeticAndControlFlowDifferentialTests
{
    [Fact]
    public void Signed_Arithmetic_And_No_Precedence_Nesting_Match()
    {
        const string source = """
            func Main yields (i32, i32, i32, i32, i32, i32)
                let a : i32 = ((10 + 5) * 3) - 7
                let b : i32 = (100 / 7) + (100 % 7)
                let c : i32 = -(42 - 50)
                let d : i32 = (-17) / 5
                let e : i32 = (-17) % 5
                let f : i32 = ((2 * 3) + (4 * 5)) - (6 / 2)
                ret (a, b, c, d, e, f)
            end
            """;

        DifferentialRunner.AssertEquivalent(source);
    }

    [Fact]
    public void Multi_Type_Scalars_I32_U32_F64_Bool_String_And_None_Match()
    {
        const string source = """
            func ReturnNone yields None
                ret None
            end

            func Main yields (i32, u32, f64, bool, string, None)
                let i : i32 = 123456
                let ch : u32 = 'A' + ('B' - 'A')
                let flt : f64 = (1.5 + 2.25) * 2.0
                let flag : bool = (10 < 20) and (not (5 == 6))
                let text : string = "hermjoll"
                let n = ReturnNone()
                ret (i, ch, flt, flag, text, n)
            end
            """;

        DifferentialRunner.AssertEquivalent(source);
    }

    [Fact]
    public void Comparisons_And_Boolean_Operators_Match()
    {
        const string source = """
            func Main yields (bool, bool, bool, bool, bool, bool, bool)
                let c1 = 3 == 3
                let c2 = 3 != 4
                let c3 = (-5) < 2
                let c4 = 7 <= 7
                let c5 = 9 > 2
                let c6 = (1 == 2) or (2 == 2)
                let c7 = not ((4 >= 5) or (2 > 3))
                ret (c1, c2, c3, c4, c5, c6, c7)
            end
            """;

        DifferentialRunner.AssertEquivalent(source);
    }

    [Fact]
    public void Checked_Overflow_Add_Matches_ErrOverflow()
    {
        const string source = """
            func Main yields i32
                let max : i32 = 2147483647
                ret max + 1
            end
            """;

        var run = DifferentialRunner.AssertEquivalent(source);
        Assert.NotNull(run.InterpreterResult.UnhandledEffect);
        Assert.Equal("Overflow", run.InterpreterResult.UnhandledEffect!.EffectName);
    }

    [Fact]
    public void Checked_DivByZero_Matches_ErrDivByZero()
    {
        const string source = """
            func Main yields i32
                let x : i32 = 42
                let y : i32 = 0
                ret x / y
            end
            """;

        var run = DifferentialRunner.AssertEquivalent(source);
        Assert.NotNull(run.InterpreterResult.UnhandledEffect);
        Assert.Equal("DivByZero", run.InterpreterResult.UnhandledEffect!.EffectName);
    }

    [Fact]
    public void Checked_ModByZero_Matches_ErrDivByZero()
    {
        const string source = """
            func Main yields i32
                let x : i32 = 42
                let y : i32 = 0
                ret x % y
            end
            """;

        var run = DifferentialRunner.AssertEquivalent(source);
        Assert.NotNull(run.InterpreterResult.UnhandledEffect);
        Assert.Equal("DivByZero", run.InterpreterResult.UnhandledEffect!.EffectName);
    }

    [Fact]
    public void Exhaustive_And_NonExhaustive_If_Elsif_Else_With_Early_Ret_Match()
    {
        const string source = """
            func Classify
                x : i32
            yields i32
                if x < 0 then
                    ret -1
                elsif x == 0 then
                    ret 0
                else
                    ret 1
                end
            end

            func EarlyGuard
                x : i32
            yields i32
                var acc : i32 = 10
                if x > 5 then
                    ret acc + x
                end
                acc = acc * 2
                if x < 0 then
                    ret acc - 1
                end
                ret acc + x
            end

            func Main yields (i32, i32, i32, i32, i32, i32)
                ret (
                    Classify(x = -9),
                    Classify(x = 0),
                    Classify(x = 7),
                    EarlyGuard(x = 8),
                    EarlyGuard(x = -3),
                    EarlyGuard(x = 2)
                )
            end
            """;

        DifferentialRunner.AssertEquivalent(source);
    }

    [Fact]
    public void For_Loops_Exclusive_Inclusive_And_Runtime_Range_Match()
    {
        const string source = """
            func SumRange
                r : Range
            yields i32
                var total : i32 = 0
                for i in r do
                    total = total + i
                end
                ret total
            end

            func Main yields (i32, i32, i32, i32)
                var excl : i32 = 0
                for i in 0..5 do
                    excl = excl + i
                end

                var incl : i32 = 0
                for i in 0..=5 do
                    incl = incl + i
                end

                let r1 = 1..5
                let r2 = 1..=5
                ret (excl, incl, SumRange(r = r1), SumRange(r = r2))
            end
            """;

        DifferentialRunner.AssertEquivalent(source);
    }

    [Fact]
    public void For_Loop_With_Early_Ret_Matches()
    {
        const string source = """
            func FindFirstSquareOver
                limit : i32
                target : i32
            yields i32
                for i in 1..=limit do
                    if (i * i) > target then
                        ret i
                    end
                end
                ret -1
            end

            func Main yields (i32, i32)
                ret (FindFirstSquareOver(limit = 10, target = 30), FindFirstSquareOver(limit = 4, target = 30))
            end
            """;

        DifferentialRunner.AssertEquivalent(source);
    }

    [Fact]
    public void While_Loop_And_Early_Ret_Match()
    {
        const string source = """
            func Gcd
                a : i32
                b : i32
            yields i32
                var x : i32 = a
                var y : i32 = b
                while y != 0 do
                    let rem = x % y
                    x = y
                    y = rem
                end
                ret x
            end

            func FindDivisor
                n : i32
            yields i32
                var d : i32 = 2
                while d < n do
                    if (n % d) == 0 then
                        ret d
                    end
                    d = d + 1
                end
                ret n
            end

            func Main yields (i32, i32, i32)
                ret (Gcd(a = 48, b = 18), FindDivisor(n = 35), FindDivisor(n = 13))
            end
            """;

        DifferentialRunner.AssertEquivalent(source);
    }
}
