using Verdandi.Frontend;
using Verdandi.Interpreter.Eval;
using Verdandi.Interpreter.Ir;

namespace Verdandi.Interpreter;

/// <summary>
/// High-level facade for compiling, lowering, and deterministically evaluating Verdandi programs.
/// </summary>
public static class VerdandiInterpreter
{
    public static IrProgram CompileAndLower(
        string source,
        string? sourcePath = null,
        FrontendOptions? frontendOptions = null,
        IrLoweringOptions? loweringOptions = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        var compiled = FrontendPipeline.Compile(source, sourcePath, frontendOptions);
        return IrLowerer.Lower(compiled, loweringOptions);
    }

    public static EvalResult CompileAndRun(
        string source,
        string entryFunction = "Main",
        IReadOnlyDictionary<string, VerdandiValue>? arguments = null,
        InterpreterOptions? options = null,
        FrontendOptions? frontendOptions = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(entryFunction);

        var opts = options ?? new InterpreterOptions();
        var program = CompileAndLower(
            source,
            sourcePath: null,
            frontendOptions,
            new IrLoweringOptions(ElideNeedsChecks: opts.ElideNeedsChecks));
        return VerdandiEvaluator.Evaluate(program, entryFunction, arguments, opts);
    }

    public static EvalResult CompileMultiNamespaceAndRun(
        IReadOnlyDictionary<string, string> namespaceSources,
        string entryNamespace,
        string entryFunction = "Main",
        IReadOnlyDictionary<string, VerdandiValue>? arguments = null,
        InterpreterOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(namespaceSources);
        ArgumentNullException.ThrowIfNull(entryNamespace);
        ArgumentNullException.ThrowIfNull(entryFunction);

        var opts = options ?? new InterpreterOptions();
        var compiled = FrontendPipeline.CompileMultiNamespace(namespaceSources, entryNamespace);
        var program = IrLowerer.Lower(compiled, new IrLoweringOptions(ElideNeedsChecks: opts.ElideNeedsChecks));
        return VerdandiEvaluator.Evaluate(program, entryFunction, arguments, opts);
    }

    public static EvalResult Run(
        IrProgram program,
        string entryFunction = "Main",
        IReadOnlyDictionary<string, VerdandiValue>? arguments = null,
        InterpreterOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(program);
        ArgumentNullException.ThrowIfNull(entryFunction);
        return VerdandiEvaluator.Evaluate(program, entryFunction, arguments, options);
    }
}
