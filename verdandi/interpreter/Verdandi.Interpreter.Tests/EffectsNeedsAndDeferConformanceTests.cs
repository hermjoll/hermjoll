using Verdandi.Frontend;
using Verdandi.Interpreter.Eval;
using Verdandi.Interpreter.Ir;
using Verdandi.Interpreter.Trace;
using Xunit;

namespace Verdandi.Interpreter.Tests;

public sealed class EffectsNeedsAndDeferConformanceTests
{
    [Fact]
    public void NeedsChecks_EnforcedByDefaultAndElidedInPerformanceMode()
    {
        const string source = """
            struct PositiveBox
            needs
                val > 0
            has
                val : i32
            end

            func RequirePositive
                n : i32
            needs
                n > 0
            yields i32
                ret n * 2
            end

            func CallBadFunc yields i32
                ret RequirePositive(n = -5)
            end

            func CallBadStruct yields i32
                let b = PositiveBox with val = -3 end
                ret b.val
            end

            func CallStaticallyDischarged
                n : i32
            yields i32
                if n > 0 then
                    ret RequirePositive(n)
                end
                ret 0
            end
            """;

        // Default mode: runtime `needs` check fails with ContractViolation
        var rFuncFail = VerdandiInterpreter.CompileAndRun(source, entryFunction: "CallBadFunc");
        Assert.False(rFuncFail.Succeeded);
        Assert.Equal("ContractViolation", rFuncFail.UnhandledEffect?.EffectName);

        var rStructFail = VerdandiInterpreter.CompileAndRun(source, entryFunction: "CallBadStruct");
        Assert.False(rStructFail.Succeeded);
        Assert.Equal("ContractViolation", rStructFail.UnhandledEffect?.EffectName);

        // Performance build mode (`ElideNeedsChecks = true`): elides runtime `needs` checks
        var perfOpts = new InterpreterOptions(ElideNeedsChecks: true);
        var rFuncElided = VerdandiInterpreter.CompileAndRun(source, entryFunction: "CallBadFunc", options: perfOpts);
        Assert.True(rFuncElided.Succeeded, rFuncElided.ToCanonicalOutcome());
        Assert.Equal(-10, Assert.IsType<IntValue>(rFuncElided.Value).Value);

        var rStructElided = VerdandiInterpreter.CompileAndRun(source, entryFunction: "CallBadStruct", options: perfOpts);
        Assert.True(rStructElided.Succeeded, rStructElided.ToCanonicalOutcome());
        Assert.Equal(-3, Assert.IsType<IntValue>(rStructElided.Value).Value);

        // Statically discharged call site skips runtime `needs` check
        var traceOpts = new InterpreterOptions(EnableTracing: true);
        var rDischarged = VerdandiInterpreter.CompileAndRun(
            source,
            entryFunction: "CallStaticallyDischarged",
            arguments: new Dictionary<string, VerdandiValue>(StringComparer.Ordinal)
            {
                ["n"] = new IntValue(7, Frontend.TypeCheck.PrimitiveType.I32),
            },
            options: traceOpts);
        Assert.True(rDischarged.Succeeded, rDischarged.ToCanonicalOutcome());
        Assert.Equal(14, Assert.IsType<IntValue>(rDischarged.Value).Value);
        Assert.DoesNotContain(rDischarged.Trace!.Events, static e => e.Kind == TraceEventKind.NeedsCheck);
    }

