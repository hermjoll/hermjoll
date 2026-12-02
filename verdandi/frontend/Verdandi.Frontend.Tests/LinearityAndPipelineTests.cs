using Verdandi.Frontend.Linearity;
using Verdandi.Frontend.TypeCheck;
using Xunit;

namespace Verdandi.Frontend.Tests;

public sealed class LinearityAndPipelineTests
{
    [Fact]
    public void Linearity_OrthogonalLetVarAndDataMutability_EnforcesAllFourModes()
    {
        const string source = """
            struct Point
            has
                let id : i32
                x : i32
            end

            func BadMutations yields None
                let a = Point with id = 1, x = 2 end
                a = Point with id = 2, x = 3 end
                var b = Point with id = 1, x = 2 end
                b.x = 5
                let c = mut Point with id = 1, x = 2 end
                c.id = 9
                c.x = 10
            end
            """;

        var result = FrontendPipeline.Compile(source);
        Assert.True(result.HasErrors);
        Assert.Contains(result.Diagnostics, static d => d.Code == "VRD4001"); // reassign let
        Assert.Contains(result.Diagnostics, static d => d.Code == "VRD4002"); // mutate non-mut data in var
        Assert.Contains(result.Diagnostics, static d => d.Code == "VRD4003"); // mutate let field on mut owner
    }

    [Fact]
    public void Linearity_MethodReceiverModes_EnforcesMutAndReadOnlyAndConsumeRules()
    {
        const string source = """
            interface IResettable
            has
                mut func Reset yields None end
            end

            struct Counter
            has
                n : i32 = 0

                func BadReadOnly yields None
                    n = n + 1
                end

                mut func NonMutatingConcrete yields i32
                    ret n
                end

                mut func EmptyAllowed yields None
                end

                consume func Destroy yields i32
                    ret n
                end
            implements IResettable
                mut func Reset yields None
                    let noop = 0
                end
            end

            func Caller yields i32
                let imm = Counter with n = 1 end
                imm.NonMutatingConcrete()
                borrow imm as r do
                    r.Destroy()
                end
                ret imm.Destroy()
            end
            """;

        var result = FrontendPipeline.Compile(source);
        Assert.True(result.HasErrors);
        Assert.Contains(result.Diagnostics, static d => d.Code == "VRD4004"); // mutating in read-only func
        Assert.Contains(result.Diagnostics, static d => d.Code == "VRD4006"); // non-mutating concrete mut func
        Assert.Contains(result.Diagnostics, static d => d.Code == "VRD4005"); // mut func on immutable receiver
        Assert.Contains(result.Diagnostics, static d => d.Code == "VRD4007"); // consume func on borrowed receiver
        // Note: implements IResettable's `mut func Reset` and `EmptyAllowed` must NOT trigger VRD4006!
        Assert.Single(result.Diagnostics, static d => d.Code == "VRD4006");
    }

    [Fact]
    public void Linearity_LexicalBorrowNonEscapeAndDisjointFieldSplitting()
    {
        const string validDisjoint = """
            struct Pair
            has
                left : i32
                right : i32
            end

            func SwapFields yields i32
                let p = mut Pair with left = 1, right = 2 end
                borrow! p.left as l do
                    borrow! p.right as r do
                        let sum = 3
                    end
                end
                ret p.left + p.right
            end
            """;
        var ok = FrontendPipeline.Compile(validDisjoint);
        Assert.False(ok.HasErrors, string.Join('\n', ok.Diagnostics));

        const string invalidOverlapAndEscape = """
            struct Pair
            has
                left : i32
                right : i32
            end

            func BadBorrows yields borrow Pair
                let p = mut Pair with left = 1, right = 2 end
                borrow! p as whole do
                    borrow p.left as sub do
                        let x = 1
                    end
                end
                ret borrow p
            end
            """;
        var bad = FrontendPipeline.Compile(invalidOverlapAndEscape);
        Assert.Contains(bad.Diagnostics, static d => d.Code == "VRD4009"); // overlapping borrow
        Assert.Contains(bad.Diagnostics, static d => d.Code == "VRD4008"); // borrow escape via ret
    }

