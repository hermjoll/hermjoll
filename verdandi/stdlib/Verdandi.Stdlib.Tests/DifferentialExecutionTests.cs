using System.Globalization;
using Laeradr.Isa.Model;
using Laeradr.Simulator;
using Laeradr.Simulator.Tile;
using Verdandi.Compiler;
using Verdandi.Frontend;
using Verdandi.Interpreter;
using Verdandi.Interpreter.Eval;
using Verdandi.Interpreter.Ir;
using Xunit;

namespace Verdandi.Stdlib.Tests;

/// <summary>
/// End-to-end differential execution tests comparing <see cref="VerdandiEvaluator"/> against
/// <see cref="ChipSimulator"/> on compiled &amp; linked <c>.lbc</c> containers covering:
/// multi-module linking, monomorphization, existential interface dispatch, arrays &amp; linear lenses,
/// string chunks, and native <c>Std.*</c> library execution.
/// </summary>
public sealed class DifferentialExecutionTests
{
    private static SimValue RunCompiledOnChip(LaeradrContainer container, ulong maxSteps = 2_000_000)
    {
        var sim = new ChipSimulator(container, new SimulatorConfig(MaxSteps: maxSteps, ValidateContainer: true));
        sim.LoadEntry();
        var res = sim.Run(maxSteps);
        Assert.True(res.ReachedNormalForm, $"ChipSimulator did not reach normal form (steps={res.TotalInteractions}, exhausted={res.StepBudgetExhausted}).");
        var entryTpl = container.Templates[(int)container.EntryTemplateIndex!.Value];
        var resultPort = entryTpl.RootPortCount >= 2 ? sim.ReadRootValue(1) : res.NormalForm;
        Assert.NotEqual(SimValueKind.Err, resultPort.Kind);
        return resultPort;
    }

    private static (VerdandiValue Interp, SimValue Chip) RunSingleModuleDifferential(string source)
    {
        var eval = VerdandiInterpreter.CompileAndRun(source, "Main");
        Assert.True(eval.Succeeded, eval.RuntimeError ?? eval.UnhandledEffect?.ToCanonicalString() ?? "Interpreter failed");

        var compiled = VerdandiCompiler.Compile(source);
        Assert.False(compiled.HasErrors, string.Join("; ", compiled.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));
        var chip = RunCompiledOnChip(compiled.Container!);
        return (eval.Value!, chip);
    }

    [Fact]
    public void Differential_MultiModule_Linked_Diamond_Dag_Matches_Interpreter()
    {
        const string baseSrc = """
            func AddConst
                x : u64
            yields u64
                ret x + 7u64
            end

            func DupBodyA
                x : u64
            yields u64
                ret x.AddWrap(other = 1u64)
            end
            """;

        const string leftSrc = """
            import base
            func LeftCalc
                v : u64
            yields u64
                ret base.AddConst(x = v) + base.DupBodyA(x = v)
            end
            """;

        const string rightSrc = """
            import base
            func RightCalc
                v : u64
            yields u64
                ret base.AddConst(x = v) + 5u64
            end
            """;

        const string appSrc = """
            import left
            import right
            func Main yields u64
                ret left.LeftCalc(v = 10u64) + right.RightCalc(v = 20u64)
            end
            """;

        var nsSources = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["base"] = baseSrc,
            ["left"] = leftSrc,
            ["right"] = rightSrc,
            ["app"] = appSrc,
        };
        var interp = VerdandiInterpreter.CompileMultiNamespaceAndRun(nsSources, "app", "Main");
        Assert.True(interp.Succeeded, interp.RuntimeError);

        var project = VerdandiCompiler.CompileProject(
            [
                new VerdandiSourceModule("app", appSrc, "app.vrd"),
                new VerdandiSourceModule("right", rightSrc, "right.vrd"),
                new VerdandiSourceModule("left", leftSrc, "left.vrd"),
                new VerdandiSourceModule("base", baseSrc, "base.vrd"),
            ],
            entryNamespace: "app",
            linkSingleContainer: true);
        Assert.False(project.HasErrors, string.Join("; ", project.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));

