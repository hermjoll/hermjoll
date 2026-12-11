using Verdandi.Frontend.Lexer;

namespace Verdandi.Frontend.Parser;

public enum ReceiverMode
{
    None,
    ReadOnly,
    Mutable,
    Consume,
}

public enum TypeParamKind
{
    Type,
    Free,
    Linear,
}

public enum UnaryOp
{
    Negate,
    Not,
}

public enum BinaryOp
{
    Add,
    Subtract,
    Multiply,
    Divide,
    Modulo,
    Equal,
    NotEqual,
    Less,
    LessEqual,
    Greater,
    GreaterEqual,
    And,
    Or,
}

public sealed record Annotation(string Name, TextSpan Span);

public sealed record ImportDecl(string Path, string? Alias, TextSpan Span);

public sealed record CompilationUnit(
    string NamespaceName,
    string? SourcePath,
    IReadOnlyList<ImportDecl> Imports,
    IReadOnlyList<TopLevelDecl> Declarations,
    TextSpan Span);

public sealed record ParseResult(
    CompilationUnit Unit,
    IReadOnlyList<Diagnostic> Diagnostics)
{
    public bool HasErrors => Diagnostics.Any(static d => d.Severity == DiagnosticSeverity.Error);
}

public abstract record TopLevelDecl(string Name, TextSpan Span);

public sealed record StructDecl(
    string Name,
    bool IsLinear,
    IReadOnlyList<Annotation> Annotations,
    IReadOnlyList<WhereClauseItem> WhereParams,
    IReadOnlyList<Expr> NeedsClauses,
    IReadOnlyList<FieldDecl> Fields,
    IReadOnlyList<TypeAliasDecl> TypeAliases,
    IReadOnlyList<FuncDecl> Methods,
    IReadOnlyList<ImplementsBlock> ImplementsBlocks,
    TextSpan Span) : TopLevelDecl(Name, Span);

public sealed record SingletonDecl(
    string Name,
    bool IsLinear,
    IReadOnlyList<Annotation> Annotations,
    IReadOnlyList<FieldDecl> Fields,
    IReadOnlyList<TypeAliasDecl> TypeAliases,
    IReadOnlyList<FuncDecl> Methods,
    IReadOnlyList<ImplementsBlock> ImplementsBlocks,
    TextSpan Span) : TopLevelDecl(Name, Span);

public sealed record InterfaceDecl(
    string Name,
    IReadOnlyList<Annotation> Annotations,
    IReadOnlyList<WhereClauseItem> WhereParams,
    IReadOnlyList<TypeAliasDecl> TypeAliases,
    IReadOnlyList<FuncDecl> Methods,
    TextSpan Span) : TopLevelDecl(Name, Span);

public sealed record EffectDecl(
    string Name,
    IReadOnlyList<Annotation> Annotations,
    IReadOnlyList<WhereClauseItem> WhereParams,
    IReadOnlyList<EffectOpDecl> Operations,
    TextSpan Span) : TopLevelDecl(Name, Span);

public sealed record ActorDecl(
    string Name,
    IReadOnlyList<Annotation> Annotations,
    IReadOnlyList<WhereClauseItem> WhereParams,
    IReadOnlyList<FieldDecl> Fields,
    IReadOnlyList<FuncDecl> Methods,
    TextSpan Span) : TopLevelDecl(Name, Span);

public sealed record FuncDecl(
    string Name,
    ReceiverMode Receiver,
    IReadOnlyList<Annotation> Annotations,
    IReadOnlyList<ParamDecl> Parameters,
    IReadOnlyList<WhereClauseItem> WhereParams,
    IReadOnlyList<Expr> NeedsClauses,
    TypeExpr? ReturnType,
    IReadOnlyList<TypeExpr> Effects,
    IReadOnlyList<Stmt>? Body,
    TextSpan Span,
    string? ExternLasmTarget = null) : TopLevelDecl(Name, Span);

