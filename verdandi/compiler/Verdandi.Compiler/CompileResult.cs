using Laeradr.Isa.Model;
using Verdandi.Compiler.Linearize;
using Verdandi.Compiler.Regions;

namespace Verdandi.Compiler;

public sealed record CompileResult(
    LaeradrContainer? Container,
    ReadOnlyMemory<byte> LbcBytes,
    ContentHash ContainerHash,
    string? Disassembly,
    LinearNetGraph? LinearGraph,
    RegionTree? RegionTree,
    IReadOnlyList<CompilerDiagnostic> Diagnostics)
{
    public bool HasErrors => Diagnostics.Any(static d => d.Severity == CompilerDiagnosticSeverity.Error);
}
