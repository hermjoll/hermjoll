namespace Verdandi.Frontend.Lexer;

/// <summary>
/// Source span with 0-based byte/char offset and 1-based line and column.
/// </summary>
public readonly record struct TextSpan(int Start, int Length, int Line, int Column)
{
    public static readonly TextSpan Empty = new(0, 0, 1, 1);

    public int End => Start + Length;

    public TextSpan Merge(TextSpan other)
    {
        var start = Start <= other.Start ? Start : other.Start;
        var line = Start <= other.Start ? Line : other.Line;
        var column = Start <= other.Start ? Column : other.Column;
        var end = End >= other.End ? End : other.End;
        return new TextSpan(start, end - start, line, column);
    }
}
