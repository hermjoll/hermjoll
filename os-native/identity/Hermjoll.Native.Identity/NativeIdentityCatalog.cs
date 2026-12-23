using System.Reflection;
using Hermjoll.Native.Tcb;
using Laeradr.Isa.Asm;
using Laeradr.Isa.Codec;
using Laeradr.Isa.Model;
using Laeradr.Isa.Validator;
using Verdandi.Compiler;
using Verdandi.Compiler.Linking;
using Verdandi.Stdlib;

namespace Hermjoll.Native.Identity;

/// <summary>
/// Thin build/packaging catalog exposing the pure native Verdandi (<c>.vrd</c>) three-tier identity,
/// <c>Argon2id</c> Vault Gate, and online/offline introduction modules (<c>id/hw_bridge</c>,
/// <c>id/hierarchy</c>, <c>id/vault_gate</c>, <c>id/introductions</c>) plus the unprivileged
/// <c>id_dma_bridge.lasm</c> status-preserving SEND adapter.
/// Contains ZERO C# identity policy and ZERO references to <c>Hermjoll.OS.*</c> or <c>Hermjoll.Network.*</c>.
/// </summary>
public static class NativeIdentityCatalog
{
    public const string HwBridgeNamespace = "id/hw_bridge";
    public const string HierarchyNamespace = "id/hierarchy";
    public const string VaultGateNamespace = "id/vault_gate";
    public const string IntroductionsNamespace = "id/introductions";
    public const string ComplianceEpochNamespace = "id/compliance_epoch";
    public const string DmaBridgeModuleName = "id_dma_bridge";

    private static readonly Lazy<string> LazyHwBridge = new(() => LoadEmbedded("Hermjoll.Native.Identity.Sources.id_hw_bridge.vrd"));
    private static readonly Lazy<string> LazyHierarchy = new(() => LoadEmbedded("Hermjoll.Native.Identity.Sources.id_hierarchy.vrd"));
    private static readonly Lazy<string> LazyVaultGate = new(() => LoadEmbedded("Hermjoll.Native.Identity.Sources.id_vault_gate.vrd"));
    private static readonly Lazy<string> LazyIntroductions = new(() => LoadEmbedded("Hermjoll.Native.Identity.Sources.id_introductions.vrd"));
    private static readonly Lazy<string> LazyComplianceEpoch = new(() => LoadEmbedded("Hermjoll.Native.Identity.Sources.id_compliance_epoch.vrd"));
    private static readonly Lazy<string> LazyDmaBridgeLasm = new(() => LoadEmbedded("Hermjoll.Native.Identity.Sources.id_dma_bridge.lasm"));
    private static readonly Lazy<LbcModuleInput> LazyDmaBridgeBundle = new(BuildDmaBridgeBundle);

    public static string HwBridgeSource => LazyHwBridge.Value;

    public static string HierarchySource => LazyHierarchy.Value;

    public static string VaultGateSource => LazyVaultGate.Value;

    public static string IntroductionsSource => LazyIntroductions.Value;

    public static string ComplianceEpochSource => LazyComplianceEpoch.Value;

    public static string DmaBridgeLasmSource => LazyDmaBridgeLasm.Value;

    public static LbcModuleInput DmaBridgeBundle => LazyDmaBridgeBundle.Value;

    public static IReadOnlyList<VerdandiSourceModule> IdentityModules =>
    [
        new VerdandiSourceModule(HwBridgeNamespace, HwBridgeSource, "id_hw_bridge.vrd", AllowExternLasm: true, LbcBundleKind.VerdandiService),
        new VerdandiSourceModule(HierarchyNamespace, HierarchySource, "id_hierarchy.vrd", AllowExternLasm: false, LbcBundleKind.VerdandiService),
        new VerdandiSourceModule(VaultGateNamespace, VaultGateSource, "id_vault_gate.vrd", AllowExternLasm: false, LbcBundleKind.VerdandiService),
        new VerdandiSourceModule(IntroductionsNamespace, IntroductionsSource, "id_introductions.vrd", AllowExternLasm: false, LbcBundleKind.VerdandiService),
        new VerdandiSourceModule(ComplianceEpochNamespace, ComplianceEpochSource, "id_compliance_epoch.vrd", AllowExternLasm: false, LbcBundleKind.VerdandiService),
    ];

