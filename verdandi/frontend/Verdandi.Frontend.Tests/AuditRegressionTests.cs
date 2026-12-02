using Verdandi.Frontend.Lexer;
using Verdandi.Frontend.Parser;
using Verdandi.Frontend.Resolver;
using Verdandi.Frontend.TypeCheck;
using Xunit;

namespace Verdandi.Frontend.Tests;

public sealed class AuditRegressionTests
{
    [Fact]
    public void Audit1_BranchLocalLinearLeaksAndMatchLinearBindings_DetectedAndDeferHonored()
    {
        const string leaks = """
            linear struct Cap
            has
                id : i32
                consume func Close yields None ret end
            end

            func BranchLeaks flag : bool opt : (Cap | None) yields i32
                if flag then
                    let leaked_if = Cap with id = 1 end
                else
                    let cleaned = Cap with id = 2 end
                    defer cleaned.Close() end
                end

                match opt
                    case c : Cap then
                        let x = 0
                    case None then
                        let leaked_match = Cap with id = 3 end
                end

                let _ = handle
                    1
                on Error.Throw(err) then
                    let leaked_handler = Cap with id = 4 end
                end
                ret 0
            end
            """;

        var result = FrontendPipeline.Compile(leaks);
        Assert.True(result.HasErrors);
        // 4 leaks: leaked_if, match binding `c`, leaked_match, leaked_handler.
        // `cleaned` has a branch-scoped `defer` so it must NOT leak!
        Assert.Equal(4, result.Diagnostics.Count(static d => d.Code == "VRD4011"));
    }

    [Fact]
    public void Audit2_LoopsRejectOuterLinearConsumptionAndLoopLocalLeaks()
    {
        const string badLoops = """
            linear struct Cap
            has
                id : i32
                consume func Close yields None ret end
            end

            func BadFor yields None
                let outer = Cap with id = 1 end
                for i in 0..3 do
                    outer.Close()
                    let inner_leak = Cap with id = i end
                end
                outer.Close()
            end

            func BadWhile flag : bool yields None
                let outer = Cap with id = 2 end
                while flag do
                    outer.Close()
                    let inner_leak = Cap with id = 3 end
                end
                outer.Close()
            end

            func GoodLoopWithDefer yields None
                for i in 0..3 do
                    let local_cap = Cap with id = i end
                    defer local_cap.Close() end
                end
            end
            """;

        var result = FrontendPipeline.Compile(badLoops);
        Assert.True(result.HasErrors);
        Assert.Equal(2, result.Diagnostics.Count(static d => d.Code == "VRD4012")); // outer consumed in for & while
        Assert.Equal(2, result.Diagnostics.Count(static d => d.Code == "VRD4011")); // inner_leak in for & while
    }

    [Fact]
    public void Audit3_UseAfterMoveViaBorrowOrMember_MoveOrMutateWhileBorrowed_VarReassign_WildcardDrop()
    {
        const string bad = """
            linear struct Cap
            has
                id : i32
                consume func Close yields None ret end
            end

            struct Box
            has
                v : i32
            end

            func UseAfterMoveBorrowAndMember yields i32
                let c = Cap with id = 1 end
                c.Close()
                let _ = borrow c
                ret c.id
            end

            func MoveWhileBorrowed yields None
                let c = Cap with id = 1 end
                borrow c as r do
                    c.Close()
                end
            end

            func MutateWhileBorrowed yields None
                let b = mut Box with v = 1 end
                borrow b as r do
                    b.v = 2
                end
            end

            func VarLinearReassignAndWildcard yields None
                var c = Cap with id = 1 end
                c = Cap with id = 2 end
                c.Close()
                let _ = Cap with id = 3 end
            end

            func GoodVarLinearReassign yields None
                var c = Cap with id = 1 end
                c.Close()
                c = Cap with id = 2 end
                c.Close()
            end
            """;

        var result = FrontendPipeline.Compile(bad);
        Assert.True(result.HasErrors);
        Assert.True(result.Diagnostics.Count(static d => d.Code == "VRD4010") >= 2); // borrow c and c.id after Close
        Assert.True(result.Diagnostics.Count(static d => d.Code == "VRD4009") >= 2); // move while borrowed + mutate while borrowed
        Assert.Equal(2, result.Diagnostics.Count(static d => d.Code == "VRD4011")); // overwrite live var + wildcard drop
    }

