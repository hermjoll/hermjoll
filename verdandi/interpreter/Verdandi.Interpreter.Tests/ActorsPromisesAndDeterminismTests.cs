using Verdandi.Frontend;
using Verdandi.Frontend.TypeCheck;
using Verdandi.Interpreter.Eval;
using Verdandi.Interpreter.Ir;
using Verdandi.Interpreter.Trace;
using Xunit;

namespace Verdandi.Interpreter.Tests;

public sealed class ActorsPromisesAndDeterminismTests
{
    [Fact]
    public void ActorsAndLaterPromises_DeterministicFifoMailboxAndRequestResponse_WorkCorrectly()
    {
        const string source = """
            actor Accumulator
            has
                total : i32 = 0

                mut func Add
                    delta : i32
                yields None
                    total = total + delta
                end

                func ComputeAsync
                    factor : i32
                    reply : Any
                yields None
                    reply.Fill(value = total * factor)
                end

                consume func Stop yields i32
                    ret total
                end
            end

            func Main yields (Any, i32, Any)
                let acc = mut Accumulator with total = 10 end
                acc.Add(delta = 5)
                acc.Add(delta = 7)
                let p = Later()
                let beforeReady = p.IsReady()
                acc.ComputeAsync(factor = 2, reply = p)
                let computed = p.Read()
                let snap = acc.Stop()
                ret (computed, snap, beforeReady)
            end
            """;

        var program = VerdandiInterpreter.CompileAndLower(source);
        var opts = new InterpreterOptions(EnableTracing: true);
        var result = VerdandiInterpreter.Run(program, options: opts);
        Assert.True(result.Succeeded, result.ToCanonicalOutcome());

        var tup = Assert.IsType<TupleValue>(result.Value);
        Assert.Equal(44, Assert.IsType<IntValue>(tup.Elements[0]).Value);
        Assert.Equal(22, Assert.IsType<IntValue>(tup.Elements[1]).Value);
        Assert.False(Assert.IsType<BoolValue>(tup.Elements[2]).Value);

        Assert.NotNull(result.Trace);
        Assert.Contains(result.Trace!.Events, static e => e.Kind == TraceEventKind.ActorEnqueue);
        Assert.Contains(result.Trace.Events, static e => e.Kind == TraceEventKind.ActorProcess);
        Assert.Contains(result.Trace.Events, static e => e.Kind == TraceEventKind.LaterCreate);
        Assert.Contains(result.Trace.Events, static e => e.Kind == TraceEventKind.LaterFill);
        Assert.Contains(result.Trace.Events, static e => e.Kind == TraceEventKind.LaterRead);

        // Verify 100% determinism across repeated runs
        var report = DeterminismVerifier.Verify(program, "Main", runs: 4);
        Assert.True(report.IsDeterministic, report.MismatchDetail);
        Assert.Equal(4, report.RunsExecuted);
        Assert.NotEmpty(report.TraceHash);
    }

    [Fact]
    public void DeterminismVerifier_PureProgramWithDupEraMarkers_ProducesIdenticalTraceHashes()
    {
        const string source = """
            func Main yields i32
                let x = 12
                let unused = 999
                let y = x + x
                var acc = 0
                for i in 0..5 do
                    acc = acc + (y + i)
                end
                ret acc
            end
            """;

        var program = VerdandiInterpreter.CompileAndLower(source);
        var result = VerdandiInterpreter.Run(program, options: new InterpreterOptions(EnableTracing: true));
        Assert.True(result.Succeeded, result.ToCanonicalOutcome());
        Assert.Equal(130, Assert.IsType<IntValue>(result.Value).Value);
        Assert.Contains(result.Trace!.Events, static e => e.Kind == TraceEventKind.DupEraMarker);

        var report = DeterminismVerifier.Verify(program, "Main", runs: 5);
        Assert.True(report.IsDeterministic, report.MismatchDetail);
        Assert.Equal("OK:130:i32", report.CanonicalOutcome);
    }