    [Fact]
    public void HandleAndRightRail_ProduceIdenticalResultsAndCanonicalAstHashes()
    {
        const string structured = """
            func CanFail
                x : i32
            yields i32
            does Error[string]
                if x < 0 then
                    throw "neg"
                end
                ret x * 10
            end

            func Main yields (i32, i32)
                let ok = handle
                    CanFail(x = 3)
                on Error.Throw(err) then
                    ret -1
                end
                let bad = handle
                    CanFail(x = -2)
                on Error.Throw(err) then
                    let fallback = 99
                    ret fallback
                end
                ret (ok, bad)
            end
            """;

        const string rightRail = """
            func CanFail
                x : i32
            yields i32
            does Error[string]
                if x < 0 then
                    throw "neg"
                end
                ret x * 10
            end

            func Main yields (i32, i32)
                let ok = CanFail(x = 3) \ on Error.Throw(err)
                    \ ret -1
                let bad = CanFail(x = -2) \ on Error.Throw(err)
                    \ let fallback = 99
                    \ ret fallback
                ret (ok, bad)
            end
            """;

        var c1 = FrontendPipeline.Compile(structured);
        var c2 = FrontendPipeline.Compile(rightRail);
        Assert.False(c1.HasErrors, string.Join('\n', c1.Diagnostics));
        Assert.False(c2.HasErrors, string.Join('\n', c2.Diagnostics));
        Assert.Equal(c1.UnitHash, c2.UnitHash);

        var r1 = VerdandiInterpreter.Run(IrLowerer.Lower(c1));
        var r2 = VerdandiInterpreter.Run(IrLowerer.Lower(c2));
        Assert.True(r1.Succeeded, r1.ToCanonicalOutcome());
        Assert.True(r2.Succeeded, r2.ToCanonicalOutcome());
        Assert.Equal(r1.ToCanonicalOutcome(), r2.ToCanonicalOutcome());

        var tup = Assert.IsType<TupleValue>(r1.Value);
        Assert.Equal(30, Assert.IsType<IntValue>(tup.Elements[0]).Value);
        Assert.Equal(99, Assert.IsType<IntValue>(tup.Elements[1]).Value);
    }

    [Fact]
    public void DeferAndErrDefer_ExecuteInStrictLifoOrderOnNormalAndAbortExits()
    {
        const string source = """
            struct Log
            has
                code : i32 = 0

                mut func Push
                    digit : i32
                yields None
                    code = (code * 10) + digit
                end
            end

            func RunPath
                log : borrow! Log
                should_fail : bool
            yields i32
            does Error[string]
                defer
                    log.Push(digit = 1)
                end
                errdefer
                    log.Push(digit = 2)
                end
                defer
                    log.Push(digit = 3)
                end
                errdefer
                    log.Push(digit = 4)
                end
                if should_fail then
                    throw "boom"
                end
                ret 77
            end

            func Main yields (i32, i32, i32, i32)
                let logNormal = mut Log with code = 0 end
                let rNormal = handle
                    RunPath(log = borrow! logNormal, should_fail = false)
                on Error.Throw(err) then
                    ret -1
                end

                let logAbort = mut Log with code = 0 end
                let rAbort = handle
                    RunPath(log = borrow! logAbort, should_fail = true)
                on Error.Throw(err) then
                    ret -2
                end

                ret (rNormal, logNormal.code, rAbort, logAbort.code)
            end
            """;

        var result = VerdandiInterpreter.CompileAndRun(source);
        Assert.True(result.Succeeded, result.ToCanonicalOutcome());
        var tup = Assert.IsType<TupleValue>(result.Value);
        Assert.Equal(77, Assert.IsType<IntValue>(tup.Elements[0]).Value);
        // Normal exit: runs defer(3) then defer(1) -> 31 (skips errdefer 4 and 2!)
        Assert.Equal(31, Assert.IsType<IntValue>(tup.Elements[1]).Value);
        Assert.Equal(-2, Assert.IsType<IntValue>(tup.Elements[2]).Value);
        // Abort exit: runs errdefer(4), defer(3), errdefer(2), defer(1) -> 4321!
        Assert.Equal(4321, Assert.IsType<IntValue>(tup.Elements[3]).Value);
    }

    [Fact]
    public void CustomEffect_PerformAndHandleWithPayload_WorksCorrectly()
    {
        const string source = """
            effect ParseErr
            has
                op Fail code : i32 yields Never
            end

            func Parse
                x : i32
            yields i32
            does ParseErr
                if x == 0 then
                    perform ParseErr.Fail(code = 422)
                end
                ret x
            end

            func Main yields i32
                let res = handle
                    Parse(x = 0)
                on ParseErr.Fail(code) then
                    ret code + 1
                end
                ret res
            end
            """;

        var result = VerdandiInterpreter.CompileAndRun(source);
        Assert.True(result.Succeeded, result.ToCanonicalOutcome());
        Assert.Equal(423, Assert.IsType<IntValue>(result.Value).Value);
    }
}
