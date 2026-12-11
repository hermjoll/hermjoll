using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Laeradr.Isa.Codec;
using Laeradr.Isa.Model;
using Laeradr.Isa.Validator;

namespace Verdandi.Compiler.Linking;

/// <summary>
/// Bundle classification matching <c>SPEC-OS-NATIVE-BOOT</c> Section 2.1 (<c>"HNBI"</c> boot images).
/// </summary>
public enum LbcBundleKind
{
    TcbLasm = 0,
    VerdandiService = 1,
    App = 2,
}

/// <summary>
/// Compiled `.lbc` module input to <see cref="LbcLinker"/>.
/// </summary>
public sealed record LbcModuleInput(
    string ModuleName,
    LaeradrContainer Container,
    ContentHash? ExpectedContainerHash = null,
    LbcBundleKind Kind = LbcBundleKind.VerdandiService);

/// <summary>
/// Named immutable binary asset blob (e.g., Noto <c>HVGF</c> font file) bundled by <see cref="LbcLinker"/>.
/// </summary>
public sealed record LbcAssetBlob(
    string AssetId,
    ReadOnlyMemory<byte> Data,
    ContentHash? ExpectedHash = null);

public sealed record LbcLinkOptions(
    IReadOnlyList<string>? RootTemplateNames = null,
    string? EntryModuleName = null,
    bool DeduplicateTemplates = true,
    bool DeduplicateChunks = true,
    bool EliminateDeadTemplates = true,
    bool ValidateOutput = true,
    bool AllowPrivilegedCapConstruction = false)
{
    public static LbcLinkOptions Default { get; } = new();
}

public sealed record LbcLinkStats(
    int InputModules,
    int InputTemplates,
    int InputChunks,
    int ResolvedImports,
    int DeduplicatedTemplates,
    int DeduplicatedChunks,
    int EliminatedDeadTemplates,
    int OutputTemplates,
    int OutputChunks);

public sealed record LbcLinkResult(
    LaeradrContainer? Container,
    ReadOnlyMemory<byte> LbcBytes,
    ContentHash ContainerHash,
    LbcLinkStats Stats,
    IReadOnlyList<CompilerDiagnostic> Diagnostics)
{
    public bool HasErrors => Diagnostics.Any(static d => d.Severity == CompilerDiagnosticSeverity.Error);
}

public sealed record LbcBundleEntry(
    string ModuleName,
    LbcBundleKind Kind,
    ContentHash ContentHash,
    ReadOnlyMemory<byte> LbcBytes,
    ImmutableArray<ContentHash> Dependencies,
    uint? EntryTemplateIndex);

public sealed record LbcAssetEntry(
    string AssetId,
    ContentHash ContentHash,
    ReadOnlyMemory<byte> Data);

public sealed record LbcBundleManifest(
    ImmutableArray<LbcBundleEntry> Bundles,
    ImmutableArray<LbcAssetEntry> Assets,
    ContentHash ManifestHash,
    IReadOnlyList<CompilerDiagnostic> Diagnostics)
{
    public bool HasErrors => Diagnostics.Any(static d => d.Severity == CompilerDiagnosticSeverity.Error);
}

