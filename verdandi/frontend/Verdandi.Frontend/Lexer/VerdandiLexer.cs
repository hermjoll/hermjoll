using System.Collections.Frozen;
using System.Globalization;
using System.Text;

namespace Verdandi.Frontend.Lexer;

/// <summary>
/// Single-pass O(n) lexer for Verdandi source text.
/// </summary>
public sealed class VerdandiLexer
{
    private static readonly FrozenDictionary<string, (TokenKind Kind, string CanonicalText)> Keywords =
        new Dictionary<string, (TokenKind, string)>(StringComparer.Ordinal)
        {
            ["struct"] = (TokenKind.Struct, "struct"),
            ["singleton"] = (TokenKind.Singleton, "singleton"),
            ["interface"] = (TokenKind.Interface, "interface"),
            ["effect"] = (TokenKind.Effect, "effect"),
            ["actor"] = (TokenKind.Actor, "actor"),
            ["func"] = (TokenKind.Func, "func"),
            ["mut"] = (TokenKind.Mut, "mut"),
            ["consume"] = (TokenKind.Consume, "consume"),
            ["where"] = (TokenKind.Where, "where"),
            ["needs"] = (TokenKind.Needs, "needs"),
            ["has"] = (TokenKind.Has, "has"),
            ["with"] = (TokenKind.With, "with"),
            ["implements"] = (TokenKind.Implements, "implements"),
            ["yields"] = (TokenKind.Yields, "yields"),
            ["does"] = (TokenKind.Does, "does"),
            ["op"] = (TokenKind.Op, "op"),
            ["perform"] = (TokenKind.Perform, "perform"),
            ["throw"] = (TokenKind.Throw, "throw"),
            ["handle"] = (TokenKind.Handle, "handle"),
            ["on"] = (TokenKind.On, "on"),
            ["then"] = (TokenKind.Then, "then"),
            ["ret"] = (TokenKind.Ret, "ret"),
            ["let"] = (TokenKind.Let, "let"),
            ["var"] = (TokenKind.Var, "var"),
            ["borrow"] = (TokenKind.Borrow, "borrow"),
            ["defer"] = (TokenKind.Defer, "defer"),
            ["errdefer"] = (TokenKind.ErrDefer, "errdefer"),
            ["if"] = (TokenKind.If, "if"),
            ["elsif"] = (TokenKind.Elsif, "elsif"),
            ["else"] = (TokenKind.Else, "else"),
            ["match"] = (TokenKind.Match, "match"),
            ["case"] = (TokenKind.Case, "case"),
            ["for"] = (TokenKind.For, "for"),
            ["in"] = (TokenKind.In, "in"),
            ["do"] = (TokenKind.Do, "do"),
            ["while"] = (TokenKind.While, "while"),
            ["end"] = (TokenKind.End, "end"),
            ["import"] = (TokenKind.Import, "import"),
            ["as"] = (TokenKind.As, "as"),
            ["typealias"] = (TokenKind.TypeAlias, "typealias"),
            ["linear"] = (TokenKind.Linear, "linear"),
            ["and"] = (TokenKind.And, "and"),
            ["or"] = (TokenKind.Or, "or"),
            ["not"] = (TokenKind.Not, "not"),
            ["true"] = (TokenKind.True, "true"),
            ["false"] = (TokenKind.False, "false"),
        }.ToFrozenDictionary(StringComparer.Ordinal);

    private static readonly FrozenDictionary<string, (TokenKind Kind, string CanonicalText)>.AlternateLookup<ReadOnlySpan<char>> KeywordSpanLookup =
        Keywords.GetAlternateLookup<ReadOnlySpan<char>>();

    private readonly string _source;
    private readonly string? _sourcePath;
    private readonly List<Token> _tokens;
    private readonly List<Diagnostic> _diagnostics = [];
    private int _index;
    private int _line = 1;
    private int _column = 1;

    private VerdandiLexer(string source, string? sourcePath)
    {
        _source = source;
        _sourcePath = sourcePath;
        _tokens = new List<Token>(Math.Max(16, source.Length / 4));
    }

    public static LexResult Lex(string source, string? sourcePath = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        var lexer = new VerdandiLexer(source, sourcePath);
        return lexer.ScanAll();
    }