public sealed record TypeAliasDecl(
    string Name,
    IReadOnlyList<WhereClauseItem> WhereParams,
    TypeExpr Target,
    TextSpan Span) : TopLevelDecl(Name, Span);

public sealed record FieldDecl(
    string Name,
    bool IsImmutable,
    TypeExpr Type,
    Expr? DefaultValue,
    IReadOnlyList<Annotation> Annotations,
    TextSpan Span);

public sealed record ParamDecl(
    string Name,
    TypeExpr Type,
    TextSpan Span);

public sealed record ImplementsBlock(
    TypeExpr InterfaceType,
    IReadOnlyList<FuncDecl> Methods,
    TextSpan Span);

public sealed record EffectOpDecl(
    string Name,
    IReadOnlyList<ParamDecl> Parameters,
    TypeExpr ReturnType,
    TextSpan Span);

public abstract record WhereClauseItem(string Name, TextSpan Span);

public sealed record ValueWhereParam(
    string Name,
    TypeExpr ValueType,
    TextSpan Span) : WhereClauseItem(Name, Span);

public sealed record TypeWhereParam(
    string Name,
    TypeExpr? Bound,
    TypeParamKind Kind,
    TextSpan Span) : WhereClauseItem(Name, Span);

public abstract record TypeExpr(TextSpan Span);

public sealed record NamedTypeExpr(
    IReadOnlyList<string> Path,
    IReadOnlyList<TypeArgExpr> TypeArgs,
    TextSpan Span) : TypeExpr(Span);

public sealed record UnionTypeExpr(
    IReadOnlyList<TypeExpr> Members,
    TextSpan Span) : TypeExpr(Span);

public sealed record IntersectionTypeExpr(
    IReadOnlyList<TypeExpr> Members,
    TextSpan Span) : TypeExpr(Span);

public sealed record TupleTypeExpr(
    IReadOnlyList<TypeExpr> Elements,
    TextSpan Span) : TypeExpr(Span);

public sealed record MutTypeExpr(
    TypeExpr Inner,
    TextSpan Span) : TypeExpr(Span);

public sealed record BorrowTypeExpr(
    TypeExpr Inner,
    bool IsMutable,
    TextSpan Span) : TypeExpr(Span);

public sealed record TypeArgExpr(
    string? Name,
    TypeExpr? TypeValue,
    Expr? ValueExpr,
    TextSpan Span);

public abstract record Stmt(TextSpan Span);

public sealed record LetStmt(
    Pattern Pattern,
    bool IsVar,
    TypeExpr? TypeAnnotation,
    Expr Initializer,
    TextSpan Span) : Stmt(Span);

public sealed record AssignStmt(
    Expr Target,
    Expr Value,
    TextSpan Span) : Stmt(Span);

public sealed record RetStmt(
    Expr? Value,
    TextSpan Span) : Stmt(Span);

public sealed record ExprStmt(
    Expr Expression,
    TextSpan Span) : Stmt(Span);

public sealed record ElsifBranch(
    Expr Condition,
    IReadOnlyList<Stmt> Body,
    TextSpan Span);

public sealed record IfStmt(
    Expr Condition,
    IReadOnlyList<Stmt> ThenBranch,
    IReadOnlyList<ElsifBranch> ElsifBranches,
    IReadOnlyList<Stmt>? ElseBranch,
    TextSpan Span) : Stmt(Span);

public sealed record MatchCase(
    Pattern Pattern,
    IReadOnlyList<Stmt> Body,
    TextSpan Span);

public sealed record MatchStmt(
    Expr Scrutinee,
    IReadOnlyList<MatchCase> Cases,
    TextSpan Span) : Stmt(Span);

public sealed record ForStmt(
    string Variable,
    Expr Iterable,
    IReadOnlyList<Stmt> Body,
    TextSpan Span) : Stmt(Span);

public sealed record WhileStmt(
    Expr Condition,
    IReadOnlyList<Stmt> Body,
    TextSpan Span) : Stmt(Span);

