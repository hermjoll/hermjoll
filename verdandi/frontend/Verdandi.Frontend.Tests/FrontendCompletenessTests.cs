using Verdandi.Frontend.Lexer;
using Verdandi.Frontend.Linearity;
using Verdandi.Frontend.Parser;
using Verdandi.Frontend.Resolver;
using Verdandi.Frontend.TypeCheck;
using Xunit;

namespace Verdandi.Frontend.Tests;

public sealed class FrontendCompletenessTests
{
    [Fact]
    public void ConstraintEnvironment_HandlesLinearArithmeticTransitivitySumsAndNegation()
    {
        var env = new ConstraintEnvironment();
        var x = new IdentExpr("x", TextSpan.Empty);
        var y = new IdentExpr("y", TextSpan.Empty);
        var z = new IdentExpr("z", TextSpan.Empty);
        var zero = new IntLiteralExpr(0, TextSpan.Empty);
        var five = new IntLiteralExpr(5, TextSpan.Empty);
        var ten = new IntLiteralExpr(10, TextSpan.Empty);

        // Assume 0 <= x, x < y, y <= z, (x + y) <= z, not (x > 5)
        env.Assume(new BinaryExpr(BinaryOp.LessEqual, zero, x, TextSpan.Empty));
        env.Assume(new BinaryExpr(BinaryOp.Less, x, y, TextSpan.Empty));
        env.Assume(new BinaryExpr(BinaryOp.LessEqual, y, z, TextSpan.Empty));
        env.Assume(new BinaryExpr(BinaryOp.LessEqual, new BinaryExpr(BinaryOp.Add, x, y, TextSpan.Empty), z, TextSpan.Empty));
        env.Assume(new UnaryExpr(UnaryOp.Not, new BinaryExpr(BinaryOp.Greater, x, five, TextSpan.Empty), TextSpan.Empty));

        // Prove x >= 0, x <= 5, x < z (1-hop transitivity), (y + x) <= z (commutative sum), x == x
        Assert.True(env.TryProve(new BinaryExpr(BinaryOp.GreaterEqual, x, zero, TextSpan.Empty)));
        Assert.True(env.TryProve(new BinaryExpr(BinaryOp.LessEqual, x, five, TextSpan.Empty)));
        Assert.True(env.TryProve(new BinaryExpr(BinaryOp.Less, x, z, TextSpan.Empty)));
        Assert.True(env.TryProve(new BinaryExpr(BinaryOp.Greater, z, x, TextSpan.Empty)));
        Assert.True(env.TryProve(new BinaryExpr(BinaryOp.LessEqual, new BinaryExpr(BinaryOp.Add, y, x, TextSpan.Empty), z, TextSpan.Empty)));
        Assert.True(env.TryProve(new BinaryExpr(BinaryOp.Equal, x, x, TextSpan.Empty)));

        // Constant folding & Or/Bool literals
        Assert.True(env.TryProve(new BoolLiteralExpr(true, TextSpan.Empty)));
        Assert.True(env.TryProve(new BinaryExpr(
            BinaryOp.Or,
            new BinaryExpr(BinaryOp.Equal, zero, five, TextSpan.Empty),
            new BinaryExpr(BinaryOp.Less, new UnaryExpr(UnaryOp.Negate, five, TextSpan.Empty), ten, TextSpan.Empty),
            TextSpan.Empty)));
        Assert.True(env.TryProve(new BinaryExpr(
            BinaryOp.Equal,
            new BinaryExpr(BinaryOp.Add, five, five, TextSpan.Empty),
            ten,
            TextSpan.Empty)));
        Assert.True(env.TryProve(new BinaryExpr(
            BinaryOp.Equal,
            new BinaryExpr(BinaryOp.Subtract, ten, five, TextSpan.Empty),
            five,
            TextSpan.Empty)));
        Assert.True(env.TryProve(new BinaryExpr(
            BinaryOp.Equal,
            new BinaryExpr(BinaryOp.Multiply, five, new IntLiteralExpr(2, TextSpan.Empty), TextSpan.Empty),
            ten,
            TextSpan.Empty)));

        // Negated assumption: !(y >= 10) => y < 10 => y <= 9, so x + y <= 14 < 20
        var clone = env.Clone();
        clone.AssumeNegated(new BinaryExpr(BinaryOp.GreaterEqual, y, ten, TextSpan.Empty));
        Assert.True(clone.TryProve(new BinaryExpr(
            BinaryOp.Less,
            new BinaryExpr(BinaryOp.Add, x, y, TextSpan.Empty),
            new IntLiteralExpr(20, TextSpan.Empty),
            TextSpan.Empty)));
        Assert.False(clone.TryProve(new BinaryExpr(BinaryOp.Greater, x, ten, TextSpan.Empty)));
    }

