using System.Globalization;
using Laeradr.Isa.Model;
using Verdandi.Compiler.Codegen;
using Verdandi.Compiler.Linearize;
using Verdandi.Compiler.Linking;
using Verdandi.Compiler.Regions;
using Verdandi.Frontend;
using Verdandi.Frontend.Parser;
using FrontendSeverity = Verdandi.Frontend.Lexer.DiagnosticSeverity;

namespace Verdandi.Compiler;

/// <summary>
/// Source module descriptor for multi-module <see cref="VerdandiCompiler.CompileProject"/> compilation.
/// </summary>
public sealed record VerdandiSourceModule(
    string NamespaceName,
    string Source,
    string? SourcePath = null,
    bool AllowExternLasm = false,
    LbcBundleKind BundleKind = LbcBundleKind.VerdandiService);

/// <summary>
/// Result of compiling a multi-module Verdandi project into per-module `.lbc` containers
/// with content-addressed <c>ImportTable</c> references and optional single-container linking.
/// </summary>
public sealed record VerdandiProjectCompileResult(
    IReadOnlyDictionary<string, CompileResult> Modules,
    IReadOnlyList<string> TopologicalOrder,
    LbcLinkResult? LinkedResult,
    IReadOnlyList<CompilerDiagnostic> Diagnostics)
{
    public bool HasErrors => Diagnostics.Any(static d => d.Severity == CompilerDiagnosticSeverity.Error);
}

/// <summary>
/// Public facade compiling Verdandi source code into a validated, deterministic
/// Laeradr Binary Container (.lbc) with region/seam metadata and optional .lasm disassembly.
/// </summary>
public static class VerdandiCompiler
{
    public static CompileResult Compile(
        string source,
        CompilerOptions? options = null,
        string? sourcePath = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        options ??= CompilerOptions.Default;

        var frontendOptions = options.FrontendOptions ?? new FrontendOptions(ComputeHashes: false, AllowExternLasm: options.AllowExternLasm);
        if (options.AllowExternLasm && !frontendOptions.AllowExternLasm)
        {
            frontendOptions = frontendOptions with { AllowExternLasm = true };
        }

        var frontend = FrontendPipeline.Compile(source, sourcePath, frontendOptions);
        return CompileFromFrontend(frontend, options);
    }

    public static CompileResult CompileFromFrontend(
        CompilationResult frontend,
        CompilerOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(frontend);
        options ??= CompilerOptions.Default;

        var diagnostics = new List<CompilerDiagnostic>(frontend.Diagnostics.Count);
        foreach (var d in frontend.Diagnostics)
        {
            diagnostics.Add(new CompilerDiagnostic(
                d.Code,
                MapSeverity(d.Severity),
                d.Message,
                d.SourcePath,
                d.Span.Line,
                d.Span.Column));
        }

        if (frontend.HasErrors)
        {
            return new CompileResult(
                Container: null,
                LbcBytes: ReadOnlyMemory<byte>.Empty,
                ContainerHash: ContentHash.Zero,
                Disassembly: null,
                LinearGraph: null,
                RegionTree: null,
                Diagnostics: diagnostics);
        }

        var linearGraph = VerdandiLinearizer.Linearize(frontend);
        var regionTree = RegionPartitioner.Partition(linearGraph, options);
        var codegen = IsaCodeGenerator.Emit(linearGraph, regionTree, options);
        diagnostics.AddRange(codegen.Diagnostics);

        return new CompileResult(
            codegen.Container,
            codegen.LbcBytes,
            codegen.ContainerHash,
            codegen.Disassembly,
            linearGraph,
            regionTree,
            diagnostics);
    }