/// <summary>
/// Content-addressed multi-module `.lbc` linker supporting:
/// <list type="number">
///   <item>Linking a DAG of compiled `.lbc` modules + named binary assets into a single self-contained
///   <see cref="LaeradrContainer"/> with external-import resolution, SHA-256 template &amp; chunk deduplication,
///   and dead-template elimination.</item>
///   <item>Producing a verified multi-bundle <see cref="LbcBundleManifest"/> preserving per-service
///   content-addressed <c>CodeBundle</c> boundaries for <c>"HNBI"</c> native boot images.</item>
/// </list>
/// </summary>
public static class LbcLinker
{
    public static LbcLinkResult LinkSingleContainer(
        IReadOnlyList<LbcModuleInput> modules,
        IReadOnlyList<LbcAssetBlob>? assets = null,
        LbcLinkOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(modules);
        options ??= LbcLinkOptions.Default;
        assets ??= [];

        var diagnostics = new List<CompilerDiagnostic>();
        var emptyStats = new LbcLinkStats(modules.Count, 0, 0, 0, 0, 0, 0, 0, 0);

        if (modules.Count == 0)
        {
            diagnostics.Add(new CompilerDiagnostic("LNK001", CompilerDiagnosticSeverity.Error, "Cannot link an empty module list."));
            return new LbcLinkResult(null, ReadOnlyMemory<byte>.Empty, ContentHash.Zero, emptyStats, diagnostics);
        }

        // 1. Validate inputs, encode each module to obtain canonical ContentHash, and index exports.
        if (!ValidateAndPrepareModules(modules, assets, options, diagnostics, out var preparedModules, out var verifiedAssets))
        {
            return new LbcLinkResult(null, ReadOnlyMemory<byte>.Empty, ContentHash.Zero, emptyStats, diagnostics);
        }

        // 2. Resolve imports across modules and check for missing imports / cycles / conflicting exports.
        if (!ResolveImportsAndSortDag(preparedModules, diagnostics, out var topoOrder, out var resolvedImports))
        {
            return new LbcLinkResult(null, ReadOnlyMemory<byte>.Empty, ContentHash.Zero, emptyStats, diagnostics);
        }

        var totalInputTemplates = 0;
        var totalInputChunks = 0;
        foreach (var pm in preparedModules)
        {
            totalInputTemplates += pm.Container.Templates.Length;
            totalInputChunks += pm.Container.ConstantChunks.Length;
        }

        // 3. Unify and deduplicate 64-byte constant chunks + explicit named asset blobs.
        var unifiedChunks = new List<ConstantChunk>(totalInputChunks + verifiedAssets.Count);
        var chunkIndexByHash = new Dictionary<ContentHash, uint>();
        var chunkRemap = new uint[preparedModules.Count][];
        var deduplicatedChunks = 0;
        var pinnedAssetChunks = new HashSet<uint>();

        foreach (var mIdx in topoOrder)
        {
            var srcChunks = preparedModules[mIdx].Container.ConstantChunks;
            var map = new uint[srcChunks.Length];
            for (var c = 0; c < srcChunks.Length; c++)
            {
                var chunk = srcChunks[c];
                var hash = chunk.ContentHash != ContentHash.Zero
                    ? chunk.ContentHash
                    : ContentHash.ComputeSha256(chunk.Data.Span);
                if (options.DeduplicateChunks && chunkIndexByHash.TryGetValue(hash, out var existingIdx))
                {
                    map[c] = existingIdx;
                    deduplicatedChunks++;
                }
                else
                {
                    var newIdx = checked((uint)unifiedChunks.Count);
                    unifiedChunks.Add(chunk with { ContentHash = hash });
                    if (options.DeduplicateChunks)
                    {
                        chunkIndexByHash[hash] = newIdx;
                    }

                    map[c] = newIdx;
                }
            }

            chunkRemap[mIdx] = map;
        }

        foreach (var asset in verifiedAssets)
        {
            var alignedData = AlignAssetTo64Bytes(asset.Data.Span);
            var alignedHash = ContentHash.ComputeSha256(alignedData);
            if (options.DeduplicateChunks && chunkIndexByHash.TryGetValue(alignedHash, out var existingAssetIdx))
            {
                pinnedAssetChunks.Add(existingAssetIdx);
                deduplicatedChunks++;
            }
            else
            {
                var newIdx = checked((uint)unifiedChunks.Count);
                unifiedChunks.Add(new ConstantChunk(alignedHash, alignedData, asset.AssetId));
                if (options.DeduplicateChunks)
                {
                    chunkIndexByHash[alignedHash] = newIdx;
                }

                pinnedAssetChunks.Add(newIdx);
            }
        }

        // 4. Assign unified template indices in topological order and rewrite all local/external REF and Chunk indices.
        var tplBaseOffset = new int[preparedModules.Count];
        var cursor = 0;
        foreach (var mIdx in topoOrder)
        {
            tplBaseOffset[mIdx] = cursor;
            cursor += preparedModules[mIdx].Container.Templates.Length;
        }

        var unifiedTemplates = new NetTemplate[cursor];
        var unifiedNameIndex = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        var resolvedImportCount = 0;

        foreach (var mIdx in topoOrder)
        {
            var pm = preparedModules[mIdx];
            var baseOff = tplBaseOffset[mIdx];
            var cMap = chunkRemap[mIdx];
            var impTargets = resolvedImports[mIdx];
            resolvedImportCount += impTargets.Length;

            for (var t = 0; t < pm.Container.Templates.Length; t++)
            {
                var srcTpl = pm.Container.Templates[t];
                var unifiedIdx = baseOff + t;
                var rewrittenNodes = RewriteNodes(srcTpl.Nodes, baseOff, impTargets, tplBaseOffset, cMap);
                var raw = srcTpl with
                {
                    Nodes = rewrittenNodes,
                    ContentHash = ContentHash.Zero,
                };
                var canonicalHash = LbcCodec.ComputeTemplateHash(raw);
                unifiedTemplates[unifiedIdx] = raw with { ContentHash = canonicalHash };

                if (!string.IsNullOrEmpty(srcTpl.Name))
                {
                    AddToNameMap(unifiedNameIndex, srcTpl.Name, unifiedIdx);
                    AddToNameMap(unifiedNameIndex, $"{pm.ModuleName}.{srcTpl.Name}", unifiedIdx);
                }
            }
        }

        // 5. Determine initial root template indices & entry template index before dedup/DCE.
        if (!ResolveRootIndices(preparedModules, topoOrder, tplBaseOffset, unifiedNameIndex, options, diagnostics, out var rootIndices, out var entryUnifiedIdx))
        {
            return new LbcLinkResult(null, ReadOnlyMemory<byte>.Empty, ContentHash.Zero, emptyStats, diagnostics);
        }

        // 6. Iterative fixed-point SHA-256 template deduplication (hash-consing).
        var workingTemplates = unifiedTemplates;
        var deduplicatedTemplates = 0;
        if (options.DeduplicateTemplates && workingTemplates.Length > 1)
        {
            workingTemplates = DeduplicateTemplatesFixedPoint(
                workingTemplates,
                rootIndices,
                ref entryUnifiedIdx,
                out deduplicatedTemplates);
        }

        // 7. Dead-template elimination (DCE) from root templates + unreferenced chunk compaction.
        var eliminatedDeadTemplates = 0;
        if (options.EliminateDeadTemplates && rootIndices.Count > 0)
        {
            workingTemplates = EliminateDeadTemplates(
                workingTemplates,
                rootIndices,
                ref entryUnifiedIdx,
                out eliminatedDeadTemplates);
        }

        var finalChunks = CompactConstantChunks(workingTemplates, unifiedChunks, pinnedAssetChunks, out var chunkRemappedTemplates);
        workingTemplates = chunkRemappedTemplates;

        var finalContainer = new LaeradrContainer(
            FormatVersion: LbcFormat.CurrentVersion,
            FeatureFlags: 0,
            Imports: [],
            Templates: [.. workingTemplates],
            ConstantChunks: [.. finalChunks],
            EntryTemplateIndex: entryUnifiedIdx);

        if (options.ValidateOutput)
        {
            var valOpts = new ValidationOptions(
                VerifyContentHashes: true,
                AllowPrivilegedCapConstruction: options.AllowPrivilegedCapConstruction);
            var val = IsaValidator.Validate(finalContainer, valOpts);
            if (!val.IsSuccess)
            {
                foreach (var d in val.Diagnostics)
                {
                    diagnostics.Add(new CompilerDiagnostic("LNK005", CompilerDiagnosticSeverity.Error, $"Linked container validation failed [{d.Code}]: {d.Message}"));
                }

                var failStats = new LbcLinkStats(
                    modules.Count,
                    totalInputTemplates,
                    totalInputChunks,
                    resolvedImportCount,
                    deduplicatedTemplates,
                    deduplicatedChunks,
                    eliminatedDeadTemplates,
                    workingTemplates.Length,
                    finalChunks.Count);
                return new LbcLinkResult(null, ReadOnlyMemory<byte>.Empty, ContentHash.Zero, failStats, diagnostics);
            }
        }

        var encoded = LbcCodec.Encode(finalContainer);
        if (!encoded.IsSuccess || encoded.Value is null)
        {
            foreach (var d in encoded.Diagnostics)
            {
                diagnostics.Add(new CompilerDiagnostic("LNK005", CompilerDiagnosticSeverity.Error, $"Linked container encoding failed [{d.Code}]: {d.Message}"));
            }

            var failStats = new LbcLinkStats(
                modules.Count,
                totalInputTemplates,
                totalInputChunks,
                resolvedImportCount,
                deduplicatedTemplates,
                deduplicatedChunks,
                eliminatedDeadTemplates,
                workingTemplates.Length,
                finalChunks.Count);
            return new LbcLinkResult(null, ReadOnlyMemory<byte>.Empty, ContentHash.Zero, failStats, diagnostics);
        }

        var containerHash = LbcCodec.ComputeContainerHash(encoded.Value);
        var stats = new LbcLinkStats(
            modules.Count,
            totalInputTemplates,
            totalInputChunks,
            resolvedImportCount,
            deduplicatedTemplates,
            deduplicatedChunks,
            eliminatedDeadTemplates,
            workingTemplates.Length,
            finalChunks.Count);

        return new LbcLinkResult(finalContainer, encoded.Value, containerHash, stats, diagnostics);
    }