    [Fact]
    public void StepBudgetAndCallDepth_PreventInfiniteLoopsAndStackOverflow()
    {
        const string infiniteLoop = """
            func Main yields i32
                var i = 0
                while true do
                    i = i + 1
                end
                ret i
            end
            """;

        var rLoop = VerdandiInterpreter.CompileAndRun(infiniteLoop, options: new InterpreterOptions(MaxSteps: 50));
        Assert.False(rLoop.Succeeded);
        Assert.NotNull(rLoop.RuntimeError);
        Assert.Contains("Step budget exceeded", rLoop.RuntimeError, StringComparison.Ordinal);

        const string infiniteRec = """
            func Spin
                n : i32
            yields i32
                ret Spin(n = n + 1)
            end

            func Main yields i32
                ret Spin(n = 0)
            end
            """;

        var rRec = VerdandiInterpreter.CompileAndRun(infiniteRec, options: new InterpreterOptions(MaxCallDepth: 16));
        Assert.False(rRec.Succeeded);
        Assert.NotNull(rRec.RuntimeError);
        Assert.Contains("Maximum call depth exceeded", rRec.RuntimeError, StringComparison.Ordinal);
    }

    [Fact]
    public void ErrorHandling_FrontendErrorsMissingEntryAndDeadlockLater_ReportCleanErrors()
    {
        var compiledErr = FrontendPipeline.Compile("func Broken yields i32\n    let x = 1 + 2 * 3\n    ret x\nend");
        Assert.True(compiledErr.HasErrors);
        Assert.Throws<InvalidOperationException>(() => IrLowerer.Lower(compiledErr));

        var okProg = VerdandiInterpreter.CompileAndLower("func Helper yields i32\n    ret 1\nend");
        var missingEntry = VerdandiInterpreter.Run(okProg, entryFunction: "DoesNotExist");
        Assert.False(missingEntry.Succeeded);
        Assert.Contains("not found", missingEntry.RuntimeError, StringComparison.Ordinal);

        const string deadlockLater = """
            func Main yields Any
                let p = Later()
                ret p.Read()
            end
            """;
        var rDeadlock = VerdandiInterpreter.CompileAndRun(deadlockLater);
        Assert.False(rDeadlock.Succeeded);
        Assert.Contains("deadlock", rDeadlock.RuntimeError, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ValueTypes_FreezeEqualityAndCanonicalFormatting_WorkCorrectly()
    {
        const string source = """
            struct Box
            has
                v : i32
            end

            func Main yields Any
                let b = mut Box with v = 10 end
                b.v = 25
                let frozen = freeze(value = b)
                ret frozen.v
            end
            """;

        var res = VerdandiInterpreter.CompileAndRun(source);
        Assert.True(res.Succeeded, res.ToCanonicalOutcome());
        Assert.Equal(25, Assert.IsType<IntValue>(res.Value).Value);

        // Direct unit coverage for value canonical strings and equality
        var i1 = new IntValue(42, PrimitiveType.I32);
        var i2 = new IntValue(42, PrimitiveType.I32);
        Assert.True(i1.ValueEquals(i2));
        Assert.Equal("42:i32", i1.ToString());

        var u1 = new UIntValue(7, PrimitiveType.U16);
        Assert.True(u1.ValueEquals(new UIntValue(7, PrimitiveType.U16)));
        Assert.Equal("7:u16", u1.ToCanonicalString());

        var f1 = new FloatValue(1.5, PrimitiveType.F64);
        Assert.True(f1.ValueEquals(new FloatValue(1.5, PrimitiveType.F64)));
        Assert.Equal("1.5:f64", f1.ToCanonicalString());

        var r1 = new RangeValue(0, 10, isInclusive: false);
        var r2 = new RangeValue(0, 10, isInclusive: true);
        Assert.False(r1.ValueEquals(r2));
        Assert.Equal("0..10", r1.ToCanonicalString());
        Assert.Equal("0..=10", r2.ToCanonicalString());

        var arr = new ArrayValue(PrimitiveType.I32, [i1, i2], isMutable: false);
        Assert.Equal("[42:i32, 42:i32]", arr.ToCanonicalString());
        Assert.True(arr.ValueEquals(new ArrayValue(PrimitiveType.I32, [i1, i2], isMutable: true)));
    }
}