    /// <summary>
    /// Compiles a multi-namespace/multi-file Verdandi module DAG cleanly, resolving cross-namespace
    /// types/functions/structs and emitting <see cref="ImportEntry"/> + <see cref="RefTarget.ExternalImport"/>
    /// links between separately compiled `.lbc` modules.
    /// </summary>
    public static VerdandiProjectCompileResult CompileProject(
        IReadOnlyList<VerdandiSourceModule> modules,
        CompilerOptions? options = null,
        string? entryNamespace = null,
        bool linkSingleContainer = false,
        IReadOnlyList<LbcAssetBlob>? assets = null)
    {
        ArgumentNullException.ThrowIfNull(modules);
        options ??= CompilerOptions.Default;

        var diagnostics = new List<CompilerDiagnostic>();
        var emptyModules = new Dictionary<string, CompileResult>(StringComparer.Ordinal);
        if (modules.Count == 0)
        {
            diagnostics.Add(new CompilerDiagnostic("VRD5001", CompilerDiagnosticSeverity.Error, "Project must contain at least one Verdandi source module."));
            return new VerdandiProjectCompileResult(emptyModules, [], null, diagnostics);
        }

        var nsSources = new Dictionary<string, string>(modules.Count, StringComparer.Ordinal);
        var moduleMeta = new Dictionary<string, VerdandiSourceModule>(modules.Count, StringComparer.Ordinal);
        var allowExternNs = new HashSet<string>(StringComparer.Ordinal);

        foreach (var mod in modules)
        {
            if (!nsSources.TryAdd(mod.NamespaceName, mod.Source))
            {
                diagnostics.Add(new CompilerDiagnostic(
                    "VRD5001",
                    CompilerDiagnosticSeverity.Error,
                    string.Format(CultureInfo.InvariantCulture, "Duplicate module namespace '{0}' in project.", mod.NamespaceName)));
                return new VerdandiProjectCompileResult(emptyModules, [], null, diagnostics);
            }

            moduleMeta[mod.NamespaceName] = mod;
            if (mod.AllowExternLasm || options.AllowExternLasm)
            {
                allowExternNs.Add(mod.NamespaceName);
            }
        }

        var resolvedEntry = entryNamespace ?? modules[^1].NamespaceName;
        var frontendOpts = options.FrontendOptions ?? new FrontendOptions(resolvedEntry, ComputeHashes: false, AllowExternLasm: options.AllowExternLasm);
        var frontend = FrontendPipeline.CompileMultiNamespace(nsSources, resolvedEntry, frontendOpts, allowExternNs);

        foreach (var d in frontend.Diagnostics)
        {
            diagnostics.Add(new CompilerDiagnostic(
                d.Code,
                MapSeverity(d.Severity),
                d.Message,
                d.SourcePath,
                d.Span.Line,
                d.Span.Column));
        }

        if (frontend.HasErrors || frontend.Resolved is null || frontend.AllUnits is null)
        {
            return new VerdandiProjectCompileResult(emptyModules, [], null, diagnostics);
        }

        var unitByNs = new Dictionary<string, CompilationUnit>(frontend.AllUnits.Count, StringComparer.Ordinal);
        foreach (var u in frontend.AllUnits)
        {
            unitByNs[u.NamespaceName] = u;
        }

        // Topologically sort namespaces based on resolved imports.
        if (!TryTopologicalSortNamespaces(frontend.Resolved, moduleMeta.Keys, diagnostics, out var topoOrder))
        {
            return new VerdandiProjectCompileResult(emptyModules, [], null, diagnostics);
        }

        var registry = new ExternalModuleRegistry();
        var symbolIndex = ProjectSymbolIndex.Build(frontend);
        var compiledModules = new Dictionary<string, CompileResult>(topoOrder.Count, StringComparer.Ordinal);

        foreach (var nsName in topoOrder)
        {
            var unit = unitByNs[nsName];
            var linearGraph = VerdandiLinearizer.Linearize(frontend, targetUnit: unit, externalModules: registry, sharedIndex: symbolIndex);
            var regionTree = RegionPartitioner.Partition(linearGraph, options);
            var codegen = IsaCodeGenerator.Emit(linearGraph, regionTree, options);
            diagnostics.AddRange(codegen.Diagnostics);

            var modResult = new CompileResult(
                codegen.Container,
                codegen.LbcBytes,
                codegen.ContainerHash,
                codegen.Disassembly,
                linearGraph,
                regionTree,
                codegen.Diagnostics);
            compiledModules[nsName] = modResult;

            if (codegen.Container is not null)
            {
                for (var t = 0; t < codegen.Container.Templates.Length; t++)
                {
                    var tpl = codegen.Container.Templates[t];
                    if (!string.IsNullOrEmpty(tpl.Name))
                    {
                        registry.Register(nsName, tpl.Name, codegen.ContainerHash, (uint)t, $"{nsName}.{tpl.Name}");
                    }
                }
            }
        }

        LbcLinkResult? linked = null;
        if (linkSingleContainer && diagnostics.All(static d => d.Severity != CompilerDiagnosticSeverity.Error))
        {
            var linkInputs = new List<LbcModuleInput>(topoOrder.Count);
            foreach (var nsName in topoOrder)
            {
                var cr = compiledModules[nsName];
                if (cr.Container is not null)
                {
                    linkInputs.Add(new LbcModuleInput(nsName, cr.Container, cr.ContainerHash, moduleMeta[nsName].BundleKind));
                }
            }

            linked = LbcLinker.LinkSingleContainer(
                linkInputs,
                assets,
                new LbcLinkOptions(EntryModuleName: resolvedEntry, ValidateOutput: options.ValidateOutput));
            diagnostics.AddRange(linked.Diagnostics);
        }

        return new VerdandiProjectCompileResult(compiledModules, topoOrder, linked, diagnostics);
    }

