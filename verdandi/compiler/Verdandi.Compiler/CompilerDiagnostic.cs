namespace Verdandi.Compiler;

public enum CompilerDiagnosticSeverity
{
    Info = 0,
    Warning = 1,
    Error = 2,
}

public sealed record CompilerDiagnostic(
    string Code,
    CompilerDiagnosticSeverity Severity,
    string Message,
    string? SourcePath = null,
    int? Line = null,
    int? Column = null);
