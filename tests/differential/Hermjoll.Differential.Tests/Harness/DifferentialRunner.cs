using Laeradr.Isa.Asm;
using Laeradr.Isa.Codec;
using Laeradr.Isa.Model;
using Laeradr.Isa.Validator;
using Laeradr.Simulator;
using Laeradr.Simulator.Tile;
using Verdandi.Compiler;
using Verdandi.Interpreter;
using Verdandi.Interpreter.Eval;
using Xunit;

namespace Hermjoll.Differential.Tests.Harness;

internal sealed record DifferentialOptions(
    int MeshWidth = 1,
    int MeshHeight = 1,
    int SlotsPerTile = 65536,
    int ActiveQueueCapacity = 8192,
    ulong MaxSteps = 1_000_000,
    bool EnableSpilling = false,
    InterpreterOptions? InterpreterOptions = null)
{
    public static DifferentialOptions Default { get; } = new();
}

internal sealed record DifferentialRunResult(
    EvalResult InterpreterResult,
    CompileResult CompileResult,
    LaeradrContainer DecodedContainer,
    SimulationResult SimulationResult,
    SimValue SimReturnValue,
    ValueEquivalenceResult Equivalence);

/// <summary>
/// End-to-end differential oracle executing a Verdandi program through both:
/// 1) <see cref="VerdandiInterpreter.CompileAndRun"/> (reference interpreter), and
/// 2) <see cref="VerdandiCompiler.Compile"/> -> <see cref="IsaValidator.Validate"/> ->
///    <see cref="LbcCodec.Encode"/>/<see cref="LbcCodec.Decode"/> -> <see cref="ChipSimulator"/>.
/// </summary>
internal static class DifferentialRunner
{
    public static DifferentialRunResult Run(
        string source,
        DifferentialOptions? options = null,
        string? sourcePath = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        options ??= DifferentialOptions.Default;

        // 1. Reference interpreter execution.
        var interpResult = VerdandiInterpreter.CompileAndRun(
            source,
            entryFunction: "Main",
            options: options.InterpreterOptions);

        // 2. Compile Verdandi source -> .lbc container.
        var compileResult = VerdandiCompiler.Compile(
            source,
            new CompilerOptions(EmitDisassembly: false, ValidateOutput: true),
            sourcePath);

        Assert.False(
            compileResult.HasErrors,
            $"VerdandiCompiler failed: {string.Join("; ", compileResult.Diagnostics.Select(static d => $"{d.Code}: {d.Message}"))}");
        Assert.NotNull(compileResult.Container);
        Assert.False(compileResult.LbcBytes.IsEmpty);

        // 3. Validate compiled container and round-trip through .lbc binary codec.
        var preValidation = IsaValidator.Validate(compileResult.Container!);
        Assert.True(
            preValidation.IsSuccess,
            $"IsaValidator (pre-codec) failed: {string.Join("; ", preValidation.Diagnostics.Select(static d => $"{d.Code}: {d.Message}"))}");

        var decodedResult = LbcCodec.Decode(compileResult.LbcBytes.Span);
        Assert.True(
            decodedResult.IsSuccess,
            $"LbcCodec.Decode failed: {string.Join("; ", decodedResult.Diagnostics.Select(static d => $"{d.Code}: {d.Message}"))}");
        var decodedContainer = decodedResult.Value!;

        var postValidation = IsaValidator.Validate(decodedContainer);
        Assert.True(
            postValidation.IsSuccess,
            $"IsaValidator (post-codec) failed: {string.Join("; ", postValidation.Diagnostics.Select(static d => $"{d.Code}: {d.Message}"))}");

        // 4. Execute decoded container on Laeradr.Simulator.
        var (simResult, returnValue) = RunContainerOnSimulator(decodedContainer, options);

        // 5. Compare value-for-value (or effect-for-ERR).
        var equivalence = ValueEquivalence.Compare(interpResult, simResult, returnValue);

        return new DifferentialRunResult(
            interpResult,
            compileResult,
            decodedContainer,
            simResult,
            returnValue,
            equivalence);
    }