    [Fact]
    public void Audit4_MethodCallsValidateNamedArgumentsPunningDuplicatesAndMissingArgs()
    {
        const string source = """
            struct Calc
            has
                base_val : i32 = 0
                func Add x : i32 y : i32 yields i32
                    ret (base_val + x) + y
                end
            end

            func Caller yields i32
                let c = Calc with base_val = 1 end
                let wrong = 5
                let a = c.Add(wrong, y = 2)
                let b = c.Add(x = 1, x = 2)
                let d = c.Add(x = 1)
                ret (a + b) + d
            end
            """;

        var result = FrontendPipeline.Compile(source);
        Assert.True(result.HasErrors);
        // Expected VRD2005 errors: bad punning `wrong` + missing `x`, duplicate `x` + missing `y`, missing `y`
        Assert.True(result.Diagnostics.Count(static d => d.Code == "VRD2005") >= 4);
    }

    [Fact]
    public void Audit5_WhereFreeEnforcedAndCrossNamespaceWhereBoundResolvedInCalleeNamespace()
    {
        const string lib = """
            interface IScore
            has
                func Value yields i32 end
            end

            struct ValidScore
            has
                v : i32
            implements IScore
                func Value yields i32
                    ret v
                end
            end

            func GetScore item : t
            where
                t <: IScore
            yields i32
                ret item.Value()
            end

            func DupFree val : t
            where
                t : Free
            yields (t, t)
                ret (val, val)
            end
            """;

        const string app = """
            import ./lib as l

            linear struct LinCap
            has
                id : i32
                consume func Close yields None ret end
            end

            struct NotScore
            has
                v : i32
            end

            func Main yields i32
                let ok = l.ValidScore with v = 10 end
                let s1 = l.GetScore(item = ok)
                let bad_score = NotScore with v = 1 end
                let s2 = l.GetScore(item = bad_score)
                let cap = LinCap with id = 1 end
                let (c1, c2) = l.DupFree(val = cap)
                c1.Close()
                c2.Close()
                ret s1 + s2
            end
            """;

        var result = FrontendPipeline.CompileMultiNamespace(
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["lib"] = lib,
                ["app"] = app,
            },
            entryNamespace: "app");

