using Laeradr.Isa.Model;
using Laeradr.Isa.Validator;
using Verdandi.Compiler.Regions;
using Xunit;

namespace Verdandi.Compiler.Tests;

public sealed class RegionPartitioningTests
{
    [Fact]
    public void Placement_Hints_Are_Preserved_On_Templates_And_Disassembly()
    {
        const string source = """
            @together
            func HotKernel
                x : i32
            yields i32
                ret x * 2
            end

            @spread
            func ParallelWork
                a : i32
                b : i32
            yields i32
                ret HotKernel(x = a) + HotKernel(x = b)
            end

            @pin
            func PinnedHelper
                x : i32
            yields i32
                ret x + 1
            end

            @frozen
            func FrozenConst yields i32
                ret 42
            end

            func Main yields i32
                ret ParallelWork(a = PinnedHelper(x = 1), b = FrozenConst())
            end
            """;

        var result = VerdandiCompiler.Compile(source, new CompilerOptions(EmitDisassembly: true));
        Assert.False(result.HasErrors, string.Join(Environment.NewLine, result.Diagnostics.Select(static d => d.Message)));
        Assert.NotNull(result.Container);
        Assert.True(IsaValidator.Validate(result.Container!).IsSuccess);

        var byName = result.Container!.Templates.ToDictionary(static t => t.Name, StringComparer.Ordinal);
        Assert.Equal(PlacementHint.Together, byName["HotKernel"].Seam.PlacementHint);
        Assert.Equal(PlacementHint.Spread, byName["ParallelWork"].Seam.PlacementHint);
        Assert.Equal(PlacementHint.Pin, byName["PinnedHelper"].Seam.PlacementHint);
        Assert.Equal(PlacementHint.Frozen, byName["FrozenConst"].Seam.PlacementHint);

        Assert.Contains("hint=@together", result.Disassembly!, StringComparison.Ordinal);
        Assert.Contains("hint=@spread", result.Disassembly!, StringComparison.Ordinal);
        Assert.Contains("hint=@pin", result.Disassembly!, StringComparison.Ordinal);
        Assert.Contains("hint=@frozen", result.Disassembly!, StringComparison.Ordinal);
    }

    [Fact]
    public void Recursive_Functions_Loops_And_Actors_Are_Classified_Correctly()
    {
        const string source = """
            actor Worker
            has
                state : i32 = 0
                mut func Step
                    delta : i32
                yields None
                    state = state + delta
                    ret None
                end
            end

            func Fact
                n : i32
            yields i32
                if n <= 1 then
                    ret 1
                else
                    ret n * Fact(n = n - 1)
                end
            end

            func MutualA
                n : i32
            yields i32
                if n <= 0 then
                    ret 0
                else
                    ret MutualB(n = n - 1)
                end
            end

            func MutualB
                n : i32
            yields i32
                if n <= 0 then
                    ret 1
                else
                    ret MutualA(n = n - 1)
                end
            end

            func LoopSum
                n : i32
            yields i32
                var s : i32 = 0
                for i in 0..=n do
                    s = s + i
                end
                ret s
            end

            func Main yields i32
                ret Fact(n = 5) + (MutualA(n = 4) + LoopSum(n = 3))
            end
            """;

        var result = VerdandiCompiler.Compile(source);
        Assert.False(result.HasErrors, string.Join(Environment.NewLine, result.Diagnostics.Select(static d => d.Message)));
        Assert.NotNull(result.RegionTree);

        var allRegions = Flatten(result.RegionTree!.Root).ToList();

        var mailbox = allRegions.Single(static r => r.Name == "Worker__mailbox");
        Assert.Equal(SeamKind.Actor, mailbox.Kind);
        Assert.True(mailbox.IsHardSeam);
        Assert.False(mailbox.MergedIntoParent);

        var factRegion = allRegions.Single(static r => r.Name == "Fact");
        Assert.Equal(SeamKind.Recursive, factRegion.Kind);

        var mutA = allRegions.Single(static r => r.Name == "MutualA");
        var mutB = allRegions.Single(static r => r.Name == "MutualB");
        Assert.Equal(SeamKind.Recursive, mutA.Kind);
        Assert.Equal(SeamKind.Recursive, mutB.Kind);

        Assert.Contains(allRegions, static r => r.Kind == SeamKind.Loop);
        Assert.Contains(allRegions, static r => r.Name == "Main" && r.IsHardSeam);
    }

    [Fact]
    public void Small_Soft_Seams_Merge_When_Below_Threshold_And_Stay_Separate_When_Threshold_Is_Zero()
    {
        const string source = """
            func TinyBranch
                x : i32
            yields i32
                if x == 0 then
                    ret 1
                else
                    ret 2
                end
            end
            """;

        var mergedResult = VerdandiCompiler.Compile(
            source,
            new CompilerOptions(MinSeamWorkThreshold: 100, MinSeamSlotsThreshold: 100));
        var unmergedResult = VerdandiCompiler.Compile(
            source,
            new CompilerOptions(MinSeamWorkThreshold: 0, MinSeamSlotsThreshold: 0));

        Assert.False(mergedResult.HasErrors);
        Assert.False(unmergedResult.HasErrors);

        Assert.True(mergedResult.RegionTree!.MergedSeamCount > 0, "Small branch seams should merge when below threshold.");
        Assert.Equal(0, unmergedResult.RegionTree!.MergedSeamCount);

        // Even after merging, every emitted template must still satisfy VAL007/VAL008.
        Assert.True(IsaValidator.Validate(mergedResult.Container!).IsSuccess);
        Assert.True(IsaValidator.Validate(unmergedResult.Container!).IsSuccess);
    }

    private static IEnumerable<RegionNode> Flatten(RegionNode node)
    {
        yield return node;
        foreach (var child in node.Children)
        {
            foreach (var desc in Flatten(child))
            {
                yield return desc;
            }
        }
    }
}
