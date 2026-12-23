using System.Reflection;
using Hermjoll.Native.Tcb;
using Laeradr.Isa.Validator;
using Verdandi.Compiler;
using Verdandi.Compiler.Linking;
using Verdandi.Stdlib;

namespace Hermjoll.Native.Persistence;

/// <summary>
/// Thin build/packaging catalog exposing the 4 pure native Verdandi (<c>.vrd</c>) persistence modules
/// (<c>persist/hjob_store</c>, <c>persist/s3fifo_cache</c>, <c>persist/checkpoint</c>, <c>persist/pin_policy</c>),
/// compiling them unprivileged (<c>AllowExternLasm = false</c>) alongside <see cref="VerdandiStdlibCatalog"/>
/// and linking them with Tier-0 <see cref="NativeTcbCatalog.CoreBundle"/> via <see cref="LbcLinker"/>.
/// Contains ZERO C# persistence or caching logic.
/// </summary>
public static class NativePersistenceCatalog
{
    public const string HjobStoreNamespace = "persist/hjob_store";
    public const string S3FifoCacheNamespace = "persist/s3fifo_cache";
    public const string CheckpointNamespace = "persist/checkpoint";
    public const string PinPolicyNamespace = "persist/pin_policy";

    private static readonly Lazy<string> LazyHjobStore = new(() => LoadEmbedded("Hermjoll.Native.Persistence.Sources.persist_hjob_store.vrd"));
    private static readonly Lazy<string> LazyS3FifoCache = new(() => LoadEmbedded("Hermjoll.Native.Persistence.Sources.persist_s3fifo_cache.vrd"));
    private static readonly Lazy<string> LazyCheckpoint = new(() => LoadEmbedded("Hermjoll.Native.Persistence.Sources.persist_checkpoint.vrd"));
    private static readonly Lazy<string> LazyPinPolicy = new(() => LoadEmbedded("Hermjoll.Native.Persistence.Sources.persist_pin_policy.vrd"));

    public static string HjobStoreSource => LazyHjobStore.Value;

    public static string S3FifoCacheSource => LazyS3FifoCache.Value;

    public static string CheckpointSource => LazyCheckpoint.Value;

    public static string PinPolicySource => LazyPinPolicy.Value;

    public static IReadOnlyList<VerdandiSourceModule> PersistenceModules =>
    [
        new VerdandiSourceModule(HjobStoreNamespace, HjobStoreSource, "persist_hjob_store.vrd", AllowExternLasm: false, LbcBundleKind.VerdandiService),
        new VerdandiSourceModule(S3FifoCacheNamespace, S3FifoCacheSource, "persist_s3fifo_cache.vrd", AllowExternLasm: false, LbcBundleKind.VerdandiService),
        new VerdandiSourceModule(CheckpointNamespace, CheckpointSource, "persist_checkpoint.vrd", AllowExternLasm: false, LbcBundleKind.VerdandiService),
        new VerdandiSourceModule(PinPolicyNamespace, PinPolicySource, "persist_pin_policy.vrd", AllowExternLasm: false, LbcBundleKind.VerdandiService),
    ];

    public static IReadOnlyList<VerdandiSourceModule> PersistenceAndStdlibModules =>
    [
        .. VerdandiStdlibCatalog.AllModules,
        .. PersistenceModules,
    ];

    /// <summary>
    /// Compiles a custom Verdandi driver module together with the native persistence modules + <c>Verdandi.Stdlib</c>,
    /// validates every unprivileged module with <see cref="IsaValidator"/>, and links with Tier-0 <c>tcb_core.lasm</c>.
    /// </summary>
    public static LbcLinkResult CompileAndLinkWithPersistence(
        string driverSource,
        string driverNamespace = "driver",
        IReadOnlyList<string>? extraRootTemplates = null,
        bool eliminateDeadTemplates = true)
    {
        ArgumentNullException.ThrowIfNull(driverSource);
        ArgumentNullException.ThrowIfNull(driverNamespace);

        var allSources = new List<VerdandiSourceModule>(PersistenceAndStdlibModules)
        {
            new(driverNamespace, driverSource, $"{driverNamespace}.vrd", AllowExternLasm: false, LbcBundleKind.App),
        };

        var compiled = VerdandiCompiler.CompileProject(
            allSources,
            options: new CompilerOptions(ValidateOutput: true),
            entryNamespace: driverNamespace,
            linkSingleContainer: false);

        if (compiled.HasErrors)
        {
            var summary = string.Join(Environment.NewLine, compiled.Diagnostics.Select(static d => $"{d.Code} ({d.SourcePath}:{d.Line}): {d.Message}"));
            throw new InvalidOperationException($"Native persistence compilation failed:{Environment.NewLine}{summary}");
        }

        foreach (var ns in compiled.TopologicalOrder)
        {
            var mod = compiled.Modules[ns];
            var val = IsaValidator.Validate(
                mod.Container!,
                new ValidationOptions(VerifyContentHashes: true, AllowPrivilegedCapConstruction: false));
            if (!val.IsSuccess)
            {
                var summary = string.Join("; ", val.Diagnostics.Select(static d => $"{d.Code}: {d.Message}"));
                throw new InvalidOperationException($"Unprivileged module '{ns}' failed IsaValidator: {summary}");
            }
        }

        var tcb = NativeTcbCatalog.CoreBundle;
        var inputs = new List<LbcModuleInput>(compiled.TopologicalOrder.Count + 1)
        {
            new(NativeTcbCatalog.TcbModuleName, tcb.Container, tcb.ContentHash, LbcBundleKind.TcbLasm),
        };

        foreach (var ns in compiled.TopologicalOrder)
        {
            var mod = compiled.Modules[ns];
            inputs.Add(new LbcModuleInput(ns, mod.Container!, mod.ContainerHash, LbcBundleKind.VerdandiService));
        }

        var linkOpts = new LbcLinkOptions(
            RootTemplateNames: extraRootTemplates,
            EntryModuleName: driverNamespace,
            EliminateDeadTemplates: eliminateDeadTemplates,
            ValidateOutput: true,
            AllowPrivilegedCapConstruction: false);

        var linked = LbcLinker.LinkSingleContainer(inputs, options: linkOpts);
        if (linked.HasErrors || linked.Container is null)
        {
            var summary = string.Join(Environment.NewLine, linked.Diagnostics.Select(static d => $"{d.Code}: {d.Message}"));
            throw new InvalidOperationException($"Native persistence linking failed:{Environment.NewLine}{summary}");
        }

        return linked;
    }

    private static string LoadEmbedded(string resourceName)
    {
        var assembly = typeof(NativePersistenceCatalog).GetTypeInfo().Assembly;
        using var stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Missing embedded native persistence source '{resourceName}'.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