    [Fact]
    public void TypeChecker_RichProgram_WhileTupleIndexLocalAliasArrayInferenceSingletonActor()
    {
        const string source = """
            interface IShow
            has
                func Tag yields string end
            end

            interface ICount
            has
                func Count yields i32 end
            end

            typealias Maybe
            where
                t : Type
            = (t | None)

            singleton Empty
            has
                code : i32 = 0
                func Tag yields string
                    ret "empty"
                end
            implements IShow
                func Tag yields string
                    ret "empty"
                end
            end

            struct Item
            where
                n : i32
            needs
                n >= 0
            has
                arr : Array[n, i32]
                mut func Touch yields None
                    let x = 0
                    self.TouchHelper()
                end
                mut func TouchHelper yields None
                    arr = arr
                end
            implements IShow
                func Tag yields string
                    ret "item"
                end
            implements ICount
                func Count yields i32
                    ret 1
                end
            end

            actor Worker
            has
                total : i32 = 0
                mut func Add v : i32 yields i32
                    total = total + v
                    ret total
                end
            end

            func SliceLen
                a : Array[n, t]
                idx : i32
            where
                n : i32
                t : Free
            needs
                (idx >= 0) and (idx < n)
            yields i32
                for elem in a do
                    let _ = elem
                end
                ret idx
            end

            func FullDemo
                a : Array[5, i32]
                opt : Maybe[i32]
                both : (IShow & ICount)
            yields i32
                typealias LocalInt = i32
                let f : f64 = 1.5
                let c : u32 = 'A'
                let pair = (10, 20)
                let first : LocalInt = pair.0
                let second : LocalInt = pair.1
                var i = 0
                while i < 3 do
                    i = i + 1
                end
                let _ = SliceLen(a = a, idx = 2)
                let _ = both.Tag()
                let _ = both.Count()
                let _ = Empty.Tag()
                let _ = (f, c)
                match opt
                    case v : i32 then
                        ret (v + first) + second
                    case None then
                        ret first + second
                end
            end
            """;

        var result = FrontendPipeline.Compile(source);
        Assert.False(result.HasErrors, string.Join('\n', result.Diagnostics));
        Assert.NotEmpty(result.DeclarationHashes);
        Assert.NotEmpty(result.UnitHash);
        Assert.Contains(result.TypeChecked!.NeedsChecks, static n => n.Status == NeedsCheckStatus.StaticallyDischarged);
    }

    [Fact]
    public void TypeChecker_ErrorPaths_DetectsAllTypeAndOperatorViolations()
    {
        const string source = """
            struct Box
            has
                v : i32 = "bad_default"
            end

            func BadTypes a : i32 yields i32
                let x : string = 123
                let (p, q) = 42
                var y : i32 = 1
                y = "nope"
                let _ = not 123
                let _ = -"abc"
                let _ = "a" + 1
                let _ = 1 and true
                let _ = "a" < "b"
                let _ = "a".."z"
                let tup = (1, 2)
                let _ = tup.5
                let _ = a.0
                let _ = undefined_var
                let _ = Box with v = "wrong", extra = 1 end
                let _ = Box with end
                if 123 then
                    ret
                elsif 456 then
                    ret "wrong_ret"
                else
                    while 789 do
                        let z = 1
                    end
                    ret 0
                end
            end

            func BadNeeds n : i32
            needs
                123
            yields i32
                ret n
            end
            """;

        var result = FrontendPipeline.Compile(source);
        Assert.True(result.HasErrors);
        Assert.Contains(result.Diagnostics, static d => d.Code == "VRD3002");
        Assert.Contains(result.Diagnostics, static d => d.Code == "VRD3003");
        Assert.Contains(result.Diagnostics, static d => d.Code == "VRD3004");
        Assert.Contains(result.Diagnostics, static d => d.Code == "VRD3007");
        Assert.Contains(result.Diagnostics, static d => d.Code == "VRD3008");
        Assert.Contains(result.Diagnostics, static d => d.Code == "VRD3009");
    }