    private LexResult ScanAll()
    {
        while (_index < _source.Length)
        {
            var ch = _source[_index];

            if (ch is ' ' or '\t' or '\f' or '\v')
            {
                Advance();
                continue;
            }

            if (ch == '\r')
            {
                var start = _index;
                var line = _line;
                var col = _column;
                Advance();
                if (_index < _source.Length && _source[_index] == '\n')
                {
                    Advance();
                }

                _tokens.Add(new Token(TokenKind.Newline, "\n", new TextSpan(start, _index - start, line, col)));
                _line++;
                _column = 1;
                continue;
            }

            if (ch == '\n')
            {
                var span = new TextSpan(_index, 1, _line, _column);
                Advance();
                _tokens.Add(new Token(TokenKind.Newline, "\n", span));
                _line++;
                _column = 1;
                continue;
            }

            if (ch == '/' && Peek(1) == '/')
            {
                SkipLineComment();
                continue;
            }

            if (ch == '/' && Peek(1) == '*')
            {
                SkipBlockComment();
                continue;
            }

            if (ch == '"')
            {
                ScanString();
                continue;
            }

            if (ch == '\'')
            {
                ScanChar();
                continue;
            }

            if (char.IsAsciiDigit(ch))
            {
                ScanNumber();
                continue;
            }

            if (IsIdentifierStart(ch))
            {
                ScanIdentifierOrKeyword();
                continue;
            }

            ScanOperatorOrPunctuation();
        }

        _tokens.Add(new Token(TokenKind.EndOfFile, string.Empty, new TextSpan(_index, 0, _line, _column)));
        return new LexResult(_tokens, _diagnostics);
    }

    private char Peek(int offset)
    {
        var pos = _index + offset;
        return pos < _source.Length ? _source[pos] : '\0';
    }

    private char Advance()
    {
        var ch = _source[_index++];
        _column++;
        return ch;
    }

    private void SkipLineComment()
    {
        Advance(); // '/'
        Advance(); // '/'
        while (_index < _source.Length && _source[_index] is not '\n' and not '\r')
        {
            Advance();
        }
    }

    private void SkipBlockComment()
    {
        var start = _index;
        var startLine = _line;
        var startCol = _column;
        Advance(); // '/'
        Advance(); // '*'
        var depth = 1;

        while (_index < _source.Length && depth > 0)
        {
            var ch = _source[_index];
            if (ch == '/' && Peek(1) == '*')
            {
                Advance();
                Advance();
                depth++;
            }
            else if (ch == '*' && Peek(1) == '/')
            {
                Advance();
                Advance();
                depth--;
            }
            else if (ch == '\r')
            {
                Advance();
                if (_index < _source.Length && _source[_index] == '\n')
                {
                    Advance();
                }

                _line++;
                _column = 1;
            }
            else if (ch == '\n')
            {
                Advance();
                _line++;
                _column = 1;
            }
            else
            {
                Advance();
            }
        }

        if (depth > 0)
        {
            ReportError(
                "VRD0001",
                "Unterminated nested block comment.",
                new TextSpan(start, _index - start, startLine, startCol));
        }
    }

    private void ScanString()
    {
        var start = _index;
        var startLine = _line;
        var startCol = _column;
        Advance(); // '"'
        var sb = new StringBuilder();

        while (_index < _source.Length)
        {
            var ch = _source[_index];
            if (ch == '"')
            {
                Advance();
                var text = _source[start.._index];
                _tokens.Add(new Token(TokenKind.StringLiteral, text, new TextSpan(start, _index - start, startLine, startCol), sb.ToString()));
                return;
            }

            if (ch is '\n' or '\r')
            {
                break;
            }

            if (ch == '\\')
            {
                if (TryScanEscape(out var escaped))
                {
                    sb.Append(escaped);
                }

                continue;
            }

            sb.Append(Advance());
        }

        var errSpan = new TextSpan(start, _index - start, startLine, startCol);
        ReportError("VRD0002", "Unterminated string literal.", errSpan);
        _tokens.Add(new Token(TokenKind.Error, _source[start.._index], errSpan));
    }

