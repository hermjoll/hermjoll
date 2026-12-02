using System.Globalization;
using System.Text;
using Hermjoll.Benchmarks.Harness;
using Laeradr.Isa.Codec;
using Laeradr.Isa.Validator;
using Laeradr.Simulator;
using Verdandi.Compiler;

namespace Hermjoll.EndToEnd.Benchmarks;

internal static class Program
{
    public static int Main()
    {
        IScalingBenchmark[] benchmarks =
        [
            new EndToEndCompileAndSimBenchmark(name: "end-to-end-sim-1x1", meshWidth: 1, meshHeight: 1, baseSize: 16),
            new EndToEndCompileAndSimBenchmark(name: "end-to-end-sim-4x4", meshWidth: 4, meshHeight: 4, baseSize: 16),
        ];

        var results = ScalingBenchmarkRunner.RunAll(benchmarks);
        Console.WriteLine(ScalingBenchmarkRunner.FormatMarkdownTable(results));

        if (!results.All(static r => r.Passed))
        {
            Console.Error.WriteLine("One or more 1x -> 8x end-to-end Verdandi->Laeradr scaling benchmarks exceeded their ceiling.");
            return 1;
        }

        return 0;
    }

    private static string GenerateVerdandiProgram(int size)
    {
        // Generates `size` linear-complexity helper functions + a Main that invokes each helper
        // and accumulates results in a `for` loop of `size` iterations, exercising the full
        // Frontend -> Linearize -> RegionPartition -> Codegen (.lbc) -> IsaValidator -> LbcDecode -> ChipSimulator pipeline.
        var sb = new StringBuilder(size * 96);

        for (var i = 0; i < size; i++)
        {
            var c = (i % 7) + 1;
            sb.AppendFormat(
                CultureInfo.InvariantCulture,
                """
                func Step{0}
                    x : i32
                yields i32
                    ret (x + {1}) * 1
                end

                """,
                i,
                c);
        }

        sb.AppendLine("func Main yields i32");
        sb.AppendLine("    var acc : i32 = 0");
        for (var i = 0; i < size; i++)
        {
            sb.AppendFormat(CultureInfo.InvariantCulture, "    acc = Step{0}(x = acc)\n", i);
        }

        sb.AppendFormat(CultureInfo.InvariantCulture, "    for i in 0..{0} do\n", size);
        sb.AppendLine("        acc = acc + i");
        sb.AppendLine("    end");
        sb.AppendLine("    ret acc");
        sb.AppendLine("end");
        return sb.ToString();
    }

    private sealed class EndToEndCompileAndSimBenchmark : IScalingBenchmark
    {
        private readonly int _meshWidth;
        private readonly int _meshHeight;

        public EndToEndCompileAndSimBenchmark(string name, int meshWidth, int meshHeight, int baseSize)
        {
            _meshWidth = meshWidth;
            _meshHeight = meshHeight;
            Spec = new ScalingBenchmarkSpec(
                Name: name,
                BaseSize: baseSize,
                WarmupIterations: 10,
                MeasuredIterations: 19);
        }

        public ScalingBenchmarkSpec Spec { get; }

        public object Prepare(int size) => GenerateVerdandiProgram(size);

        public long Run(int size, object? state)
        {
            var source = (string)state!;

            // 1. Compile Verdandi source -> .lbc bytes.
            var compile = VerdandiCompiler.Compile(source, new CompilerOptions(EmitDisassembly: false, ValidateOutput: false));
            if (compile.HasErrors || compile.Container is null || compile.LbcBytes.IsEmpty)
            {
                throw new InvalidOperationException("End-to-end benchmark compilation failed.");
            }

            // 2. Decode .lbc and validate with IsaValidator.
            var decoded = LbcCodec.Decode(compile.LbcBytes.Span);
            if (!decoded.IsSuccess || decoded.Value is null)
            {
                throw new InvalidOperationException("End-to-end benchmark .lbc decode failed.");
            }

            var container = decoded.Value;
            var validation = IsaValidator.Validate(container);
            if (!validation.IsSuccess)
            {
                throw new InvalidOperationException("End-to-end benchmark IsaValidator failed.");
            }

            // 3. Execute on Laeradr.Simulator (1x1 or 4x4 grid).
            var simConfig = new SimulatorConfig(
                MeshWidth: _meshWidth,
                MeshHeight: _meshHeight,
                SlotsPerTile: (size * 32) + 256,
                ActiveQueueCapacity: 2048,
                MaxSteps: 500_000,
                EnableSpilling: false,
                ValidateContainer: false);

            var sim = new ChipSimulator(container, simConfig);
            sim.LoadEntry(tileId: 0, regionId: 0);
            var simResult = sim.Run(500_000);
            if (!simResult.ReachedNormalForm)
            {
                throw new InvalidOperationException("End-to-end benchmark simulator did not reach normal form.");
            }

            var returnValue = sim.ReadRootValue(1, tileId: 0);
            return (long)simResult.TotalInteractions + returnValue.AsI32();
        }
    }
}
