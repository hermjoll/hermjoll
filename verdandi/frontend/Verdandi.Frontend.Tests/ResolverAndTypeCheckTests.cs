using Verdandi.Frontend.TypeCheck;
using Xunit;

namespace Verdandi.Frontend.Tests;

public sealed class ResolverAndTypeCheckTests
{
    [Fact]
    public void TypeAlgebra_DnfLaws_IdempotentAssociativeCommutativeDistributive()
    {
        var algebra = new TypeAlgebra();
        var a = new NominalType("m.A", NominalKind.Struct, false);
        var b = new NominalType("m.B", NominalKind.Struct, false);
        var i1 = new NominalType("m.I1", NominalKind.Interface, false);
        var i2 = new NominalType("m.I2", NominalKind.Interface, false);

        // Commutativity
        Assert.Equal(algebra.MakeUnion(a, b), algebra.MakeUnion(b, a));
        Assert.Equal(algebra.MakeIntersection(i1, i2), algebra.MakeIntersection(i2, i1));

        // Associativity
        Assert.Equal(
            algebra.MakeUnion(algebra.MakeUnion(a, b), PrimitiveType.I32),
            algebra.MakeUnion(a, algebra.MakeUnion(b, PrimitiveType.I32)));

        // Distributivity: I1 & (A | B) == (I1 & A) | (I1 & B)
        var lhs = algebra.MakeIntersection(i1, algebra.MakeUnion(a, b));
        var rhs = algebra.MakeUnion(algebra.MakeIntersection(i1, a), algebra.MakeIntersection(i1, b));
        Assert.Equal(lhs, rhs);

        // Idempotence
        Assert.Equal(lhs, algebra.Canonicalize(lhs));
        Assert.Equal(a, algebra.MakeUnion(a, a));
        Assert.Equal(a, algebra.MakeIntersection(a, a));

        // Identities
        Assert.Equal(a, algebra.MakeIntersection(a, AnyType.Instance));
        Assert.Equal(a, algebra.MakeUnion(a, NeverType.Instance));
        Assert.Equal(NeverType.Instance, algebra.MakeIntersection(a, NeverType.Instance));
        Assert.Equal(AnyType.Instance, algebra.MakeUnion(a, AnyType.Instance));

        // Disjoint concrete structs -> Never
        Assert.Equal(NeverType.Instance, algebra.MakeIntersection(a, b));
    }

    [Fact]
    public void TypeAlgebra_FactoredTuplesAndExactProductOverUnionSubtyping()
    {
        var algebra = new TypeAlgebra();
        var a = new NominalType("m.A", NominalKind.Struct, false);
        var b = new NominalType("m.B", NominalKind.Struct, false);
        var c = new NominalType("m.C", NominalKind.Struct, false);
        var d = new NominalType("m.D", NominalKind.Struct, false);

        // Factored canonical form: ((a | b), (c | d)) stays a single TupleType, NOT 4 union clauses!
        var factored = algebra.MakeTuple([algebra.MakeUnion(a, b), algebra.MakeUnion(c, d)]);
        Assert.IsType<TupleType>(factored);

        var partialUnion = algebra.MakeUnion(algebra.MakeTuple([a, c]), algebra.MakeTuple([b, d]));
        var fullUnion = algebra.MakeUnion(
            algebra.MakeTuple([a, c]),
            algebra.MakeTuple([a, d]),
            algebra.MakeTuple([b, c]),
            algebra.MakeTuple([b, d]));

        // (a, c) | (b, d) <: ((a | b), (c | d)) is TRUE
        Assert.True(algebra.IsSubtype(partialUnion, factored));

        // ((a | b), (c | d)) <: (a, c) | (b, d) is FALSE (missing (a, d) and (b, c))
        Assert.False(algebra.IsSubtype(factored, partialUnion));

        // ((a | b), (c | d)) <: (a, c) | (a, d) | (b, c) | (b, d) is TRUE
        Assert.True(algebra.IsSubtype(factored, fullUnion));

        // Pointwise tuple intersection & arity disjointness & Never collapse
        var t1 = algebra.MakeTuple([algebra.MakeUnion(a, b), c]);
        var t2 = algebra.MakeTuple([b, algebra.MakeUnion(c, d)]);
        Assert.Equal(algebra.MakeTuple([b, c]), algebra.MakeIntersection(t1, t2));
        Assert.Equal(NeverType.Instance, algebra.MakeIntersection(t1, algebra.MakeTuple([a, b, c])));
        Assert.Equal(NeverType.Instance, algebra.MakeTuple([a, NeverType.Instance]));
    }