    private void ScanChar()
    {
        var start = _index;
        var startLine = _line;
        var startCol = _column;
        Advance(); // '\''

        if (_index >= _source.Length || _source[_index] is '\n' or '\r')
        {
            var errSpan = new TextSpan(start, _index - start, startLine, startCol);
            ReportError("VRD0003", "Unterminated character literal.", errSpan);
            _tokens.Add(new Token(TokenKind.Error, _source[start.._index], errSpan));
            return;
        }

        if (_source[_index] == '\'')
        {
            Advance();
            var errSpan = new TextSpan(start, _index - start, startLine, startCol);
            ReportError("VRD0004", "Empty character literal.", errSpan);
            _tokens.Add(new Token(TokenKind.Error, _source[start.._index], errSpan));
            return;
        }

        char value;
        if (_source[_index] == '\\')
        {
            TryScanEscape(out value);
        }
        else
        {
            value = Advance();
        }

        if (_index < _source.Length && _source[_index] == '\'')
        {
            Advance();
            var span = new TextSpan(start, _index - start, startLine, startCol);
            _tokens.Add(new Token(TokenKind.CharLiteral, _source[start.._index], span, value));
            return;
        }

        while (_index < _source.Length && _source[_index] is not '\'' and not '\n' and not '\r')
        {
            Advance();
        }

        if (_index < _source.Length && _source[_index] == '\'')
        {
            Advance();
        }

        var invalidSpan = new TextSpan(start, _index - start, startLine, startCol);
        ReportError("VRD0003", "Invalid or unterminated character literal.", invalidSpan);
        _tokens.Add(new Token(TokenKind.Error, _source[start.._index], invalidSpan));
    }

    private bool TryScanEscape(out char result)
    {
        var start = _index;
        var line = _line;
        var col = _column;
        Advance(); // '\\'

        if (_index >= _source.Length)
        {
            ReportError("VRD0005", "Incomplete escape sequence.", new TextSpan(start, 1, line, col));
            result = '\0';
            return false;
        }

        var esc = Advance();
        switch (esc)
        {
            case 'n':
                result = '\n';
                return true;
            case 'r':
                result = '\r';
                return true;
            case 't':
                result = '\t';
                return true;
            case '\\':
                result = '\\';
                return true;
            case '"':
                result = '"';
                return true;
            case '\'':
                result = '\'';
                return true;
            case '0':
                result = '\0';
                return true;
            case 'x':
                if (_index + 1 < _source.Length && IsHexDigit(_source[_index]) && IsHexDigit(_source[_index + 1]))
                {
                    var hex = _source.Substring(_index, 2);
                    Advance();
                    Advance();
                    result = (char)Convert.ToInt32(hex, 16);
                    return true;
                }

                ReportError("VRD0005", "Invalid hexadecimal escape sequence.", new TextSpan(start, _index - start, line, col));
                result = '\0';
                return false;
            default:
                ReportError(
                    "VRD0005",
                    string.Format(CultureInfo.InvariantCulture, "Unknown escape sequence '\\{0}'.", esc),
                    new TextSpan(start, _index - start, line, col));
                result = esc;
                return false;
        }
    }

