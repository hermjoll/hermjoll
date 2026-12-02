using Verdandi.Frontend.Parser;
using Xunit;

namespace Verdandi.Frontend.Tests;

public sealed class ParserAndHasherTests
{
    [Fact]
    public void Parse_SpecCoreDeclarations_SucceedsWithZeroErrors()
    {
        const string source = """
            import ../foo
            import ./bar as b
            import std/collections

            @together
            struct MinimalStruct has f : Array[4, i64] end

            func MinimalFunc n : i32 yields i32 ret n + 1 end

            typealias Maybe
            where
                t : Type
            = (t | None)

            interface IFoo
            has
                func DoSomething yields bool end
            end

            interface IComparable
            where
                self <: IComparable[self]
            has
                func Compare
                    other : self
                yields i32
            end

            effect Error
            where
                e : Type
            has
                op Throw
                    err : e
                yields Never
            end

            singleton NotFound
            has
                code : i32 = 404
            implements IFoo
                func DoSomething yields bool
                    ret false
                end
            end

            actor Counter
            has
                count : i32 = 0
                mut func Inc yields None
                    count = count + 1
                end
            end
            """;

        var result = VerdandiParser.Parse(source);

        Assert.False(result.HasErrors, string.Join('\n', result.Diagnostics));
        Assert.Equal(3, result.Unit.Imports.Count);
        Assert.Equal("b", result.Unit.Imports[1].Alias);
        Assert.Equal(8, result.Unit.Declarations.Count);
        Assert.IsType<StructDecl>(result.Unit.Declarations[0]);
        Assert.IsType<FuncDecl>(result.Unit.Declarations[1]);
        Assert.IsType<TypeAliasDecl>(result.Unit.Declarations[2]);
        Assert.IsType<InterfaceDecl>(result.Unit.Declarations[3]);
        Assert.IsType<InterfaceDecl>(result.Unit.Declarations[4]);
        Assert.IsType<EffectDecl>(result.Unit.Declarations[5]);
        Assert.IsType<SingletonDecl>(result.Unit.Declarations[6]);
        Assert.IsType<ActorDecl>(result.Unit.Declarations[7]);
    }

    [Fact]
    public void Parse_InfixOperatorNoMixedPrecedence_AllowsSameOpRejectsMixed()
    {
        const string valid = """
            func Sum a : i32 b : i32 c : i32 yields i32
                ret a + b + c
            end
            """;
        var ok = VerdandiParser.Parse(valid);
        Assert.False(ok.HasErrors);

        const string invalid = """
            func Bad a : i32 b : i32 c : i32 yields i32
                ret a + b * c
            end
            """;
        var err = VerdandiParser.Parse(invalid);
        Assert.True(err.HasErrors);
        Assert.Contains(err.Diagnostics, static d => d.Code == "VRD1010");
    }

    [Fact]
    public void Parse_MultilineExpression_RequiresExplicitParentheses()
    {
        const string valid = """
            func Good a : i32 b : i32 yields i32
                let x = (
                    a +
                    b
                )
                ret x
            end
            """;
        Assert.False(VerdandiParser.Parse(valid).HasErrors);

        const string invalid = """
            func Bad a : i32 b : i32 yields i32
                let x = a +
                    b
                ret x
            end
            """;
        var err = VerdandiParser.Parse(invalid);
        Assert.True(err.HasErrors);
        Assert.Contains(err.Diagnostics, static d => d.Code == "VRD1011");
    }

    [Fact]
    public void Parse_PositionalCallArgument_ReportsErrorWhileNamedAndPunningSucceed()
    {
        const string valid = """
            func Caller yields i32
                let n = 5
                let a = Target(n)
                let b = Target(n = 1 + 2)
                let c = Target
                    (
                        n = 3,
                    )
                ret a + b + c
            end
            """;
        Assert.False(VerdandiParser.Parse(valid).HasErrors);

        const string invalid = """
            func Caller yields i32
                ret Target(1 + 2)
            end
            """;
        var err = VerdandiParser.Parse(invalid);
        Assert.True(err.HasErrors);
        Assert.Contains(err.Diagnostics, static d => d.Code == "VRD1012");
    }

    [Fact]
    public void Hash_DualFormHandlers_ProduceIdenticalCanonicalAstHash()
    {
        const string canonical = """
            func Compute bar : i32 yields i32
                let baz = handle
                    CanThrow(n = bar)
                on Error.Throw(err) then
                    let qux = 345
                    ret qux * 2
                end
                ret baz
            end
            """;

        const string rightRail = """
            func Compute bar : i32 yields i32
                let baz = CanThrow(n = bar) \ on Error.Throw(err)
                    \ let qux = 345
                    \ ret qux * 2
                ret baz
            end
            """;

        var p1 = VerdandiParser.Parse(canonical);
        var p2 = VerdandiParser.Parse(rightRail);

        Assert.False(p1.HasErrors, string.Join('\n', p1.Diagnostics));
        Assert.False(p2.HasErrors, string.Join('\n', p2.Diagnostics));

        var h1 = AstCanonicalHasher.HashDeclaration(p1.Unit.Declarations[0]);
        var h2 = AstCanonicalHasher.HashDeclaration(p2.Unit.Declarations[0]);
        Assert.Equal(h1, h2);
    }

    [Fact]
    public void Hash_AlphaRenamedLocalsAndComments_ProduceIdenticalHash()
    {
        const string v1 = """
            // version 1
            func Demo x : i32 yields i32
                let alpha = x + 1
                for i in 0..10 do
                    let tmp = alpha + i
                    ret tmp
                end
                ret alpha
            end
            """;

        const string v2 = """
            /* version 2 /* nested */ */
            func Demo x : i32 yields i32
                let renamed_var = x + 1
                for idx in 0..10 do
                    let other_name = renamed_var + idx
                    ret other_name
                end
                ret renamed_var
            end
            """;

        var p1 = VerdandiParser.Parse(v1);
        var p2 = VerdandiParser.Parse(v2);

        Assert.False(p1.HasErrors);
        Assert.False(p2.HasErrors);
        Assert.Equal(
            AstCanonicalHasher.HashCompilationUnit(p1.Unit),
            AstCanonicalHasher.HashCompilationUnit(p2.Unit));
    }

    [Fact]
    public void Parse_ControlFlowBorrowDeferAndStructConstruction_BuildsTypedAst()
    {
        const string source = """
            func FullControl x : i32 yields i32
                let (a, b) = (1, 2)
                var s = mut Box with
                    v = a + b
                end
                borrow! s as r do
                    r.v = x
                end
                defer
                    s.v = 0
                end
                errdefer
                    s.v = -1
                end
                if x < 0 then
                    ret -x
                elsif x == 0 then
                    ret 0
                else
                    match x
                        case i : i32 then
                            ret i
                        case _ then
                            ret 1
                    end
                end
            end
            """;

        var parsed = VerdandiParser.Parse(source);
        Assert.False(parsed.HasErrors, string.Join('\n', parsed.Diagnostics));
        var fn = Assert.IsType<FuncDecl>(parsed.Unit.Declarations[0]);
        Assert.NotNull(fn.Body);
        Assert.Contains(fn.Body, static s => s is BorrowStmt { IsMutable: true });
        Assert.Contains(fn.Body, static s => s is DeferStmt { IsErrDefer: false });
        Assert.Contains(fn.Body, static s => s is DeferStmt { IsErrDefer: true });
        Assert.Contains(fn.Body, static s => s is IfStmt { ElsifBranches.Count: 1, ElseBranch: not null });
    }
}
