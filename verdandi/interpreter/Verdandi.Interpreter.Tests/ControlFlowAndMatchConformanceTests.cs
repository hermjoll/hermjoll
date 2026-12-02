using Verdandi.Interpreter.Ir;
using Xunit;

namespace Verdandi.Interpreter.Tests;

public sealed class ControlFlowAndMatchConformanceTests
{
    [Fact]
    public void IfElsifElse_EvaluatesCorrectBranch()
    {
        const string source = """
            func Classify
                x : i32
            yields i32
                if x < 0 then
                    ret -1
                elsif x == 0 then
                    ret 0
                elsif x < 10 then
                    ret 1
                else
                    ret 2
                end
            end

            func Main yields (i32, i32, i32, i32)
                ret (Classify(x = -5), Classify(x = 0), Classify(x = 7), Classify(x = 99))
            end
            """;

        var result = VerdandiInterpreter.CompileAndRun(source);
        Assert.True(result.Succeeded, result.ToCanonicalOutcome());
        var tup = Assert.IsType<TupleValue>(result.Value);
        Assert.Equal(-1, Assert.IsType<IntValue>(tup.Elements[0]).Value);
        Assert.Equal(0, Assert.IsType<IntValue>(tup.Elements[1]).Value);
        Assert.Equal(1, Assert.IsType<IntValue>(tup.Elements[2]).Value);
        Assert.Equal(2, Assert.IsType<IntValue>(tup.Elements[3]).Value);
    }

    [Fact]
    public void Match_TypedTypeOnlyTupleIdentWildcard_DispatchesByRuntimeType()
    {
        const string source = """
            singleton NotFound
            has
                code : i32 = 404
            end

            func Describe
                val : (i32 | string | NotFound | None)
            yields Any
                match val
                    case n : i32 then
                        ret n * 2
                    case s : string then
                        ret s.len()
                    case NotFound then
                        ret 404
                    case None then
                        ret 0
                end
            end

            func MatchPair
                p : ((i32 | None), (i32 | None))
            yields i32
                match p
                    case (a : i32, b : i32) then
                        ret a + b
                    case (a : i32, None) then
                        ret a
                    case (None, b : i32) then
                        ret b
                    case _ then
                        ret -1
                end
            end

            func Main yields (Any, Any, Any, Any, i32, i32, i32)
                ret (
                    Describe(val = 21),
                    Describe(val = "abcde"),
                    Describe(val = NotFound),
                    Describe(val = None),
                    MatchPair(p = (10, 20)),
                    MatchPair(p = (7, None)),
                    MatchPair(p = (None, None))
                )
            end
            """;

        var result = VerdandiInterpreter.CompileAndRun(source);
        Assert.True(result.Succeeded, result.ToCanonicalOutcome());
        var tup = Assert.IsType<TupleValue>(result.Value);
        Assert.Equal(42, Assert.IsType<IntValue>(tup.Elements[0]).Value);
        Assert.Equal(5, Assert.IsType<IntValue>(tup.Elements[1]).Value);
        Assert.Equal(404, Assert.IsType<IntValue>(tup.Elements[2]).Value);
        Assert.Equal(0, Assert.IsType<IntValue>(tup.Elements[3]).Value);
        Assert.Equal(30, Assert.IsType<IntValue>(tup.Elements[4]).Value);
        Assert.Equal(7, Assert.IsType<IntValue>(tup.Elements[5]).Value);
        Assert.Equal(-1, Assert.IsType<IntValue>(tup.Elements[6]).Value);
    }

    [Fact]
    public void Loops_ForHalfOpenInclusiveArrayAndWhile_ComputeExactSums()
    {
        const string source = """
            func Main yields (i32, i32, i32, i32)
                var sumHalf = 0
                for i in 0..5 do
                    sumHalf = sumHalf + i
                end

                var sumInc = 0
                for j in 1..=5 do
                    sumInc = sumInc + j
                end

                let arr = Array(length = 4, fill = 0)
                arr.set(index = 0, value = 10)
                arr.set(index = 1, value = 20)
                arr.set(index = 2, value = 30)
                arr.set(index = 3, value = 40)
                var sumArr = 0
                for item in arr do
                    sumArr = sumArr + item
                end

                var k = 1
                var fact = 1
                while k <= 5 do
                    fact = fact * k
                    k = k + 1
                end

                ret (sumHalf, sumInc, sumArr, fact)
            end
            """;

        var result = VerdandiInterpreter.CompileAndRun(source);
        Assert.True(result.Succeeded, result.ToCanonicalOutcome());
        var tup = Assert.IsType<TupleValue>(result.Value);
        Assert.Equal(10, Assert.IsType<IntValue>(tup.Elements[0]).Value);
        Assert.Equal(15, Assert.IsType<IntValue>(tup.Elements[1]).Value);
        Assert.Equal(100, Assert.IsType<IntValue>(tup.Elements[2]).Value);
        Assert.Equal(120, Assert.IsType<IntValue>(tup.Elements[3]).Value);
    }

    [Fact]
    public void Recursion_AndMultiNamespaceImports_WorkCorrectly()
    {
        const string mathNs = """
            singleton Zero
            has
                val : i32 = 0
            end

            func Fib
                n : i32
            yields i32
                if n <= 1 then
                    ret n
                end
                ret Fib(n = n - 1) + Fib(n = n - 2)
            end
            """;

        const string appNs = """
            import ./math as m

            func Main yields i32
                let z = m.Zero
                ret m.Fib(n = 8) + z.val
            end
            """;

        var result = VerdandiInterpreter.CompileMultiNamespaceAndRun(
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["math"] = mathNs,
                ["app"] = appNs,
            },
            entryNamespace: "app");

        Assert.True(result.Succeeded, result.ToCanonicalOutcome());
        Assert.Equal(21, Assert.IsType<IntValue>(result.Value).Value);
    }
}
