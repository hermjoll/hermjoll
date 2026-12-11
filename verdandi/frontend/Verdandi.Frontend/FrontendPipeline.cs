using Verdandi.Frontend.Lexer;
using Verdandi.Frontend.Linearity;
using Verdandi.Frontend.Parser;
using Verdandi.Frontend.Resolver;
using Verdandi.Frontend.TypeCheck;

namespace Verdandi.Frontend;

public sealed record FrontendOptions(
    string DefaultNamespace = "main",
    bool ComputeHashes = true,
    bool AllowExternLasm = false);

public sealed record CompilationResult(
    CompilationUnit Ast,
    IReadOnlyList<Diagnostic> Diagnostics,
    IReadOnlyDictionary<string, string> DeclarationHashes,
    string UnitHash,
    ResolveResult? Resolved,
    TypeCheckResult? TypeChecked,
    LinearityResult? Linearity,
    IReadOnlyList<CompilationUnit>? AllUnits = null)
{
    public bool HasErrors => Diagnostics.Any(static d => d.Severity == DiagnosticSeverity.Error);
}

/// <summary>
/// Public facade executing the full Verdandi frontend pipeline:
/// Lex -> Parse -> Resolve -> TypeCheck -> LinearityCheck + canonical AST hashing.
/// </summary>
public static class FrontendPipeline
{
    public static CompilationResult Compile(
        string source,
        string? sourcePath = null,
        FrontendOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        var opts = options ?? new FrontendOptions();
        return CompileUnits(
            new Dictionary<string, (string Source, string? Path)>(StringComparer.Ordinal)
            {
                [opts.DefaultNamespace] = (source, sourcePath),
            },
            opts.DefaultNamespace,
            opts);
    }

    public static CompilationResult CompileMultiNamespace(
        IReadOnlyDictionary<string, string> namespaceSources,
        string entryNamespace,
        FrontendOptions? options = null,
        IReadOnlySet<string>? externLasmAllowedNamespaces = null)
    {
        ArgumentNullException.ThrowIfNull(namespaceSources);
        ArgumentNullException.ThrowIfNull(entryNamespace);

        var opts = options ?? new FrontendOptions(entryNamespace);
        var map = new Dictionary<string, (string Source, string? Path)>(namespaceSources.Count, StringComparer.Ordinal);
        foreach (var kv in namespaceSources)
        {
            map[kv.Key] = (kv.Value, $"{kv.Key}.vrd");
        }

        return CompileUnits(map, entryNamespace, opts, externLasmAllowedNamespaces);
    }

    private static CompilationResult CompileUnits(
        Dictionary<string, (string Source, string? Path)> sources,
        string entryNamespace,
        FrontendOptions options,
        IReadOnlySet<string>? externLasmAllowedNamespaces = null)
    {
        var diagnostics = new List<Diagnostic>();
        var units = new List<CompilationUnit>(sources.Count);
        CompilationUnit? entryUnit = null;

        foreach (var kv in sources)
        {
            var parse = VerdandiParser.Parse(kv.Value.Source, kv.Key, kv.Value.Path);
            diagnostics.AddRange(parse.Diagnostics);
            units.Add(parse.Unit);
            if (string.Equals(kv.Key, entryNamespace, StringComparison.Ordinal))
            {
                entryUnit = parse.Unit;
            }
        }

        entryUnit ??= units[0];

        IReadOnlyDictionary<string, string> declHashes;
        string unitHash;
        if (options.ComputeHashes)
        {
            declHashes = AstCanonicalHasher.HashAllDeclarations(entryUnit);
            unitHash = AstCanonicalHasher.HashUnitFromDeclarationHashes(entryUnit, declHashes);
        }
        else
        {
            declHashes = new Dictionary<string, string>(StringComparer.Ordinal);
            unitHash = string.Empty;
        }

        var resolved = NameResolver.Resolve(units);
        diagnostics.AddRange(resolved.Diagnostics);

        var typed = TypeChecker.Check(resolved, units);
        diagnostics.AddRange(typed.Diagnostics);

        var linearity = LinearityChecker.Check(resolved, typed, units, options.AllowExternLasm, externLasmAllowedNamespaces);
        diagnostics.AddRange(linearity.Diagnostics);

        return new CompilationResult(
            entryUnit,
            diagnostics,
            declHashes,
            unitHash,
            resolved,
            typed,
            linearity,
            units);
    }
}
