using Laeradr.Isa.Model;
using Verdandi.Compiler.Codegen;
using Verdandi.Compiler.Linearize;
using Verdandi.Compiler.Regions;
using Verdandi.Frontend;
using FrontendSeverity = Verdandi.Frontend.Lexer.DiagnosticSeverity;

namespace Verdandi.Compiler;

/// <summary>
/// Public facade compiling Verdandi source code into a validated, deterministic
/// Laeradr Binary Container (.lbc) with region/seam metadata and optional .lasm disassembly.
/// </summary>
public static class VerdandiCompiler
{
    public static CompileResult Compile(
        string source,
        CompilerOptions? options = null,
        string? sourcePath = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        options ??= CompilerOptions.Default;

        var frontendOptions = options.FrontendOptions ?? new FrontendOptions(ComputeHashes: false);
        var frontend = FrontendPipeline.Compile(source, sourcePath, frontendOptions);
        return CompileFromFrontend(frontend, options);
    }

    public static CompileResult CompileFromFrontend(
        CompilationResult frontend,
        CompilerOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(frontend);
        options ??= CompilerOptions.Default;

        var diagnostics = new List<CompilerDiagnostic>(frontend.Diagnostics.Count);
        foreach (var d in frontend.Diagnostics)
        {
            diagnostics.Add(new CompilerDiagnostic(
                d.Code,
                MapSeverity(d.Severity),
                d.Message,
                d.SourcePath,
                d.Span.Line,
                d.Span.Column));
        }

        if (frontend.HasErrors)
        {
            return new CompileResult(
                Container: null,
                LbcBytes: ReadOnlyMemory<byte>.Empty,
                ContainerHash: ContentHash.Zero,
                Disassembly: null,
                LinearGraph: null,
                RegionTree: null,
                Diagnostics: diagnostics);
        }

        var linearGraph = VerdandiLinearizer.Linearize(frontend);
        var regionTree = RegionPartitioner.Partition(linearGraph, options);
        var codegen = IsaCodeGenerator.Emit(linearGraph, regionTree, options);
        diagnostics.AddRange(codegen.Diagnostics);

        return new CompileResult(
            codegen.Container,
            codegen.LbcBytes,
            codegen.ContainerHash,
            codegen.Disassembly,
            linearGraph,
            regionTree,
            diagnostics);
    }

    private static CompilerDiagnosticSeverity MapSeverity(FrontendSeverity severity) => severity switch
    {
        FrontendSeverity.Error => CompilerDiagnosticSeverity.Error,
        FrontendSeverity.Warning => CompilerDiagnosticSeverity.Warning,
        _ => CompilerDiagnosticSeverity.Info,
    };
}
