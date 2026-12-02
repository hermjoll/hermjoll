using Hermjoll.Differential.Tests.Harness;
using Xunit;

namespace Hermjoll.Differential.Tests.Corpus;

public sealed class UnionsEffectsAndExamplesDifferentialTests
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
    public void Unions_Rich_Singletons_Match_And_Nested_Tuples_Match()
    {
        const string source = """
            singleton NotFound
            has
                code : i32 = 404
                func Status yields i32
                    ret code
                end
            end

            typealias Result = (i32 | NotFound)

            func Lookup
                key : i32
            yields Result
                if key == 1 then
                    ret 42
                else
                    ret NotFound
                end
            end

            func Unwrap
                res : Result
            yields i32
                match res
                    case v : i32 then
                        ret v + 1
                    case nf : NotFound then
                        ret nf.Status()
                end
            end

            func Main yields ((i32, i32), NotFound)
                let a = Unwrap(res = Lookup(key = 1))
                let b = Unwrap(res = Lookup(key = 9))
                ret ((a, b), NotFound)
            end
            """;

        DifferentialRunner.AssertEquivalent(source);
    }

    [Fact]
    public void Abortive_Effects_Handle_And_RightRail_Parity_Match()
    {
        const string source = """
            effect Fail
            has
                op Boom
                    line : i32
                    code : i32
                yields Never
            end

            func Compute
                x : i32
            yields i32
            does Fail
                if x < 0 then
                    perform Fail.Boom(code = 500, line = 17)
                end
                ret x * 3
            end

            func Main yields (i32, Any, Any)
                let ok = handle
                    Compute(x = 14)
                on Fail.Boom(line, code) then
                    ret 0
                end

                let handled = handle
                    Compute(x = -1)
                on Fail.Boom(line, code) then
                    ret line + code
                end

                let rail = Compute(x = -2) \ on Fail.Boom(line, code)
                    \ ret line + code

                ret (ok, handled, rail)
            end
            """;

        DifferentialRunner.AssertEquivalent(source);
    }

    [Fact]
    public void Defer_And_ErrDefer_Linear_Cleanup_Match()
    {
        const string source = """
            effect Abort
            has
                op Stop
                    code : i32
                yields Never
            end

            linear struct Resource
            has
                id : i32 = 0
                consume func Close yields None
                    ret None
                end
            end

            func WorkWithDefers
                shouldFail : bool
            yields i32
            does Abort
                let r = Resource with id = 1 end
                defer r.Close() end
                errdefer
                    let unused = 0
                end
                if shouldFail then
                    perform Abort.Stop(code = 77)
                end
                ret 123
            end

            func Main yields (Any, Any)
                let a = handle
                    WorkWithDefers(shouldFail = false)
                on Abort.Stop(code) then
                    ret code
                end

                let b = handle
                    WorkWithDefers(shouldFail = true)
                on Abort.Stop(code) then
                    ret code
                end

                ret (a, b)
            end
            """;

        DifferentialRunner.AssertEquivalent(source);
    }

    [Fact]
    public void Unhandled_User_Effect_And_Needs_Precondition_Match_Err()
    {
        const string userEffSource = """
            effect Fail
            has
                op Crash
                    code : i32
                yields Never
            end

            func Main yields i32
            does Fail
                perform Fail.Crash(code = 13)
            end
            """;

        var effRun = DifferentialRunner.AssertEquivalent(userEffSource);
        Assert.NotNull(effRun.InterpreterResult.UnhandledEffect);

        const string needsSource = """
            func RequirePositive
                n : i32
            needs
                n > 0
            yields i32
                ret n
            end

            func Main yields i32
                ret RequirePositive(n = -5)
            end
            """;

        var needsRun = DifferentialRunner.AssertEquivalent(needsSource);
        Assert.NotNull(needsRun.InterpreterResult.UnhandledEffect);
        Assert.Equal("ContractViolation", needsRun.InterpreterResult.UnhandledEffect!.EffectName);
    }

    [Theory]
    [InlineData("01_wirthian_and_named_args.vrd")]
    [InlineData("02_types_unions_singletons_tuples.vrd")]
    [InlineData("03_linearity_mutability_borrowing.vrd")]
    [InlineData("04_effects_right_rail_defer.vrd")]
    public void Pure_Verdandi_Example_Programs_Match_End_To_End(string fileName)
    {
        var path = Path.Combine(FindExamplesDirectory(), fileName);
        var source = File.ReadAllText(path);

        DifferentialRunner.AssertEquivalent(source, sourcePath: path);
    }
}