    public static (SimulationResult Result, SimValue ReturnValue) RunContainerOnSimulator(
        LaeradrContainer container,
        DifferentialOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(container);
        options ??= DifferentialOptions.Default;

        var simConfig = new SimulatorConfig(
            MeshWidth: options.MeshWidth,
            MeshHeight: options.MeshHeight,
            SlotsPerTile: options.SlotsPerTile,
            ActiveQueueCapacity: options.ActiveQueueCapacity,
            MaxSteps: options.MaxSteps,
            EnableSpilling: options.EnableSpilling,
            ValidateContainer: true);

        var sim = new ChipSimulator(container, simConfig);
        sim.LoadEntry(tileId: 0, regionId: 0);

        var simResult = sim.Run(options.MaxSteps);

        // Verdandi functions are lowered as 2-root templates: root.0 = parameter tuple, root.1 = return value.
        var entryTemplate = container.Templates[(int)container.EntryTemplateIndex!.Value];
        var returnRootIndex = entryTemplate.RootPortCount >= 2 ? 1u : 0u;
        var returnValue = sim.ReadRootValue(returnRootIndex, tileId: 0);

        return (simResult, returnValue);
    }

    public static DifferentialRunResult AssertEquivalent(
        string source,
        DifferentialOptions? options = null,
        string? sourcePath = null)
    {
        var run = Run(source, options, sourcePath);
        if (!run.Equivalence.IsEquivalent)
        {
            var lasm = LasmDisassembler.Disassemble(run.DecodedContainer);
            Assert.Fail(
                $"Differential mismatch: {run.Equivalence.DifferenceReason}\n"
                + $"  Interpreter: {run.InterpreterResult.ToCanonicalOutcome()} (steps={run.InterpreterResult.StepsExecuted})\n"
                + $"  Simulator:   {ValueEquivalence.FormatSimValue(run.SimReturnValue)} "
                + $"(normalForm={run.SimulationResult.ReachedNormalForm}, interactions={run.SimulationResult.TotalInteractions})\n"
                + $"--- LASM ---\n{lasm}");
        }

        return run;
    }

    public static void AssertMultiTileConfluence(
        string source,
        DifferentialOptions? baseOptions = null,
        string? sourcePath = null)
    {
        baseOptions ??= DifferentialOptions.Default;

        // Run 1x1 baseline and verify equivalence with interpreter.
        var run1x1 = AssertEquivalent(source, baseOptions with { MeshWidth = 1, MeshHeight = 1 }, sourcePath);

        // Run the exact same decoded container on 2x2 and 4x4 grids.
        var (res2x2, val2x2) = RunContainerOnSimulator(
            run1x1.DecodedContainer,
            baseOptions with { MeshWidth = 2, MeshHeight = 2 });
        var (res4x4, val4x4) = RunContainerOnSimulator(
            run1x1.DecodedContainer,
            baseOptions with { MeshWidth = 4, MeshHeight = 4 });

        Assert.True(res2x2.ReachedNormalForm, "2x2 grid failed to reach normal form.");
        Assert.True(res4x4.ReachedNormalForm, "4x4 grid failed to reach normal form.");

        Assert.True(
            run1x1.SimReturnValue.StructurallyEquals(val2x2),
            $"Multi-tile confluence mismatch (1x1 vs 2x2): 1x1={ValueEquivalence.FormatSimValue(run1x1.SimReturnValue)} vs 2x2={ValueEquivalence.FormatSimValue(val2x2)}");
        Assert.True(
            run1x1.SimReturnValue.StructurallyEquals(val4x4),
            $"Multi-tile confluence mismatch (1x1 vs 4x4): 1x1={ValueEquivalence.FormatSimValue(run1x1.SimReturnValue)} vs 4x4={ValueEquivalence.FormatSimValue(val4x4)}");
    }

    public static void AssertPlacementHintInvariance(
        string baselineSource,
        string annotatedSource,
        DifferentialOptions? options = null)
    {
        options ??= new DifferentialOptions(MeshWidth: 4, MeshHeight: 4);

        var baseline = AssertEquivalent(baselineSource, options);
        var annotated = AssertEquivalent(annotatedSource, options);

        Assert.True(
            baseline.SimReturnValue.StructurallyEquals(annotated.SimReturnValue),
            $"Placement-hint invariance violated: baseline={ValueEquivalence.FormatSimValue(baseline.SimReturnValue)} vs annotated={ValueEquivalence.FormatSimValue(annotated.SimReturnValue)}");
    }
}