    [Fact]
    public void Linearity_ExactOnceLinearConsumptionAndBranchConsistency()
    {
        const string doubleUse = """
            linear struct Token
            has
                id : i32
                consume func Use yields i32
                    ret id
                end
            end

            func BadDoubleUse yields i32
                let t = Token with id = 1 end
                let a = t.Use()
                let b = t.Use()
                ret a + b
            end
            """;
        var r1 = FrontendPipeline.Compile(doubleUse);
        Assert.Contains(r1.Diagnostics, static d => d.Code == "VRD4010");

        const string unconsumed = """
            linear struct Token
            has
                id : i32
            end

            func BadLeak yields i32
                let t = Token with id = 1 end
                ret 0
            end
            """;
        var r2 = FrontendPipeline.Compile(unconsumed);
        Assert.Contains(r2.Diagnostics, static d => d.Code == "VRD4011");

        const string inconsistentBranch = """
            linear struct Token
            has
                id : i32
                consume func Drop yields None
                    ret
                end
            end

            func BadBranch flag : bool yields None
                let t = Token with id = 1 end
                if flag then
                    t.Drop()
                end
            end
            """;
        var r3 = FrontendPipeline.Compile(inconsistentBranch);
        Assert.Contains(r3.Diagnostics, static d => d.Code == "VRD4012");
    }

    [Fact]
    public void Linearity_DeferAndErrdeferAbortPathCleanupVerification()
    {
        const string safeWithDefer = """
            linear struct FileHandle
            has
                fd : i32
                consume func Close yields None
                    ret
                end
            end

            func MayFail flag : bool yields i32
            does Error[string]
                if flag then
                    throw "io"
                end
                ret 1
            end

            func GoodCleanup flag : bool yields i32
            does Error[string]
                let f = FileHandle with fd = 3 end
                defer f.Close() end
                ret MayFail(flag)
            end
            """;
        var ok = FrontendPipeline.Compile(safeWithDefer);
        Assert.False(ok.HasErrors, string.Join('\n', ok.Diagnostics));

        const string missingAbortCleanup = """
            linear struct FileHandle
            has
                fd : i32
                consume func Close yields None
                    ret
                end
            end

            func MayFail flag : bool yields i32
            does Error[string]
                if flag then
                    throw "io"
                end
                ret 1
            end

            func BadAbortLeak flag : bool yields i32
            does Error[string]
                let f = FileHandle with fd = 3 end
                let res = MayFail(flag)
                f.Close()
                ret res
            end
            """;
        var bad = FrontendPipeline.Compile(missingAbortCleanup);
        Assert.Contains(bad.Diagnostics, static d => d.Code == "VRD4013");
    }

    [Fact]
    public void Linearity_EmitsExplicitDupAndEraLoweringMetadataForFreeVariables()
    {
        const string source = """
            func DupAndEra a : i32 b : i32 yields i32
                let unused = 99
                ret a + a + a
            end
            """;

        var result = FrontendPipeline.Compile(source);
        Assert.False(result.HasErrors, string.Join('\n', result.Diagnostics));
        Assert.NotNull(result.Linearity);

        var ops = result.Linearity.LoweringPlan.Operations;
        Assert.Contains(ops, static o => o.Kind == LoweringOpKind.Dup && o.VariableName == "a" && o.CopyCount == 2);
        Assert.Contains(ops, static o => o.Kind == LoweringOpKind.Era && o.VariableName == "b" && o.CopyCount == 0);
        Assert.Contains(ops, static o => o.Kind == LoweringOpKind.Era && o.VariableName == "unused" && o.CopyCount == 0);
    }

    [Fact]
    public void Linearity_UniversePropagation_LaterAndStructWithLinearFieldAreLinear()
    {
        const string source = """
            linear struct Cap
            has
                id : i32
            end

            struct Wrapper
            has
                cap : Cap
            end

            func LeakWrapper w : Wrapper yields i32
                ret 0
            end

            func LeakPromise p : Later[i32] yields i32
                ret 0
            end
            """;

        var result = FrontendPipeline.Compile(source);
        Assert.True(result.HasErrors);
        Assert.Equal(2, result.Diagnostics.Count(static d => d.Code == "VRD4011"));
    }
}
