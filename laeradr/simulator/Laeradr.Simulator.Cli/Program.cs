using System.Globalization;
using Laeradr.Isa.Asm;
using Laeradr.Isa.Codec;
using Laeradr.Isa.Model;
using Laeradr.Isa.Validator;
using Laeradr.Simulator.Tile;
using Verdandi.Compiler;
using Verdandi.Interpreter;

namespace Laeradr.Simulator.Cli;

internal static class Program
{
    public static int Main(string[] args)
    {
        if (args.Length == 0 || args.Contains("--help") || args.Contains("-h"))
        {
            PrintUsage();
            return 0;
        }

        string? filePath = null;
        var gridWidth = 4;
        var gridHeight = 4;
        ulong maxSteps = 1_000_000;
        var showLasm = false;
        var showStats = false;
        var showTrace = false;
        var compareInterpreter = false;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--grid":
                    if (i + 1 >= args.Length || !TryParseGrid(args[++i], out gridWidth, out gridHeight))
                    {
                        Console.Error.WriteLine("Invalid --grid value (expected WxH, e.g., 1x1, 2x2, 4x4).");
                        return 2;
                    }

                    break;
                case "--max-steps":
                    if (i + 1 >= args.Length || !ulong.TryParse(args[++i], CultureInfo.InvariantCulture, out maxSteps) || maxSteps == 0)
                    {
                        Console.Error.WriteLine("Invalid positive integer for --max-steps.");
                        return 2;
                    }

                    break;
                case "--lasm":
                    showLasm = true;
                    break;
                case "--stats":
                    showStats = true;
                    break;
                case "--trace":
                    showTrace = true;
                    break;
                case "--compare":
                    compareInterpreter = true;
                    break;
                default:
                    filePath = args[i];
                    break;
            }
        }

        if (filePath is null || !File.Exists(filePath))
        {
            Console.Error.WriteLine(string.Format(CultureInfo.InvariantCulture, "File not found: {0}", filePath ?? "<none>"));
            return 2;
        }

        var source = File.ReadAllText(filePath);
        var isLasm = filePath.EndsWith(".lasm", StringComparison.OrdinalIgnoreCase);

        LaeradrContainer container;
        ReadOnlyMemory<byte> lbcBytes;

        if (isLasm)
        {
            var assembled = LasmAssembler.Assemble(source);
            if (!assembled.IsSuccess || assembled.Value is null)
            {
                foreach (var diag in assembled.Diagnostics)
                {
                    Console.Error.WriteLine(string.Format(CultureInfo.InvariantCulture, "[{0}] {1}", diag.Code, diag.Message));
                }

                return 1;
            }

            container = assembled.Value;
            var encoded = LbcCodec.Encode(container);
            if (!encoded.IsSuccess || encoded.Value is null)
            {
                Console.Error.WriteLine("Failed to encode .lbc binary.");
                return 1;
            }

            lbcBytes = encoded.Value;
        }
        else
        {
            var compiled = VerdandiCompiler.Compile(source, new CompilerOptions(
                EmitDisassembly: showLasm,
                ValidateOutput: true), filePath);
            if (compiled.HasErrors || compiled.Container is null || compiled.LbcBytes.IsEmpty)
            {
                foreach (var diag in compiled.Diagnostics)
                {
                    Console.Error.WriteLine(string.Format(CultureInfo.InvariantCulture, "[{0}] {1}", diag.Code, diag.Message));
                }

                return 1;
            }

            container = compiled.Container;
            lbcBytes = compiled.LbcBytes;

            if (showLasm && compiled.Disassembly is not null)
            {
                Console.WriteLine("=== Compiled Laeradr Assembly (.lasm) ===");
                Console.WriteLine(compiled.Disassembly);
            }
        }

        var validation = IsaValidator.Validate(container);
        if (!validation.IsSuccess)
        {
            foreach (var diag in validation.Diagnostics)
            {
                Console.Error.WriteLine(string.Format(CultureInfo.InvariantCulture, "[{0}] {1}", diag.Code, diag.Message));
            }

            return 1;
        }

        var decoded = LbcCodec.Decode(lbcBytes.Span);
        if (!decoded.IsSuccess || decoded.Value is null)
        {
            Console.Error.WriteLine("Failed to decode .lbc container.");
            return 1;
        }

        var decodedContainer = decoded.Value;
        var config = new SimulatorConfig(
            MeshWidth: gridWidth,
            MeshHeight: gridHeight,
            SlotsPerTile: 65536,
            ActiveQueueCapacity: 8192,
            MaxSteps: maxSteps,
            EnableFullTrace: showTrace,
            ValidateContainer: true);

        var sim = new ChipSimulator(decodedContainer, config);
        sim.LoadEntry(tileId: 0, regionId: 0);
        var result = sim.Run(maxSteps);

        var entryTemplate = decodedContainer.Templates[(int)decodedContainer.EntryTemplateIndex!.Value];
        var returnRootIndex = entryTemplate.RootPortCount >= 2 ? 1u : 0u;
        var rootValue = sim.ReadRootValue(returnRootIndex, tileId: 0);

        if (showTrace && !result.FullTrace.IsDefaultOrEmpty)
        {
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "=== Full Interaction Trace (first 20 of {0}) ===", result.FullTrace.Length));
            foreach (var entry in result.FullTrace.Take(20))
            {
                Console.WriteLine(string.Format(
                    CultureInfo.InvariantCulture,
                    "  tile={0} step={1} region={2} {3} <-> {4}",
                    entry.TileId,
                    entry.LocalStep,
                    entry.RegionId,
                    entry.KindA,
                    entry.KindB));
            }
        }

        Console.WriteLine(string.Format(
            CultureInfo.InvariantCulture,
            "Laeradr ({0}x{1}): {2}",
            gridWidth,
            gridHeight,
            FormatSimValue(rootValue)));

        if (showStats)
        {
            ulong annihilations = 0;
            ulong commutations = 0;
            ulong erasures = 0;
            ulong expansions = 0;
            var peakSlots = 0;
            var activeTiles = 0;
            foreach (var c in result.PerTileCounters)
            {
                annihilations += c.Annihilations;
                commutations += c.Commutations;
                erasures += c.Erasures;
                expansions += c.TemplateExpansions;
                if (c.PeakLiveSlots > peakSlots)
                {
                    peakSlots = c.PeakLiveSlots;
                }

                if (c.TotalInteractions > 0)
                {
                    activeTiles++;
                }
            }

            Console.WriteLine(string.Format(
                CultureInfo.InvariantCulture,
                "Stats: {0} bytes .lbc, {1} templates, {2} interactions across {3}/{4} tiles (annihilations={5}, commutations={6}, erasures={7}, ref_expansions={8}, peak_slots={9})",
                lbcBytes.Length,
                decodedContainer.Templates.Length,
                result.TotalInteractions,
                activeTiles,
                gridWidth * gridHeight,
                annihilations,
                commutations,
                erasures,
                expansions,
                peakSlots));
        }

        if (compareInterpreter && !isLasm)
        {
            var interp = VerdandiInterpreter.CompileAndRun(source, entryFunction: "Main");
            Console.WriteLine(string.Format(
                CultureInfo.InvariantCulture,
                "Verdandi Interpreter: {0}",
                interp.Succeeded ? (interp.Value?.ToCanonicalString() ?? "None") : interp.ToCanonicalOutcome()));
        }

        return result.ReachedNormalForm ? 0 : 1;
    }

    private static bool TryParseGrid(string text, out int w, out int h)
    {
        w = 0;
        h = 0;
        var parts = text.Split('x', 'X');
        return parts.Length == 2
            && int.TryParse(parts[0], CultureInfo.InvariantCulture, out w)
            && int.TryParse(parts[1], CultureInfo.InvariantCulture, out h)
            && w > 0
            && h > 0;
    }

    private static string FormatSimValue(SimValue? value) => value?.Kind switch
    {
        null or SimValueKind.Unwired or SimValueKind.Era => "None",
        SimValueKind.I8 => string.Format(CultureInfo.InvariantCulture, "{0}:i8", value.AsI8()),
        SimValueKind.I16 => string.Format(CultureInfo.InvariantCulture, "{0}:i16", value.AsI16()),
        SimValueKind.I32 => string.Format(CultureInfo.InvariantCulture, "{0}:i32", value.AsI32()),
        SimValueKind.I64 => string.Format(CultureInfo.InvariantCulture, "{0}:i64", value.AsI64()),
        SimValueKind.U8 => string.Format(CultureInfo.InvariantCulture, "{0}:u8", value.AsU8()),
        SimValueKind.U16 => string.Format(CultureInfo.InvariantCulture, "{0}:u16", value.AsU16()),
        SimValueKind.U32 => string.Format(CultureInfo.InvariantCulture, "{0}:u32", value.AsU32()),
        SimValueKind.U64 => string.Format(CultureInfo.InvariantCulture, "{0}:u64", value.AsU64()),
        SimValueKind.F32 => string.Format(CultureInfo.InvariantCulture, "{0:G}:f32", value.AsF32()),
        SimValueKind.F64 => string.Format(CultureInfo.InvariantCulture, "{0:G}:f64", value.AsF64()),
        SimValueKind.Bool => value.AsBool() ? "true" : "false",
        SimValueKind.Singleton => value.AsSingletonTag() == 0 ? "None" : string.Format(CultureInfo.InvariantCulture, "Singleton#{0}", value.AsSingletonTag()),
        SimValueKind.Err => string.Format(CultureInfo.InvariantCulture, "ERR(0x{0:X4})", value.AsErrorCode()),
        SimValueKind.Comb => string.Format(CultureInfo.InvariantCulture, "({0}, {1})", FormatSimValue(value.Left), FormatSimValue(value.Right)),
        SimValueKind.Tag => string.Format(CultureInfo.InvariantCulture, "Tag#{0}({1})", value.LabelOrCode, FormatSimValue(value.Left)),
        _ => value.Kind.ToString(),
    };

    private static void PrintUsage()
    {
        Console.WriteLine("Usage: laeradr-sim [options] <file.vrd | file.lasm>");
        Console.WriteLine("  --grid <WxH>       Laeradr tile mesh grid (default: 4x4; e.g., 1x1, 2x2, 4x4)");
        Console.WriteLine("  --stats            Print .lbc size, cycles, and interaction counters");
        Console.WriteLine("  --lasm             Print compiled .lasm interaction-net assembly");
        Console.WriteLine("  --trace            Print first 20 full-trace interaction events");
        Console.WriteLine("  --compare          Also run Verdandi.Interpreter side-by-side");
        Console.WriteLine("  --max-steps <n>    Maximum simulation steps (default: 1000000)");
    }
}
