using System.Globalization;
using Verdandi.Frontend.Lexer;

namespace Verdandi.Frontend.Parser;

/// <summary>
/// Recursive-descent Wirthian parser for Verdandi with explicit end-delimiters,
/// no mixed infix operator precedence, and dual-form handler desugaring.
/// </summary>
public sealed class VerdandiParser
{
    private static readonly TokenKind[] EndOnly = [TokenKind.End];
    private static readonly TokenKind[] IfTerminators = [TokenKind.Elsif, TokenKind.Else, TokenKind.End];
    private static readonly TokenKind[] MatchCaseTerminators = [TokenKind.Case, TokenKind.End];
    private static readonly TokenKind[] HandleTerminators = [TokenKind.On, TokenKind.End];

    private readonly IReadOnlyList<Token> _tokens;
    private readonly string _namespaceName;
    private readonly string? _sourcePath;
    private readonly List<Diagnostic> _diagnostics = [];
    private int _pos;
    private int _parenDepth;

    private VerdandiParser(IReadOnlyList<Token> tokens, string namespaceName, string? sourcePath)
    {
        _tokens = tokens;
        _namespaceName = namespaceName;
        _sourcePath = sourcePath;
    }

    public static ParseResult Parse(string source, string namespaceName = "main", string? sourcePath = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        var lex = VerdandiLexer.Lex(source, sourcePath);
        var parser = new VerdandiParser(lex.Tokens, namespaceName, sourcePath);
        var result = parser.ParseCompilationUnit();
        if (lex.Diagnostics.Count == 0)
        {
            return result;
        }

        var combined = new List<Diagnostic>(lex.Diagnostics.Count + result.Diagnostics.Count);
        combined.AddRange(lex.Diagnostics);
        combined.AddRange(result.Diagnostics);
        return new ParseResult(result.Unit, combined);
    }

