using System.Collections.Immutable;

namespace Laeradr.Isa.Model;

public enum DiagnosticSeverity
{
    Error = 0,
    Warning = 1,
}

public sealed record IsaDiagnostic(
    string Code,
    DiagnosticSeverity Severity,
    string Message,
    long? ByteOffset = null,
    int? TemplateIndex = null,
    int? Line = null,
    int? Column = null);

public sealed record IsaResult<T>(T? Value, ImmutableArray<IsaDiagnostic> Diagnostics)
{
    public bool IsSuccess =>
        Diagnostics.IsDefaultOrEmpty
        || !Diagnostics.Any(static d => d.Severity == DiagnosticSeverity.Error);
}

public static class IsaResult
{
    public static IsaResult<T> Ok<T>(T value) => new(value, []);

    public static IsaResult<T> Fail<T>(params IsaDiagnostic[] diagnostics) =>
        new(default, [.. diagnostics]);

    public static IsaResult<T> Fail<T>(ImmutableArray<IsaDiagnostic> diagnostics) =>
        new(default, diagnostics);
}