    public static LbcBundleManifest LinkMultiBundleManifest(
        IReadOnlyList<LbcModuleInput> modules,
        IReadOnlyList<LbcAssetBlob>? assets = null,
        LbcLinkOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(modules);
        options ??= LbcLinkOptions.Default;
        assets ??= [];

        var diagnostics = new List<CompilerDiagnostic>();
        if (modules.Count == 0)
        {
            diagnostics.Add(new CompilerDiagnostic("LNK001", CompilerDiagnosticSeverity.Error, "Cannot build a multi-bundle manifest from an empty module list."));
            return new LbcBundleManifest([], [], ContentHash.Zero, diagnostics);
        }

        if (!ValidateAndPrepareModules(modules, assets, options, diagnostics, out var preparedModules, out var verifiedAssets))
        {
            return new LbcBundleManifest([], [], ContentHash.Zero, diagnostics);
        }

        if (!ResolveImportsAndSortDag(preparedModules, diagnostics, out var topoOrder, out var resolvedImports))
        {
            return new LbcBundleManifest([], [], ContentHash.Zero, diagnostics);
        }

        var bundles = ImmutableArray.CreateBuilder<LbcBundleEntry>(topoOrder.Count);
        foreach (var mIdx in topoOrder)
        {
            var pm = preparedModules[mIdx];
            var deps = new SortedSet<ContentHash>(Comparer<ContentHash>.Create(static (a, b) => string.CompareOrdinal(a.ToHexString(), b.ToHexString())));
            foreach (var (targetModIdx, _) in resolvedImports[mIdx])
            {
                if (targetModIdx != mIdx)
                {
                    deps.Add(preparedModules[targetModIdx].ContainerHash);
                }
            }

            bundles.Add(new LbcBundleEntry(
                pm.ModuleName,
                pm.Kind,
                pm.ContainerHash,
                pm.LbcBytes,
                [.. deps],
                pm.Container.EntryTemplateIndex));
        }

        var assetEntries = ImmutableArray.CreateBuilder<LbcAssetEntry>(verifiedAssets.Count);
        foreach (var asset in verifiedAssets)
        {
            assetEntries.Add(new LbcAssetEntry(asset.AssetId, asset.Hash, asset.Data));
        }

        var finalBundles = bundles.MoveToImmutable();
        var finalAssets = assetEntries.MoveToImmutable();
        var manifestHash = ComputeManifestHash(finalBundles, finalAssets);
        return new LbcBundleManifest(finalBundles, finalAssets, manifestHash, diagnostics);
    }

    private sealed record PreparedModule(
        int Index,
        string ModuleName,
        LbcBundleKind Kind,
        LaeradrContainer Container,
        byte[] LbcBytes,
        ContentHash ContainerHash);

    private sealed record VerifiedAsset(
        string AssetId,
        ReadOnlyMemory<byte> Data,
        ContentHash Hash);

