using System.Globalization;
using System.Text;
using Hermjoll.Benchmarks.Harness;
using Verdandi.Frontend;
using Verdandi.Frontend.TypeCheck;
using Verdandi.Interpreter;
using Verdandi.Interpreter.Eval;
using Verdandi.Interpreter.Ir;

namespace Verdandi.Interpreter.Benchmarks;

internal static class Program
{
    public static int Main()
    {
        IScalingBenchmark[] benchmarks =
        [
            new IrLoweringScalingBenchmark(),
            new LoopArithmeticEvalScalingBenchmark(),
            new ArrayStructReductionScalingBenchmark(),
            new EffectsAndHandlersScalingBenchmark(),
        ];

        var results = ScalingBenchmarkRunner.RunAll(benchmarks);
        Console.WriteLine(ScalingBenchmarkRunner.FormatMarkdownTable(results));

        if (!results.All(static r => r.Passed))
        {
            Console.Error.WriteLine("One or more 1x -> 8x Verdandi interpreter scaling benchmarks exceeded their ceiling.");
            return 1;
        }

        return 0;
    }

    private static string GenerateModulesForLowering(int moduleCount)
    {
        var sb = new StringBuilder(moduleCount * 360);
        for (var i = 0; i < moduleCount; i++)
        {
            sb.AppendFormat(
                CultureInfo.InvariantCulture,
                """
                struct Node{0}
                needs
                    v >= 0
                has
                    v : i32 = {1}
                    func Value yields i32
                        ret v + {1}
                    end
                end

                func Step{0}
                    x : i32
                needs
                    x >= 0
                yields i32
                    let n = Node{0} with v = x end
                    var acc = n.Value()
                    for k in 0..4 do
                        acc = acc + k
                    end
                    ret acc
                end

                """,
                i,
                (i % 13) + 1);
        }

        return sb.ToString();
    }

    private sealed class IrLoweringScalingBenchmark : IScalingBenchmark
    {
        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "verdandi-ir-lowering",
            BaseSize: 64,
            WarmupIterations: 6,
            MeasuredIterations: 11);

        public object Prepare(int size)
        {
            var source = GenerateModulesForLowering(size);
            return FrontendPipeline.Compile(source, options: new FrontendOptions(ComputeHashes: false));
        }

        public long Run(int size, object? state)
        {
            var compiled = (CompilationResult)state!;
            var ir = IrLowerer.Lower(compiled);
            return ir.StructsByQualifiedName.Count + ir.Namespaces[ir.EntryNamespace].Functions.Count + ir.LoweringOps.Count;
        }
    }

    private sealed class LoopArithmeticEvalScalingBenchmark : IScalingBenchmark
    {
        private const string Source = """
            func SumLoop
                n : i32
            yields i32
                var acc = 0
                var i = 0
                while i < n do
                    let delta = ((i % 97) * 3) + 1
                    acc = acc + delta
                    i = i + 1
                end
                ret acc
            end
            """;

        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "verdandi-eval-loop-arith",
            BaseSize: 512,
            WarmupIterations: 6,
            MeasuredIterations: 11);

        public object Prepare(int size)
        {
            var program = VerdandiInterpreter.CompileAndLower(Source);
            var args = new Dictionary<string, VerdandiValue>(StringComparer.Ordinal)
            {
                ["n"] = new IntValue(size, PrimitiveType.I32),
            };
            var opts = new InterpreterOptions(MaxSteps: size * 32 + 1024);
            return (program, args, opts);
        }

        public long Run(int size, object? state)
        {
            var (program, args, opts) = ((IrProgram, Dictionary<string, VerdandiValue>, InterpreterOptions))state!;
            var res = VerdandiEvaluator.Evaluate(program, "SumLoop", args, opts);
            return ((IntValue)res.Value!).Value;
        }
    }

    private sealed class ArrayStructReductionScalingBenchmark : IScalingBenchmark
    {
        private const string Source = """
            struct Item
            has
                weight : i32
                bonus : i32 = 2

                func Score yields i32
                    ret (weight * 2) + bonus
                end
            end

            func ReduceItems
                n : i32
            yields i32
                let arr = Array(length = n, fill = 0)
                for i in 0..n do
                    let it = Item with weight = (i % 17) + 1 end
                    arr.set(index = i, value = it.Score())
                end
                var total = 0
                for v in arr do
                    total = total + v
                end
                ret total
            end
            """;

        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "verdandi-eval-array-struct",
            BaseSize: 128,
            WarmupIterations: 5,
            MeasuredIterations: 11);

        public object Prepare(int size)
        {
            var program = VerdandiInterpreter.CompileAndLower(Source);
            var args = new Dictionary<string, VerdandiValue>(StringComparer.Ordinal)
            {
                ["n"] = new IntValue(size, PrimitiveType.I32),
            };
            var opts = new InterpreterOptions(MaxSteps: size * 64 + 2048);
            return (program, args, opts);
        }

        public long Run(int size, object? state)
        {
            var (program, args, opts) = ((IrProgram, Dictionary<string, VerdandiValue>, InterpreterOptions))state!;
            var res = VerdandiEvaluator.Evaluate(program, "ReduceItems", args, opts);
            return ((IntValue)res.Value!).Value;
        }
    }

    private sealed class EffectsAndHandlersScalingBenchmark : IScalingBenchmark
    {
        private const string Source = """
            struct Counter
            has
                n : i32 = 0

                mut func Inc yields None
                    n = n + 1
                end
            end

            func MaybeFail
                k : i32
                c : borrow! Counter
            yields i32
            does Error[i32]
                defer
                    c.Inc()
                end
                if (k % 2) == 0 then
                    throw k
                end
                ret k + 1
            end

            func RunEffects
                n : i32
            yields i32
                let c = mut Counter with n = 0 end
                var sum = 0
                for i in 0..n do
                    let v = handle
                        MaybeFail(k = i, c = borrow! c)
                    on Error.Throw(err) then
                        ret err + 3
                    end
                    sum = sum + v
                end
                ret sum + c.n
            end
            """;

        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "verdandi-eval-effects-handlers",
            BaseSize: 128,
            WarmupIterations: 5,
            MeasuredIterations: 11);

        public object Prepare(int size)
        {
            var program = VerdandiInterpreter.CompileAndLower(Source);
            var args = new Dictionary<string, VerdandiValue>(StringComparer.Ordinal)
            {
                ["n"] = new IntValue(size, PrimitiveType.I32),
            };
            var opts = new InterpreterOptions(MaxSteps: size * 64 + 2048);
            return (program, args, opts);
        }

        public long Run(int size, object? state)
        {
            var (program, args, opts) = ((IrProgram, Dictionary<string, VerdandiValue>, InterpreterOptions))state!;
            var res = VerdandiEvaluator.Evaluate(program, "RunEffects", args, opts);
            return ((IntValue)res.Value!).Value;
        }
    }
}
