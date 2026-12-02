using Hermjoll.Differential.Tests.Harness;
using Xunit;

namespace Hermjoll.Differential.Tests.Determinism;

public sealed class MultiTileConfluenceAndHintsTests
{
    private static string FindExamplesDirectory()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "examples", "verdandi");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate examples/verdandi directory.");
    }

    [Fact]
    public void Arithmetic_Recursion_And_Loops_Are_Confluent_Across_1x1_2x2_4x4()
    {
        const string source = """
            func Fib
                n : i32
            yields i32
                if n <= 1 then
                    ret n
                else
                    ret Fib(n = n - 1) + Fib(n = n - 2)
                end
            end

            func SumSquares
                limit : i32
            yields i32
                var acc : i32 = 0
                for i in 1..=limit do
                    acc = acc + (i * i)
                end
                ret acc
            end

            func Main yields (i32, i32)
                ret (Fib(n = 9), SumSquares(limit = 12))
            end
            """;

        DifferentialRunner.AssertMultiTileConfluence(source);
    }

    [Fact]
    public void Structs_Unions_And_Effects_Are_Confluent_Across_1x1_2x2_4x4()
    {
        const string source = """
            singleton Empty
            has
                code : i32 = 0
            end

            effect BadInput
            has
                op Reject
                    val : i32
                yields Never
            end

            typealias MaybeInt = (i32 | Empty)

            func Validate
                n : i32
            yields MaybeInt
            does BadInput
                if n < 0 then
                    perform BadInput.Reject(val = -n)
                elsif n == 0 then
                    ret Empty
                else
                    ret n * 2
                end
            end

            func ValidateAndUnwrap
                n : i32
            yields i32
            does BadInput
                let m = Validate(n = n)
                match m
                    case v : i32 then
                        ret v
                    case e : Empty then
                        ret 999
                end
            end

            func Main yields (Any, Any, Any)
                let a = handle
                    ValidateAndUnwrap(n = 15)
                on BadInput.Reject(val) then
                    ret val
                end

                let b = handle
                    ValidateAndUnwrap(n = 0)
                on BadInput.Reject(val) then
                    ret val
                end

                let c = handle
                    ValidateAndUnwrap(n = -7)
                on BadInput.Reject(val) then
                    ret val
                end

                ret (a, b, c)
            end
            """;

        DifferentialRunner.AssertMultiTileConfluence(source);
    }

    [Theory]
    [InlineData("01_wirthian_and_named_args.vrd")]
    [InlineData("02_types_unions_singletons_tuples.vrd")]
    [InlineData("03_linearity_mutability_borrowing.vrd")]
    [InlineData("04_effects_right_rail_defer.vrd")]
    public void Pure_Examples_Produce_BitIdentical_NormalForms_Across_1x1_2x2_4x4(string fileName)
    {
        var path = Path.Combine(FindExamplesDirectory(), fileName);
        var source = File.ReadAllText(path);

        DifferentialRunner.AssertMultiTileConfluence(source, sourcePath: path);
    }

    [Fact]
    public void Placement_Hints_Together_Spread_Pin_Frozen_Are_Result_Invariant()
    {
        const string baseline = """
            func Leaf
                n : i32
            yields i32
                ret (n * n) + 1
            end

            func Combine
                a : i32
                b : i32
            yields i32
                ret Leaf(n = a) + Leaf(n = b)
            end

            func Main yields i32
                var total : i32 = 0
                for i in 1..=6 do
                    total = total + Combine(a = i, b = i + 1)
                end
                ret total
            end
            """;

        const string withHints = """
            @together
            func Leaf
                n : i32
            yields i32
                ret (n * n) + 1
            end

            @spread
            func Combine
                a : i32
                b : i32
            yields i32
                ret Leaf(n = a) + Leaf(n = b)
            end

            @pin
            func Main yields i32
                var total : i32 = 0
                for i in 1..=6 do
                    total = total + Combine(a = i, b = i + 1)
                end
                ret total
            end
            """;

        const string withFrozen = """
            @frozen
            func Leaf
                n : i32
            yields i32
                ret (n * n) + 1
            end

            func Combine
                a : i32
                b : i32
            yields i32
                ret Leaf(n = a) + Leaf(n = b)
            end

            func Main yields i32
                var total : i32 = 0
                for i in 1..=6 do
                    total = total + Combine(a = i, b = i + 1)
                end
                ret total
            end
            """;

        DifferentialRunner.AssertPlacementHintInvariance(baseline, withHints);
        DifferentialRunner.AssertPlacementHintInvariance(baseline, withFrozen);
    }
}