public sealed record BorrowStmt(
    Expr Target,
    string Alias,
    bool IsMutable,
    IReadOnlyList<Stmt> Body,
    TextSpan Span) : Stmt(Span);

public sealed record DeferStmt(
    bool IsErrDefer,
    IReadOnlyList<Stmt> Body,
    TextSpan Span) : Stmt(Span);

public sealed record LocalTypeAliasStmt(
    TypeAliasDecl Alias,
    TextSpan Span) : Stmt(Span);

public abstract record Pattern(TextSpan Span);

public sealed record IdentPattern(string Name, TextSpan Span) : Pattern(Span);

public sealed record TuplePattern(IReadOnlyList<Pattern> Elements, TextSpan Span) : Pattern(Span);

public sealed record TypedPattern(string Name, TypeExpr Type, TextSpan Span) : Pattern(Span);

public sealed record TypeOnlyPattern(TypeExpr Type, TextSpan Span) : Pattern(Span);

public sealed record WildcardPattern(TextSpan Span) : Pattern(Span);

public abstract record Expr(TextSpan Span);

public sealed record IntLiteralExpr(
    long Value,
    TextSpan Span,
    string? TypeSuffix = null,
    ulong? UnsignedValue = null) : Expr(Span);

public sealed record FloatLiteralExpr(
    double Value,
    TextSpan Span,
    string? TypeSuffix = null) : Expr(Span);

public sealed record StringLiteralExpr(string Value, TextSpan Span) : Expr(Span);

public sealed record CharLiteralExpr(char Value, TextSpan Span) : Expr(Span);

public sealed record BoolLiteralExpr(bool Value, TextSpan Span) : Expr(Span);

public sealed record IdentExpr(string Name, TextSpan Span) : Expr(Span);

public sealed record UnaryExpr(UnaryOp Op, Expr Operand, TextSpan Span) : Expr(Span);

public sealed record BinaryExpr(BinaryOp Op, Expr Left, Expr Right, TextSpan Span) : Expr(Span);

public sealed record RangeExpr(Expr Start, Expr End, bool IsInclusive, TextSpan Span) : Expr(Span);

public sealed record CallArg(string? Name, Expr Value, bool IsPunning, TextSpan Span);

public sealed record CallExpr(Expr Callee, IReadOnlyList<CallArg> Arguments, TextSpan Span) : Expr(Span);

public sealed record MemberAccessExpr(Expr Target, string Member, TextSpan Span) : Expr(Span);

public sealed record TupleIndexExpr(Expr Target, int Index, TextSpan Span) : Expr(Span);

public sealed record TupleExpr(IReadOnlyList<Expr> Elements, TextSpan Span) : Expr(Span);

public sealed record ArrayLiteralExpr(IReadOnlyList<Expr> Elements, bool IsMutable, TextSpan Span) : Expr(Span);

public sealed record ArrayRepeatExpr(Expr Value, Expr Count, bool IsMutable, TextSpan Span) : Expr(Span);

public sealed record IndexExpr(Expr Target, Expr Index, TextSpan Span) : Expr(Span);

public sealed record FieldInit(string Name, Expr Value, TextSpan Span);

public sealed record StructConstructExpr(
    TypeExpr StructType,
    bool IsMutable,
    IReadOnlyList<FieldInit> Fields,
    TextSpan Span) : Expr(Span);

public sealed record BorrowExpr(Expr Target, bool IsMutable, TextSpan Span) : Expr(Span);

public sealed record PerformExpr(
    string EffectName,
    string OpName,
    IReadOnlyList<CallArg> Arguments,
    TextSpan Span) : Expr(Span);

public sealed record HandleClause(
    string EffectName,
    string OpName,
    IReadOnlyList<string> ParamNames,
    IReadOnlyList<Stmt> Body,
    TextSpan Span);

public sealed record HandleExpr(
    IReadOnlyList<Stmt> Body,
    IReadOnlyList<HandleClause> Clauses,
    TextSpan Span) : Expr(Span);