    [Fact]
    public void Resolver_ErrorPaths_DuplicatesUnresolvedImportsAndImplementsMismatches()
    {
        const string source = """
            import ./nonexistent

            struct NotAnIface has x : i32 end
            struct NotAnIface has y : i32 end

            func Dup yields None ret end
            func Dup yields None ret end

            interface IService
            has
                mut func Run a : i32 b : i32 yields i32 end
                func Stop yields None end
            end

            struct Broken
            has
                x : i32 = 0
            implements NotAnIface
                func Ignored yields None ret end
            implements IService
                func Run a : i32 yields i32
                    ret a
                end
            end

            func BadCalls x : UnknownType y : ghost.Type yields None
                let _ = Dup(a = 1)
                let _ = Broken with x = 1 end
                ret
            end

            func TwoArgs a : i32 b : i32 yields i32
                ret a + b
            end

            func CallTwoArgs yields i32
                ret TwoArgs(a = 1, a = 2)
            end
            """;

        var result = FrontendPipeline.Compile(source);
        Assert.True(result.HasErrors);
        Assert.Contains(result.Diagnostics, static d => d.Code == "VRD2000");
        Assert.Contains(result.Diagnostics, static d => d.Code == "VRD2003");
        Assert.Contains(result.Diagnostics, static d => d.Code == "VRD2004");
        Assert.Contains(result.Diagnostics, static d => d.Code == "VRD2005");
        Assert.Contains(result.Diagnostics, static d => d.Code == "VRD2006");
        Assert.Contains(result.Diagnostics, static d => d.Code == "VRD2007");
    }

    [Fact]
    public void Parser_ErrorPaths_LinearOnInvalidDeclsAndRecovery()
    {
        const string source = """
            import
            linear interface BadIface end
            linear effect BadEff end
            linear actor BadActor end
            12345
            struct S
            has
                123
            end
            func F yields i32
                let x = )
                ret 1
            end
            """;

        var parsed = VerdandiParser.Parse(source);
        Assert.True(parsed.HasErrors);
        Assert.Contains(parsed.Diagnostics, static d => d.Code == "VRD1003");
        Assert.Contains(parsed.Diagnostics, static d => d.Code == "VRD1004");
        Assert.Contains(parsed.Diagnostics, static d => d.Code == "VRD1005");
        Assert.Contains(parsed.Diagnostics, static d => d.Code == "VRD1006");
        Assert.Contains(parsed.Diagnostics, static d => d.Code == "VRD1007");
    }

    [Fact]
    public void Linearity_CallSiteBorrowConflictsTupleDestructureMatchBranchAndErrdefer()
    {
        const string source = """
            linear struct Cap
            has
                id : i32
                consume func Close yields None ret end
            end

            struct Pair
            has
                a : i32
                b : i32
            end

            func TakeTwo x : borrow! i32 y : borrow! i32 yields i32
                ret 0
            end

            func TestErrdeferAndDisjointTuple flag : bool yields i32
            does Error[string]
                let c = Cap with id = 1 end
                errdefer c.Close() end
                if flag then
                    throw "abort"
                end
                c.Close()
                let p = mut Pair with a = 1, b = 2 end
                let _ = TakeTwo(x = borrow! p.a, y = borrow! p.b)
                ret 0
            end

            func TestCallSiteConflict yields i32
                let p = mut Pair with a = 1, b = 2 end
                let _ = TakeTwo(x = borrow! p.a, y = borrow! p.a)
                ret 0
            end

            func TestMatchInconsistent opt : (i32 | None) yields None
                let c = Cap with id = 2 end
                match opt
                    case i : i32 then
                        c.Close()
                    case None then
                        let x = 0
                end
            end

            func TestTupleDestructure yields None
                let pair = (Cap with id = 1 end, Cap with id = 2 end)
                let (c1, c2) = pair
                c1.Close()
                c2.Close()
            end
            """;

        var result = FrontendPipeline.Compile(source);
        Assert.True(result.HasErrors);
        Assert.Contains(result.Diagnostics, static d => d.Code == "VRD4009"); // call-site borrow conflict
        Assert.Contains(result.Diagnostics, static d => d.Code == "VRD4012"); // match inconsistent linear consumption
        Assert.DoesNotContain(result.Diagnostics, static d => d.Code == "VRD4013"); // errdefer satisfied abort path!
    }