    [Fact]
    public void Resolver_NamespacePrivacyAndImports_BlocksCrossNamespaceUnderscoreAccess()
    {
        const string lib = """
            struct _Secret
            has
                v : i32
            end

            struct PublicBox
            has
                _hidden : i32 = 1
                shown : i32 = 2
            end

            func _InternalHelper yields i32
                ret 42
            end

            func PublicHelper yields i32
                ret _InternalHelper()
            end
            """;

        const string app = """
            import ./lib as l

            func Main yields i32
                let a = l.PublicHelper()
                let b = l._InternalHelper()
                let box = l.PublicBox with shown = 3 end
                ret a + b + box._hidden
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
        Assert.True(result.Diagnostics.Count(static d => d.Code == "VRD2001") >= 2);
    }

    [Fact]
    public void Resolver_TypeAliasExpansionAndCycleDetection_DetectsDirectAndMutualCycles()
    {
        const string cyclic = """
            typealias A = B
            typealias B = A
            """;

        var result = FrontendPipeline.Compile(cyclic);
        Assert.True(result.HasErrors);
        Assert.Contains(result.Diagnostics, static d => d.Code == "VRD2002");
    }

    [Fact]
    public void Resolver_NominalImplementsAndPunningValidation_ChecksContracts()
    {
        const string source = """
            interface IGreeter
            has
                func Greet name : string yields i32 end
            end

            struct BadGreeter
            has
                x : i32 = 1
            implements IGreeter
                func Greet wrong_param : string yields i32
                    ret x
                end
            end

            func Helper n : i32 yields i32
                ret n + 1
            end

            func Caller yields i32
                let m = 10
                ret Helper(m)
            end
            """;

        var result = FrontendPipeline.Compile(source);
        Assert.True(result.HasErrors);
        Assert.Contains(result.Diagnostics, static d => d.Code == "VRD2004");
        Assert.Contains(result.Diagnostics, static d => d.Code == "VRD2005");
    }

    [Fact]
    public void TypeChecker_FBoundedPolymorphismAndWhereInference_TerminatesAndChecksBounds()
    {
        const string source = """
            interface IComparable
            where
                self <: IComparable[self]
            has
                func Compare
                    other : borrow self
                yields i32
            end

            struct Score
            has
                pts : i32
            implements IComparable[Score]
                func Compare
                    other : borrow Score
                yields i32
                    ret pts - other.pts
                end
            end

            func SortPair
                a : t
                b : t
            where
                t <: IComparable[t]
            yields (t, t)
                if a.Compare(other = borrow b) >= 0 then
                    ret (b, a)
                else
                    ret (a, b)
                end
            end

            func UseSort yields (Score, Score)
                let s1 = Score with pts = 10 end
                let s2 = Score with pts = 20 end
                ret SortPair(a = s1, b = s2)
            end
            """;

        var result = FrontendPipeline.Compile(source);
        Assert.False(result.HasErrors, string.Join('\n', result.Diagnostics));
    }

    [Fact]
    public void TypeChecker_NeedsStaticDischargeVsRuntimeCheckAnnotation()
    {
        const string source = """
            func SafeIndex
                i : i32
                n : i32
            needs
                (i >= 0) and (i < n)
            yields i32
                ret i
            end

            func Caller
                m : i32
                n : i32
            yields i32
                if (m >= 0) and (m < n) then
                    ret SafeIndex(i = m, n = n)
                else
                    ret SafeIndex(i = m, n = n)
                end
            end
            """;

        var result = FrontendPipeline.Compile(source);
        Assert.False(result.HasErrors, string.Join('\n', result.Diagnostics));
        Assert.NotNull(result.TypeChecked);
        Assert.Equal(2, result.TypeChecked.NeedsChecks.Count);
        Assert.Equal(NeedsCheckStatus.StaticallyDischarged, result.TypeChecked.NeedsChecks[0].Status);
        Assert.Equal(NeedsCheckStatus.RuntimeCheckRequired, result.TypeChecked.NeedsChecks[1].Status);
    }

    [Fact]
    public void TypeChecker_ExplicitRetAndCheckedIntegerOpsAndV1AbortiveEffects()
    {
        const string missingRet = """
            func ForgotRet x : i32 yields i32
                let y = x + 1
                y
            end
            """;
        var r1 = FrontendPipeline.Compile(missingRet);
        Assert.Contains(r1.Diagnostics, static d => d.Code == "VRD3001");
        Assert.NotEmpty(r1.TypeChecked!.CheckedArithmeticOps);

        const string badEffectOp = """
            effect Resumable
            has
                op Ask yields i32
            end
            """;
        var r2 = FrontendPipeline.Compile(badEffectOp);
        Assert.Contains(r2.Diagnostics, static d => d.Code == "VRD3020");

        const string unhandledEffect = """
            func Boom yields i32
                throw "oops"
            end
            """;
        var r3 = FrontendPipeline.Compile(unhandledEffect);
        Assert.Contains(r3.Diagnostics, static d => d.Code == "VRD3021");

        const string handledEffect = """
            func CanThrow n : i32 yields i32
            does Error[string]
                if n < 0 then
                    throw "neg"
                end
                ret n * 2
            end

            func Safe n : i32 yields i32
                let v = CanThrow(n) \ on Error.Throw(err)
                    \ ret 0
                ret v
            end
            """;
        var r4 = FrontendPipeline.Compile(handledEffect);
        Assert.False(r4.HasErrors, string.Join('\n', r4.Diagnostics));
    }

    [Fact]
    public void TypeChecker_MatchExhaustiveness_RejectsNonExhaustiveMatch()
    {
        const string source = """
            func Unwrap x : (i32 | None) yields i32
                match x
                    case i : i32 then
                        ret i
                end
            end
            """;

        var result = FrontendPipeline.Compile(source);
        Assert.Contains(result.Diagnostics, static d => d.Code == "VRD3010");
    }
}