    private static bool ValidateAndPrepareModules(
        IReadOnlyList<LbcModuleInput> modules,
        IReadOnlyList<LbcAssetBlob> assets,
        LbcLinkOptions options,
        List<CompilerDiagnostic> diagnostics,
        out List<PreparedModule> preparedModules,
        out List<VerifiedAsset> verifiedAssets)
    {
        preparedModules = new List<PreparedModule>(modules.Count);
        verifiedAssets = new List<VerifiedAsset>(assets.Count);
        var seenModuleNames = new HashSet<string>(StringComparer.Ordinal);
        var exportedHashesByName = new Dictionary<string, (string ModuleName, ContentHash Hash)>(StringComparer.Ordinal);

        for (var i = 0; i < modules.Count; i++)
        {
            var mod = modules[i];
            if (mod is null || string.IsNullOrWhiteSpace(mod.ModuleName))
            {
                diagnostics.Add(new CompilerDiagnostic(
                    "LNK005",
                    CompilerDiagnosticSeverity.Error,
                    $"Link input at index {i} has a null or empty module name."));
                continue;
            }

            if (mod.Container is null)
            {
                diagnostics.Add(new CompilerDiagnostic(
                    "LNK005",
                    CompilerDiagnosticSeverity.Error,
                    $"Module '{mod.ModuleName}' has a null container."));
                continue;
            }

            if (!seenModuleNames.Add(mod.ModuleName))
            {
                diagnostics.Add(new CompilerDiagnostic(
                    "LNK003",
                    CompilerDiagnosticSeverity.Error,
                    $"Duplicate module name '{mod.ModuleName}' in link input."));
                continue;
            }

            var allowPriv = options.AllowPrivilegedCapConstruction || mod.Kind == LbcBundleKind.TcbLasm;
            var val = IsaValidator.Validate(
                mod.Container,
                new ValidationOptions(VerifyContentHashes: true, AllowPrivilegedCapConstruction: allowPriv));
            if (!val.IsSuccess)
            {
                foreach (var d in val.Diagnostics)
                {
                    var code = d.Code is "VAL005" or "VAL009" ? "LNK004" : "LNK005";
                    diagnostics.Add(new CompilerDiagnostic(
                        code,
                        CompilerDiagnosticSeverity.Error,
                        $"Module '{mod.ModuleName}' failed validation [{d.Code}]: {d.Message}"));
                }

                continue;
            }

            var encoded = LbcCodec.Encode(mod.Container);
            if (!encoded.IsSuccess || encoded.Value is null)
            {
                foreach (var d in encoded.Diagnostics)
                {
                    diagnostics.Add(new CompilerDiagnostic(
                        "LNK005",
                        CompilerDiagnosticSeverity.Error,
                        $"Module '{mod.ModuleName}' failed .lbc encoding [{d.Code}]: {d.Message}"));
                }

                continue;
            }

            var actualHash = LbcCodec.ComputeContainerHash(encoded.Value);
            if (mod.ExpectedContainerHash is ContentHash expectedHash && expectedHash != ContentHash.Zero && expectedHash != actualHash)
            {
                diagnostics.Add(new CompilerDiagnostic(
                    "LNK004",
                    CompilerDiagnosticSeverity.Error,
                    $"Module '{mod.ModuleName}' hash mismatch: expected {expectedHash}, computed {actualHash}."));
                continue;
            }

            // Detect duplicate conflicting template exports across distinct modules (both `@`-prefixed TCB symbols and regular exports).
            foreach (var tpl in mod.Container.Templates)
            {
                if (string.IsNullOrEmpty(tpl.Name) || tpl.Name.StartsWith("__", StringComparison.Ordinal))
                {
                    continue;
                }

                var tplHash = tpl.ContentHash != ContentHash.Zero ? tpl.ContentHash : LbcCodec.ComputeTemplateHash(tpl);
                if (exportedHashesByName.TryGetValue(tpl.Name, out var prev) && prev.Hash != tplHash)
                {
                    diagnostics.Add(new CompilerDiagnostic(
                        "LNK003",
                        CompilerDiagnosticSeverity.Error,
                        $"Conflicting duplicate export '{tpl.Name}' in modules '{prev.ModuleName}' and '{mod.ModuleName}'."));
                }
                else
                {
                    exportedHashesByName[tpl.Name] = (mod.ModuleName, tplHash);
                }
            }

            preparedModules.Add(new PreparedModule(i, mod.ModuleName, mod.Kind, mod.Container, encoded.Value, actualHash));
        }

        // Validate named binary assets.
        var seenAssets = new Dictionary<string, ContentHash>(StringComparer.Ordinal);
        for (var aIdx = 0; aIdx < assets.Count; aIdx++)
        {
            var asset = assets[aIdx];
            if (asset is null || string.IsNullOrWhiteSpace(asset.AssetId))
            {
                diagnostics.Add(new CompilerDiagnostic(
                    "LNK005",
                    CompilerDiagnosticSeverity.Error,
                    $"Asset at index {aIdx} has a null or empty AssetId."));
                continue;
            }

            if ((long)asset.Data.Length + ConstantChunk.AlignmentBytes - 1 > Array.MaxLength)
            {
                diagnostics.Add(new CompilerDiagnostic(
                    "LNK005",
                    CompilerDiagnosticSeverity.Error,
                    $"Asset '{asset.AssetId}' exceeds maximum 64-byte aligned buffer size."));
                continue;
            }
            var computed = ContentHash.ComputeSha256(asset.Data.Span);
            if (asset.ExpectedHash is ContentHash expected && expected != ContentHash.Zero && expected != computed)
            {
                diagnostics.Add(new CompilerDiagnostic(
                    "LNK004",
                    CompilerDiagnosticSeverity.Error,
                    $"Asset '{asset.AssetId}' SHA-256 mismatch: expected {expected}, computed {computed}."));
                continue;
            }

            if (seenAssets.TryGetValue(asset.AssetId, out var prevHash))
            {
                if (prevHash != computed)
                {
                    diagnostics.Add(new CompilerDiagnostic(
                        "LNK003",
                        CompilerDiagnosticSeverity.Error,
                        $"Duplicate conflicting asset '{asset.AssetId}' with different SHA-256 hashes."));
                }

                continue;
            }

            seenAssets[asset.AssetId] = computed;
            verifiedAssets.Add(new VerifiedAsset(asset.AssetId, asset.Data, computed));
        }

        return diagnostics.Count == 0;
    }

