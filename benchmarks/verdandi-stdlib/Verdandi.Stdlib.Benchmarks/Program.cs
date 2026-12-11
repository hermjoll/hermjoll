using System.Globalization;
using System.Text;
using Hermjoll.Benchmarks.Harness;
using Laeradr.Isa.Model;
using Verdandi.Compiler;
using Verdandi.Compiler.Linking;
using Verdandi.Frontend;
using Verdandi.Interpreter.Eval;
using Verdandi.Interpreter.Ir;
using Verdandi.Stdlib;

namespace Verdandi.Stdlib.Benchmarks;

internal static class Program
{
    public static int Main()
    {
        IScalingBenchmark[] benchmarks =
        [
            new MultiModuleCompileScalingBenchmark(),
            new LbcLinkerDedupScalingBenchmark(),
            new StdlibMathCodecInterpScalingBenchmark(),
        ];

        var results = ScalingBenchmarkRunner.RunAll(benchmarks);
        Console.WriteLine(ScalingBenchmarkRunner.FormatMarkdownTable(results));

        if (!results.All(static r => r.Passed))
        {
            Console.Error.WriteLine("One or more 1x -> 8x Verdandi stdlib/linker scaling benchmarks exceeded their ceiling.");
            return 1;
        }

        return 0;
    }

    private sealed class MultiModuleCompileScalingBenchmark : IScalingBenchmark
    {
        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "verdandi-multimodule-compile",
            BaseSize: 4,
            WarmupIterations: 4,
            MeasuredIterations: 9);

        public object Prepare(int size)
        {
            var modules = new List<VerdandiSourceModule>(size + 1);
            const string sharedBase = """
                interface IVal
                has
                    func Score yields u64 end
                end

                func PickMax
                    a : t
                    b : t
                where
                    t : Free
                    t <: IVal
                yields u64
                    let sa = a.Score()
                    let sb = b.Score()
                    if sa >= sb then
                        ret sa
                    else
                        ret sb
                    end
                end
                """;
            modules.Add(new VerdandiSourceModule("shared", sharedBase, "shared.vrd"));

            for (var i = 0; i < size; i++)
            {
                var sb = new StringBuilder(320);
                sb.Append("import shared\n");
                if (i > 0)
                {
                    sb.Append(CultureInfo.InvariantCulture, $"import mod_{i - 1}\n");
                }

                sb.Append(CultureInfo.InvariantCulture, $"struct Item_{i}\nhas\n    v : u64\nimplements shared.IVal\n    func Score yields u64\n        ret v.AddWrap(other = {i + 1}u64)\n    end\nend\n\n");
                sb.Append(CultureInfo.InvariantCulture, $"func Step_{i}\n    x : u64\nyields u64\n");
                sb.Append(CultureInfo.InvariantCulture, $"    let a = Item_{i} with v = x end\n");
                sb.Append(CultureInfo.InvariantCulture, $"    let b = Item_{i} with v = x.BitXor(other = 0x5Au64) end\n");
                sb.Append("    let best = shared.PickMax(a = a, b = b)\n");
                if (i > 0)
                {
                    sb.Append(CultureInfo.InvariantCulture, $"    ret best.AddWrap(other = mod_{i - 1}.Step_{i - 1}(x = x))\n");
                }
                else
                {
                    sb.Append("    ret best\n");
                }

                sb.Append("end\n");
                modules.Add(new VerdandiSourceModule($"mod_{i}", sb.ToString(), $"mod_{i}.vrd"));
            }

            return (modules, $"mod_{size - 1}");
        }

