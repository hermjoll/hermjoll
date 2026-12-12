using System.Reflection;
using Hermjoll.Native.Identity;
using Hermjoll.Native.Tcb;
using Laeradr.Isa.Validator;
using Verdandi.Compiler;
using Verdandi.Compiler.Linking;
using Verdandi.Stdlib;

namespace Hermjoll.Native.Payments;

/// <summary>
/// Thin build/packaging catalog exposing the pure native Verdandi (<c>.vrd</c>) micro-Joule
/// <c>EnergyCredit</c> ledger, notional content-viewing royalty meter, and bidirectional
/// <c>"HVCH"</c> <c>PaymentVoucher</c> channel modules (<c>pay/energy_ledger</c>, <c>pay/royalty_channels</c>).
/// Contains ZERO C# payment logic and ZERO references to <c>Hermjoll.OS.*</c> or <c>Hermjoll.Network.*</c>.
/// </summary>
public static class NativePaymentsCatalog
{
    public const string EnergyLedgerNamespace = "pay/energy_ledger";
    public const string RoyaltyChannelsNamespace = "pay/royalty_channels";

    private static readonly Lazy<string> LazyEnergyLedger = new(() => LoadEmbedded("Hermjoll.Native.Payments.Sources.pay_energy_ledger.vrd"));
    private static readonly Lazy<string> LazyRoyaltyChannels = new(() => LoadEmbedded("Hermjoll.Native.Payments.Sources.pay_royalty_channels.vrd"));

    public static string EnergyLedgerSource => LazyEnergyLedger.Value;

    public static string RoyaltyChannelsSource => LazyRoyaltyChannels.Value;

    public static IReadOnlyList<VerdandiSourceModule> PaymentModules =>
    [
        new VerdandiSourceModule(EnergyLedgerNamespace, EnergyLedgerSource, "pay_energy_ledger.vrd", AllowExternLasm: false, LbcBundleKind.VerdandiService),
        new VerdandiSourceModule(RoyaltyChannelsNamespace, RoyaltyChannelsSource, "pay_royalty_channels.vrd", AllowExternLasm: false, LbcBundleKind.VerdandiService),
    ];

    public static IReadOnlyList<VerdandiSourceModule> AllIdPayAndStdlibModules =>
    [
        .. VerdandiStdlibCatalog.AllModules,
        .. NativeIdentityCatalog.IdentityModules,
        .. PaymentModules,
    ];

    /// <summary>
    /// Compiles a custom Verdandi driver module together with <c>Hermjoll.Native.Payments</c> +
    /// <c>Hermjoll.Native.Identity</c> + <c>Verdandi.Stdlib</c>, validates every module strictly
    /// with unprivileged <see cref="IsaValidator"/>, and links with <c>tcb_core.lasm</c> +
    /// <c>id_dma_bridge.lasm</c> into a single executable <c>.lbc</c> container.
    /// </summary>
    public static LbcLinkResult CompileAndLinkWithIdPay(
        string driverSource,
        string driverNamespace = "idpay_driver",
        IReadOnlyList<string>? extraRootTemplates = null,
        bool eliminateDeadTemplates = true)
    {
        ArgumentNullException.ThrowIfNull(driverSource);
        ArgumentNullException.ThrowIfNull(driverNamespace);

        var allSources = new List<VerdandiSourceModule>(AllIdPayAndStdlibModules)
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
            throw new InvalidOperationException($"Native identity/payments compilation failed:{Environment.NewLine}{summary}");
        }

        var tcb = NativeTcbCatalog.CoreBundle;
        var dmaBridge = NativeIdentityCatalog.DmaBridgeBundle;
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
                throw new InvalidOperationException($"Unprivileged module '{ns}' failed IsaValidator: {summary}");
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
            throw new InvalidOperationException($"Native identity/payments linking failed:{Environment.NewLine}{summary}");
        }

        return linked;
    }

    private static string LoadEmbedded(string resourceName)
    {
        var assembly = typeof(NativePaymentsCatalog).GetTypeInfo().Assembly;
        using var stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Missing embedded native payments source '{resourceName}'.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
