namespace Verdandi.Frontend.Lexer;

public readonly record struct Token(
    TokenKind Kind,
    string Text,
    TextSpan Span,
    object? Value = null,
    string? Suffix = null);

public sealed record LexResult(
    IReadOnlyList<Token> Tokens,
    IReadOnlyList<Diagnostic> Diagnostics)
{
    public bool HasErrors => Diagnostics.Any(static d => d.Severity == DiagnosticSeverity.Error);
}
