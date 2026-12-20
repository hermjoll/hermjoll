using System.Reflection;
using Hermjoll.Native.Identity;
using Hermjoll.Native.Tcb;
using Hermjoll.Native.UxShell;
using Laeradr.Isa.Model;
using Laeradr.Isa.Validator;
using Verdandi.Compiler;
using Verdandi.Compiler.Linking;
using Verdandi.Stdlib;

namespace Hermjoll.Native.Apps;

/// <summary>
/// Thin build/packaging catalog exposing the pure native Verdandi (<c>.vrd</c>) core shell applications
/// (<c>apps/core_shell</c>) and the native Verdandi-in-Verdandi <c>VerdandiMiniCompiler</c>
/// (<c>apps/verdandi_mini_compiler</c>).
/// Contains ZERO C# application/compiler policy and ZERO references to <c>Hermjoll.OS.*</c> or <c>Hermjoll.Network.*</c>.
/// </summary>
public static class NativeAppsCatalog
{
    public const string VerdandiMiniCompilerNamespace = "apps/verdandi_mini_compiler";
    public const string CoreShellNamespace = "apps/core_shell";
    public const string DocsContactsAnnotationsNamespace = "apps/docs_contacts_annotations";
    public const string SystemDirectoryNamespace = "apps/system_directory";

    private static readonly Lazy<string> LazyMiniCompiler = new(() => LoadEmbedded("Hermjoll.Native.Apps.Sources.app_verdandi_mini_compiler.vrd"));
    private static readonly Lazy<string> LazyCoreShell = new(() => LoadEmbedded("Hermjoll.Native.Apps.Sources.app_core_shell.vrd"));
    private static readonly Lazy<string> LazyDocsContactsAnnotations = new(() => LoadEmbedded("Hermjoll.Native.Apps.Sources.app_docs_contacts_annotations.vrd"));
    private static readonly Lazy<string> LazySystemDirectory = new(() => LoadEmbedded("Hermjoll.Native.Apps.Sources.app_system_directory.vrd"));

    public static string VerdandiMiniCompilerSource => LazyMiniCompiler.Value;

    public static string CoreShellSource => LazyCoreShell.Value;

    public static string DocsContactsAnnotationsSource => LazyDocsContactsAnnotations.Value;

    public static string SystemDirectorySource => LazySystemDirectory.Value;

    public static IReadOnlyList<VerdandiSourceModule> AppModules =>
    [
        new VerdandiSourceModule(VerdandiMiniCompilerNamespace, VerdandiMiniCompilerSource, "app_verdandi_mini_compiler.vrd", AllowExternLasm: false, LbcBundleKind.App),
        new VerdandiSourceModule(CoreShellNamespace, CoreShellSource, "app_core_shell.vrd", AllowExternLasm: false, LbcBundleKind.App),
        new VerdandiSourceModule(DocsContactsAnnotationsNamespace, DocsContactsAnnotationsSource, "app_docs_contacts_annotations.vrd", AllowExternLasm: false, LbcBundleKind.App),
        new VerdandiSourceModule(SystemDirectoryNamespace, SystemDirectorySource, "app_system_directory.vrd", AllowExternLasm: false, LbcBundleKind.App),
    ];

    public static IReadOnlyList<VerdandiSourceModule> AllUxAndAppModules =>
    [
        .. VerdandiStdlibCatalog.AllModules,
        .. NativeUxShellCatalog.UxShellModules,
        .. AppModules,
    ];

    /// <summary>
    /// Compiles a Verdandi driver module together with <c>Hermjoll.Native.Apps</c> +
    /// <c>Hermjoll.Native.UxShell</c> + <c>Verdandi.Stdlib</c>, validates every module strictly with
    /// unprivileged <see cref="IsaValidator"/> (<c>AllowPrivilegedCapConstruction = false</c>),
    /// and links with <c>tcb_core.lasm</c> + <c>id_dma_bridge.lasm</c> into a single executable <c>.lbc</c> container.
    /// </summary>
    public static LbcLinkResult CompileAndLinkWithApps(
        string driverSource,
        string driverNamespace = "apps_driver",
        IReadOnlyList<string>? extraRootTemplates = null,
        bool eliminateDeadTemplates = true)
    {
        ArgumentNullException.ThrowIfNull(driverSource);
        ArgumentNullException.ThrowIfNull(driverNamespace);

        var allSources = new List<VerdandiSourceModule>(AllUxAndAppModules)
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
            throw new InvalidOperationException($"Native UX apps compilation failed:{Environment.NewLine}{summary}");
        }

        var tcb = NativeTcbCatalog.CoreBundle;
        var dmaBridge = NativeIdentityCatalog.DmaBridgeBundle;
        var uxIoBridge = NativeUxShellCatalog.IoBridgeBundle;
        var inputs = new List<LbcModuleInput>(compiled.TopologicalOrder.Count + 3)
        {
            new(NativeTcbCatalog.TcbModuleName, tcb.Container, tcb.ContentHash, LbcBundleKind.TcbLasm),
            dmaBridge,
            uxIoBridge,
        };

        foreach (var ns in compiled.TopologicalOrder)
        {
            var mod = compiled.Modules[ns];
            var val = IsaValidator.Validate(
                mod.Container!,
                new ValidationOptions(VerifyContentHashes: true, AllowPrivilegedCapConstruction: false));
            if (!val.IsSuccess)
            {
                var summary = string.Join("; ", val.Diagnostics.Select(static d => $"{d.Code}: {d.Message}"));
                throw new InvalidOperationException($"Unprivileged app/UX module '{ns}' failed IsaValidator: {summary}");
            }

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
            throw new InvalidOperationException($"Native UX apps linking failed:{Environment.NewLine}{summary}");
        }

        return linked;
    }

    private static string LoadEmbedded(string resourceName)
    {
        var assembly = typeof(NativeAppsCatalog).GetTypeInfo().Assembly;
        using var stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Missing embedded native app source '{resourceName}'.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