    [Fact]
    public void TypeAlgebra_AdditionalCoverage_MutBorrowAndNominalSubtyping()
    {
        var table = new ImplementsTable();
        var iface = new NominalType("m.IFoo", NominalKind.Interface, false);
        var concrete = new NominalType("m.S", NominalKind.Struct, false);
        table.Register(concrete.QualifiedName, iface, []);

        var algebra = new TypeAlgebra(table);
        Assert.True(algebra.IsSubtype(concrete, iface));
        Assert.True(algebra.IsSubtype(new MutType(concrete), concrete));
        Assert.True(algebra.IsSubtype(new MutType(concrete), new MutType(iface)));
        Assert.True(algebra.IsSubtype(new BorrowType(concrete, true), new BorrowType(iface, false)));
        Assert.False(algebra.IsSubtype(new BorrowType(concrete, false), new BorrowType(concrete, true)));
        Assert.True(algebra.IsSubtype(NeverType.Instance, concrete));
        Assert.False(algebra.IsSubtype(AnyType.Instance, concrete));
        Assert.False(algebra.IsSubtype(concrete, NeverType.Instance));
        Assert.Equal("mut m.S", new MutType(concrete).ToString());
        Assert.Equal("borrow! m.S", new BorrowType(concrete, true).ToString());
        Assert.Equal("borrow m.S", new BorrowType(concrete, false).ToString());
        Assert.Equal(concrete, algebra.MakeUnion(concrete, NeverType.Instance));
        Assert.Equal(iface, algebra.MakeUnion(concrete, iface));
        Assert.Equal(concrete, algebra.MakeIntersection(concrete, iface));
        Assert.Equal("4", TypeArg.FromInt(4).ToString());
        Assert.Equal("n", TypeArg.FromParam("n").ToString());
        Assert.Equal("i32", TypeArg.FromType(PrimitiveType.I32).ToString());
    }

    [Fact]
    public void FrontendPipeline_ComputeHashesFalse_SkipsHashing()
    {
        var result = FrontendPipeline.Compile("func F yields i32 ret 1 end", options: new FrontendOptions(ComputeHashes: false));
        Assert.False(result.HasErrors);
        Assert.Empty(result.DeclarationHashes);
        Assert.Equal(string.Empty, result.UnitHash);
    }

    [Fact]
    public void Frontend_MutTypeAnnotationTupleMatchPerformAndDispatchLookup()
    {
        const string source = """
            interface IAct
            has
                func Go yields i32 end
            end

            struct Runner
            has
                v : i32 = 1
            implements IAct
                func Go yields i32
                    ret v
                end
            end

            func Demo
                pair : (i32, (i32 | None))
            yields i32
            does Error[string]
                let r : mut Runner = mut Runner with v = 7 end
                let _ = r.Go()
                match pair
                    case (a : i32, b : i32) then
                        ret a + b
                    case (a : i32, None) then
                        ret a
                    case (_, _) then
                        perform Error.Throw(err = "unreachable")
                end
            end
            """;

        var result = FrontendPipeline.Compile(source);
        Assert.False(result.HasErrors, string.Join('\n', result.Diagnostics));
        Assert.True(result.Resolved!.ImplementsTable.TryGetMethods("main.Runner", "main.IAct", out var methods));
        Assert.Single(methods!);
    }
}