    private static bool ResolveImportsAndSortDag(
        List<PreparedModule> modules,
        List<CompilerDiagnostic> diagnostics,
        out List<int> topoOrder,
        out (int TargetModuleIdx, int TargetTemplateIdx)[][] resolvedImports)
    {
        var moduleByHash = new Dictionary<ContentHash, int>();
        var moduleByName = new Dictionary<string, int>(StringComparer.Ordinal);
        var templateByExactName = new Dictionary<string, (int ModuleIdx, int TemplateIdx)>(StringComparer.Ordinal);

        for (var m = 0; m < modules.Count; m++)
        {
            var pm = modules[m];
            moduleByHash[pm.ContainerHash] = m;
            moduleByName[pm.ModuleName] = m;

            for (var t = 0; t < pm.Container.Templates.Length; t++)
            {
                var name = pm.Container.Templates[t].Name;
                if (string.IsNullOrEmpty(name))
                {
                    continue;
                }

                templateByExactName.TryAdd(name, (m, t));
                templateByExactName[$"{pm.ModuleName}.{name}"] = (m, t);
            }
        }

        resolvedImports = new (int, int)[modules.Count][];
        var dependents = new List<int>[modules.Count];
        var inDegree = new int[modules.Count];
        for (var i = 0; i < modules.Count; i++)
        {
            dependents[i] = [];
        }

        for (var m = 0; m < modules.Count; m++)
        {
            var pm = modules[m];
            var imports = pm.Container.Imports;
            var targets = new (int, int)[imports.Length];
            var seenDepModules = new HashSet<int>();

            for (var impIdx = 0; impIdx < imports.Length; impIdx++)
            {
                var imp = imports[impIdx];
                if (!TryResolveSingleImport(pm, imp, modules, moduleByHash, moduleByName, templateByExactName, out var targetModIdx, out var targetTplIdx, out var errorCode, out var errorReason))
                {
                    diagnostics.Add(new CompilerDiagnostic(
                        errorCode,
                        CompilerDiagnosticSeverity.Error,
                        string.Format(
                            CultureInfo.InvariantCulture,
                            "Module '{0}' import #{1} (hash={2}, member={3}, alias='{4}') {5}",
                            pm.ModuleName,
                            impIdx,
                            imp.Hash,
                            imp.MemberIndex,
                            imp.Alias ?? string.Empty,
                            errorReason)));
                    continue;
                }

                targets[impIdx] = (targetModIdx, targetTplIdx);
                if (targetModIdx == m)
                {
                    diagnostics.Add(new CompilerDiagnostic(
                        "LNK002",
                        CompilerDiagnosticSeverity.Error,
                        $"Module '{pm.ModuleName}' has a self-cyclic external import."));
                }
                else if (seenDepModules.Add(targetModIdx))
                {
                    dependents[targetModIdx].Add(m);
                    inDegree[m]++;
                }
            }

            resolvedImports[m] = targets;
        }

        if (diagnostics.Count > 0)
        {
            topoOrder = [];
            return false;
        }

        // Deterministic Kahn's topological sort (ordered by module name).
        var ready = new SortedSet<(string Name, int Index)>(
            Comparer<(string Name, int Index)>.Create(static (a, b) =>
            {
                var c = string.CompareOrdinal(a.Name, b.Name);
                return c != 0 ? c : a.Index.CompareTo(b.Index);
            }));

        for (var i = 0; i < modules.Count; i++)
        {
            if (inDegree[i] == 0)
            {
                ready.Add((modules[i].ModuleName, i));
            }
        }

        topoOrder = new List<int>(modules.Count);
        while (ready.Count > 0)
        {
            var next = ready.Min;
            ready.Remove(next);
            topoOrder.Add(next.Index);

            foreach (var dep in dependents[next.Index])
            {
                inDegree[dep]--;
                if (inDegree[dep] == 0)
                {
                    ready.Add((modules[dep].ModuleName, dep));
                }
            }
        }

        if (topoOrder.Count != modules.Count)
        {
            var cyclicNames = modules
                .Where((_, idx) => inDegree[idx] > 0)
                .Select(static pm => pm.ModuleName)
                .OrderBy(static n => n, StringComparer.Ordinal);
            diagnostics.Add(new CompilerDiagnostic(
                "LNK002",
                CompilerDiagnosticSeverity.Error,
                $"Cyclic module dependency detected involving: {string.Join(", ", cyclicNames)}."));
            return false;
        }

        return true;
    }