    public static ParseResult ParseTokens(IReadOnlyList<Token> tokens, string namespaceName = "main", string? sourcePath = null)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        var parser = new VerdandiParser(tokens, namespaceName, sourcePath);
        return parser.ParseCompilationUnit();
    }

    private Token Current => _pos < _tokens.Count ? _tokens[_pos] : _tokens[^1];

    private Token Peek(int offset)
    {
        var idx = _pos + offset;
        return idx < _tokens.Count ? _tokens[idx] : _tokens[^1];
    }

    private Token PeekSkippingNewlines(int offset = 0)
    {
        var idx = _pos;
        while (idx < _tokens.Count && _tokens[idx].Kind == TokenKind.Newline)
        {
            idx++;
        }

        while (offset > 0 && idx < _tokens.Count)
        {
            idx++;
            while (idx < _tokens.Count && _tokens[idx].Kind == TokenKind.Newline)
            {
                idx++;
            }

            offset--;
        }

        return idx < _tokens.Count ? _tokens[idx] : _tokens[^1];
    }

    private Token Advance()
    {
        var tok = Current;
        if (_pos < _tokens.Count - 1)
        {
            _pos++;
        }

        return tok;
    }

    private void SkipNewlines()
    {
        while (Current.Kind == TokenKind.Newline)
        {
            Advance();
        }
    }

    private bool Match(TokenKind kind)
    {
        if (Current.Kind == kind)
        {
            Advance();
            return true;
        }

        return false;
    }

    private Token Expect(TokenKind kind, string expected)
    {
        if (Current.Kind == kind)
        {
            return Advance();
        }

        ReportError(
            "VRD1001",
            string.Format(CultureInfo.InvariantCulture, "Expected {0}, found '{1}'.", expected, Current.Text),
            Current.Span);
        return new Token(kind, string.Empty, Current.Span);
    }

    private Token ExpectIdentifier(string context)
    {
        if (Current.Kind == TokenKind.Identifier)
        {
            return Advance();
        }

        ReportError(
            "VRD1002",
            string.Format(CultureInfo.InvariantCulture, "Expected identifier for {0}, found '{1}'.", context, Current.Text),
            Current.Span);
        return new Token(TokenKind.Identifier, "<missing>", Current.Span);
    }

    private ParseResult ParseCompilationUnit()
    {
        var startSpan = Current.Span;
        var imports = new List<ImportDecl>();
        var decls = new List<TopLevelDecl>();

        SkipNewlines();
        while (Current.Kind != TokenKind.EndOfFile)
        {
            if (Current.Kind == TokenKind.Import)
            {
                imports.Add(ParseImport());
            }
            else
            {
                var decl = ParseTopLevelDecl();
                if (decl is not null)
                {
                    decls.Add(decl);
                }
                else
                {
                    SynchronizeTopLevel();
                }
            }

            SkipNewlines();
        }

        var endSpan = Current.Span;
        var unit = new CompilationUnit(_namespaceName, _sourcePath, imports, decls, startSpan.Merge(endSpan));
        return new ParseResult(unit, _diagnostics);
    }

    private ImportDecl ParseImport()
    {
        var start = Expect(TokenKind.Import, "'import'").Span;
        var pathParts = new List<string>();
        while (Current.Kind is TokenKind.Identifier or TokenKind.Dot or TokenKind.DotDot or TokenKind.Slash or TokenKind.Minus)
        {
            pathParts.Add(Advance().Text);
        }

        var path = string.Concat(pathParts);
        if (path.Length == 0)
        {
            ReportError("VRD1003", "Expected import path after 'import'.", Current.Span);
        }

        string? alias = null;
        var end = Current.Span;
        if (Match(TokenKind.As))
        {
            var aliasTok = ExpectIdentifier("import alias");
            alias = aliasTok.Text;
            end = aliasTok.Span;
        }

        return new ImportDecl(path, alias, start.Merge(end));
    }

    private IReadOnlyList<Annotation> ParseAnnotations()
    {
        if (Current.Kind != TokenKind.At)
        {
            return Array.Empty<Annotation>();
        }

        var list = new List<Annotation>();
        while (Current.Kind == TokenKind.At)
        {
            var atTok = Advance();
            var nameTok = ExpectIdentifier("annotation name");
            list.Add(new Annotation(nameTok.Text, atTok.Span.Merge(nameTok.Span)));
            SkipNewlines();
        }

        return list;
    }

    private TopLevelDecl? ParseTopLevelDecl()
    {
        var annotations = ParseAnnotations();
        var isLinear = false;
        var startSpan = annotations.Count > 0 ? annotations[0].Span : Current.Span;

        if (Current.Kind == TokenKind.Linear)
        {
            isLinear = true;
            Advance();
        }

        if (Current.Kind == TokenKind.Identifier
            && string.Equals(Current.Text, "extern", StringComparison.Ordinal)
            && Peek(1).Kind == TokenKind.Identifier
            && string.Equals(Peek(1).Text, "lasm", StringComparison.Ordinal))
        {
            if (isLinear)
            {
                ReportError("VRD1004", "'linear' modifier is only valid on struct or singleton declarations.", startSpan);
            }

            return ParseExternLasmFuncDecl(annotations, startSpan);
        }

        switch (Current.Kind)
        {
            case TokenKind.Struct:
                return ParseStructDecl(isLinear, annotations, startSpan);
            case TokenKind.Singleton:
                return ParseSingletonDecl(isLinear, annotations, startSpan);
            case TokenKind.Interface:
                if (isLinear)
                {
                    ReportError("VRD1004", "'linear' modifier is only valid on struct or singleton declarations.", startSpan);
                }

                return ParseInterfaceDecl(annotations, startSpan);
            case TokenKind.Effect:
                if (isLinear)
                {
                    ReportError("VRD1004", "'linear' modifier is only valid on struct or singleton declarations.", startSpan);
                }

                return ParseEffectDecl(annotations, startSpan);
            case TokenKind.Actor:
                if (isLinear)
                {
                    ReportError("VRD1004", "'linear' modifier is only valid on struct or singleton declarations.", startSpan);
                }

                return ParseActorDecl(annotations, startSpan);
            case TokenKind.Func:
            case TokenKind.Mut:
            case TokenKind.Consume:
                return ParseFuncDecl(annotations, startSpan, isMethod: false, isInterfaceMethod: false);
            case TokenKind.TypeAlias:
                return ParseTypeAliasDecl(startSpan);
            default:
                ReportError(
                    "VRD1005",
                    string.Format(CultureInfo.InvariantCulture, "Unexpected token '{0}' at top level.", Current.Text),
                    Current.Span);
                return null;
        }
    }

    private StructDecl ParseStructDecl(bool isLinear, IReadOnlyList<Annotation> annotations, TextSpan startSpan)
    {
        Expect(TokenKind.Struct, "'struct'");
        var nameTok = ExpectIdentifier("struct name");
        SkipNewlines();

        var whereParams = Current.Kind == TokenKind.Where ? ParseWhereClause() : [];
        SkipNewlines();

        var needsClauses = Current.Kind == TokenKind.Needs ? ParseNeedsClause() : [];
        SkipNewlines();

        var fields = new List<FieldDecl>();
        var aliases = new List<TypeAliasDecl>();
        var methods = new List<FuncDecl>();
        if (Match(TokenKind.Has))
        {
            SkipNewlines();
            ParseMemberSection(fields, aliases, methods);
        }

        var implementsBlocks = new List<ImplementsBlock>();
        SkipNewlines();
        while (Current.Kind == TokenKind.Implements)
        {
            implementsBlocks.Add(ParseImplementsBlock());
            SkipNewlines();
        }

        var endTok = Expect(TokenKind.End, "'end' to close struct");
        return new StructDecl(
            nameTok.Text,
            isLinear,
            annotations,
            whereParams,
            needsClauses,
            fields,
            aliases,
            methods,
            implementsBlocks,
            startSpan.Merge(endTok.Span));
    }

    private SingletonDecl ParseSingletonDecl(bool isLinear, IReadOnlyList<Annotation> annotations, TextSpan startSpan)
    {
        Expect(TokenKind.Singleton, "'singleton'");
        var nameTok = ExpectIdentifier("singleton name");
        SkipNewlines();

        var fields = new List<FieldDecl>();
        var aliases = new List<TypeAliasDecl>();
        var methods = new List<FuncDecl>();
        if (Match(TokenKind.Has))
        {
            SkipNewlines();
            ParseMemberSection(fields, aliases, methods);
        }

        var implementsBlocks = new List<ImplementsBlock>();
        SkipNewlines();
        while (Current.Kind == TokenKind.Implements)
        {
            implementsBlocks.Add(ParseImplementsBlock());
            SkipNewlines();
        }

        var endTok = Expect(TokenKind.End, "'end' to close singleton");
        return new SingletonDecl(
            nameTok.Text,
            isLinear,
            annotations,
            fields,
            aliases,
            methods,
            implementsBlocks,
            startSpan.Merge(endTok.Span));
    }

    private InterfaceDecl ParseInterfaceDecl(IReadOnlyList<Annotation> annotations, TextSpan startSpan)
    {
        Expect(TokenKind.Interface, "'interface'");
        var nameTok = ExpectIdentifier("interface name");
        SkipNewlines();

        var whereParams = Current.Kind == TokenKind.Where ? ParseWhereClause() : [];
        SkipNewlines();

        var aliases = new List<TypeAliasDecl>();
        var methods = new List<FuncDecl>();
        if (Match(TokenKind.Has))
        {
            SkipNewlines();
            while (Current.Kind is not TokenKind.End and not TokenKind.EndOfFile)
            {
                var memberAnnots = ParseAnnotations();
                if (Current.Kind == TokenKind.TypeAlias)
                {
                    aliases.Add(ParseTypeAliasDecl(Current.Span));
                }
                else if (Current.Kind is TokenKind.Func or TokenKind.Mut or TokenKind.Consume)
                {
                    methods.Add(ParseFuncDecl(memberAnnots, Current.Span, isMethod: true, isInterfaceMethod: true));
                }
                else
                {
                    ReportError(
                        "VRD1006",
                        string.Format(CultureInfo.InvariantCulture, "Unexpected token '{0}' in interface body.", Current.Text),
                        Current.Span);
                    Advance();
                }

                SkipNewlines();
            }
        }

        var endTok = Expect(TokenKind.End, "'end' to close interface");
        return new InterfaceDecl(
            nameTok.Text,
            annotations,
            whereParams,
            aliases,
            methods,
            startSpan.Merge(endTok.Span));
    }

    private EffectDecl ParseEffectDecl(IReadOnlyList<Annotation> annotations, TextSpan startSpan)
    {
        Expect(TokenKind.Effect, "'effect'");
        var nameTok = ExpectIdentifier("effect name");
        SkipNewlines();

        var whereParams = Current.Kind == TokenKind.Where ? ParseWhereClause() : [];
        SkipNewlines();

        var ops = new List<EffectOpDecl>();
        if (Match(TokenKind.Has))
        {
            SkipNewlines();
            while (Current.Kind == TokenKind.Op)
            {
                ops.Add(ParseEffectOpDecl());
                SkipNewlines();
            }
        }

        var endTok = Expect(TokenKind.End, "'end' to close effect");
        return new EffectDecl(nameTok.Text, annotations, whereParams, ops, startSpan.Merge(endTok.Span));
    }

    private EffectOpDecl ParseEffectOpDecl()
    {
        var start = Expect(TokenKind.Op, "'op'").Span;
        var nameTok = ExpectIdentifier("effect operation name");
        SkipNewlines();

        var parameters = ParseParamList();
        SkipNewlines();

        TypeExpr returnType;
        if (Match(TokenKind.Yields))
        {
            returnType = ParseTypeExpr();
        }
        else
        {
            returnType = new NamedTypeExpr(["None"], [], Current.Span);
        }

        SkipNewlines();
        var endSpan = returnType.Span;
        if (Current.Kind == TokenKind.End && PeekSkippingNewlines(1).Kind is TokenKind.Op or TokenKind.End)
        {
            endSpan = Advance().Span;
        }

        return new EffectOpDecl(nameTok.Text, parameters, returnType, start.Merge(endSpan));
    }

    private ActorDecl ParseActorDecl(IReadOnlyList<Annotation> annotations, TextSpan startSpan)
    {
        Expect(TokenKind.Actor, "'actor'");
        var nameTok = ExpectIdentifier("actor name");
        SkipNewlines();

        var whereParams = Current.Kind == TokenKind.Where ? ParseWhereClause() : [];
        SkipNewlines();

        var fields = new List<FieldDecl>();
        var aliases = new List<TypeAliasDecl>();
        var methods = new List<FuncDecl>();
        if (Match(TokenKind.Has))
        {
            SkipNewlines();
            ParseMemberSection(fields, aliases, methods);
        }

        var endTok = Expect(TokenKind.End, "'end' to close actor");
        return new ActorDecl(
            nameTok.Text,
            annotations,
            whereParams,
            fields,
            methods,
            startSpan.Merge(endTok.Span));
    }

    private void ParseMemberSection(List<FieldDecl> fields, List<TypeAliasDecl> aliases, List<FuncDecl> methods)
    {
        while (Current.Kind is not TokenKind.End and not TokenKind.Implements and not TokenKind.EndOfFile)
        {
            var memberAnnots = ParseAnnotations();
            var memberStart = memberAnnots.Count > 0 ? memberAnnots[0].Span : Current.Span;

            if (Current.Kind is TokenKind.Func or TokenKind.Mut or TokenKind.Consume)
            {
                methods.Add(ParseFuncDecl(memberAnnots, memberStart, isMethod: true, isInterfaceMethod: false));
            }
            else if (Current.Kind == TokenKind.TypeAlias)
            {
                aliases.Add(ParseTypeAliasDecl(memberStart));
            }
            else if (Current.Kind is TokenKind.Let or TokenKind.Identifier)
            {
                var isImmutable = Match(TokenKind.Let);
                var fieldName = ExpectIdentifier("field name");
                Expect(TokenKind.Colon, "':' after field name");
                var fieldType = ParseTypeExpr();
                Expr? defaultVal = null;
                var endSpan = fieldType.Span;
                if (Match(TokenKind.Equal))
                {
                    defaultVal = ParseExpr();
                    endSpan = defaultVal.Span;
                }

                fields.Add(new FieldDecl(fieldName.Text, isImmutable, fieldType, defaultVal, memberAnnots, memberStart.Merge(endSpan)));
            }
            else
            {
                ReportError(
                    "VRD1006",
                    string.Format(CultureInfo.InvariantCulture, "Unexpected token '{0}' in member section.", Current.Text),
                    Current.Span);
                Advance();
            }

            SkipNewlines();
        }
    }

    private ImplementsBlock ParseImplementsBlock()
    {
        var start = Expect(TokenKind.Implements, "'implements'").Span;
        var ifaceType = ParseTypeExpr();
        SkipNewlines();

        var methods = new List<FuncDecl>();
        while (Current.Kind is TokenKind.At or TokenKind.Func or TokenKind.Mut or TokenKind.Consume)
        {
            var annots = ParseAnnotations();
            methods.Add(ParseFuncDecl(annots, Current.Span, isMethod: true, isInterfaceMethod: false));
            SkipNewlines();
        }

        var endSpan = methods.Count > 0 ? methods[^1].Span : ifaceType.Span;
        return new ImplementsBlock(ifaceType, methods, start.Merge(endSpan));
    }

    private FuncDecl ParseExternLasmFuncDecl(IReadOnlyList<Annotation> annotations, TextSpan startSpan)
    {
        Advance(); // 'extern'
        Advance(); // 'lasm'
        Expect(TokenKind.Func, "'func' after 'extern lasm'");
        var nameTok = ExpectIdentifier("extern lasm function name");
        SkipNewlines();

        List<ParamDecl> parameters;
        if (Match(TokenKind.LParen))
        {
            _parenDepth++;
            SkipNewlines();
            parameters = [];
            while (Current.Kind is not TokenKind.RParen and not TokenKind.EndOfFile)
            {
                var pName = ExpectIdentifier("parameter name");
                Expect(TokenKind.Colon, "':' after parameter name");
                var pType = ParseTypeExpr();
                parameters.Add(new ParamDecl(pName.Text, pType, pName.Span.Merge(pType.Span)));
                SkipNewlines();
                Match(TokenKind.Comma);
                SkipNewlines();
            }

            Expect(TokenKind.RParen, "')' to close extern lasm parameter list");
            _parenDepth--;
        }
        else
        {
            parameters = ParseParamList();
        }

        SkipNewlines();
        var whereParams = Current.Kind == TokenKind.Where ? ParseWhereClause() : [];
        SkipNewlines();

        var needsClauses = Current.Kind == TokenKind.Needs ? ParseNeedsClause() : [];
        SkipNewlines();

        TypeExpr? returnType = null;
        if (Match(TokenKind.Yields))
        {
            returnType = ParseTypeExpr();
            SkipNewlines();
        }

        var effects = new List<TypeExpr>();
        if (Match(TokenKind.Does))
        {
            effects.Add(ParseTypeExpr());
            while (Match(TokenKind.Comma))
            {
                SkipNewlines();
                effects.Add(ParseTypeExpr());
            }

            SkipNewlines();
        }

        Expect(TokenKind.Equal, "'=' before extern lasm template name");
        SkipNewlines();
        var targetTok = Expect(TokenKind.StringLiteral, "string literal template name (e.g. \"@tcb_io_send\")");
        var targetName = targetTok.Value as string ?? string.Empty;

        return new FuncDecl(
            nameTok.Text,
            ReceiverMode.None,
            annotations,
            parameters,
            whereParams,
            needsClauses,
            returnType,
            effects,
            Body: null,
            startSpan.Merge(targetTok.Span),
            ExternLasmTarget: targetName);
    }

    private FuncDecl ParseFuncDecl(IReadOnlyList<Annotation> annotations, TextSpan startSpan, bool isMethod, bool isInterfaceMethod)
    {
        var receiver = isMethod ? ReceiverMode.ReadOnly : ReceiverMode.None;
        if (Match(TokenKind.Mut))
        {
            receiver = ReceiverMode.Mutable;
        }
        else if (Match(TokenKind.Consume))
        {
            receiver = ReceiverMode.Consume;
        }

        Expect(TokenKind.Func, "'func'");
        var nameTok = ExpectIdentifier("function name");
        SkipNewlines();

        var parameters = ParseParamList();
        SkipNewlines();

        var whereParams = Current.Kind == TokenKind.Where ? ParseWhereClause() : [];
        SkipNewlines();

        var needsClauses = Current.Kind == TokenKind.Needs ? ParseNeedsClause() : [];
        SkipNewlines();

        TypeExpr? returnType = null;
        if (Match(TokenKind.Yields))
        {
            returnType = ParseTypeExpr();
            SkipNewlines();
        }

        var effects = new List<TypeExpr>();
        if (Match(TokenKind.Does))
        {
            effects.Add(ParseTypeExpr());
            while (Match(TokenKind.Comma))
            {
                SkipNewlines();
                effects.Add(ParseTypeExpr());
            }

            SkipNewlines();
        }

        if (isInterfaceMethod)
        {
            var endSpan = returnType?.Span ?? nameTok.Span;
            // Interface method may optionally be terminated by 'end' if not closing the interface itself.
            if (Current.Kind == TokenKind.End)
            {
                var nextAfterEnd = PeekSkippingNewlines(1);
                if (nextAfterEnd.Kind is TokenKind.Func or TokenKind.Mut or TokenKind.Consume or TokenKind.TypeAlias or TokenKind.At or TokenKind.End)
                {
                    endSpan = Advance().Span;
                }
            }

            return new FuncDecl(
                nameTok.Text,
                receiver,
                annotations,
                parameters,
                whereParams,
                needsClauses,
                returnType,
                effects,
                Body: null,
                startSpan.Merge(endSpan));
        }

        var body = ParseStmtList(EndOnly);
        var endTok = Expect(TokenKind.End, "'end' to close function");
        return new FuncDecl(
            nameTok.Text,
            receiver,
            annotations,
            parameters,
            whereParams,
            needsClauses,
            returnType,
            effects,
            body,
            startSpan.Merge(endTok.Span));
    }

    private List<ParamDecl> ParseParamList()
    {
        var list = new List<ParamDecl>();
        while (Current.Kind == TokenKind.Identifier && Peek(1).Kind == TokenKind.Colon)
        {
            var nameTok = Advance();
            Advance(); // ':'
            var typeExpr = ParseTypeExpr();
            list.Add(new ParamDecl(nameTok.Text, typeExpr, nameTok.Span.Merge(typeExpr.Span)));
            SkipNewlines();
        }

        return list;
    }

    private List<WhereClauseItem> ParseWhereClause()
    {
        Expect(TokenKind.Where, "'where'");
        SkipNewlines();

        var items = new List<WhereClauseItem>();
        while (Current.Kind == TokenKind.Identifier && Peek(1).Kind is TokenKind.Colon or TokenKind.Subtype)
        {
            var nameTok = Advance();
            if (Match(TokenKind.Subtype))
            {
                var bound = ParseTypeExpr();
                items.Add(new TypeWhereParam(nameTok.Text, bound, TypeParamKind.Type, nameTok.Span.Merge(bound.Span)));
            }
            else
            {
                Expect(TokenKind.Colon, "':'");
                if (Current.Kind == TokenKind.Identifier && Current.Text is "Type" or "Free" or "Linear")
                {
                    var kindTok = Advance();
                    var kind = kindTok.Text switch
                    {
                        "Free" => TypeParamKind.Free,
                        "Linear" => TypeParamKind.Linear,
                        _ => TypeParamKind.Type,
                    };
                    items.Add(new TypeWhereParam(nameTok.Text, null, kind, nameTok.Span.Merge(kindTok.Span)));
                }
                else
                {
                    var valType = ParseTypeExpr();
                    items.Add(new ValueWhereParam(nameTok.Text, valType, nameTok.Span.Merge(valType.Span)));
                }
            }

            SkipNewlines();
        }

        return items;
    }

    private List<Expr> ParseNeedsClause()
    {
        Expect(TokenKind.Needs, "'needs'");
        SkipNewlines();

        var clauses = new List<Expr>();
        while (!IsNeedsTerminator(Current.Kind))
        {
            clauses.Add(ParseExpr());
            SkipNewlines();
        }

        return clauses;
    }

    private static bool IsNeedsTerminator(TokenKind kind) =>
        kind is TokenKind.Has or TokenKind.Yields or TokenKind.Does or TokenKind.Implements
            or TokenKind.End or TokenKind.EndOfFile or TokenKind.Let or TokenKind.Var
            or TokenKind.Ret or TokenKind.If or TokenKind.Match or TokenKind.For
            or TokenKind.While or TokenKind.Borrow or TokenKind.BorrowMut
            or TokenKind.Defer or TokenKind.ErrDefer or TokenKind.TypeAlias
            or TokenKind.Perform or TokenKind.Throw or TokenKind.Handle;

    private TypeAliasDecl ParseTypeAliasDecl(TextSpan startSpan)
    {
        Expect(TokenKind.TypeAlias, "'typealias'");
        var nameTok = ExpectIdentifier("typealias name");
        SkipNewlines();

        var whereParams = Current.Kind == TokenKind.Where ? ParseWhereClause() : [];
        SkipNewlines();

        Expect(TokenKind.Equal, "'=' in typealias");
        var target = ParseTypeExpr();
        return new TypeAliasDecl(nameTok.Text, whereParams, target, startSpan.Merge(target.Span));
    }

    private TypeExpr ParseTypeExpr() => ParseTypeUnionOrIntersection();

    private TypeExpr ParseTypeUnionOrIntersection()
    {
        var first = ParseTypeAtom();

        if (Current.Kind == TokenKind.Pipe)
        {
            var members = new List<TypeExpr> { first };
            while (Match(TokenKind.Pipe))
            {
                if (_parenDepth > 0)
                {
                    SkipNewlines();
                }

                members.Add(ParseTypeAtom());
            }

            return new UnionTypeExpr(members, first.Span.Merge(members[^1].Span));
        }

        if (Current.Kind == TokenKind.Ampersand)
        {
            var members = new List<TypeExpr> { first };
            while (Match(TokenKind.Ampersand))
            {
                if (_parenDepth > 0)
                {
                    SkipNewlines();
                }

                members.Add(ParseTypeAtom());
            }

            return new IntersectionTypeExpr(members, first.Span.Merge(members[^1].Span));
        }

        return first;
    }

    private TypeExpr ParseTypeAtom()
    {
        if (Current.Kind == TokenKind.Mut)
        {
            var mutTok = Advance();
            var inner = ParseTypeAtom();
            return new MutTypeExpr(inner, mutTok.Span.Merge(inner.Span));
        }

        if (Current.Kind is TokenKind.Borrow or TokenKind.BorrowMut)
        {
            var borrowTok = Advance();
            var inner = ParseTypeAtom();
            return new BorrowTypeExpr(inner, borrowTok.Kind == TokenKind.BorrowMut, borrowTok.Span.Merge(inner.Span));
        }

        if (Current.Kind == TokenKind.LParen)
        {
            var openTok = Advance();
            _parenDepth++;
            SkipNewlines();
            var first = ParseTypeExpr();
            SkipNewlines();
            if (Current.Kind == TokenKind.Comma)
            {
                var elements = new List<TypeExpr> { first };
                while (Match(TokenKind.Comma))
                {
                    SkipNewlines();
                    if (Current.Kind == TokenKind.RParen)
                    {
                        break;
                    }

                    elements.Add(ParseTypeExpr());
                    SkipNewlines();
                }

                var closeTok = Expect(TokenKind.RParen, "')' to close tuple type");
                _parenDepth--;
                return new TupleTypeExpr(elements, openTok.Span.Merge(closeTok.Span));
            }

            Expect(TokenKind.RParen, "')' to close grouped type");
            _parenDepth--;
            return first;
        }

        return ParseNamedTypeExpr();
    }

    private NamedTypeExpr ParseNamedTypeExpr()
    {
        var first = ExpectIdentifier("type name");
        var path = new List<string> { first.Text };
        var endSpan = first.Span;

        while (Current.Kind == TokenKind.Dot && Peek(1).Kind == TokenKind.Identifier)
        {
            Advance(); // '.'
            var seg = Advance();
            path.Add(seg.Text);
            endSpan = seg.Span;
        }

        IReadOnlyList<TypeArgExpr> args = [];
        if (Match(TokenKind.LBracket))
        {
            var argList = new List<TypeArgExpr>();
            _parenDepth++;
            SkipNewlines();
            if (Current.Kind != TokenKind.RBracket)
            {
                while (true)
                {
                    argList.Add(ParseTypeArg());
                    SkipNewlines();
                    if (!Match(TokenKind.Comma))
                    {
                        break;
                    }

                    SkipNewlines();
                    if (Current.Kind == TokenKind.RBracket)
                    {
                        break;
                    }
                }
            }

            var closeTok = Expect(TokenKind.RBracket, "']' to close type arguments");
            _parenDepth--;
            endSpan = closeTok.Span;
            args = argList;
        }

        return new NamedTypeExpr(path, args, first.Span.Merge(endSpan));
    }

    private TypeArgExpr ParseTypeArg()
    {
        var start = Current.Span;
        string? name = null;
        if (Current.Kind == TokenKind.Identifier && Peek(1).Kind == TokenKind.Equal)
        {
            name = Advance().Text;
            Advance(); // '='
        }

        if (Current.Kind == TokenKind.IntLiteral)
        {
            var lit = Advance();
            var expr = MakeIntLiteralExpr(lit);
            return new TypeArgExpr(name, null, expr, start.Merge(lit.Span));
        }

        var typeExpr = ParseTypeExpr();
        return new TypeArgExpr(name, typeExpr, null, start.Merge(typeExpr.Span));
    }

    private List<Stmt> ParseStmtList(TokenKind[] terminators)
    {
        var stmts = new List<Stmt>();
        SkipNewlines();
        while (Current.Kind != TokenKind.EndOfFile && !IsTerminator(Current.Kind, terminators))
        {
            var before = _pos;
            stmts.Add(ParseStmt());
            if (_pos == before)
            {
                Advance();
            }

            SkipNewlines();
        }

        return stmts;
    }

    private static bool IsTerminator(TokenKind kind, TokenKind[] terminators)
    {
        for (var i = 0; i < terminators.Length; i++)
        {
            if (terminators[i] == kind)
            {
                return true;
            }
        }

        return false;
    }

    private Stmt ParseStmt()
    {
        switch (Current.Kind)
        {
            case TokenKind.Let:
            case TokenKind.Var:
                return ParseLetOrVarStmt();
            case TokenKind.Ret:
                return ParseRetStmt();
            case TokenKind.If:
                return ParseIfStmt();
            case TokenKind.Match:
                return ParseMatchStmt();
            case TokenKind.For:
                return ParseForStmt();
            case TokenKind.While:
                return ParseWhileStmt();
            case TokenKind.Borrow:
            case TokenKind.BorrowMut:
                if (IsBorrowStatement())
                {
                    return ParseBorrowStmt();
                }

                break;
            case TokenKind.Defer:
            case TokenKind.ErrDefer:
                return ParseDeferStmt();
            case TokenKind.TypeAlias:
                var alias = ParseTypeAliasDecl(Current.Span);
                return new LocalTypeAliasStmt(alias, alias.Span);
        }

        var expr = ParseExpr();
        expr = TryParseRightRailHandler(expr);
        if (Match(TokenKind.Equal))
        {
            var rhs = TryParseRightRailHandler(ParseExpr());
            return new AssignStmt(expr, rhs, expr.Span.Merge(rhs.Span));
        }

        return new ExprStmt(expr, expr.Span);
    }

    private bool IsBorrowStatement()
    {
        // Look ahead on the same line for 'as' keyword: `borrow[!] <target> as <alias> do`
        var idx = _pos + 1;
        while (idx < _tokens.Count && _tokens[idx].Kind is not TokenKind.Newline and not TokenKind.EndOfFile)
        {
            if (_tokens[idx].Kind == TokenKind.As)
            {
                return true;
            }

            if (_tokens[idx].Kind is TokenKind.RParen or TokenKind.Comma)
            {
                return false;
            }

            idx++;
        }

        return false;
    }

    private LetStmt ParseLetOrVarStmt()
    {
        var kw = Advance();
        var isVar = kw.Kind == TokenKind.Var;
        var pattern = ParseBindingPattern();

        TypeExpr? typeAnnot = null;
        if (Match(TokenKind.Colon))
        {
            typeAnnot = ParseTypeExpr();
        }

        Expect(TokenKind.Equal, "'=' in variable binding");
        var init = TryParseRightRailHandler(ParseExpr());
        return new LetStmt(pattern, isVar, typeAnnot, init, kw.Span.Merge(init.Span));
    }

    private Pattern ParseBindingPattern()
    {
        if (Current.Kind == TokenKind.LParen)
        {
            var open = Advance();
            _parenDepth++;
            SkipNewlines();
            var elements = new List<Pattern> { ParseBindingPattern() };
            SkipNewlines();
            while (Match(TokenKind.Comma))
            {
                SkipNewlines();
                if (Current.Kind == TokenKind.RParen)
                {
                    break;
                }

                elements.Add(ParseBindingPattern());
                SkipNewlines();
            }

            var close = Expect(TokenKind.RParen, "')' to close tuple pattern");
            _parenDepth--;
            return new TuplePattern(elements, open.Span.Merge(close.Span));
        }

        var nameTok = ExpectIdentifier("binding name");
        if (nameTok.Text == "_")
        {
            return new WildcardPattern(nameTok.Span);
        }

        return new IdentPattern(nameTok.Text, nameTok.Span);
    }

    private RetStmt ParseRetStmt()
    {
        var kw = Expect(TokenKind.Ret, "'ret'");
        if (Current.Kind is TokenKind.Newline or TokenKind.End or TokenKind.EndOfFile or TokenKind.Else or TokenKind.Elsif or TokenKind.Case or TokenKind.On)
        {
            return new RetStmt(null, kw.Span);
        }

        var value = TryParseRightRailHandler(ParseExpr());
        return new RetStmt(value, kw.Span.Merge(value.Span));
    }

    private IfStmt ParseIfStmt()
    {
        var start = Expect(TokenKind.If, "'if'").Span;
        var cond = ParseExpr();
        Expect(TokenKind.Then, "'then'");
        var thenBranch = ParseStmtList(IfTerminators);

        var elsifs = new List<ElsifBranch>();
        while (Current.Kind == TokenKind.Elsif)
        {
            var elsifStart = Advance().Span;
            var elsifCond = ParseExpr();
            Expect(TokenKind.Then, "'then'");
            var elsifBody = ParseStmtList(IfTerminators);
            var elsifEnd = elsifBody.Count > 0 ? elsifBody[^1].Span : elsifCond.Span;
            elsifs.Add(new ElsifBranch(elsifCond, elsifBody, elsifStart.Merge(elsifEnd)));
        }

        List<Stmt>? elseBranch = null;
        if (Match(TokenKind.Else))
        {
            elseBranch = ParseStmtList(EndOnly);
        }

        var endTok = Expect(TokenKind.End, "'end' to close if");
        return new IfStmt(cond, thenBranch, elsifs, elseBranch, start.Merge(endTok.Span));
    }

    private MatchStmt ParseMatchStmt()
    {
        var start = Expect(TokenKind.Match, "'match'").Span;
        var scrutinee = ParseExpr();
        SkipNewlines();

        var cases = new List<MatchCase>();
        while (Current.Kind == TokenKind.Case)
        {
            var caseStart = Advance().Span;
            var pat = ParseMatchPattern();
            Expect(TokenKind.Then, "'then'");
            var body = ParseStmtList(MatchCaseTerminators);
            var caseEnd = body.Count > 0 ? body[^1].Span : pat.Span;
            cases.Add(new MatchCase(pat, body, caseStart.Merge(caseEnd)));
            SkipNewlines();
        }

        var endTok = Expect(TokenKind.End, "'end' to close match");
        return new MatchStmt(scrutinee, cases, start.Merge(endTok.Span));
    }

    private Pattern ParseMatchPattern()
    {
        if (Current.Kind == TokenKind.Identifier && Current.Text == "_")
        {
            var tok = Advance();
            return new WildcardPattern(tok.Span);
        }

        if (Current.Kind == TokenKind.LParen)
        {
            var open = Advance();
            _parenDepth++;
            SkipNewlines();
            var elements = new List<Pattern> { ParseMatchPattern() };
            SkipNewlines();
            while (Match(TokenKind.Comma))
            {
                SkipNewlines();
                if (Current.Kind == TokenKind.RParen)
                {
                    break;
                }

                elements.Add(ParseMatchPattern());
                SkipNewlines();
            }

            var close = Expect(TokenKind.RParen, "')' to close tuple match pattern");
            _parenDepth--;
            return new TuplePattern(elements, open.Span.Merge(close.Span));
        }

        if (Current.Kind == TokenKind.Identifier && Peek(1).Kind == TokenKind.Colon)
        {
            var nameTok = Advance();
            Advance(); // ':'
            var typeExpr = ParseTypeExpr();
            return new TypedPattern(nameTok.Text, typeExpr, nameTok.Span.Merge(typeExpr.Span));
        }

        var typeOnly = ParseTypeExpr();
        return new TypeOnlyPattern(typeOnly, typeOnly.Span);
    }

    private ForStmt ParseForStmt()
    {
        var start = Expect(TokenKind.For, "'for'").Span;
        var varTok = ExpectIdentifier("loop variable");
        Expect(TokenKind.In, "'in'");
        var iterable = ParseExpr();
        Expect(TokenKind.Do, "'do'");
        var body = ParseStmtList(EndOnly);
        var endTok = Expect(TokenKind.End, "'end' to close for");
        return new ForStmt(varTok.Text, iterable, body, start.Merge(endTok.Span));
    }

    private WhileStmt ParseWhileStmt()
    {
        var start = Expect(TokenKind.While, "'while'").Span;
        var cond = ParseExpr();
        Expect(TokenKind.Do, "'do'");
        var body = ParseStmtList(EndOnly);
        var endTok = Expect(TokenKind.End, "'end' to close while");
        return new WhileStmt(cond, body, start.Merge(endTok.Span));
    }

    private BorrowStmt ParseBorrowStmt()
    {
        var kw = Advance();
        var isMutable = kw.Kind == TokenKind.BorrowMut;
        var target = ParsePostfixExpr();
        Expect(TokenKind.As, "'as'");
        var aliasTok = ExpectIdentifier("borrow alias");
        Expect(TokenKind.Do, "'do'");
        var body = ParseStmtList(EndOnly);
        var endTok = Expect(TokenKind.End, "'end' to close borrow");
        return new BorrowStmt(target, aliasTok.Text, isMutable, body, kw.Span.Merge(endTok.Span));
    }

    private DeferStmt ParseDeferStmt()
    {
        var kw = Advance();
        var isErrDefer = kw.Kind == TokenKind.ErrDefer;
        var body = ParseStmtList(EndOnly);
        var endTok = Expect(TokenKind.End, "'end' to close defer");
        return new DeferStmt(isErrDefer, body, kw.Span.Merge(endTok.Span));
    }

    private Expr ParseExpr()
    {
        if (Current.Kind == TokenKind.Handle)
        {
            return ParseHandleExpr();
        }

        if (Current.Kind == TokenKind.Perform)
        {
            return ParsePerformExpr();
        }

        if (Current.Kind == TokenKind.Throw)
        {
            return ParseThrowExpr();
        }

        return ParseBinaryOrRangeExpr();
    }

    private HandleExpr ParseHandleExpr()
    {
        var start = Expect(TokenKind.Handle, "'handle'").Span;
        var body = ParseStmtList(HandleTerminators);

        var clauses = new List<HandleClause>();
        while (Current.Kind == TokenKind.On)
        {
            clauses.Add(ParseHandleClause());
            SkipNewlines();
        }

        var endTok = Expect(TokenKind.End, "'end' to close handle");
        return new HandleExpr(body, clauses, start.Merge(endTok.Span));
    }

    private HandleClause ParseHandleClause()
    {
        var start = Expect(TokenKind.On, "'on'").Span;
        var effectTok = ExpectIdentifier("effect name");
        Expect(TokenKind.Dot, "'.' in effect operation");
        var opTok = ExpectIdentifier("effect operation name");

        var paramNames = new List<string>();
        if (Match(TokenKind.LParen))
        {
            _parenDepth++;
            SkipNewlines();
            if (Current.Kind != TokenKind.RParen)
            {
                while (true)
                {
                    paramNames.Add(ExpectIdentifier("handler parameter").Text);
                    SkipNewlines();
                    if (!Match(TokenKind.Comma))
                    {
                        break;
                    }

                    SkipNewlines();
                }
            }

            Expect(TokenKind.RParen, "')'");
            _parenDepth--;
        }

        Expect(TokenKind.Then, "'then'");
        var body = ParseStmtList(HandleTerminators);
        var endSpan = body.Count > 0 ? body[^1].Span : opTok.Span;
        return new HandleClause(effectTok.Text, opTok.Text, paramNames, body, start.Merge(endSpan));
    }

    private Expr TryParseRightRailHandler(Expr expr)
    {
        if (Current.Kind != TokenKind.Backslash)
        {
            return expr;
        }

        var clauses = new List<HandleClause>();
        var endSpan = expr.Span;

        while (Current.Kind == TokenKind.Backslash)
        {
            Advance(); // '\'
            var clauseStart = Expect(TokenKind.On, "'on' in right-rail handler").Span;
            var effectTok = ExpectIdentifier("effect name");
            Expect(TokenKind.Dot, "'.' in effect operation");
            var opTok = ExpectIdentifier("effect operation name");

            var paramNames = new List<string>();
            if (Match(TokenKind.LParen))
            {
                _parenDepth++;
                SkipNewlines();
                if (Current.Kind != TokenKind.RParen)
                {
                    while (true)
                    {
                        paramNames.Add(ExpectIdentifier("handler parameter").Text);
                        SkipNewlines();
                        if (!Match(TokenKind.Comma))
                        {
                            break;
                        }

                        SkipNewlines();
                    }
                }

                Expect(TokenKind.RParen, "')'");
                _parenDepth--;
            }

            // Optional 'then' on right-rail header
            Match(TokenKind.Then);

            var clauseBody = new List<Stmt>();
            // Inline statement after `then` on the same line, if present
            if (Current.Kind is not TokenKind.Newline and not TokenKind.EndOfFile)
            {
                clauseBody.Add(ParseStmt());
            }

            // Subsequent right-rail lines beginning with `\`
            while (true)
            {
                var saved = _pos;
                SkipNewlines();
                if (Current.Kind == TokenKind.Backslash && Peek(1).Kind != TokenKind.On)
                {
                    Advance(); // '\'
                    clauseBody.Add(ParseStmt());
                }
                else if (Current.Kind == TokenKind.Backslash && Peek(1).Kind == TokenKind.On)
                {
                    // Another right-rail `on` clause follows
                    break;
                }
                else
                {
                    _pos = saved;
                    break;
                }
            }

            endSpan = clauseBody.Count > 0 ? clauseBody[^1].Span : opTok.Span;
            clauses.Add(new HandleClause(effectTok.Text, opTok.Text, paramNames, clauseBody, clauseStart.Merge(endSpan)));

            // Check if another `\ on ...` clause follows on a new line
            var checkpoint = _pos;
            SkipNewlines();
            if (!(Current.Kind == TokenKind.Backslash && Peek(1).Kind == TokenKind.On))
            {
                _pos = checkpoint;
                break;
            }
        }

        // Desugar identically to `handle <expr> on ... then ... end`
        return new HandleExpr([new ExprStmt(expr, expr.Span)], clauses, expr.Span.Merge(endSpan));
    }

    private PerformExpr ParsePerformExpr()
    {
        var start = Expect(TokenKind.Perform, "'perform'").Span;
        var effectTok = ExpectIdentifier("effect name");
        Expect(TokenKind.Dot, "'.' in perform");
        var opTok = ExpectIdentifier("operation name");
        var (args, closeSpan) = ParseCallArguments();
        return new PerformExpr(effectTok.Text, opTok.Text, args, start.Merge(closeSpan));
    }

    private PerformExpr ParseThrowExpr()
    {
        var start = Expect(TokenKind.Throw, "'throw'").Span;
        var errExpr = ParseExpr();
        var arg = new CallArg("err", errExpr, IsPunning: false, errExpr.Span);
        return new PerformExpr("Error", "Throw", [arg], start.Merge(errExpr.Span));
    }

    private Expr ParseBinaryOrRangeExpr()
    {
        var left = ParseUnaryExpr();

        if (Current.Kind is TokenKind.DotDot or TokenKind.DotDotEqual)
        {
            var opTok = Advance();
            var right = ParseUnaryExpr();
            return new RangeExpr(left, right, opTok.Kind == TokenKind.DotDotEqual, left.Span.Merge(right.Span));
        }

        BinaryOp? chainOp = null;
        while (TryGetBinaryOp(Current.Kind, out var op))
        {
            var opTok = Advance();
            if (chainOp.HasValue && chainOp.Value != op)
            {
                ReportError(
                    "VRD1010",
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "Cannot mix infix operators '{0}' and '{1}' without explicit parentheses.",
                        chainOp.Value,
                        op),
                    opTok.Span);
            }
            else
            {
                chainOp = op;
            }

            if (_parenDepth > 0)
            {
                SkipNewlines();
            }
            else if (Current.Kind == TokenKind.Newline)
            {
                ReportError(
                    "VRD1011",
                    "Multi-line expressions require explicit parentheses '(...)'.",
                    Current.Span);
                SkipNewlines();
            }

            var right = ParseUnaryExpr();
            left = new BinaryExpr(op, left, right, left.Span.Merge(right.Span));
        }

        return left;
    }

    private static bool TryGetBinaryOp(TokenKind kind, out BinaryOp op)
    {
        switch (kind)
        {
            case TokenKind.Plus:
                op = BinaryOp.Add;
                return true;
            case TokenKind.Minus:
                op = BinaryOp.Subtract;
                return true;
            case TokenKind.Star:
                op = BinaryOp.Multiply;
                return true;
            case TokenKind.Slash:
                op = BinaryOp.Divide;
                return true;
            case TokenKind.Percent:
                op = BinaryOp.Modulo;
                return true;
            case TokenKind.EqualEqual:
                op = BinaryOp.Equal;
                return true;
            case TokenKind.BangEqual:
                op = BinaryOp.NotEqual;
                return true;
            case TokenKind.Less:
                op = BinaryOp.Less;
                return true;
            case TokenKind.LessEqual:
                op = BinaryOp.LessEqual;
                return true;
            case TokenKind.Greater:
                op = BinaryOp.Greater;
                return true;
            case TokenKind.GreaterEqual:
                op = BinaryOp.GreaterEqual;
                return true;
            case TokenKind.And:
                op = BinaryOp.And;
                return true;
            case TokenKind.Or:
                op = BinaryOp.Or;
                return true;
            default:
                op = default;
                return false;
        }
    }

    private Expr ParseUnaryExpr()
    {
        if (Current.Kind == TokenKind.Minus)
        {
            var tok = Advance();
            var operand = ParseUnaryExpr();
            return new UnaryExpr(UnaryOp.Negate, operand, tok.Span.Merge(operand.Span));
        }

        if (Current.Kind == TokenKind.Not)
        {
            var tok = Advance();
            var operand = ParseUnaryExpr();
            return new UnaryExpr(UnaryOp.Not, operand, tok.Span.Merge(operand.Span));
        }

        if (Current.Kind is TokenKind.Borrow or TokenKind.BorrowMut)
        {
            var tok = Advance();
            var operand = ParsePostfixExpr();
            return new BorrowExpr(operand, tok.Kind == TokenKind.BorrowMut, tok.Span.Merge(operand.Span));
        }

        return ParsePostfixExpr();
    }

    private Expr ParsePostfixExpr()
    {
        var expr = ParsePrimaryExpr();

        while (true)
        {
            if (Current.Kind == TokenKind.LParen)
            {
                var (args, closeSpan) = ParseCallArguments();
                expr = new CallExpr(expr, args, expr.Span.Merge(closeSpan));
                continue;
            }

            if (Current.Kind == TokenKind.Newline && PeekSkippingNewlines().Kind == TokenKind.LParen)
            {
                SkipNewlines();
                var (args, closeSpan) = ParseCallArguments();
                expr = new CallExpr(expr, args, expr.Span.Merge(closeSpan));
                continue;
            }

            if (Current.Kind == TokenKind.LBracket)
            {
                Advance(); // '['
                _parenDepth++;
                SkipNewlines();
                var indexExpr = ParseExpr();
                SkipNewlines();
                var closeTok = Expect(TokenKind.RBracket, "']' to close index expression");
                _parenDepth--;
                expr = new IndexExpr(expr, indexExpr, expr.Span.Merge(closeTok.Span));
                continue;
            }

            if (Current.Kind == TokenKind.Dot)
            {
                Advance(); // '.'
                if (Current.Kind == TokenKind.IntLiteral)
                {
                    var idxTok = Advance();
                    var rawIndex = (long)idxTok.Value!;
                    int index;
                    if (rawIndex is < 0 or > int.MaxValue)
                    {
                        ReportError(
                            "VRD1013",
                            string.Format(CultureInfo.InvariantCulture, "Tuple index '{0}' is out of valid 32-bit range.", rawIndex),
                            idxTok.Span);
                        index = 0;
                    }
                    else
                    {
                        index = (int)rawIndex;
                    }

                    expr = new TupleIndexExpr(expr, index, expr.Span.Merge(idxTok.Span));
                }
                else
                {
                    var memberTok = ExpectIdentifier("member name");
                    expr = new MemberAccessExpr(expr, memberTok.Text, expr.Span.Merge(memberTok.Span));
                }

                continue;
            }

            break;
        }

        return expr;
    }

    private Expr ParsePrimaryExpr()
    {
        switch (Current.Kind)
        {
            case TokenKind.IntLiteral:
                {
                    var tok = Advance();
                    return MakeIntLiteralExpr(tok);
                }

            case TokenKind.FloatLiteral:
                {
                    var tok = Advance();
                    return new FloatLiteralExpr((double)tok.Value!, tok.Span, tok.Suffix);
                }

            case TokenKind.StringLiteral:
                {
                    var tok = Advance();
                    return new StringLiteralExpr((string)tok.Value!, tok.Span);
                }

            case TokenKind.CharLiteral:
                {
                    var tok = Advance();
                    return new CharLiteralExpr((char)tok.Value!, tok.Span);
                }

            case TokenKind.True:
            case TokenKind.False:
                {
                    var tok = Advance();
                    return new BoolLiteralExpr(tok.Kind == TokenKind.True, tok.Span);
                }

            case TokenKind.LBracket:
                return ParseArrayExpr(isMutable: false, Current.Span);

            case TokenKind.Mut:
                {
                    var mutTok = Advance();
                    if (Current.Kind == TokenKind.LBracket)
                    {
                        return ParseArrayExpr(isMutable: true, mutTok.Span);
                    }

                    var structType = ParseNamedTypeExpr();
                    return ParseStructConstruct(structType, isMutable: true, mutTok.Span);
                }

            case TokenKind.LParen:
                return ParseParenOrTupleExpr();

            case TokenKind.Identifier:
                {
                    if (LooksLikeStructConstruct())
                    {
                        var structType = ParseNamedTypeExpr();
                        return ParseStructConstruct(structType, isMutable: false, structType.Span);
                    }

                    var tok = Advance();
                    return new IdentExpr(tok.Text, tok.Span);
                }

            default:
                {
                    var bad = Advance();
                    ReportError(
                        "VRD1007",
                        string.Format(CultureInfo.InvariantCulture, "Unexpected token '{0}' in expression.", bad.Text),
                        bad.Span);
                    return new IdentExpr("<error>", bad.Span);
                }
        }
    }

    private bool LooksLikeStructConstruct()
    {
        // Scan past `Ident (. Ident)* ([ ... ])?` and optional newlines to see if `with` follows.
        var idx = _pos;
        if (_tokens[idx].Kind != TokenKind.Identifier)
        {
            return false;
        }

        idx++;
        while (idx + 1 < _tokens.Count && _tokens[idx].Kind == TokenKind.Dot && _tokens[idx + 1].Kind == TokenKind.Identifier)
        {
            idx += 2;
        }

        if (idx < _tokens.Count && _tokens[idx].Kind == TokenKind.LBracket)
        {
            var depth = 1;
            idx++;
            while (idx < _tokens.Count && depth > 0)
            {
                if (_tokens[idx].Kind == TokenKind.LBracket)
                {
                    depth++;
                }
                else if (_tokens[idx].Kind == TokenKind.RBracket)
                {
                    depth--;
                }

                idx++;
            }
        }

        while (idx < _tokens.Count && _tokens[idx].Kind == TokenKind.Newline)
        {
            idx++;
        }

        return idx < _tokens.Count && _tokens[idx].Kind == TokenKind.With;
    }

    private StructConstructExpr ParseStructConstruct(TypeExpr structType, bool isMutable, TextSpan startSpan)
    {
        SkipNewlines();
        Expect(TokenKind.With, "'with' in struct construction");
        SkipNewlines();

        var fields = new List<FieldInit>();
        while (Current.Kind is not TokenKind.End and not TokenKind.EndOfFile)
        {
            var fieldName = ExpectIdentifier("field initializer name");
            Expect(TokenKind.Equal, "'=' in field initializer");
            var val = ParseExpr();
            fields.Add(new FieldInit(fieldName.Text, val, fieldName.Span.Merge(val.Span)));
            Match(TokenKind.Comma);
            SkipNewlines();
        }

        var endTok = Expect(TokenKind.End, "'end' to close struct construction");
        return new StructConstructExpr(structType, isMutable, fields, startSpan.Merge(endTok.Span));
    }

    private static IntLiteralExpr MakeIntLiteralExpr(Token tok)
    {
        if (tok.Value is ulong uVal)
        {
            return new IntLiteralExpr(unchecked((long)uVal), tok.Span, tok.Suffix, uVal);
        }

        var sVal = (long)tok.Value!;
        ulong? unsigned = tok.Suffix is "u8" or "u16" or "u32" or "u64" ? (ulong)sVal : null;
        return new IntLiteralExpr(sVal, tok.Span, tok.Suffix, unsigned);
    }

    private Expr ParseArrayExpr(bool isMutable, TextSpan startSpan)
    {
        Expect(TokenKind.LBracket, "'['");
        _parenDepth++;
        SkipNewlines();

        if (Current.Kind == TokenKind.RBracket)
        {
            var closeEmpty = Advance();
            _parenDepth--;
            return new ArrayLiteralExpr([], isMutable, startSpan.Merge(closeEmpty.Span));
        }

        var first = ParseExpr();
        SkipNewlines();

        if (Match(TokenKind.Semicolon))
        {
            SkipNewlines();
            var countExpr = ParseExpr();
            SkipNewlines();
            var closeRepeat = Expect(TokenKind.RBracket, "']' to close array repeat literal");
            _parenDepth--;
            return new ArrayRepeatExpr(first, countExpr, isMutable, startSpan.Merge(closeRepeat.Span));
        }

        var elements = new List<Expr> { first };
        while (Match(TokenKind.Comma))
        {
            SkipNewlines();
            if (Current.Kind == TokenKind.RBracket)
            {
                break;
            }

            elements.Add(ParseExpr());
            SkipNewlines();
        }

        var closeTok = Expect(TokenKind.RBracket, "']' to close array literal");
        _parenDepth--;
        return new ArrayLiteralExpr(elements, isMutable, startSpan.Merge(closeTok.Span));
    }

    private Expr ParseParenOrTupleExpr()
    {
        var open = Expect(TokenKind.LParen, "'('");
        _parenDepth++;
        SkipNewlines();
        var first = ParseExpr();
        SkipNewlines();

        if (Current.Kind == TokenKind.Comma)
        {
            var elements = new List<Expr> { first };
            while (Match(TokenKind.Comma))
            {
                SkipNewlines();
                if (Current.Kind == TokenKind.RParen)
                {
                    break;
                }

                elements.Add(ParseExpr());
                SkipNewlines();
            }

            var close = Expect(TokenKind.RParen, "')' to close tuple");
            _parenDepth--;
            return new TupleExpr(elements, open.Span.Merge(close.Span));
        }

        Expect(TokenKind.RParen, "')'");
        _parenDepth--;
        return first;
    }

    private (List<CallArg> Args, TextSpan CloseSpan) ParseCallArguments()
    {
        Expect(TokenKind.LParen, "'('");
        _parenDepth++;
        SkipNewlines();

        var args = new List<CallArg>();
        while (Current.Kind is not TokenKind.RParen and not TokenKind.EndOfFile)
        {
            if (Current.Kind == TokenKind.Identifier && Peek(1).Kind == TokenKind.Equal)
            {
                var nameTok = Advance();
                Advance(); // '='
                var val = ParseExpr();
                args.Add(new CallArg(nameTok.Text, val, IsPunning: false, nameTok.Span.Merge(val.Span)));
            }
            else
            {
                var val = ParseExpr();
                if (val is IdentExpr ident)
                {
                    args.Add(new CallArg(ident.Name, ident, IsPunning: true, ident.Span));
                }
                else
                {
                    ReportError(
                        "VRD1012",
                        "Positional arguments are not allowed; pass arguments by name as 'param = expr'.",
                        val.Span);
                    args.Add(new CallArg(null, val, IsPunning: false, val.Span));
                }
            }

            SkipNewlines();
            Match(TokenKind.Comma);
            SkipNewlines();
        }

        var closeTok = Expect(TokenKind.RParen, "')' to close call arguments");
        _parenDepth--;
        return (args, closeTok.Span);
    }

    private void SynchronizeTopLevel()
    {
        Advance();
        while (Current.Kind is not TokenKind.EndOfFile
            and not TokenKind.Struct
            and not TokenKind.Singleton
            and not TokenKind.Interface
            and not TokenKind.Effect
            and not TokenKind.Actor
            and not TokenKind.Func
            and not TokenKind.TypeAlias
            and not TokenKind.Import
            and not TokenKind.Linear
            and not TokenKind.At)
        {
            Advance();
        }
    }

    private void ReportError(string code, string message, TextSpan span)
    {
        _diagnostics.Add(new Diagnostic(code, DiagnosticSeverity.Error, message, span, _sourcePath));
    }
}