    public static IReadOnlyList<VerdandiSourceModule> IdentityAndStdlibModules =>
    [
        .. VerdandiStdlibCatalog.AllModules,
        .. IdentityModules,
    ];

    /// <summary>
    /// Compiles a custom Verdandi driver module together with <c>Hermjoll.Native.Identity</c> +
    /// <c>Verdandi.Stdlib</c>, validates every module strictly with unprivileged <see cref="IsaValidator"/>,
    /// and links with <c>tcb_core.lasm</c> + <c>id_dma_bridge.lasm</c> into a single executable <c>.lbc</c> container.
    /// </summary>
    public static LbcLinkResult CompileAndLinkWithIdentity(
        string driverSource,
        string driverNamespace = "id_driver",
        IReadOnlyList<string>? extraRootTemplates = null,
        bool eliminateDeadTemplates = true)
    {
        ArgumentNullException.ThrowIfNull(driverSource);
        ArgumentNullException.ThrowIfNull(driverNamespace);

        var allSources = new List<VerdandiSourceModule>(IdentityAndStdlibModules)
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
            throw new InvalidOperationException($"Native identity compilation failed:{Environment.NewLine}{summary}");
        }

        var tcb = NativeTcbCatalog.CoreBundle;
        var dmaBridge = DmaBridgeBundle;
        var inputs = new List<LbcModuleInput>(compiled.TopologicalOrder.Count + 2)
        {
            new(NativeTcbCatalog.TcbModuleName, tcb.Container, tcb.ContentHash, LbcBundleKind.TcbLasm),
            dmaBridge,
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
                throw new InvalidOperationException($"Unprivileged identity module '{ns}' failed IsaValidator: {summary}");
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
            throw new InvalidOperationException($"Native identity linking failed:{Environment.NewLine}{summary}");
        }

        return linked;
    }

    private static LbcModuleInput BuildDmaBridgeBundle()
    {
        var assembled = LasmAssembler.Assemble(DmaBridgeLasmSource);
        if (!assembled.IsSuccess || assembled.Value is null)
        {
            var summary = string.Join(Environment.NewLine, assembled.Diagnostics.Select(static d => $"{d.Code}: {d.Message}"));
            throw new InvalidOperationException($"Failed to assemble id_dma_bridge.lasm:{Environment.NewLine}{summary}");
        }

        var container = assembled.Value;
        // Strictly unprivileged: ZERO CAP literals permitted!
        var validated = IsaValidator.Validate(
            container,
            new ValidationOptions(VerifyContentHashes: true, AllowPrivilegedCapConstruction: false));
        if (!validated.IsSuccess)
        {
            var summary = string.Join("; ", validated.Diagnostics.Select(static d => $"{d.Code}: {d.Message}"));
            throw new InvalidOperationException($"id_dma_bridge.lasm failed unprivileged IsaValidator: {summary}");
        }

        var encoded = LbcCodec.Encode(container);
        if (!encoded.IsSuccess || encoded.Value is null)
        {
            var summary = string.Join("; ", encoded.Diagnostics.Select(static d => $"{d.Code}: {d.Message}"));
            throw new InvalidOperationException($"id_dma_bridge.lasm failed LbcCodec.Encode: {summary}");
        }

        var hash = ContentHash.ComputeSha256(encoded.Value);
        return new LbcModuleInput(DmaBridgeModuleName, container, hash, LbcBundleKind.VerdandiService);
    }

    private static string LoadEmbedded(string resourceName)
    {
        var assembly = typeof(NativeIdentityCatalog).GetTypeInfo().Assembly;
        using var stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Missing embedded native identity source '{resourceName}'.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