    private static bool TryResolveSingleImport(
        PreparedModule requester,
        ImportEntry imp,
        List<PreparedModule> modules,
        Dictionary<ContentHash, int> moduleByHash,
        Dictionary<string, int> moduleByName,
        Dictionary<string, (int ModuleIdx, int TemplateIdx)> templateByExactName,
        out int targetModuleIdx,
        out int targetTemplateIdx,
        out string errorCode,
        out string errorReason)
    {
        _ = requester;

        // 1. Strict SHA-256 content-addressed pinning: whenever `imp.Hash != ContentHash.Zero`,
        // fail closed if the pinned container hash is absent or MemberIndex is out of range.
        // NEVER fall through to alias resolution on a hash mismatch!
        if (imp.Hash != ContentHash.Zero)
        {
            if (!moduleByHash.TryGetValue(imp.Hash, out var modIdx))
            {
                targetModuleIdx = -1;
                targetTemplateIdx = -1;
                errorCode = "LNK004";
                errorReason = "failed strict SHA-256 pinning: no linked module matches the pinned container hash.";
                return false;
            }

            var targetMod = modules[modIdx];
            if (imp.MemberIndex >= (uint)targetMod.Container.Templates.Length)
            {
                targetModuleIdx = -1;
                targetTemplateIdx = -1;
                errorCode = "LNK001";
                errorReason = $"pinned member index {imp.MemberIndex} is out of bounds for module '{targetMod.ModuleName}' (template count {targetMod.Container.Templates.Length}).";
                return false;
            }

            targetModuleIdx = modIdx;
            targetTemplateIdx = (int)imp.MemberIndex;
            errorCode = string.Empty;
            errorReason = string.Empty;
            return true;
        }

        // 2. Alias-based resolution (ONLY permitted for unpinned `ContentHash.Zero` link-time imports such as `@tcb_*`).
        if (!string.IsNullOrEmpty(imp.Alias))
        {
            if (templateByExactName.TryGetValue(imp.Alias, out var found))
            {
                targetModuleIdx = found.ModuleIdx;
                targetTemplateIdx = found.TemplateIdx;
                errorCode = string.Empty;
                errorReason = string.Empty;
                return true;
            }

            // Support stripping leading '@' when matching template names assembled from `.lasm`.
            if (imp.Alias.StartsWith('@', StringComparison.Ordinal) && templateByExactName.TryGetValue(imp.Alias[1..], out var stripped))
            {
                targetModuleIdx = stripped.ModuleIdx;
                targetTemplateIdx = stripped.TemplateIdx;
                errorCode = string.Empty;
                errorReason = string.Empty;
                return true;
            }

            var dot = imp.Alias.AsSpan().LastIndexOf('.');
            if (dot > 0)
            {
                var modName = imp.Alias[..dot];
                var tplName = imp.Alias[(dot + 1)..];
                if (moduleByName.TryGetValue(modName, out var byNameIdx))
                {
                    var tpls = modules[byNameIdx].Container.Templates;
                    for (var t = 0; t < tpls.Length; t++)
                    {
                        if (string.Equals(tpls[t].Name, tplName, StringComparison.Ordinal))
                        {
                            targetModuleIdx = byNameIdx;
                            targetTemplateIdx = t;
                            errorCode = string.Empty;
                            errorReason = string.Empty;
                            return true;
                        }
                    }
                }
            }
        }

        targetModuleIdx = -1;
        targetTemplateIdx = -1;
        errorCode = "LNK001";
        errorReason = "could not be resolved.";
        return false;
    }

    private static ImmutableArray<NodeDescriptor> RewriteNodes(
        ImmutableArray<NodeDescriptor> nodes,
        int localTemplateOffset,
        (int TargetModuleIdx, int TargetTemplateIdx)[] resolvedImports,
        int[] moduleTemplateOffsets,
        uint[] chunkRemap)
    {
        var builder = ImmutableArray.CreateBuilder<NodeDescriptor>(nodes.Length);
        for (var i = 0; i < nodes.Length; i++)
        {
            var node = nodes[i];
            if (node.Kind == NodeKind.Ref)
            {
                var raw = (uint)node.Payload;
                var idx = RefTarget.GetIndex(raw);
                uint mappedTarget;
                if (RefTarget.IsExternal(raw))
                {
                    var (targetMod, targetTpl) = resolvedImports[idx];
                    mappedTarget = RefTarget.LocalTemplate((uint)(moduleTemplateOffsets[targetMod] + targetTpl));
                }
                else
                {
                    mappedTarget = RefTarget.LocalTemplate((uint)(localTemplateOffset + (int)idx));
                }

                builder.Add(node with { Payload = mappedTarget });
            }
            else if (node.Kind == NodeKind.Chunk && node.SubOpOrLabel == (ushort)ChunkOp.Const)
            {
                var mappedChunk = chunkRemap[(int)node.Payload];
                builder.Add(node with { Payload = mappedChunk });
            }
            else
            {
                builder.Add(node);
            }
        }

        return builder.MoveToImmutable();
    }

    private static bool ResolveRootIndices(
        List<PreparedModule> modules,
        List<int> topoOrder,
        int[] tplBaseOffset,
        Dictionary<string, List<int>> nameIndex,
        LbcLinkOptions options,
        List<CompilerDiagnostic> diagnostics,
        out List<int> rootIndices,
        out uint? entryTemplateIndex)
    {
        rootIndices = [];
        entryTemplateIndex = null;

        if (options.RootTemplateNames is { Count: > 0 })
        {
            foreach (var rootName in options.RootTemplateNames)
            {
                if (!nameIndex.TryGetValue(rootName, out var matches) || matches.Count == 0)
                {
                    diagnostics.Add(new CompilerDiagnostic(
                        "LNK006",
                        CompilerDiagnosticSeverity.Error,
                        $"Specified root template '{rootName}' was not found in any linked module."));
                    return false;
                }

                var chosen = matches[^1];
                rootIndices.Add(chosen);
                entryTemplateIndex ??= (uint)chosen;
            }

            return true;
        }

        if (!string.IsNullOrEmpty(options.EntryModuleName))
        {
            var entryMod = modules.FirstOrDefault(m => string.Equals(m.ModuleName, options.EntryModuleName, StringComparison.Ordinal));
            if (entryMod is null)
            {
                diagnostics.Add(new CompilerDiagnostic(
                    "LNK006",
                    CompilerDiagnosticSeverity.Error,
                    $"Specified entry module '{options.EntryModuleName}' was not found."));
                return false;
            }

            if (entryMod.Container.EntryTemplateIndex is uint eIdx)
            {
                var unified = tplBaseOffset[entryMod.Index] + (int)eIdx;
                rootIndices.Add(unified);
                entryTemplateIndex = (uint)unified;
                return true;
            }

            diagnostics.Add(new CompilerDiagnostic(
                "LNK006",
                CompilerDiagnosticSeverity.Error,
                $"Specified entry module '{options.EntryModuleName}' does not define an EntryTemplateIndex."));
            return false;
        }

        // Default: use the entry template of the last (root/top-level) module in topological order that has one.
        for (var i = topoOrder.Count - 1; i >= 0; i--)
        {
            var pm = modules[topoOrder[i]];
            if (pm.Container.EntryTemplateIndex is uint eIdx)
            {
                var unified = tplBaseOffset[pm.Index] + (int)eIdx;
                rootIndices.Add(unified);
                entryTemplateIndex = (uint)unified;
                return true;
            }
        }

        return true;
    }

