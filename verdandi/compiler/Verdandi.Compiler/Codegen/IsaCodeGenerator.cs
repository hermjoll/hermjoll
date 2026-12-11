using System.Collections.Immutable;
using Laeradr.Isa.Asm;
using Laeradr.Isa.Codec;
using Laeradr.Isa.Model;
using Laeradr.Isa.Validator;
using Verdandi.Compiler.Linearize;
using Verdandi.Compiler.Regions;

namespace Verdandi.Compiler.Codegen;

public sealed record CodegenOutput(
    LaeradrContainer Container,
    ReadOnlyMemory<byte> LbcBytes,
    ContentHash ContainerHash,
    string? Disassembly,
    IReadOnlyList<CompilerDiagnostic> Diagnostics);

/// <summary>
/// Emits a canonical, deterministic <see cref="LaeradrContainer"/>, encodes `.lbc`,
/// optionally disassembles `.lasm`, and validates output via <see cref="IsaValidator"/>.
/// </summary>
public static class IsaCodeGenerator
{
    public static CodegenOutput Emit(
        LinearNetGraph graph,
        RegionTree regions,
        CompilerOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(regions);
        options ??= CompilerOptions.Default;

        var diagnostics = new List<CompilerDiagnostic>();
        var templates = ImmutableArray.CreateBuilder<NetTemplate>(graph.Templates.Length);

        for (var i = 0; i < graph.Templates.Length; i++)
        {
            var linear = graph.Templates[i];
            var seam = regions.SeamByTemplateIndex.TryGetValue(i, out var meta)
                ? meta
                : new SeamMetadata(
                    (ushort)Math.Min(linear.RootPortCount, ushort.MaxValue),
                    (uint)linear.Nodes.Length,
                    (uint)linear.Nodes.Length,
                    linear.PlacementHint);

            var rawTemplate = new NetTemplate(
                linear.Name,
                ContentHash.Zero,
                linear.RootPortCount,
                seam,
                linear.Nodes,
                linear.Wires,
                linear.ActivePairs);

            var hash = LbcCodec.ComputeTemplateHash(rawTemplate);
            templates.Add(rawTemplate with { ContentHash = hash });
        }

        var container = new LaeradrContainer(
            FormatVersion: LbcFormat.CurrentVersion,
            FeatureFlags: 0,
            Imports: graph.Imports.IsDefault ? [] : graph.Imports,
            Templates: templates.MoveToImmutable(),
            ConstantChunks: graph.ConstantChunks,
            EntryTemplateIndex: graph.EntryTemplateIndex);

        if (options.ValidateOutput)
        {
            var validation = IsaValidator.Validate(container, new ValidationOptions(VerifyContentHashes: false));
            if (!validation.IsSuccess)
            {
                foreach (var diag in validation.Diagnostics)
                {
                    diagnostics.Add(new CompilerDiagnostic(
                        diag.Code,
                        CompilerDiagnosticSeverity.Error,
                        diag.Message));
                }
            }
        }

        ReadOnlyMemory<byte> lbcBytes = ReadOnlyMemory<byte>.Empty;
        var containerHash = ContentHash.Zero;
        var encoded = LbcCodec.Encode(container);
        if (encoded.IsSuccess && encoded.Value is not null)
        {
            lbcBytes = encoded.Value;
            containerHash = LbcCodec.ComputeContainerHash(encoded.Value);
        }
        else
        {
            foreach (var diag in encoded.Diagnostics)
            {
                diagnostics.Add(new CompilerDiagnostic(
                    diag.Code,
                    CompilerDiagnosticSeverity.Error,
                    diag.Message));
            }
        }

        string? disassembly = options.EmitDisassembly
            ? LasmDisassembler.Disassemble(container)
            : null;

        return new CodegenOutput(container, lbcBytes, containerHash, disassembly, diagnostics);
    }
}
