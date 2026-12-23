using System.Reflection;
using Hermjoll.Native.Identity;
using Hermjoll.Native.Tcb;
using Laeradr.Isa.Asm;
using Laeradr.Isa.Codec;
using Laeradr.Isa.Model;
using Laeradr.Isa.Validator;
using Verdandi.Compiler;
using Verdandi.Compiler.Linking;
using Verdandi.Stdlib;

namespace Hermjoll.Native.UxShell;

/// <summary>
/// Thin build/packaging catalog exposing the pure native Verdandi (<c>.vrd</c>) 3D UX Shell,
/// Input Router, HVGF Typography Engine, and H3DC v1 Compositor modules (<c>ux/hw_bridge</c>,
/// <c>ux/scene_graph</c>, <c>ux/input_router</c>, <c>ux/hvgf_typography</c>, <c>ux/h3dc_compositor</c>).
/// Contains ZERO C# UX/compositor policy and ZERO references to <c>Hermjoll.OS.*</c> or <c>Hermjoll.Network.*</c>.
/// </summary>
public static class NativeUxShellCatalog
{
    public const string HwBridgeNamespace = "ux/hw_bridge";
    public const string SceneGraphNamespace = "ux/scene_graph";
    public const string InputRouterNamespace = "ux/input_router";
    public const string HvgfTypographyNamespace = "ux/hvgf_typography";
    public const string H3dcCompositorNamespace = "ux/h3dc_compositor";
    public const string GovernanceDisclosureNamespace = "ux/governance_disclosure";
    public const string IoBridgeModuleName = "ux_io_bridge";

    private static readonly Lazy<string> LazyHwBridge = new(() => LoadEmbedded("Hermjoll.Native.UxShell.Sources.ux_hw_bridge.vrd"));
    private static readonly Lazy<string> LazySceneGraph = new(() => LoadEmbedded("Hermjoll.Native.UxShell.Sources.ux_scene_graph.vrd"));
    private static readonly Lazy<string> LazyInputRouter = new(() => LoadEmbedded("Hermjoll.Native.UxShell.Sources.ux_input_router.vrd"));
    private static readonly Lazy<string> LazyHvgfTypography = new(() => LoadEmbedded("Hermjoll.Native.UxShell.Sources.ux_hvgf_typography.vrd"));
    private static readonly Lazy<string> LazyH3dcCompositor = new(() => LoadEmbedded("Hermjoll.Native.UxShell.Sources.ux_h3dc_compositor.vrd"));
    private static readonly Lazy<string> LazyGovernanceDisclosure = new(() => LoadEmbedded("Hermjoll.Native.UxShell.Sources.ux_governance_disclosure.vrd"));
    private static readonly Lazy<string> LazyIoBridgeLasm = new(() => LoadEmbedded("Hermjoll.Native.UxShell.Sources.ux_io_bridge.lasm"));
    private static readonly Lazy<LbcModuleInput> LazyIoBridgeBundle = new(BuildIoBridgeBundle);

    public static string HwBridgeSource => LazyHwBridge.Value;

    public static string SceneGraphSource => LazySceneGraph.Value;

    public static string InputRouterSource => LazyInputRouter.Value;

    public static string HvgfTypographySource => LazyHvgfTypography.Value;

    public static string H3dcCompositorSource => LazyH3dcCompositor.Value;

    public static string GovernanceDisclosureSource => LazyGovernanceDisclosure.Value;

    public static string IoBridgeLasmSource => LazyIoBridgeLasm.Value;

    public static LbcModuleInput IoBridgeBundle => LazyIoBridgeBundle.Value;