        Assert.True(result.HasErrors);
        // Two VRD3006 errors: NotScore fails `t <: lib.IScore` AND LinCap fails `t : Free`!
        // Meanwhile `l.ValidScore` MUST satisfy `t <: lib.IScore` even though `IScore` is not imported directly in `app`!
        Assert.Equal(2, result.Diagnostics.Count(static d => d.Code == "VRD3006"));
    }

    [Fact]
    public void Audit6_MutableBorrowIsInvariantWhileReadOnlyBorrowIsCovariant()
    {
        var table = new ImplementsTable();
        var iface = new NominalType("m.IFoo", NominalKind.Interface, false);
        var concrete = new NominalType("m.Concrete", NominalKind.Struct, false);
        table.Register(concrete.QualifiedName, iface, []);
        var algebra = new TypeAlgebra(table);

        // Read-only borrow is covariant: `borrow Concrete <: borrow IFoo` and `borrow! Concrete <: borrow IFoo`
        Assert.True(algebra.IsSubtype(new BorrowType(concrete, false), new BorrowType(iface, false)));
        Assert.True(algebra.IsSubtype(new BorrowType(concrete, true), new BorrowType(iface, false)));

        // Mutable borrow is invariant: `borrow! Concrete </: borrow! IFoo`
        Assert.False(algebra.IsSubtype(new BorrowType(concrete, true), new BorrowType(iface, true)));
        Assert.True(algebra.IsSubtype(new BorrowType(concrete, true), new BorrowType(concrete, true)));
    }

    [Fact]
    public void Audit7_UnionAndIntersectionTypesStartingWithMutOrBorrowParseCleanly()
    {
        const string source = """
            interface IA has func A yields i32 end end
            interface IB has func B yields i32 end end
            struct S has x : i32 end

            typealias OptMut = (mut S | None)
            typealias EitherBorrow = (borrow S | borrow! S)
            typealias BothBorrows = (borrow IA & borrow IB)

            func Take
                a : mut S | None
                b : borrow S | None
                c : borrow! S | None
            yields None
                ret
            end
            """;

        var result = FrontendPipeline.Compile(source);
        Assert.False(result.HasErrors, string.Join('\n', result.Diagnostics));
    }

    [Fact]
    public void Audit8_OverflowingTupleIndexAndExtremeConstraintBoundsDoNotThrowOrWrap()
    {
        const string hugeIdxSource = """
            func BadIdx p : (i32, i32) yields i32
                ret p.999999999999999
            end
            """;

        var parsed = VerdandiParser.Parse(hugeIdxSource);
        Assert.True(parsed.HasErrors);
        Assert.Contains(parsed.Diagnostics, static d => d.Code == "VRD1013");

        // ConstraintEnvironment extreme bounds must not throw OverflowException or silently wrap
        var env = new ConstraintEnvironment();
        var x = new IdentExpr("x", TextSpan.Empty);
        var y = new IdentExpr("y", TextSpan.Empty);
        env.Assume(new BinaryExpr(BinaryOp.Greater, x, new IntLiteralExpr(long.MaxValue, TextSpan.Empty), TextSpan.Empty));
        env.Assume(new BinaryExpr(BinaryOp.Less, y, new IntLiteralExpr(long.MinValue, TextSpan.Empty), TextSpan.Empty));
        env.AssumeLowerBound("a", long.MaxValue - 1);
        env.AssumeLowerBound("b", long.MaxValue - 1);

        // (a + b) must NOT silently wrap to negative in TryGetBounds!
        Assert.False(env.TryProve(new BinaryExpr(
            BinaryOp.Less,
            new BinaryExpr(BinaryOp.Add, new IdentExpr("a", TextSpan.Empty), new IdentExpr("b", TextSpan.Empty), TextSpan.Empty),
            new IntLiteralExpr(0, TextSpan.Empty),
            TextSpan.Empty)));
    }

    [Fact]
    public void Audit9_MutableMethodCallRespectsActiveBorrowsAndCallBorrowsCoverReceiver()
    {
        const string source = """
            struct Box
            has
                v : i32 = 0
                mut func Inc yields None
                    v = v + 1
                end
                mut func MutWith r : borrow Box yields None
                    v = v + 1
                end
            end

            linear struct Cap
            has
                id : i32
                consume func CloseWith r : borrow Cap yields None
                    ret
                end
            end

            func BadCalls yields None
                let b = mut Box with v = 1 end
                borrow b as r do
                    b.Inc()
                end
                b.MutWith(r = borrow b)
                let c = Cap with id = 1 end
                c.CloseWith(r = borrow c)
            end
            """;

        var result = FrontendPipeline.Compile(source);
        Assert.True(result.HasErrors);
        // 3 VRD4009 errors: b.Inc() while borrowed, b.MutWith(r = borrow b), c.CloseWith(r = borrow c)
        Assert.Equal(3, result.Diagnostics.Count(static d => d.Code == "VRD4009"));
    }

    [Fact]
    public void Audit10_BareExprStmtAndTypeOnlyMatchPatternCannotDropLinearValues()
    {
        const string source = """
            linear struct Cap
            has
                id : i32
                consume func Close yields None ret end
            end

            func MakeCap yields Cap
                ret Cap with id = 1 end
            end

            func BadDrops opt : (Cap | None) yields None
                MakeCap()
                match opt
                    case Cap then
                        let x = 0
                    case None then
                        let y = 0
                end
            end
            """;

        var result = FrontendPipeline.Compile(source);
        Assert.True(result.HasErrors);
        // 2 VRD4011 errors: bare ExprStmt `MakeCap()` and `case Cap then` TypeOnlyPattern
        Assert.Equal(2, result.Diagnostics.Count(static d => d.Code == "VRD4011"));
    }

    [Fact]
    public void Audit11_ShadowingOuterLinearInBranchOrLoopDoesNotCorruptConsumptionTracking()
    {
        const string cleanShadowing = """
            linear struct Cap
            has
                id : i32
                consume func Close yields None ret end
            end

            func SafeShadowing flag : bool yields None
                let c = Cap with id = 1 end
                if flag then
                    let c = Cap with id = 2 end
                    c.Close()
                end
                for i in 0..2 do
                    let c = Cap with id = i end
                    c.Close()
                end
                c.Close()
            end
            """;

        var ok = FrontendPipeline.Compile(cleanShadowing);
        Assert.False(ok.HasErrors, string.Join('\n', ok.Diagnostics));

        const string consumeThenShadow = """
            linear struct Cap
            has
                id : i32
                consume func Close yields None ret end
            end

            func BadConsumeThenShadow flag : bool yields None
                let c = Cap with id = 1 end
                if flag then
                    c.Close()
                    let c = Cap with id = 2 end
                    c.Close()
                else
                    let x = 0
                end
                c.Close()
            end
            """;

        var bad = FrontendPipeline.Compile(consumeThenShadow);
        Assert.True(bad.HasErrors);
        Assert.Contains(bad.Diagnostics, static d => d.Code == "VRD4012");
    }
}
