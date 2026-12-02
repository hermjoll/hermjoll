using System.Globalization;
using Verdandi.Frontend;
using Verdandi.Interpreter.Eval;
using Verdandi.Interpreter.Ir;
using Verdandi.Interpreter.Trace;

namespace Verdandi.Interpreter.Cli;

internal static class Program
{
    public static int Main(string[] args)
    {
        return RunCli(args, Console.In, Console.Out, Console.Error);
    }

    internal static int RunCli(string[] args, TextReader input, TextWriter output, TextWriter error)
    {
        if (args.Length == 0 || args.Contains("--help") || args.Contains("-h"))
        {
            PrintUsage(output);
            return 0;
        }

        string? filePath = null;
        string? evalSource = null;
        var entryFunc = "Main";
        var elideNeeds = false;
        var enableTrace = false;
        var checkDeterminism = false;
        var replMode = false;
        var maxSteps = 100_000;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--eval":
                case "-e":
                    if (i + 1 >= args.Length)
                    {
                        error.WriteLine("Missing source argument for --eval.");
                        return 2;
                    }

                    evalSource = args[++i];
                    break;
                case "--entry":
                    if (i + 1 >= args.Length)
                    {
                        error.WriteLine("Missing function name for --entry.");
                        return 2;
                    }

                    entryFunc = args[++i];
                    break;
                case "--max-steps":
                    if (i + 1 >= args.Length || !int.TryParse(args[++i], CultureInfo.InvariantCulture, out maxSteps) || maxSteps <= 0)
                    {
                        error.WriteLine("Invalid positive integer for --max-steps.");
                        return 2;
                    }

                    break;
                case "--elide-needs":
                    elideNeeds = true;
                    break;
                case "--trace":
                    enableTrace = true;
                    break;
                case "--check-determinism":
                    checkDeterminism = true;
                    break;
                case "--repl":
                    replMode = true;
                    break;
                default:
                    filePath = args[i];
                    break;
            }
        }

        var options = new InterpreterOptions(
            MaxSteps: maxSteps,
            ElideNeedsChecks: elideNeeds,
            EnableTracing: enableTrace);

        if (replMode)
        {
            return RunRepl(input, output, error, options);
        }

        string source;
        if (evalSource is not null)
        {
            source = evalSource;
        }
        else if (filePath is not null)
        {
            if (!File.Exists(filePath))
            {
                error.WriteLine(string.Format(CultureInfo.InvariantCulture, "File not found: {0}", filePath));
                return 2;
            }

            source = File.ReadAllText(filePath);
        }
        else
        {
            error.WriteLine("Provide a .vrd file path, --eval \"<code>\", or --repl.");
            return 2;
        }

        return ExecuteSource(source, filePath, entryFunc, options, checkDeterminism, output, error);
    }

    private static int ExecuteSource(
        string source,
        string? sourcePath,
        string entryFunc,
        InterpreterOptions options,
        bool checkDeterminism,
        TextWriter output,
        TextWriter error)
    {
        var compiled = FrontendPipeline.Compile(source, sourcePath);
        if (compiled.HasErrors)
        {
            foreach (var diag in compiled.Diagnostics)
            {
                error.WriteLine(string.Format(CultureInfo.InvariantCulture, "[{0}] {1}", diag.Code, diag.Message));
            }

            return 1;
        }

        var program = IrLowerer.Lower(compiled, new IrLoweringOptions(ElideNeedsChecks: options.ElideNeedsChecks));
        if (checkDeterminism)
        {
            var report = DeterminismVerifier.Verify(program, entryFunc, options: options, runs: 3);
            output.WriteLine(string.Format(
                CultureInfo.InvariantCulture,
                "Determinism: {0} ({1} runs, {2} steps, trace={3})",
                report.IsDeterministic ? "PASS" : "FAIL",
                report.RunsExecuted,
                report.StepsExecuted,
                report.TraceHash));
            output.WriteLine(report.CanonicalOutcome);
            return report.IsDeterministic ? 0 : 1;
        }

        var result = VerdandiEvaluator.Evaluate(program, entryFunc, options: options);
        if (options.EnableTracing && result.Trace is not null)
        {
            foreach (var ev in result.Trace.Events)
            {
                output.WriteLine(string.Format(CultureInfo.InvariantCulture, "[step {0}] {1}: {2}", ev.Step, ev.Kind, ev.Detail));
            }
        }

        if (!result.Succeeded)
        {
            error.WriteLine(result.ToCanonicalOutcome());
            return 1;
        }

        output.WriteLine(result.Value?.ToCanonicalString() ?? "None");
        return 0;
    }

    private static int RunRepl(TextReader input, TextWriter output, TextWriter error, InterpreterOptions options)
    {
        output.WriteLine("Verdandi Reference Interpreter REPL (type ':quit' to exit)");
        while (true)
        {
            output.Write("vrd> ");
            var line = input.ReadLine();
            if (line is null || string.Equals(line.Trim(), ":quit", StringComparison.Ordinal))
            {
                break;
            }

            var trimmed = line.Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            var wrapped = trimmed.StartsWith("func ", StringComparison.Ordinal)
                ? trimmed
                : $"func Main yields Any\n    ret {trimmed}\nend";
            _ = ExecuteSource(wrapped, "<repl>", "Main", options, checkDeterminism: false, output, error);
        }

        return 0;
    }

    private static void PrintUsage(TextWriter output)
    {
        output.WriteLine("Usage: verdandi-interp [options] <file.vrd>");
        output.WriteLine("  -e, --eval <code>       Evaluate Verdandi source string");
        output.WriteLine("  --entry <func>          Entry function name (default: Main)");
        output.WriteLine("  --elide-needs           Elide runtime 'needs' checks (performance mode)");
        output.WriteLine("  --trace                 Print execution trace events");
        output.WriteLine("  --max-steps <n>         Maximum evaluation steps (default: 100000)");
        output.WriteLine("  --check-determinism     Verify bit-identical output across 3 runs");
        output.WriteLine("  --repl                  Start interactive expression REPL");
    }
}
