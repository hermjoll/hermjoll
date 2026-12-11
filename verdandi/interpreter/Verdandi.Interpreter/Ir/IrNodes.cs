using Verdandi.Frontend.Lexer;
using Verdandi.Frontend.Linearity;
using Verdandi.Frontend.Parser;
using Verdandi.Frontend.Resolver;
using Verdandi.Frontend.TypeCheck;

namespace Verdandi.Interpreter.Ir;

public sealed record IrLoweringOptions(
    bool ElideNeedsChecks = false,
    bool EmitDupEraMarkers = true);

public sealed record IrProgram(
    string EntryNamespace,
    string UnitHash,
    IReadOnlyDictionary<string, IrNamespace> Namespaces,
    IReadOnlyDictionary<string, IrStruct> StructsByQualifiedName,
    IReadOnlyDictionary<string, IrSingleton> SingletonsByQualifiedName,
    IReadOnlyDictionary<string, IrActor> ActorsByQualifiedName,
    ImplementsTable ImplementsTable,
    TypeAlgebra TypeAlgebra,
    IReadOnlyList<NeedsCheckAnnotation> FrontendNeedsChecks,
    IReadOnlyList<LoweringOp> LoweringOps,
    bool ElidedNeedsChecks);

public sealed record IrNamespace(
    string Name,
    IReadOnlyDictionary<string, IrFunction> Functions,
    IReadOnlyDictionary<string, string> ImportAliases);

public sealed record IrParam(string Name, VerdandiType Type);

public sealed record IrField(
    string Name,
    bool IsImmutable,
    VerdandiType Type,
    IrExpr? DefaultValue);

public sealed record IrNeedsCheck(
    string TargetName,
    IrExpr Predicate,
    bool WasStaticallyDischarged,
    TextSpan SourceSpan);

public sealed record IrFunction(
    string Name,
    string OwnerNamespace,
    string? OwnerType,
    ReceiverMode Receiver,
    IReadOnlyList<IrParam> Parameters,
    IReadOnlyList<WhereClauseItem> WhereParams,
    IReadOnlyList<IrNeedsCheck> NeedsClauses,
    VerdandiType ReturnType,
    IReadOnlyList<VerdandiType> Effects,
    IReadOnlyList<IrStmt>? Body,
    IReadOnlyList<LoweringOp> DupEraMarkers,
    string? ExternLasmTarget = null);

public sealed record IrStruct(
    string Name,
    string QualifiedName,
    string OwnerNamespace,
    bool IsLinear,
    IReadOnlyList<WhereClauseItem> WhereParams,
    IReadOnlyList<IrNeedsCheck> NeedsClauses,
    IReadOnlyList<IrField> Fields,
    IReadOnlyDictionary<string, IrFunction> Methods,
    IReadOnlyList<NominalType> ImplementedInterfaces);

public sealed record IrSingleton(
    string Name,
    string QualifiedName,
    string OwnerNamespace,
    bool IsLinear,
    IReadOnlyList<IrField> Fields,
    IReadOnlyDictionary<string, IrFunction> Methods,
    IReadOnlyList<NominalType> ImplementedInterfaces);

public sealed record IrActor(
    string Name,
    string QualifiedName,
    string OwnerNamespace,
    IReadOnlyList<IrField> Fields,
    IReadOnlyDictionary<string, IrFunction> Methods);

public abstract record IrStmt(TextSpan Span);

public sealed record IrLetStmt(
    Pattern Pattern,
    bool IsVar,
    VerdandiType? DeclaredType,
    IrExpr Initializer,
    TextSpan Span) : IrStmt(Span);

public sealed record IrAssignStmt(
    IrExpr Target,
    IrExpr Value,
    TextSpan Span) : IrStmt(Span);

public sealed record IrRetStmt(
    IrExpr? Value,
    TextSpan Span) : IrStmt(Span);

public sealed record IrExprStmt(
    IrExpr Expression,
    TextSpan Span) : IrStmt(Span);

public sealed record IrElsifBranch(
    IrExpr Condition,
    IReadOnlyList<IrStmt> Body,
    TextSpan Span);

public sealed record IrIfStmt(
    IrExpr Condition,
    IReadOnlyList<IrStmt> ThenBranch,
    IReadOnlyList<IrElsifBranch> ElsifBranches,
    IReadOnlyList<IrStmt>? ElseBranch,
    TextSpan Span) : IrStmt(Span);

public sealed record IrMatchCase(
    Pattern Pattern,
    VerdandiType? ResolvedPatternType,
    IReadOnlyList<IrStmt> Body,
    TextSpan Span);

public sealed record IrMatchStmt(
    IrExpr Scrutinee,
    IReadOnlyList<IrMatchCase> Cases,
    TextSpan Span) : IrStmt(Span);

public sealed record IrForStmt(
    string Variable,
    IrExpr Iterable,
    IReadOnlyList<IrStmt> Body,
    TextSpan Span) : IrStmt(Span);

public sealed record IrWhileStmt(
    IrExpr Condition,
    IReadOnlyList<IrStmt> Body,
    TextSpan Span) : IrStmt(Span);

