using System.Globalization;
using System.Text;
using Hermjoll.Benchmarks.Harness;
using Laeradr.Isa.Validator;
using Verdandi.Compiler;
using Verdandi.Compiler.Codegen;
using Verdandi.Compiler.Linearize;
using Verdandi.Compiler.Regions;
using Verdandi.Frontend;

namespace Verdandi.Compiler.Benchmarks;

internal static class Program
{
    public static int Main()
    {
        IScalingBenchmark[] benchmarks =
        [
            new LinearizeScalingBenchmark(),
            new RegionPartitionScalingBenchmark(),
            new CodegenScalingBenchmark(),
            new EndToEndCompileScalingBenchmark(),
        ];

        var results = ScalingBenchmarkRunner.RunAll(benchmarks);
        Console.WriteLine(ScalingBenchmarkRunner.FormatMarkdownTable(results));

        if (!results.All(static r => r.Passed))
        {
            Console.Error.WriteLine("One or more 1x -> 8x Verdandi compiler scaling benchmarks exceeded their ceiling.");
            return 1;
        }

        return 0;
    }

    internal static string GenerateVerdandiProgram(int functionCount)
    {
        var sb = new StringBuilder(functionCount * 220);

        for (var i = 0; i < functionCount; i++)
        {
            sb.Append(CultureInfo.InvariantCulture, $"func Calc_{i}\n");
            sb.Append("    x : i32\n");
            sb.Append("    y : i32\n");
            sb.Append("yields i32\n");
            sb.Append(CultureInfo.InvariantCulture, $"    let a = (x + y) + {i + 1}\n");
            sb.Append("    var acc : i32 = a\n");
            sb.Append("    if x > y then\n");
            sb.Append("        acc = acc + (a * 2)\n");
            sb.Append("    else\n");
            sb.Append("        acc = acc + y\n");
            sb.Append("    end\n");
            if (i > 0)
            {
                sb.Append(CultureInfo.InvariantCulture, $"    let prev = Calc_{i - 1}(x = x, y = y)\n");
                sb.Append("    ret acc + prev\n");
            }
            else
            {
                sb.Append("    ret acc\n");
            }

            sb.Append("end\n\n");
        }

        sb.Append("func Main yields i32\n");
        sb.Append(CultureInfo.InvariantCulture, $"    ret Calc_{functionCount - 1}(x = 7, y = 3)\n");
        sb.Append("end\n");
        return sb.ToString();
    }

    private sealed class LinearizeScalingBenchmark : IScalingBenchmark
    {
        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "verdandi-compiler-linearize",
            BaseSize: 16,
            WarmupIterations: 6,
            MeasuredIterations: 11);

        public object Prepare(int size)
        {
            var src = GenerateVerdandiProgram(size);
            var fe = FrontendPipeline.Compile(src, options: new FrontendOptions(ComputeHashes: false));
            if (fe.HasErrors)
            {
                throw new InvalidOperationException("Benchmark program failed frontend checks.");
            }

            return fe;
        }

        public long Run(int size, object? state)
        {
            var fe = (CompilationResult)state!;
            var graph = VerdandiLinearizer.Linearize(fe);
            return graph.Templates.Length;
        }
    }

    private sealed class RegionPartitionScalingBenchmark : IScalingBenchmark
    {
        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "verdandi-compiler-regions",
            BaseSize: 32,
            WarmupIterations: 5,
            MeasuredIterations: 11);

        public object Prepare(int size)
        {
            var src = GenerateVerdandiProgram(size);
            var fe = FrontendPipeline.Compile(src, options: new FrontendOptions(ComputeHashes: false));
            return VerdandiLinearizer.Linearize(fe);
        }

        public long Run(int size, object? state)
        {
            var graph = (LinearNetGraph)state!;
            var tree = RegionPartitioner.Partition(graph);
            return tree.TotalRegions;
        }
    }

    private sealed class CodegenScalingBenchmark : IScalingBenchmark
    {
        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "verdandi-compiler-codegen",
            BaseSize: 64,
            WarmupIterations: 6,
            MeasuredIterations: 11);

        public object Prepare(int size)
        {
            var src = GenerateVerdandiProgram(size);
            var fe = FrontendPipeline.Compile(src, options: new FrontendOptions(ComputeHashes: false));
            var graph = VerdandiLinearizer.Linearize(fe);
            var regions = RegionPartitioner.Partition(graph);
            return (graph, regions);
        }

        public long Run(int size, object? state)
        {
            var (graph, regions) = ((LinearNetGraph, RegionTree))state!;
            var output = IsaCodeGenerator.Emit(graph, regions, CompilerOptions.Default);
            return output.LbcBytes.Length;
        }
    }

    private sealed class EndToEndCompileScalingBenchmark : IScalingBenchmark
    {
        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "verdandi-compiler-e2e",
            BaseSize: 8,
            WarmupIterations: 6,
            MeasuredIterations: 11);

        public object Prepare(int size) => GenerateVerdandiProgram(size);

        public long Run(int size, object? state)
        {
            var src = (string)state!;
            var res = VerdandiCompiler.Compile(src, new CompilerOptions(ValidateOutput: false));
            if (res.HasErrors || res.Container is null || !IsaValidator.Validate(res.Container).IsSuccess)
            {
                throw new InvalidOperationException("End-to-end compile benchmark produced invalid output.");
            }

            return res.LbcBytes.Length;
        }
    }
}