    private static NetTemplate[] DeduplicateTemplatesFixedPoint(
        NetTemplate[] templates,
        List<int> rootIndices,
        ref uint? entryTemplateIndex,
        out int totalDeduplicated)
    {
        totalDeduplicated = 0;
        var current = templates;

        for (var pass = 0; pass < 8; pass++)
        {
            var canonicalByHash = new Dictionary<ContentHash, int>(current.Length);
            var remap = new int[current.Length];
            var kept = new List<NetTemplate>(current.Length);
            var passDeduped = 0;

            for (var i = 0; i < current.Length; i++)
            {
                var tpl = current[i];
                if (canonicalByHash.TryGetValue(tpl.ContentHash, out var canonicalNewIdx))
                {
                    remap[i] = canonicalNewIdx;
                    passDeduped++;
                }
                else
                {
                    var newIdx = kept.Count;
                    canonicalByHash[tpl.ContentHash] = newIdx;
                    remap[i] = newIdx;
                    kept.Add(tpl);
                }
            }

            if (passDeduped == 0)
            {
                break;
            }

            totalDeduplicated += passDeduped;
            for (var r = 0; r < rootIndices.Count; r++)
            {
                rootIndices[r] = remap[rootIndices[r]];
            }

            if (entryTemplateIndex is uint eIdx)
            {
                entryTemplateIndex = (uint)remap[eIdx];
            }

            current = RemapLocalRefsAndRehash(kept, remap);
        }

        return current;
    }

    private static NetTemplate[] EliminateDeadTemplates(
        NetTemplate[] templates,
        List<int> rootIndices,
        ref uint? entryTemplateIndex,
        out int eliminatedCount)
    {
        var reachable = new bool[templates.Length];
        var queue = new Queue<int>(rootIndices.Count);

        foreach (var root in rootIndices)
        {
            if (root >= 0 && root < templates.Length && !reachable[root])
            {
                reachable[root] = true;
                queue.Enqueue(root);
            }
        }

        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            var nodes = templates[cur].Nodes;
            for (var i = 0; i < nodes.Length; i++)
            {
                if (nodes[i].Kind == NodeKind.Ref)
                {
                    var raw = (uint)nodes[i].Payload;
                    if (!RefTarget.IsExternal(raw))
                    {
                        var target = (int)RefTarget.GetIndex(raw);
                        if (target >= 0 && target < templates.Length && !reachable[target])
                        {
                            reachable[target] = true;
                            queue.Enqueue(target);
                        }
                    }
                }
            }
        }

        var remap = new int[templates.Length];
        var survivors = new List<NetTemplate>(templates.Length);
        for (var i = 0; i < templates.Length; i++)
        {
            if (reachable[i])
            {
                remap[i] = survivors.Count;
                survivors.Add(templates[i]);
            }
            else
            {
                remap[i] = -1;
            }
        }

        eliminatedCount = templates.Length - survivors.Count;
        if (eliminatedCount == 0)
        {
            return templates;
        }

        if (entryTemplateIndex is uint eIdx && eIdx < (uint)remap.Length && remap[eIdx] >= 0)
        {
            entryTemplateIndex = (uint)remap[eIdx];
        }
        else
        {
            entryTemplateIndex = survivors.Count > 0 ? 0u : null;
        }

