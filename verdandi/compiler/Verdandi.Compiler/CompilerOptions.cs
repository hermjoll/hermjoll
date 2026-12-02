using Verdandi.Frontend;

namespace Verdandi.Compiler;

public sealed record CompilerOptions(
    FrontendOptions? FrontendOptions = null,
    uint MinSeamWorkThreshold = 8,
    uint MinSeamSlotsThreshold = 4,
    bool EmitDisassembly = false,
    bool ValidateOutput = true)
{
    public static CompilerOptions Default { get; } = new();
}