    private void ScanNumber()
    {
        var start = _index;
        var startLine = _line;
        var startCol = _column;

        if (_source[_index] == '0' && Peek(1) is 'x' or 'X')
        {
            Advance();
            Advance();
            ScanRadixInt(start, startLine, startCol, 16, IsHexDigit);
            return;
        }

        if (_source[_index] == '0' && Peek(1) is 'b' or 'B')
        {
            Advance();
            Advance();
            ScanRadixInt(start, startLine, startCol, 2, static c => c is '0' or '1');
            return;
        }

        if (_source[_index] == '0' && Peek(1) is 'o' or 'O')
        {
            Advance();
            Advance();
            ScanRadixInt(start, startLine, startCol, 8, static c => c is >= '0' and <= '7');
            return;
        }

        while (_index < _source.Length && (char.IsAsciiDigit(_source[_index]) || _source[_index] == '_'))
        {
            Advance();
        }

        var isFloat = false;
        if (_index < _source.Length && _source[_index] == '.' && Peek(1) != '.' && char.IsAsciiDigit(Peek(1)))
        {
            isFloat = true;
            Advance(); // '.'
            while (_index < _source.Length && (char.IsAsciiDigit(_source[_index]) || _source[_index] == '_'))
            {
                Advance();
            }
        }

        if (_index < _source.Length && _source[_index] is 'e' or 'E')
        {
            isFloat = true;
            Advance();
            if (_index < _source.Length && _source[_index] is '+' or '-')
            {
                Advance();
            }

            var expDigits = 0;
            while (_index < _source.Length && (char.IsAsciiDigit(_source[_index]) || _source[_index] == '_'))
            {
                if (_source[_index] != '_')
                {
                    expDigits++;
                }

                Advance();
            }

            if (expDigits == 0)
            {
                var errSpan = new TextSpan(start, _index - start, startLine, startCol);
                ReportError("VRD0006", "Missing exponent digits in floating-point literal.", errSpan);
                _tokens.Add(new Token(TokenKind.Error, _source[start.._index], errSpan));
                return;
            }
        }

        var text = _source[start.._index];
        var cleaned = text.Replace("_", string.Empty, StringComparison.Ordinal);
        var span = new TextSpan(start, _index - start, startLine, startCol);

        if (isFloat)
        {
            if (double.TryParse(cleaned, NumberStyles.Float, CultureInfo.InvariantCulture, out var floatValue) && double.IsFinite(floatValue))
            {
                _tokens.Add(new Token(TokenKind.FloatLiteral, text, span, floatValue));
            }
            else
            {
                ReportError("VRD0006", "Invalid or out-of-range floating-point literal.", span);
                _tokens.Add(new Token(TokenKind.Error, text, span));
            }
        }
        else
        {
            if (long.TryParse(cleaned, NumberStyles.Integer, CultureInfo.InvariantCulture, out var intValue))
            {
                _tokens.Add(new Token(TokenKind.IntLiteral, text, span, intValue));
            }
            else
            {
                ReportError("VRD0007", "Integer literal overflows 64-bit signed range.", span);
                _tokens.Add(new Token(TokenKind.Error, text, span));
            }
        }
    }

    private void ScanRadixInt(int start, int startLine, int startCol, int radix, Func<char, bool> isValidDigit)
    {
        var digitStart = _index;
        while (_index < _source.Length && (isValidDigit(_source[_index]) || _source[_index] == '_'))
        {
            Advance();
        }

        var text = _source[start.._index];
        var span = new TextSpan(start, _index - start, startLine, startCol);
        var digits = _source[digitStart.._index].Replace("_", string.Empty, StringComparison.Ordinal);

        if (digits.Length == 0)
        {
            ReportError("VRD0007", "Missing digits in integer literal.", span);
            _tokens.Add(new Token(TokenKind.Error, text, span));
            return;
        }

        try
        {
            var value = Convert.ToInt64(digits, radix);
            _tokens.Add(new Token(TokenKind.IntLiteral, text, span, value));
        }
        catch (OverflowException)
        {
            ReportError("VRD0007", "Integer literal overflows 64-bit signed range.", span);
            _tokens.Add(new Token(TokenKind.Error, text, span));
        }
    }

    private void ScanIdentifierOrKeyword()
    {
        var start = _index;
        var startLine = _line;
        var startCol = _column;
        Advance();

        while (_index < _source.Length && IsIdentifierPart(_source[_index]))
        {
            Advance();
        }

        var textSpan = _source.AsSpan(start, _index - start);
        if (textSpan.SequenceEqual("borrow") && _index < _source.Length && _source[_index] == '!')
        {
            Advance();
            _tokens.Add(new Token(TokenKind.BorrowMut, "borrow!", new TextSpan(start, _index - start, startLine, startCol)));
            return;
        }

        var span = new TextSpan(start, _index - start, startLine, startCol);
        if (KeywordSpanLookup.TryGetValue(textSpan, out var kw))
        {
            object? val = kw.Kind switch
            {
                TokenKind.True => true,
                TokenKind.False => false,
                _ => null,
            };
            _tokens.Add(new Token(kw.Kind, kw.CanonicalText, span, val));
        }
        else
        {
            _tokens.Add(new Token(TokenKind.Identifier, _source[start.._index], span));
        }
    }

