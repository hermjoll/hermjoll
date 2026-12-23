using System.Reflection;
using Hermjoll.Native.Persistence;
using Hermjoll.Native.Tcb;
using Laeradr.Isa.Validator;
using Verdandi.Compiler;
using Verdandi.Compiler.Linking;
using Verdandi.Stdlib;

namespace Hermjoll.Native.Network;

/// <summary>
/// Thin build/packaging catalog exposing the 3 pure native Verdandi (<c>.vrd</c>) FLIP networking &amp; governance modules
/// (<c>net/flip_codec</c>, <c>net/flip_router</c>, <c>net/governance_epoch</c>), compiling them unprivileged
/// (<c>AllowExternLasm = false</c>) alongside <see cref="NativePersistenceCatalog"/> and <see cref="VerdandiStdlibCatalog"/>,
/// and linking them with Tier-0 <see cref="NativeTcbCatalog.CoreBundle"/> via <see cref="LbcLinker"/>.
/// Contains ZERO C# networking or protocol logic.
/// </summary>
public static class NativeNetworkCatalog
{
    public const string FlipCodecNamespace = "net/flip_codec";
    public const string FlipRouterNamespace = "net/flip_router";
    public const string GovernanceEpochNamespace = "net/governance_epoch";

    private static readonly Lazy<string> LazyFlipCodec = new(() => LoadEmbedded("Hermjoll.Native.Network.Sources.net_flip_codec.vrd"));
    private static readonly Lazy<string> LazyFlipRouter = new(() => LoadEmbedded("Hermjoll.Native.Network.Sources.net_flip_router.vrd"));
    private static readonly Lazy<string> LazyGovernanceEpoch = new(() => LoadEmbedded("Hermjoll.Native.Network.Sources.net_governance_epoch.vrd"));

    public static string FlipCodecSource => LazyFlipCodec.Value;

    public static string FlipRouterSource => LazyFlipRouter.Value;

    public static string GovernanceEpochSource => LazyGovernanceEpoch.Value;

    public static IReadOnlyList<VerdandiSourceModule> NetworkModules =>
    [
        new VerdandiSourceModule(FlipCodecNamespace, FlipCodecSource, "net_flip_codec.vrd", AllowExternLasm: false, LbcBundleKind.VerdandiService),
        new VerdandiSourceModule(FlipRouterNamespace, FlipRouterSource, "net_flip_router.vrd", AllowExternLasm: false, LbcBundleKind.VerdandiService),
        new VerdandiSourceModule(GovernanceEpochNamespace, GovernanceEpochSource, "net_governance_epoch.vrd", AllowExternLasm: false, LbcBundleKind.VerdandiService),
    ];

    public static IReadOnlyList<VerdandiSourceModule> NetworkPersistenceAndStdlibModules =>
    [
        .. VerdandiStdlibCatalog.AllModules,
        .. NativePersistenceCatalog.PersistenceModules,
        .. NetworkModules,
    ];

    /// <summary>
    /// Compiles a custom Verdandi driver module together with the native FLIP network + persistence + stdlib modules,
    /// validates every unprivileged module with <see cref="IsaValidator"/>, and links with Tier-0 <c>tcb_core.lasm</c>.
    /// </summary>
    public static LbcLinkResult CompileAndLinkWithNetwork(
        string driverSource,
        string driverNamespace = "driver",
        IReadOnlyList<string>? extraRootTemplates = null,
        bool eliminateDeadTemplates = true)
    {
        ArgumentNullException.ThrowIfNull(driverSource);
        ArgumentNullException.ThrowIfNull(driverNamespace);

        var allSources = new List<VerdandiSourceModule>(NetworkPersistenceAndStdlibModules)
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
            throw new InvalidOperationException($"Native network compilation failed:{Environment.NewLine}{summary}");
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
            throw new InvalidOperationException($"Native network linking failed:{Environment.NewLine}{summary}");
        }

        return linked;
    }

    private static string LoadEmbedded(string resourceName)
    {
        var assembly = typeof(NativeNetworkCatalog).GetTypeInfo().Assembly;
        using var stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Missing embedded native network source '{resourceName}'.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