    public static IReadOnlyList<VerdandiSourceModule> UxShellModules =>
    [
        new VerdandiSourceModule(HwBridgeNamespace, HwBridgeSource, "ux_hw_bridge.vrd", AllowExternLasm: true, LbcBundleKind.VerdandiService),
        new VerdandiSourceModule(SceneGraphNamespace, SceneGraphSource, "ux_scene_graph.vrd", AllowExternLasm: false, LbcBundleKind.VerdandiService),
        new VerdandiSourceModule(InputRouterNamespace, InputRouterSource, "ux_input_router.vrd", AllowExternLasm: false, LbcBundleKind.VerdandiService),
        new VerdandiSourceModule(HvgfTypographyNamespace, HvgfTypographySource, "ux_hvgf_typography.vrd", AllowExternLasm: false, LbcBundleKind.VerdandiService),
        new VerdandiSourceModule(H3dcCompositorNamespace, H3dcCompositorSource, "ux_h3dc_compositor.vrd", AllowExternLasm: false, LbcBundleKind.VerdandiService),
        new VerdandiSourceModule(GovernanceDisclosureNamespace, GovernanceDisclosureSource, "ux_governance_disclosure.vrd", AllowExternLasm: false, LbcBundleKind.VerdandiService),
    ];

    public static IReadOnlyList<VerdandiSourceModule> UxShellAndStdlibModules =>
    [
        .. VerdandiStdlibCatalog.AllModules,
        .. UxShellModules,
    ];

    /// <summary>
    /// Compiles a Verdandi driver module together with <c>Hermjoll.Native.UxShell</c> +
    /// <c>Verdandi.Stdlib</c>, validates every module strictly with unprivileged <see cref="IsaValidator"/>
    /// (<c>AllowPrivilegedCapConstruction = false</c>), and links with <c>tcb_core.lasm</c> +
    /// <c>id_dma_bridge.lasm</c> into a single executable <c>.lbc</c> container.
    /// </summary>
    public static LbcLinkResult CompileAndLinkWithUxShell(
        string driverSource,
        string driverNamespace = "ux_driver",
        IReadOnlyList<string>? extraRootTemplates = null,
        bool eliminateDeadTemplates = true)
    {
        ArgumentNullException.ThrowIfNull(driverSource);
        ArgumentNullException.ThrowIfNull(driverNamespace);

        var allSources = new List<VerdandiSourceModule>(UxShellAndStdlibModules)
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
            throw new InvalidOperationException($"Native UX shell compilation failed:{Environment.NewLine}{summary}");
        }

        var tcb = NativeTcbCatalog.CoreBundle;
        var dmaBridge = NativeIdentityCatalog.DmaBridgeBundle;
        var uxIoBridge = IoBridgeBundle;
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
                throw new InvalidOperationException($"Unprivileged UX shell module '{ns}' failed IsaValidator: {summary}");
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
            throw new InvalidOperationException($"Native UX shell linking failed:{Environment.NewLine}{summary}");
        }

        return linked;
    }

    private static LbcModuleInput BuildIoBridgeBundle()
    {
        var assembled = LasmAssembler.Assemble(IoBridgeLasmSource);
        if (!assembled.IsSuccess || assembled.Value is null)
        {
            var summary = string.Join(Environment.NewLine, assembled.Diagnostics.Select(static d => $"{d.Code}: {d.Message}"));
            throw new InvalidOperationException($"Failed to assemble ux_io_bridge.lasm:{Environment.NewLine}{summary}");
        }

        var container = assembled.Value;
        // Strictly unprivileged: ZERO CAP literals permitted!
        var validated = IsaValidator.Validate(
            container,
            new ValidationOptions(VerifyContentHashes: true, AllowPrivilegedCapConstruction: false));
        if (!validated.IsSuccess)
        {
            var summary = string.Join("; ", validated.Diagnostics.Select(static d => $"{d.Code}: {d.Message}"));
            throw new InvalidOperationException($"ux_io_bridge.lasm failed unprivileged IsaValidator: {summary}");
        }

        var encoded = LbcCodec.Encode(container);
        if (!encoded.IsSuccess || encoded.Value is null)
        {
            var summary = string.Join("; ", encoded.Diagnostics.Select(static d => $"{d.Code}: {d.Message}"));
            throw new InvalidOperationException($"ux_io_bridge.lasm failed LbcCodec.Encode: {summary}");
        }

        var hash = ContentHash.ComputeSha256(encoded.Value);
        return new LbcModuleInput(IoBridgeModuleName, container, hash, LbcBundleKind.VerdandiService);
    }

    private static string LoadEmbedded(string resourceName)
    {
        var assembly = typeof(NativeUxShellCatalog).GetTypeInfo().Assembly;
        using var stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Missing embedded native UX shell source '{resourceName}'.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
