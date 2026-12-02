using Hermjoll.Differential.Tests.Harness;
using Xunit;

namespace Hermjoll.Differential.Tests.Corpus;

public sealed class FunctionsStructsAndLinearityDifferentialTests
{
    [Fact]
    public void Recursion_Named_Args_And_Punning_Match()
    {
        const string source = """
            func Fact
                n : i32
            yields i32
                if n <= 1 then
                    ret 1
                else
                    ret n * Fact(n = n - 1)
                end
            end

            func Fib
                n : i32
            yields i32
                if n <= 1 then
                    ret n
                else
                    ret Fib(n = n - 1) + Fib(n = n - 2)
                end
            end

            func LinearCombo
                x : i32
                y : i32
                z : i32
            yields i32
                ret ((x * 100) + (y * 10)) + z
            end

            func Main yields (i32, i32, i32)
                let x = 3
                let y = 7
                let combo = LinearCombo(z = 5, x, y)
                ret (Fact(n = 6), Fib(n = 8), combo)
            end
            """;

        DifferentialRunner.AssertEquivalent(source);
    }

    [Fact]
    public void Structs_Defaults_Field_Projection_And_Return_Match()
    {
        const string source = """
            struct Point
            has
                x : i32 = 10
                y : i32 = 20
                func Manhattan yields i32
                    ret x + y
                end
            end

            func MakeShifted
                dx : i32
            yields Point
                let p = Point with x = 10 + dx end
                ret p
            end

            func Main yields (Point, i32, i32)
                let p1 = Point with end
                let p2 = MakeShifted(dx = 5)
                ret (p2, p1.Manhattan(), p2.x + p2.y)
            end
            """;

        DifferentialRunner.AssertEquivalent(source);
    }

    [Fact]
    public void Mut_Structs_Mut_Func_Value_Copy_Isolation_And_BorrowMut_Match()
    {
        const string source = """
            struct Counter
            has
                n : i32 = 0
                func Read yields i32
                    ret n
                end
                mut func Add
                    delta : i32
                yields None
                    n = n + delta
                    ret None
                end
            end

            func BumpTwice
                target : borrow! Counter
                step : i32
            yields None
                target.Add(delta = step)
                target.Add(delta = step)
                ret None
            end

            func Main yields (i32, i32)
                let a : mut Counter = mut Counter with n = 5 end
                let b : mut Counter = a
                b.Add(delta = 100)
                BumpTwice(target = borrow! a, step = 7)
                ret (a.Read(), b.Read())
            end
            """;

        DifferentialRunner.AssertEquivalent(source);
    }

    [Fact]
    public void Linear_Struct_ReadOnly_And_Consume_Func_Match()
    {
        const string source = """
            linear struct Token
            has
                value : i32 = 0
                func Peek yields i32
                    ret value
                end
                consume func Spend
                    mult : i32
                yields i32
                    ret value * mult
                end
            end

            func Main yields (i32, i32)
                let tok = Token with value = 11 end
                let p = tok.Peek()
                let s = tok.Spend(mult = 4)
                ret (p, s)
            end
            """;

        DifferentialRunner.AssertEquivalent(source);
    }

    [Fact]
    public void Nominal_Interface_And_FBounded_Polymorphism_Match()
    {
        const string source = """
            interface IComparable
            where
                self <: IComparable[self]
            has
                func Compare
                    other : borrow self
                yields i32
            end

            struct Score
            has
                points : i32 = 0
            implements IComparable[Score]
                func Compare
                    other : borrow Score
                yields i32
                    ret points - other.points
                end
            end

            func PickMax
                a : borrow t
                b : borrow t
            where
                t <: IComparable[t]
            yields i32
                if a.Compare(other = b) >= 0 then
                    ret 1
                else
                    ret 2
                end
            end

            func Main yields (i32, i32)
                let low = Score with points = 15 end
                let high = Score with points = 99 end
                let r1 = PickMax(a = borrow low, b = borrow high)
                let r2 = PickMax(a = borrow high, b = borrow low)
                ret (r1, r2)
            end
            """;

        DifferentialRunner.AssertEquivalent(source);
    }
}