    private void ScanOperatorOrPunctuation()
    {
        var start = _index;
        var startLine = _line;
        var startCol = _column;
        var ch = Advance();

        TokenKind kind;
        string text;
        switch (ch)
        {
            case '(':
                kind = TokenKind.LParen;
                text = "(";
                break;
            case ')':
                kind = TokenKind.RParen;
                text = ")";
                break;
            case '[':
                kind = TokenKind.LBracket;
                text = "[";
                break;
            case ']':
                kind = TokenKind.RBracket;
                text = "]";
                break;
            case ',':
                kind = TokenKind.Comma;
                text = ",";
                break;
            case ':':
                kind = TokenKind.Colon;
                text = ":";
                break;
            case '+':
                kind = TokenKind.Plus;
                text = "+";
                break;
            case '-':
                kind = TokenKind.Minus;
                text = "-";
                break;
            case '*':
                kind = TokenKind.Star;
                text = "*";
                break;
            case '/':
                kind = TokenKind.Slash;
                text = "/";
                break;
            case '%':
                kind = TokenKind.Percent;
                text = "%";
                break;
            case '|':
                kind = TokenKind.Pipe;
                text = "|";
                break;
            case '&':
                kind = TokenKind.Ampersand;
                text = "&";
                break;
            case '\\':
                kind = TokenKind.Backslash;
                text = "\\";
                break;
            case '@':
                kind = TokenKind.At;
                text = "@";
                break;
            case '.':
                if (_index < _source.Length && _source[_index] == '.')
                {
                    Advance();
                    if (_index < _source.Length && _source[_index] == '=')
                    {
                        Advance();
                        kind = TokenKind.DotDotEqual;
                        text = "..=";
                    }
                    else
                    {
                        kind = TokenKind.DotDot;
                        text = "..";
                    }
                }
                else
                {
                    kind = TokenKind.Dot;
                    text = ".";
                }

                break;
            case '=':
                if (_index < _source.Length && _source[_index] == '=')
                {
                    Advance();
                    kind = TokenKind.EqualEqual;
                    text = "==";
                }
                else
                {
                    kind = TokenKind.Equal;
                    text = "=";
                }

                break;
            case '!':
                if (_index < _source.Length && _source[_index] == '=')
                {
                    Advance();
                    kind = TokenKind.BangEqual;
                    text = "!=";
                }
                else
                {
                    kind = TokenKind.Bang;
                    text = "!";
                }

                break;
            case '<':
                if (_index < _source.Length && _source[_index] == ':')
                {
                    Advance();
                    kind = TokenKind.Subtype;
                    text = "<:";
                }
                else if (_index < _source.Length && _source[_index] == '=')
                {
                    Advance();
                    kind = TokenKind.LessEqual;
                    text = "<=";
                }
                else
                {
                    kind = TokenKind.Less;
                    text = "<";
                }

                break;
            case '>':
                if (_index < _source.Length && _source[_index] == '=')
                {
                    Advance();
                    kind = TokenKind.GreaterEqual;
                    text = ">=";
                }
                else
                {
                    kind = TokenKind.Greater;
                    text = ">";
                }

                break;
            default:
                var errSpan = new TextSpan(start, 1, startLine, startCol);
                ReportError(
                    "VRD0008",
                    string.Format(CultureInfo.InvariantCulture, "Unexpected character '{0}'.", ch),
                    errSpan);
                _tokens.Add(new Token(TokenKind.Error, _source[start.._index], errSpan));
                return;
        }

        var span = new TextSpan(start, _index - start, startLine, startCol);
        _tokens.Add(new Token(kind, text, span));
    }

    private static bool IsIdentifierStart(char ch) => char.IsAsciiLetter(ch) || ch == '_';

    private static bool IsIdentifierPart(char ch) => char.IsAsciiLetterOrDigit(ch) || ch == '_';

    private static bool IsHexDigit(char ch) =>
        char.IsAsciiDigit(ch) || ch is (>= 'a' and <= 'f') or (>= 'A' and <= 'F');

    private void ReportError(string code, string message, TextSpan span)
    {
        _diagnostics.Add(new Diagnostic(code, DiagnosticSeverity.Error, message, span, _sourcePath));
    }
}