    private static bool TryTopologicalSortNamespaces(
        Verdandi.Frontend.Resolver.ResolveResult resolved,
        IEnumerable<string> namespaces,
        List<CompilerDiagnostic> diagnostics,
        out List<string> topoOrder)
    {
        var nsSet = new HashSet<string>(namespaces, StringComparer.Ordinal);
        var dependents = new Dictionary<string, List<string>>(nsSet.Count, StringComparer.Ordinal);
        var inDegree = new Dictionary<string, int>(nsSet.Count, StringComparer.Ordinal);
        foreach (var ns in nsSet)
        {
            dependents[ns] = [];
            inDegree[ns] = 0;
        }

        foreach (var ns in nsSet)
        {
            if (!resolved.Namespaces.TryGetValue(ns, out var nsSym))
            {
                continue;
            }

            var seenDeps = new HashSet<string>(StringComparer.Ordinal);
            foreach (var depNs in nsSym.Imports.Values)
            {
                if (string.Equals(depNs.Name, ns, StringComparison.Ordinal))
                {
                    diagnostics.Add(new CompilerDiagnostic("LNK002", CompilerDiagnosticSeverity.Error, $"Namespace '{ns}' imports itself."));
                    topoOrder = [];
                    return false;
                }

                if (nsSet.Contains(depNs.Name) && seenDeps.Add(depNs.Name))
                {
                    dependents[depNs.Name].Add(ns);
                    inDegree[ns]++;
                }
            }
        }

        var ready = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var kv in inDegree)
        {
            if (kv.Value == 0)
            {
                ready.Add(kv.Key);
            }
        }

        topoOrder = new List<string>(nsSet.Count);
        while (ready.Count > 0)
        {
            var next = ready.Min!;
            ready.Remove(next);
            topoOrder.Add(next);
            foreach (var dependent in dependents[next])
            {
                inDegree[dependent]--;
                if (inDegree[dependent] == 0)
                {
                    ready.Add(dependent);
                }
            }
        }

        if (topoOrder.Count != nsSet.Count)
        {
            var cyclic = inDegree.Where(static kv => kv.Value > 0).Select(static kv => kv.Key).OrderBy(static n => n, StringComparer.Ordinal);
            diagnostics.Add(new CompilerDiagnostic(
                "LNK002",
                CompilerDiagnosticSeverity.Error,
                $"Cyclic namespace import dependency detected involving: {string.Join(", ", cyclic)}."));
            return false;
        }

        return true;
    }

    private static CompilerDiagnosticSeverity MapSeverity(FrontendSeverity severity) => severity switch
    {
        FrontendSeverity.Error => CompilerDiagnosticSeverity.Error,
        FrontendSeverity.Warning => CompilerDiagnosticSeverity.Warning,
        _ => CompilerDiagnosticSeverity.Info,
    };
}
