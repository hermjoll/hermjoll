using System.Globalization;

namespace Verdandi.Frontend.Lexer;

public enum DiagnosticSeverity
{
    Info,
    Warning,
    Error,
}

public sealed record Diagnostic(
    string Code,
    DiagnosticSeverity Severity,
    string Message,
    TextSpan Span,
    string? SourcePath = null)
{
    public override string ToString()
    {
        var location = SourcePath is null
            ? string.Format(CultureInfo.InvariantCulture, "({0},{1})", Span.Line, Span.Column)
            : string.Format(CultureInfo.InvariantCulture, "{0}({1},{2})", SourcePath, Span.Line, Span.Column);
        return string.Format(CultureInfo.InvariantCulture, "{0} {1} {2}: {3}", location, Severity, Code, Message);
    }
}