        var chip = RunCompiledOnChip(project.LinkedResult!.Container!);
        var expected = Assert.IsType<UIntValue>(interp.Value).Value;
        Assert.Equal(expected, chip.AsU64());
        // (10+7)+(10+1) + (20+7)+5 = 17+11+27+5 = 60
        Assert.Equal(60UL, chip.AsU64());
    }

    [Fact]
    public void Differential_Monomorphization_And_Existential_Interface_Dispatch_Match_Interpreter()
    {
        const string source = """
            interface IScore
            has
                func Value yields i32 end
            end

            struct Alpha
            has
                x : i32
            implements IScore
                func Value yields i32
                    ret x * 2
                end
            end

            struct Beta
            has
                y : i32
            implements IScore
                func Value yields i32
                    ret y + 10
                end
            end

            struct Box
            where
                t : Free
            has
                item : t
                func Get yields t ret item end
            end

            func PickHigher
                a : t
                b : t
            where
                t : Free
                t <: IScore
            yields i32
                let va = a.Value()
                let vb = b.Value()
                if va >= vb then
                    ret va
                else
                    ret vb
                end
            end

            func EvalExistential
                s : IScore
            yields i32
                ret s.Value()
            end

            func Main yields i32
                let a1 = Alpha with x = 3 end
                let a2 = Alpha with x = 7 end
                let b1 = Beta with y = 5 end
                let b2 = Beta with y = 12 end
                let hi_a = PickHigher(a = a1, b = a2)
                let hi_b = PickHigher(a = b1, b = b2)
                let ex_a = EvalExistential(s = Alpha with x = 4 end)
                let ex_b = EvalExistential(s = Beta with y = 9 end)
                let bx = Box[i32] with item = 11 end
                ret (((hi_a + hi_b) + (ex_a + ex_b)) + bx.Get())
            end
            """;

        var (interp, chip) = RunSingleModuleDifferential(source);
        var expected = Assert.IsType<IntValue>(interp).Value;
        Assert.Equal((int)expected, chip.AsI32());
        // 14 + 22 + 8 + 19 + 11 = 74
        Assert.Equal(74, chip.AsI32());
    }

    [Fact]
    public void Differential_Arrays_Nested_Lens_Mutation_And_String_Chunks_Match_Interpreter()
    {
        const string source = """
            struct Inner
            has
                val : i32
                buf : Array[4, u8]
            end

            struct Outer
            has
                inner : Inner
            end

            func Main yields i32
                let lit = [10u8, 20u8, 30u8, 40u8]
                var rep = mut [0u8; 8]
                rep[0] = lit[1]
                rep[7] = lit[3]

                let out_obj = mut Outer with
                    inner = mut Inner with
                        val = 5
                        buf = mut [1u8, 2u8, 3u8, 4u8]
                    end
                end
                out_obj.inner.val = out_obj.inner.val + 10
                out_obj.inner.buf[2] = 99u8

                let s = "Hello"
                let t = s.Concat(other = "!")
                let sub = t.Slice(start = 1, length = 4)
                let blen = t.ByteLen()
                let sub_len = sub.ByteLen()
                let b0 = sub.ByteAt(index = 0)

                ret (((((rep[0].ToI32() + rep[7].ToI32()) + out_obj.inner.val) + out_obj.inner.buf[2].ToI32()) + blen) + sub_len) + b0.ToI32()
            end
            """;

        var (interp, chip) = RunSingleModuleDifferential(source);
        var expected = Assert.IsType<IntValue>(interp).Value;
        Assert.Equal((int)expected, chip.AsI32());
        // 20 + 40 + 15 + 99 + 6 + 4 + 101('e') = 285
        Assert.Equal(285, chip.AsI32());
    }

    [Fact]
    public void Differential_Stdlib_Bytes_Codec_Collections_And_Math_Match_Interpreter()
    {
        const string driver = """
            import std/bytes as bytes
            import std/codec as codec
            import std/collections as col
            import std/math as math

            func Main yields u64
                var buf = mut [0u8; 64]
                bytes.WriteU32Le(buf = borrow! buf, offset = 0, value = 0x1234_5678u32)
                let r32 = bytes.ReadU32Le(buf = buf, offset = 0)
                let fnv = codec.Fnv1aHash64(buf = buf, length = 4)

                var sorted = mut [0u64; 16]
                sorted[0] = 5u64
                sorted[1] = 12u64
                sorted[2] = 27u64
                sorted[3] = 44u64
                let bs_idx = col.BinarySearchU64(arr = sorted, count = 4, target = 27u64)

                let jd = math.JulianDateFromUnixNs(unix_ns = 0i64)
                let v2 = math.Vec2 with x = 3.0, y = 4.0 end
                let vlen = v2.Length().ToU64()

                ret ((r32.ToU64().BitXor(other = fnv)).AddWrap(other = bs_idx.ToU64())).AddWrap(other = jd.jdn.ToU64().AddWrap(other = vlen))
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
        var fe = FrontendPipeline.CompileMultiNamespace(nsSources, "main", new FrontendOptions("main", ComputeHashes: false));
        Assert.False(fe.HasErrors, string.Join("; ", fe.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));
        var interp = VerdandiEvaluator.Evaluate(IrLowerer.Lower(fe), "Main");
        Assert.True(interp.Succeeded, interp.RuntimeError);

        var compiled = VerdandiStdlibCatalog.CompileWithStdlib(driver);
        Assert.False(compiled.HasErrors, string.Join("; ", compiled.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));

        var chip = RunCompiledOnChip(compiled.LinkedResult!.Container!, maxSteps: 5_000_000);
        var expected = Assert.IsType<UIntValue>(interp.Value).Value;
        Assert.Equal(expected, chip.AsU64());
    }
}
