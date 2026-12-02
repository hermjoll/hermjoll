using Verdandi.Interpreter.Ir;
using Xunit;

namespace Verdandi.Interpreter.Tests;

public sealed class StructsInterfacesAndBorrowConformanceTests
{
    [Fact]
    public void Structs_ConstructionDefaultsMethodsAndReceiverModes_WorkCorrectly()
    {
        const string source = """
            struct Counter
            has
                let id : i32 = 1
                count : i32 = 10

                func Get yields i32
                    ret count
                end

                mut func Add
                    delta : i32
                yields None
                    count = count + delta
                end

                consume func Finish yields i32
                    ret count + id
                end
            end

            func Main yields (i32, i32)
                let c = mut Counter with count = 5 end
                c.Add(delta = 7)
                let mid = c.Get()
                let done = c.Finish()
                ret (mid, done)
            end
            """;

        var result = VerdandiInterpreter.CompileAndRun(source);
        Assert.True(result.Succeeded, result.ToCanonicalOutcome());
        var tup = Assert.IsType<TupleValue>(result.Value);
        Assert.Equal(12, Assert.IsType<IntValue>(tup.Elements[0]).Value);
        Assert.Equal(13, Assert.IsType<IntValue>(tup.Elements[1]).Value);
    }

    [Fact]
    public void Interfaces_NominalImplementsAndFBoundedGenerics_DispatchCorrectly()
    {
        const string source = """
            interface IComparable
            where
                self <: IComparable[self]
            has
                func Compare other : borrow self yields i32 end
            end

            struct Score
            has
                points : i32
            implements IComparable[Score]
                func Compare other : borrow Score yields i32
                    ret points - other.points
                end
            end

            func OrderPair
                a : t
                b : t
            where
                t <: IComparable[t]
            yields (t, t)
                if a.Compare(other = borrow b) >= 0 then
                    ret (a, b)
                else
                    ret (b, a)
                end
            end

            func Main yields i32
                let s1 = Score with points = 15 end
                let s2 = Score with points = 42 end
                let (best, other) = OrderPair(a = s1, b = s2)
                ret best.points
            end
            """;

        var result = VerdandiInterpreter.CompileAndRun(source);
        Assert.True(result.Succeeded, result.ToCanonicalOutcome());
        Assert.Equal(42, Assert.IsType<IntValue>(result.Value).Value);
    }

    [Fact]
    public void BorrowAndBorrowMut_MutatesTargetInPlaceAndSupportsDisjointFields()
    {
        const string source = """
            struct Pair
            has
                left : i32
                right : i32

                mut func BumpLeft
                    amount : i32
                yields None
                    left = left + amount
                end
            end

            func Inspect
                p : borrow Pair
            yields i32
                ret p.left + p.right
            end

            func IncrementRight
                p : borrow! Pair
            yields None
                p.right = p.right + 10
            end

            func Main yields (i32, i32, i32)
                let p = mut Pair with left = 1, right = 2 end
                borrow! p as r do
                    r.BumpLeft(amount = 4)
                    r.right = r.right + 3
                end
                borrow! p.left as l do
                    borrow! p.right as r do
                        let ok = true
                    end
                end
                IncrementRight(p = borrow! p)
                let sum = Inspect(p = borrow p)
                ret (p.left, p.right, sum)
            end
            """;

        var result = VerdandiInterpreter.CompileAndRun(source);
        Assert.True(result.Succeeded, result.ToCanonicalOutcome());
        var tup = Assert.IsType<TupleValue>(result.Value);
        Assert.Equal(5, Assert.IsType<IntValue>(tup.Elements[0]).Value);
        Assert.Equal(15, Assert.IsType<IntValue>(tup.Elements[1]).Value);
        Assert.Equal(20, Assert.IsType<IntValue>(tup.Elements[2]).Value);
    }

    [Fact]
    public void Arrays_SliceAndBoundsChecks_WorkCorrectly()
    {
        const string source = """
            func Main yields (Any, Any, Any)
                let arr = Array(length = 5, fill = 0)
                for i in 0..5 do
                    arr.set(index = i, value = (i + 1) * 10)
                end
                let sub = arr.slice(start = 1, length = 3)
                let oob = handle
                    arr.get(index = 99)
                on ContractViolation.Throw(err) then
                    ret -1
                end
                ret (sub.len(), sub.get(index = 1), oob)
            end
            """;

        var result = VerdandiInterpreter.CompileAndRun(source);
        Assert.True(result.Succeeded, result.ToCanonicalOutcome());
        var tup = Assert.IsType<TupleValue>(result.Value);
        Assert.Equal(3, Assert.IsType<IntValue>(tup.Elements[0]).Value);
        Assert.Equal(30, Assert.IsType<IntValue>(tup.Elements[1]).Value);
        Assert.Equal(-1, Assert.IsType<IntValue>(tup.Elements[2]).Value);
    }

    [Fact]
    public void Singletons_WithFieldsAndMethods_WorkCorrectly()
    {
        const string source = """
            interface ICode
            has
                func Code yields i32 end
            end

            singleton Empty
            has
                base_code : i32 = 204
            implements ICode
                func Code yields i32
                    ret base_code
                end
            end

            func Main yields i32
                ret Empty.Code()
            end
            """;

        var result = VerdandiInterpreter.CompileAndRun(source);
        Assert.True(result.Succeeded, result.ToCanonicalOutcome());
        Assert.Equal(204, Assert.IsType<IntValue>(result.Value).Value);
    }
}
