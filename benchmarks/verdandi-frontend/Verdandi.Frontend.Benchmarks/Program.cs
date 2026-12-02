using System.Globalization;
using System.Text;
using Hermjoll.Benchmarks.Harness;
using Verdandi.Frontend;
using Verdandi.Frontend.Lexer;
using Verdandi.Frontend.Parser;
using Verdandi.Frontend.TypeCheck;

namespace Verdandi.Frontend.Benchmarks;

internal static class Program
{
    public static int Main()
    {
        IScalingBenchmark[] benchmarks =
        [
            new LexerScalingBenchmark(),
            new ParserScalingBenchmark(),
            new TypeAlgebraDnfScalingBenchmark(),
            new FullFrontendPipelineScalingBenchmark(),
        ];

        var results = ScalingBenchmarkRunner.RunAll(benchmarks);
        Console.WriteLine(ScalingBenchmarkRunner.FormatMarkdownTable(results));

        if (!results.All(static r => r.Passed))
        {
            Console.Error.WriteLine("One or more 1x -> 8x Verdandi frontend scaling benchmarks exceeded their ceiling.");
            return 1;
        }

        return 0;
    }

    internal static string GenerateVerdandiProgram(int moduleCount)
    {
        var sb = new StringBuilder(moduleCount * 640);
        sb.AppendLine("interface IWorker");
        sb.AppendLine("has");
        sb.AppendLine("    func Compute x : i32 yields i32 end");
        sb.AppendLine("end");
        sb.AppendLine();

        for (var i = 0; i < moduleCount; i++)
        {
            sb.AppendFormat(
                CultureInfo.InvariantCulture,
                """
                /* module {0} /* nested comment */ */
                typealias Alias{0} = (i32 | None)

                struct Data{0}
                needs
                    val >= 0
                has
                    val : i32 = {1}
                    tag : string = "mod_{0}"
                implements IWorker
                    func Compute x : i32 yields i32
                        ret (val + x) + {1}
                    end
                end

                linear struct Handle{0}
                has
                    id : i32
                    consume func Close yields None
                        ret
                    end
                end

                func Process{0}
                    n : i32
                needs
                    n >= 0
                yields i32
                does Error[string]
                    let h = Handle{0} with id = n end
                    defer h.Close() end
                    let d = Data{0} with val = n end
                    var acc = 0
                    for k in 0..4 do
                        acc = acc + k
                    end
                    let res = d.Compute(x = acc) \ on Error.Throw(err)
                        \ ret 0
                    ret res + n
                end

                """,
                i,
                (i % 17) + 1);
        }

        return sb.ToString();
    }

    private sealed class LexerScalingBenchmark : IScalingBenchmark
    {
        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "verdandi-lexer",
            BaseSize: 128,
            WarmupIterations: 6,
            MeasuredIterations: 11);

        public object Prepare(int size) => GenerateVerdandiProgram(size);

        public long Run(int size, object? state)
        {
            var source = (string)state!;
            var result = VerdandiLexer.Lex(source);
            return result.Tokens.Count + (result.Diagnostics.Count * 31L);
        }
    }

    private sealed class ParserScalingBenchmark : IScalingBenchmark
    {
        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "verdandi-parser-and-hash",
            BaseSize: 32,
            WarmupIterations: 6,
            MeasuredIterations: 11);

        public object Prepare(int size)
        {
            var source = GenerateVerdandiProgram(size);
            return VerdandiLexer.Lex(source).Tokens;
        }

        public long Run(int size, object? state)
        {
            var tokens = (IReadOnlyList<Token>)state!;
            var parsed = VerdandiParser.ParseTokens(tokens);
            var hash = AstCanonicalHasher.HashCompilationUnit(parsed.Unit);
            return parsed.Unit.Declarations.Count + hash.Length;
        }
    }

    private sealed class TypeAlgebraDnfScalingBenchmark : IScalingBenchmark
    {
        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "verdandi-type-dnf-algebra",
            BaseSize: 64,
            WarmupIterations: 6,
            MeasuredIterations: 11);

        public object Prepare(int size)
        {
            var types = new VerdandiType[size];
            for (var i = 0; i < size; i++)
            {
                var sA = new NominalType($"m.S{i}", NominalKind.Struct, isDeclaredLinear: false);
                var sB = new NominalType($"m.T{i}", NominalKind.Struct, isDeclaredLinear: false);
                var iX = new NominalType("m.IX", NominalKind.Interface, isDeclaredLinear: false);
                types[i] = new IntersectionType([
                    new UnionType([sA, sB, PrimitiveType.I32]),
                    new UnionType([iX, PrimitiveType.I32, NoneType.Instance]),
                ]);
            }

            return (new TypeAlgebra(), types);
        }

        public long Run(int size, object? state)
        {
            var (algebra, types) = ((TypeAlgebra, VerdandiType[]))state!;
            long checksum = 0;
            for (var i = 0; i < size; i++)
            {
                var canon = algebra.Canonicalize(types[i]);
                var tup = algebra.MakeTuple([canon, new UnionType([PrimitiveType.I32, NoneType.Instance])]);
                checksum += canon.CanonicalKey.Length + (algebra.IsSubtype(canon, AnyType.Instance) ? 1 : 0) + tup.CanonicalKey.Length;
            }

            return checksum;
        }
    }

    private sealed class FullFrontendPipelineScalingBenchmark : IScalingBenchmark
    {
        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "verdandi-full-pipeline",
            BaseSize: 16,
            WarmupIterations: 4,
            MeasuredIterations: 9);

        public object Prepare(int size) => GenerateVerdandiProgram(size);

        public long Run(int size, object? state)
        {
            var source = (string)state!;
            var res = FrontendPipeline.Compile(source);
            return res.Ast.Declarations.Count
                + res.DeclarationHashes.Count
                + (res.TypeChecked?.CheckedArithmeticOps.Count ?? 0)
                + (res.Linearity?.LoweringPlan.Operations.Count ?? 0)
                + res.Diagnostics.Count;
        }
    }
}
