using Verdandi.Frontend.Lexer;
using Xunit;

namespace Verdandi.Frontend.Tests;

public sealed class LexerTests
{
    [Fact]
    public void Lex_AllKeywordsAndBorrowMut_ProducesExpectedTokenKinds()
    {
        const string source =
            "struct singleton interface effect actor func mut consume where needs has with " +
            "implements yields does op perform throw handle on then ret let var borrow borrow! " +
            "defer errdefer if elsif else match case for in do while end import as typealias " +
            "linear and or not true false";

        var result = VerdandiLexer.Lex(source);

        Assert.False(result.HasErrors);
        TokenKind[] expected =
        [
            TokenKind.Struct, TokenKind.Singleton, TokenKind.Interface, TokenKind.Effect,
            TokenKind.Actor, TokenKind.Func, TokenKind.Mut, TokenKind.Consume,
            TokenKind.Where, TokenKind.Needs, TokenKind.Has, TokenKind.With,
            TokenKind.Implements, TokenKind.Yields, TokenKind.Does, TokenKind.Op,
            TokenKind.Perform, TokenKind.Throw, TokenKind.Handle, TokenKind.On,
            TokenKind.Then, TokenKind.Ret, TokenKind.Let, TokenKind.Var,
            TokenKind.Borrow, TokenKind.BorrowMut, TokenKind.Defer, TokenKind.ErrDefer,
            TokenKind.If, TokenKind.Elsif, TokenKind.Else, TokenKind.Match,
            TokenKind.Case, TokenKind.For, TokenKind.In, TokenKind.Do,
            TokenKind.While, TokenKind.End, TokenKind.Import, TokenKind.As,
            TokenKind.TypeAlias, TokenKind.Linear, TokenKind.And, TokenKind.Or,
            TokenKind.Not, TokenKind.True, TokenKind.False, TokenKind.EndOfFile,
        ];

        Assert.Equal(expected, result.Tokens.Select(static t => t.Kind).ToArray());
        Assert.Equal(true, result.Tokens[^3].Value);
        Assert.Equal(false, result.Tokens[^2].Value);
    }

    [Fact]
    public void Lex_NestedBlockCommentsAndLineComments_SkipsCleanly()
    {
        const string source =
            "// line comment\n" +
            "let /* outer /* inner /* deep */ */ still outer\nline2 */ x = 42 // trailing\r\n" +
            "ret x";

        var result = VerdandiLexer.Lex(source, "sample.vrd");

        Assert.False(result.HasErrors);
        var kinds = result.Tokens.Where(static t => t.Kind != TokenKind.Newline).Select(static t => t.Kind).ToArray();
        Assert.Equal(
            [TokenKind.Let, TokenKind.Identifier, TokenKind.Equal, TokenKind.IntLiteral, TokenKind.Ret, TokenKind.Identifier, TokenKind.EndOfFile],
            kinds);
    }

    [Fact]
    public void Lex_LiteralsAndRanges_DistinguishesFloatsFromRangeDots()
    {
        const string source =
            "0..100 1..=10 1_000 0x42 0b1010 0o755 3.14 2.5e-2 1e+3 \"hi\\n\\r\\t\\\\\\\"\\'\\0\\x41\" 'a' '\\n' '\\x42'";

        var result = VerdandiLexer.Lex(source);

        Assert.False(result.HasErrors);
        var tokens = result.Tokens;
        Assert.Equal(TokenKind.IntLiteral, tokens[0].Kind);
        Assert.Equal(0L, tokens[0].Value);
        Assert.Equal(TokenKind.DotDot, tokens[1].Kind);
        Assert.Equal(100L, tokens[2].Value);
        Assert.Equal(TokenKind.DotDotEqual, tokens[4].Kind);
        Assert.Equal(1000L, tokens[6].Value);
        Assert.Equal(0x42L, tokens[7].Value);
        Assert.Equal(0b1010L, tokens[8].Value);
        Assert.Equal(493L, tokens[9].Value);
        Assert.Equal(3.14, (double)tokens[10].Value!, 6);
        Assert.Equal(0.025, (double)tokens[11].Value!, 6);
        Assert.Equal(1000.0, (double)tokens[12].Value!, 6);
        Assert.Equal("hi\n\r\t\\\"'\0A", tokens[13].Value);
        Assert.Equal('a', tokens[14].Value);
        Assert.Equal('\n', tokens[15].Value);
        Assert.Equal('B', tokens[16].Value);
    }

    [Fact]
    public void Lex_OperatorsAndPunctuation_ScansAllSymbols()
    {
        const string source = "( ) [ ] , . .. ..= : <: = == != < <= > >= + - * / % | & \\ @ !";
        var result = VerdandiLexer.Lex(source);

        Assert.False(result.HasErrors);
        TokenKind[] expected =
        [
            TokenKind.LParen, TokenKind.RParen, TokenKind.LBracket, TokenKind.RBracket,
            TokenKind.Comma, TokenKind.Dot, TokenKind.DotDot, TokenKind.DotDotEqual,
            TokenKind.Colon, TokenKind.Subtype, TokenKind.Equal, TokenKind.EqualEqual,
            TokenKind.BangEqual, TokenKind.Less, TokenKind.LessEqual, TokenKind.Greater,
            TokenKind.GreaterEqual, TokenKind.Plus, TokenKind.Minus, TokenKind.Star,
            TokenKind.Slash, TokenKind.Percent, TokenKind.Pipe, TokenKind.Ampersand,
            TokenKind.Backslash, TokenKind.At, TokenKind.Bang, TokenKind.EndOfFile,
        ];
        Assert.Equal(expected, result.Tokens.Select(static t => t.Kind).ToArray());
    }

    [Theory]
    [InlineData("/* unterminated /* nested */", "VRD0001")]
    [InlineData("\"unterminated\n", "VRD0002")]
    [InlineData("'a", "VRD0003")]
    [InlineData("'ab'", "VRD0003")]
    [InlineData("''", "VRD0004")]
    [InlineData("\"\\q\"", "VRD0005")]
    [InlineData("\"\\xZ\"", "VRD0005")]
    [InlineData("1.0e", "VRD0006")]
    [InlineData("1e9999", "VRD0006")]
    [InlineData("9999999999999999999999999", "VRD0007")]
    [InlineData("0x", "VRD0007")]
    [InlineData("0xFFFFFFFFFFFFFFFFFFFF", "VRD0007")]
    [InlineData("$", "VRD0008")]
    public void Lex_MalformedInputs_ReportsExpectedDiagnosticCode(string source, string expectedCode)
    {
        var result = VerdandiLexer.Lex(source, "bad.vrd");

        Assert.True(result.HasErrors);
        Assert.Contains(result.Diagnostics, d => d.Code == expectedCode);
        Assert.Contains("bad.vrd", result.Diagnostics[0].ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void TextSpan_MergeAndDiagnosticFormatting_WorksAsExpected()
    {
        var a = new TextSpan(2, 3, 1, 3);
        var b = new TextSpan(10, 4, 2, 1);
        var merged = a.Merge(b);
        var mergedRev = b.Merge(a);

        Assert.Equal(2, merged.Start);
        Assert.Equal(14, merged.End);
        Assert.Equal(merged, mergedRev);

        var diagNoPath = new Diagnostic("VRD0001", DiagnosticSeverity.Warning, "msg", a);
        Assert.Contains("(1,3) Warning VRD0001: msg", diagNoPath.ToString(), StringComparison.Ordinal);
    }
}
