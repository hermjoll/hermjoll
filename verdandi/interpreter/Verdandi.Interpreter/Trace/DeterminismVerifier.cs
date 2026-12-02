using System.Globalization;
using Verdandi.Interpreter.Eval;
using Verdandi.Interpreter.Ir;

namespace Verdandi.Interpreter.Trace;

public sealed record DeterminismReport(
    bool IsDeterministic,
    int RunsExecuted,
    string CanonicalOutcome,
    long StepsExecuted,
    string TraceHash,
    string? MismatchDetail);

/// <summary>
/// Verifies that a pure or single-sender Verdandi program produces bit-identical
/// canonical outcomes, step counts, and execution trace hashes across repeated runs.
/// </summary>
public static class DeterminismVerifier
{
    public static DeterminismReport Verify(
        IrProgram program,
        string entryFunction = "Main",
        IReadOnlyDictionary<string, VerdandiValue>? arguments = null,
        InterpreterOptions? options = null,
        int runs = 3)
    {
        ArgumentNullException.ThrowIfNull(program);
        ArgumentNullException.ThrowIfNull(entryFunction);
        if (runs < 2)
        {
            throw new ArgumentOutOfRangeException(nameof(runs), runs, "At least 2 runs are required to verify determinism.");
        }

        var effectiveOptions = (options ?? new InterpreterOptions()) with { EnableTracing = true };

        var baseline = VerdandiEvaluator.Evaluate(program, entryFunction, arguments, effectiveOptions);
        var baseOutcome = baseline.ToCanonicalOutcome();
        var baseSteps = baseline.StepsExecuted;
        var baseHash = baseline.Trace?.ComputeSha256Hex() ?? string.Empty;

        for (var i = 1; i < runs; i++)
        {
            var current = VerdandiEvaluator.Evaluate(program, entryFunction, arguments, effectiveOptions);
            var mismatch = CompareRun(baseOutcome, baseSteps, baseHash, current, i + 1);
            if (mismatch is not null)
            {
                return new DeterminismReport(
                    IsDeterministic: false,
                    RunsExecuted: i + 1,
                    CanonicalOutcome: baseOutcome,
                    StepsExecuted: baseSteps,
                    TraceHash: baseHash,
                    MismatchDetail: mismatch);
            }
        }

        return new DeterminismReport(
            IsDeterministic: true,
            RunsExecuted: runs,
            CanonicalOutcome: baseOutcome,
            StepsExecuted: baseSteps,
            TraceHash: baseHash,
            MismatchDetail: null);
    }

    public static string? CompareRun(
        string baseOutcome,
        long baseSteps,
        string baseHash,
        EvalResult current,
        int runNumber)
    {
        ArgumentNullException.ThrowIfNull(baseOutcome);
        ArgumentNullException.ThrowIfNull(baseHash);
        ArgumentNullException.ThrowIfNull(current);

        var curOutcome = current.ToCanonicalOutcome();
        if (!string.Equals(baseOutcome, curOutcome, StringComparison.Ordinal))
        {
            return string.Format(
                CultureInfo.InvariantCulture,
                "Run {0} outcome '{1}' differed from baseline '{2}'.",
                runNumber,
                curOutcome,
                baseOutcome);
        }

        if (current.StepsExecuted != baseSteps)
        {
            return string.Format(
                CultureInfo.InvariantCulture,
                "Run {0} step count {1} differed from baseline {2}.",
                runNumber,
                current.StepsExecuted,
                baseSteps);
        }

        var curHash = current.Trace?.ComputeSha256Hex() ?? string.Empty;
        if (!string.Equals(baseHash, curHash, StringComparison.Ordinal))
        {
            return string.Format(
                CultureInfo.InvariantCulture,
                "Run {0} trace hash '{1}' differed from baseline '{2}'.",
                runNumber,
                curHash,
                baseHash);
        }

        return null;
    }
}
