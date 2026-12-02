using Verdandi.Interpreter.Ir;
using Verdandi.Interpreter.Trace;

namespace Verdandi.Interpreter.Eval;

public sealed record InterpreterOptions(
    int MaxSteps = 100_000,
    int MaxCallDepth = 256,
    bool ElideNeedsChecks = false,
    bool EnableTracing = false);

public sealed record EvalResult(
    VerdandiValue? Value,
    RuntimeEffect? UnhandledEffect,
    string? RuntimeError,
    long StepsExecuted,
    ExecutionTrace? Trace)
{
    public bool Succeeded => UnhandledEffect is null && RuntimeError is null;

    public string ToCanonicalOutcome()
    {
        if (RuntimeError is not null)
        {
            return $"ERROR:{RuntimeError}";
        }

        if (UnhandledEffect is not null)
        {
            return $"EFFECT:{UnhandledEffect.ToCanonicalString()}";
        }

        return $"OK:{(Value ?? NoneValue.Instance).ToCanonicalString()}";
    }
}