        return RemapLocalRefsAndRehash(survivors, remap);
    }

    private static NetTemplate[] RemapLocalRefsAndRehash(List<NetTemplate> kept, int[] oldToNew)
    {
        var result = new NetTemplate[kept.Count];
        for (var i = 0; i < kept.Count; i++)
        {
            var tpl = kept[i];
            var nodes = tpl.Nodes;
            var changed = false;

            for (var n = 0; n < nodes.Length; n++)
            {
                if (nodes[n].Kind == NodeKind.Ref)
                {
                    var raw = (uint)nodes[n].Payload;
                    if (!RefTarget.IsExternal(raw))
                    {
                        var oldTarget = (int)RefTarget.GetIndex(raw);
                        var newTarget = oldToNew[oldTarget];
                        if (newTarget != oldTarget)
                        {
                            changed = true;
                            break;
                        }
                    }
                }
            }

            if (!changed)
            {
                result[i] = tpl;
                continue;
            }

            var newNodes = ImmutableArray.CreateBuilder<NodeDescriptor>(nodes.Length);
            for (var n = 0; n < nodes.Length; n++)
            {
                var node = nodes[n];
                if (node.Kind == NodeKind.Ref)
                {
                    var raw = (uint)node.Payload;
                    if (!RefTarget.IsExternal(raw))
                    {
                        var mapped = oldToNew[(int)RefTarget.GetIndex(raw)];
                        newNodes.Add(node with { Payload = RefTarget.LocalTemplate((uint)mapped) });
                        continue;
                    }
                }

                newNodes.Add(node);
            }

            var rebuilt = tpl with
            {
                Nodes = newNodes.MoveToImmutable(),
                ContentHash = ContentHash.Zero,
            };
            result[i] = rebuilt with { ContentHash = LbcCodec.ComputeTemplateHash(rebuilt) };
        }

        return result;
    }

    private static List<ConstantChunk> CompactConstantChunks(
        NetTemplate[] templates,
        List<ConstantChunk> chunks,
        HashSet<uint> pinnedChunks,
        out NetTemplate[] updatedTemplates)
    {
        if (chunks.Count == 0)
        {
            updatedTemplates = templates;
            return chunks;
        }

        var used = new bool[chunks.Count];
        foreach (var p in pinnedChunks)
        {
            if (p < (uint)used.Length)
            {
                used[p] = true;
            }
        }

        for (var t = 0; t < templates.Length; t++)
        {
            var nodes = templates[t].Nodes;
            for (var n = 0; n < nodes.Length; n++)
            {
                if (nodes[n].Kind == NodeKind.Chunk && nodes[n].SubOpOrLabel == (ushort)ChunkOp.Const)
                {
                    var idx = (int)nodes[n].Payload;
                    if (idx >= 0 && idx < used.Length)
                    {
                        used[idx] = true;
                    }
                }
            }
        }

        var remap = new int[chunks.Count];
        var compacted = new List<ConstantChunk>(chunks.Count);
        for (var i = 0; i < chunks.Count; i++)
        {
            if (used[i])
            {
                remap[i] = compacted.Count;
                compacted.Add(chunks[i]);
            }
            else
            {
                remap[i] = -1;
            }
        }

        if (compacted.Count == chunks.Count)
        {
            updatedTemplates = templates;
            return chunks;
        }

        updatedTemplates = new NetTemplate[templates.Length];
        for (var t = 0; t < templates.Length; t++)
        {
            var tpl = templates[t];
            var nodes = tpl.Nodes;
            var changed = false;
            for (var n = 0; n < nodes.Length; n++)
            {
                if (nodes[n].Kind == NodeKind.Chunk && nodes[n].SubOpOrLabel == (ushort)ChunkOp.Const)
                {
                    var oldC = (int)nodes[n].Payload;
                    if (remap[oldC] != oldC)
                    {
                        changed = true;
                        break;
                    }
                }
            }

            if (!changed)
            {
                updatedTemplates[t] = tpl;
                continue;
            }

            var newNodes = ImmutableArray.CreateBuilder<NodeDescriptor>(nodes.Length);
            for (var n = 0; n < nodes.Length; n++)
            {
                var node = nodes[n];
                if (node.Kind == NodeKind.Chunk && node.SubOpOrLabel == (ushort)ChunkOp.Const)
                {
                    newNodes.Add(node with { Payload = (uint)remap[(int)node.Payload] });
                }
                else
                {
                    newNodes.Add(node);
                }
            }

            var rebuilt = tpl with
            {
                Nodes = newNodes.MoveToImmutable(),
                ContentHash = ContentHash.Zero,
            };
            updatedTemplates[t] = rebuilt with { ContentHash = LbcCodec.ComputeTemplateHash(rebuilt) };
        }

        return compacted;
    }

    private static byte[] AlignAssetTo64Bytes(ReadOnlySpan<byte> data)
    {
        var alignedLong = Math.Max(
            (long)ConstantChunk.AlignmentBytes,
            (((long)data.Length + ConstantChunk.AlignmentBytes - 1L) / ConstantChunk.AlignmentBytes) * ConstantChunk.AlignmentBytes);
        var alignedLen = checked((int)alignedLong);
        var buf = new byte[alignedLen];
        data.CopyTo(buf);
        return buf;
    }

    private static void AddToNameMap(Dictionary<string, List<int>> map, string key, int index)
    {
        if (!map.TryGetValue(key, out var list))
        {
            list = [];
            map[key] = list;
        }

        list.Add(index);
    }

    private static ContentHash ComputeManifestHash(
        ImmutableArray<LbcBundleEntry> bundles,
        ImmutableArray<LbcAssetEntry> assets)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hasher.AppendData("HNBI-MANIFEST-V1"u8);

        Span<byte> lenBuf = stackalloc byte[4];
        Span<byte> hashBuf = stackalloc byte[ContentHash.ByteLength];

        static void AppendLengthPrefixedUtf8(IncrementalHash h, string value)
        {
            Span<byte> lb = stackalloc byte[4];
            var utf8 = Encoding.UTF8.GetBytes(value);
            BinaryPrimitives.WriteUInt32LittleEndian(lb, (uint)utf8.Length);
            h.AppendData(lb);
            h.AppendData(utf8);
        }

        BinaryPrimitives.WriteUInt32LittleEndian(lenBuf, (uint)bundles.Length);
        hasher.AppendData(lenBuf);

        foreach (var b in bundles)
        {
            AppendLengthPrefixedUtf8(hasher, b.ModuleName);
            BinaryPrimitives.WriteUInt32LittleEndian(lenBuf, (uint)b.Kind);
            hasher.AppendData(lenBuf);
            b.ContentHash.WriteTo(hashBuf);
            hasher.AppendData(hashBuf);

            BinaryPrimitives.WriteUInt32LittleEndian(lenBuf, b.EntryTemplateIndex.HasValue ? 1u : 0u);
            hasher.AppendData(lenBuf);
            BinaryPrimitives.WriteUInt32LittleEndian(lenBuf, b.EntryTemplateIndex ?? 0u);
            hasher.AppendData(lenBuf);

            BinaryPrimitives.WriteUInt32LittleEndian(lenBuf, (uint)b.Dependencies.Length);
            hasher.AppendData(lenBuf);
            foreach (var dep in b.Dependencies)
            {
                dep.WriteTo(hashBuf);
                hasher.AppendData(hashBuf);
            }
        }

        BinaryPrimitives.WriteUInt32LittleEndian(lenBuf, (uint)assets.Length);
        hasher.AppendData(lenBuf);
        foreach (var a in assets)
        {
            AppendLengthPrefixedUtf8(hasher, a.AssetId);
            a.ContentHash.WriteTo(hashBuf);
            hasher.AppendData(hashBuf);
        }

        return ContentHash.FromBytes(hasher.GetHashAndReset());
    }
}