public sealed record IrBorrowStmt(
    IrExpr Target,
    string Alias,
    bool IsMutable,
    IReadOnlyList<IrStmt> Body,
    TextSpan Span) : IrStmt(Span);

public sealed record IrDeferFrameStmt(
    bool IsErrDefer,
    IReadOnlyList<IrStmt> Body,
    TextSpan Span) : IrStmt(Span);

public sealed record IrNeedsCheckStmt(
    IrNeedsCheck Check,
    TextSpan Span) : IrStmt(Span);

public sealed record IrDupEraMarkerStmt(
    LoweringOp Operation,
    TextSpan Span) : IrStmt(Span);

public abstract record IrExpr(VerdandiType Type, TextSpan Span);

public sealed record IrIntLiteral(
    long Value,
    PrimitiveType IntType,
    TextSpan Span,
    ulong? UnsignedValue = null) : IrExpr(IntType, Span);

public sealed record IrFloatLiteral(
    double Value,
    PrimitiveType FloatType,
    TextSpan Span) : IrExpr(FloatType, Span);

public sealed record IrStringLiteral(
    string Value,
    TextSpan Span) : IrExpr(PrimitiveType.Str, Span);

public sealed record IrCharLiteral(
    char Value,
    TextSpan Span) : IrExpr(PrimitiveType.U32, Span);

public sealed record IrBoolLiteral(
    bool Value,
    TextSpan Span) : IrExpr(PrimitiveType.Bool, Span);

public sealed record IrIdent(
    string Name,
    VerdandiType ExprType,
    TextSpan Span) : IrExpr(ExprType, Span);

public sealed record IrUnary(
    UnaryOp Op,
    IrExpr Operand,
    VerdandiType ExprType,
    TextSpan Span) : IrExpr(ExprType, Span);

public sealed record IrBinary(
    BinaryOp Op,
    IrExpr Left,
    IrExpr Right,
    VerdandiType ExprType,
    bool IsCheckedInteger,
    TextSpan Span) : IrExpr(ExprType, Span);

public sealed record IrRange(
    IrExpr Start,
    IrExpr End,
    bool IsInclusive,
    TextSpan Span) : IrExpr(PrimitiveType.Range, Span);

public sealed record IrCallArg(
    string? Name,
    IrExpr Value,
    bool IsPunning,
    TextSpan Span);

public sealed record IrCall(
    IrExpr Callee,
    IReadOnlyList<IrCallArg> Arguments,
    VerdandiType ExprType,
    bool AllNeedsStaticallyDischarged,
    TextSpan Span) : IrExpr(ExprType, Span);

public sealed record IrMemberAccess(
    IrExpr Target,
    string Member,
    VerdandiType ExprType,
    TextSpan Span) : IrExpr(ExprType, Span);

public sealed record IrTupleIndex(
    IrExpr Target,
    int Index,
    VerdandiType ExprType,
    TextSpan Span) : IrExpr(ExprType, Span);

public sealed record IrTuple(
    IReadOnlyList<IrExpr> Elements,
    VerdandiType ExprType,
    TextSpan Span) : IrExpr(ExprType, Span);

public sealed record IrArrayLiteral(
    IReadOnlyList<IrExpr> Elements,
    bool IsMutable,
    VerdandiType ExprType,
    TextSpan Span) : IrExpr(ExprType, Span);

public sealed record IrArrayRepeat(
    IrExpr Value,
    IrExpr Count,
    bool IsMutable,
    VerdandiType ExprType,
    TextSpan Span) : IrExpr(ExprType, Span);

public sealed record IrIndex(
    IrExpr Target,
    IrExpr Index,
    VerdandiType ExprType,
    TextSpan Span) : IrExpr(ExprType, Span);

public sealed record IrFieldInit(
    string Name,
    IrExpr Value,
    TextSpan Span);

public sealed record IrStructConstruct(
    string QualifiedTypeName,
    NominalKind Kind,
    bool IsMutable,
    IReadOnlyList<TypeArg> TypeArgs,
    IReadOnlyList<IrFieldInit> Fields,
    IReadOnlyList<IrNeedsCheck> NeedsChecks,
    VerdandiType ExprType,
    TextSpan Span) : IrExpr(ExprType, Span);

public sealed record IrBorrow(
    IrExpr Target,
    bool IsMutable,
    VerdandiType ExprType,
    TextSpan Span) : IrExpr(ExprType, Span);

public sealed record IrPerform(
    string EffectName,
    string OpName,
    IReadOnlyList<IrCallArg> Arguments,
    TextSpan Span) : IrExpr(NeverType.Instance, Span);

public sealed record IrHandleClause(
    string EffectName,
    string OpName,
    IReadOnlyList<string> ParamNames,
    IReadOnlyList<IrStmt> Body,
    TextSpan Span);

public sealed record IrHandle(
    IReadOnlyList<IrStmt> Body,
    IReadOnlyList<IrHandleClause> Clauses,
    VerdandiType ExprType,
    TextSpan Span) : IrExpr(ExprType, Span);