        public long Run(int size, object? state)
        {
            var (modules, entryNs) = ((List<VerdandiSourceModule>, string))state!;
            var res = VerdandiCompiler.CompileProject(
                modules,
                new CompilerOptions(ValidateOutput: false),
                entryNamespace: entryNs,
                linkSingleContainer: false);
            if (res.HasErrors)
            {
                throw new InvalidOperationException("Multi-module compile benchmark failed: " + res.Diagnostics[0].Message);
            }

            return res.Modules.Count;
        }
    }

    private sealed class LbcLinkerDedupScalingBenchmark : IScalingBenchmark
    {
        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "verdandi-lbc-linker-dedup",
            BaseSize: 32,
            WarmupIterations: 4,
            MeasuredIterations: 9);

        public object Prepare(int size)
        {
            var modules = new List<VerdandiSourceModule>(size + 1);
            for (var i = 0; i < size; i++)
            {
                var sb = new StringBuilder(260);
                if (i > 0)
                {
                    sb.Append(CultureInfo.InvariantCulture, $"import leaf_{i - 1}\n");
                }

                // Shared identical body across modules to exercise SHA-256 deduplication, plus an unreachable dead helper for DCE.
                sb.Append(CultureInfo.InvariantCulture, $"func SharedOp_{i}\n    x : u64\nyields u64\n    ret x.BitXor(other = 0xFFu64)\nend\n\n");
                sb.Append(CultureInfo.InvariantCulture, $"func Dead_{i}\n    x : u64\nyields u64\n    ret x + {i + 1}u64\nend\n\n");
                sb.Append(CultureInfo.InvariantCulture, $"func Chain_{i}\n    x : u64\nyields u64\n");
                if (i > 0)
                {
                    sb.Append(CultureInfo.InvariantCulture, $"    let prev = leaf_{i - 1}.Chain_{i - 1}(x = x)\n");
                    sb.Append(CultureInfo.InvariantCulture, $"    ret prev.AddWrap(other = SharedOp_{i}(x = x))\n");
                }
                else
                {
                    sb.Append(CultureInfo.InvariantCulture, $"    ret SharedOp_{i}(x = x)\n");
                }

                sb.Append("end\n");
                modules.Add(new VerdandiSourceModule($"leaf_{i}", sb.ToString(), $"leaf_{i}.vrd"));
            }

            var rootSrc = $"import leaf_{size - 1}\nfunc Main yields u64 ret leaf_{size - 1}.Chain_{size - 1}(x = 42u64) end\n";
            modules.Add(new VerdandiSourceModule("root", rootSrc, "root.vrd"));

            var compiled = VerdandiCompiler.CompileProject(modules, entryNamespace: "root", linkSingleContainer: false);
            if (compiled.HasErrors)
            {
                throw new InvalidOperationException("Linker benchmark preparation failed: " + compiled.Diagnostics[0].Message);
            }

            var inputs = new List<LbcModuleInput>(compiled.TopologicalOrder.Count);
            foreach (var ns in compiled.TopologicalOrder)
            {
                var cr = compiled.Modules[ns];
                inputs.Add(new LbcModuleInput(ns, cr.Container!, cr.ContainerHash));
            }

            return inputs;
        }

        public long Run(int size, object? state)
        {
            var inputs = (List<LbcModuleInput>)state!;
            var linked = LbcLinker.LinkSingleContainer(
                inputs,
                options: new LbcLinkOptions(EntryModuleName: "root", ValidateOutput: false));
            if (linked.HasErrors || linked.Container is null)
            {
                throw new InvalidOperationException("LbcLinker benchmark failed.");
            }

            return linked.LbcBytes.Length;
        }
    }

    private sealed class StdlibMathCodecInterpScalingBenchmark : IScalingBenchmark
    {
        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "verdandi-stdlib-math-codec-interp",
            BaseSize: 16,
            WarmupIterations: 4,
            MeasuredIterations: 9);

        public object Prepare(int size)
        {
            var driver = $$"""
                import std/bytes as bytes
                import std/codec as codec
                import std/collections as col
                import std/math as math

                func Main yields u64
                    var acc : u64 = 0u64
                    var buf = mut [0u8; 64]
                    let rb = col.NewRingBuf16()
                    var i : i32 = 0
                    while i < {{size}} do
                        let angle = (i.ToF64() * 0.05)
                        let s = math.Sin(angle = angle)
                        let c = math.Cos(angle = angle)
                        let jd = math.JulianDateFromUnixNs(unix_ns = (i.ToI64() * 86_400_000_000_000i64))
                        let g = math.JulianDateToGregorianUtc(jd = jd)
                        let v = (g.year.ToU64().AddWrap(other = ((s * s) + (c * c)).ToU64()))
                        let n = codec.EncodeVarintU64(buf = borrow! buf, offset = 0, value = v)
                        let (dec, _) = codec.DecodeVarintU64(buf = buf, offset = 0)
                        let hash = codec.Fnv1aHash64(buf = buf, length = n)
                        let _ = rb.Push(value = dec.BitXor(other = hash))
                        if rb.IsFull() then
                            let (_, popped) = rb.Pop()
                            acc = acc.AddWrap(other = popped)
                        end
                        i = i + 1
                    end
                    ret acc
                end
                """;

            var nsSources = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [VerdandiStdlibCatalog.BytesNamespace] = VerdandiStdlibCatalog.BytesSource,
                [VerdandiStdlibCatalog.CodecNamespace] = VerdandiStdlibCatalog.CodecSource,
                [VerdandiStdlibCatalog.CollectionsNamespace] = VerdandiStdlibCatalog.CollectionsSource,
                [VerdandiStdlibCatalog.MathNamespace] = VerdandiStdlibCatalog.MathSource,
                ["main"] = driver,
            };

            var frontend = FrontendPipeline.CompileMultiNamespace(nsSources, "main", new FrontendOptions("main", ComputeHashes: false));
            if (frontend.HasErrors)
            {
                throw new InvalidOperationException("Stdlib benchmark frontend failed: " + frontend.Diagnostics[0].Message);
            }

            return IrLowerer.Lower(frontend, new IrLoweringOptions(ElideNeedsChecks: true, EmitDupEraMarkers: false));
        }

        public long Run(int size, object? state)
        {
            var ir = (IrProgram)state!;
            var res = VerdandiEvaluator.Evaluate(ir, "Main", options: new InterpreterOptions(MaxSteps: 10_000_000, ElideNeedsChecks: true));
            if (!res.Succeeded)
            {
                throw new InvalidOperationException("Stdlib benchmark evaluation failed: " + res.RuntimeError);
            }

            return res.StepsExecuted;
        }
    }
}
