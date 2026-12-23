using System.Collections.Immutable;
using System.Reflection;
using Hermjoll.Native.Tcb;
using Laeradr.Isa.Codec;
using Laeradr.Isa.Model;
using Laeradr.Isa.Validator;
using Verdandi.Compiler;
using Verdandi.Compiler.Linking;
using Verdandi.Stdlib;

namespace Hermjoll.Native.Microkernel;

/// <summary>
/// Compiled native Verdandi microkernel bundle set linked against the Tier-0 <c>.lasm</c> TCB
/// and packaged into a PQ-signed <c>"HNBI"</c> v1 boot image.
/// Contains ZERO C# microkernel policy — strictly compiles/links native <c>.vrd</c> + <c>.lasm</c>.
/// </summary>
public sealed record CompiledNativeMicrokernel(
    VerdandiProjectCompileResult ProjectResult,
    LbcLinkResult LinkedSingleContainer,
    ImmutableArray<HnbiBundlePayload> MultiBundles,
    HbmfBootManifest BootManifest,
    ReadOnlyMemory<byte> SignedHnbiImage);

/// <summary>
/// Thin build/packaging catalog exposing the 5 pure native Verdandi (<c>.vrd</c>) microkernel modules
/// (<c>kernel/cap_table</c>, <c>kernel/scheduler</c>, <c>kernel/compartment</c>, <c>kernel/supervisor</c>,
/// <c>kernel/boot</c>), compiling them with <see cref="VerdandiCompiler.CompileProject"/> alongside
/// <see cref="VerdandiStdlibCatalog"/>, linking them with <see cref="NativeTcbCatalog.CoreBundle"/> via
/// <see cref="LbcLinker"/>, and signing an <c>"HNBI"</c>/<c>"HBMF"</c> native boot image.
/// </summary>
public static class NativeMicrokernelCatalog
{
    public const string CapTableNamespace = "kernel/cap_table";
    public const string SchedulerNamespace = "kernel/scheduler";
    public const string CompartmentNamespace = "kernel/compartment";
    public const string SupervisorNamespace = "kernel/supervisor";
    public const string BootServiceNamespace = "kernel/boot";
    public const string LegalCapNamespace = "kernel/legal_cap";

    private static readonly Lazy<string> LazyCapTable = new(() => LoadEmbedded("Hermjoll.Native.Microkernel.Sources.kernel_cap_table.vrd"));
    private static readonly Lazy<string> LazyScheduler = new(() => LoadEmbedded("Hermjoll.Native.Microkernel.Sources.kernel_scheduler.vrd"));
    private static readonly Lazy<string> LazyCompartment = new(() => LoadEmbedded("Hermjoll.Native.Microkernel.Sources.kernel_compartment.vrd"));
    private static readonly Lazy<string> LazySupervisor = new(() => LoadEmbedded("Hermjoll.Native.Microkernel.Sources.kernel_supervisor.vrd"));
    private static readonly Lazy<string> LazyBootService = new(() => LoadEmbedded("Hermjoll.Native.Microkernel.Sources.kernel_boot_service.vrd"));
    private static readonly Lazy<string> LazyLegalCap = new(() => LoadEmbedded("Hermjoll.Native.Microkernel.Sources.kernel_legal_cap.vrd"));

    public static string CapTableSource => LazyCapTable.Value;

    public static string SchedulerSource => LazyScheduler.Value;

    public static string CompartmentSource => LazyCompartment.Value;

    public static string SupervisorSource => LazySupervisor.Value;

    public static string BootServiceSource => LazyBootService.Value;

    public static string LegalCapSource => LazyLegalCap.Value;

    public static IReadOnlyList<VerdandiSourceModule> KernelModules =>
    [
        new VerdandiSourceModule(CapTableNamespace, CapTableSource, "kernel_cap_table.vrd", AllowExternLasm: false, LbcBundleKind.VerdandiService),
        new VerdandiSourceModule(SchedulerNamespace, SchedulerSource, "kernel_scheduler.vrd", AllowExternLasm: false, LbcBundleKind.VerdandiService),
        new VerdandiSourceModule(CompartmentNamespace, CompartmentSource, "kernel_compartment.vrd", AllowExternLasm: false, LbcBundleKind.VerdandiService),
        new VerdandiSourceModule(SupervisorNamespace, SupervisorSource, "kernel_supervisor.vrd", AllowExternLasm: false, LbcBundleKind.VerdandiService),
        new VerdandiSourceModule(BootServiceNamespace, BootServiceSource, "kernel_boot_service.vrd", AllowExternLasm: false, LbcBundleKind.VerdandiService),
        new VerdandiSourceModule(LegalCapNamespace, LegalCapSource, "kernel_legal_cap.vrd", AllowExternLasm: false, LbcBundleKind.VerdandiService),
    ];

    public static IReadOnlyList<VerdandiSourceModule> KernelAndStdlibModules =>
    [
        .. VerdandiStdlibCatalog.AllModules,
        .. KernelModules,
    ];

    /// <summary>
    /// Compiles a custom Verdandi driver module together with the native microkernel + <c>Verdandi.Stdlib</c>,
    /// and links it with the real Tier-0 <c>tcb_core.lasm</c> bundle into a single executable <c>.lbc</c> container.
    /// </summary>
    public static LbcLinkResult CompileAndLinkWithKernel(
        string driverSource,
        string driverNamespace = "driver",
        IReadOnlyList<string>? extraRootTemplates = null,
        bool eliminateDeadTemplates = true)
    {
        ArgumentNullException.ThrowIfNull(driverSource);
        ArgumentNullException.ThrowIfNull(driverNamespace);

        var allSources = new List<VerdandiSourceModule>(KernelAndStdlibModules)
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
            throw new InvalidOperationException($"Native microkernel driver compilation failed:{Environment.NewLine}{summary}");
        }

        var driverMod = compiled.Modules[driverNamespace];
        var driverVal = IsaValidator.Validate(
            driverMod.Container!,
            new ValidationOptions(VerifyContentHashes: true, AllowPrivilegedCapConstruction: false));
        if (!driverVal.IsSuccess)
        {
            var summary = string.Join("; ", driverVal.Diagnostics.Select(static d => $"{d.Code}: {d.Message}"));
            throw new InvalidOperationException($"Unprivileged driver '{driverNamespace}' failed IsaValidator: {summary}");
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
            throw new InvalidOperationException($"Native microkernel linking failed:{Environment.NewLine}{summary}");
        }

        return linked;
    }

    /// <summary>
    /// Compiles all 5 native Verdandi microkernel modules + <c>Verdandi.Stdlib</c>, links with <c>tcb_core.lasm</c>,
    /// and builds a PQ-signed <c>"HNBI"</c>/<c>"HBMF"</c> boot image ready for <see cref="NativeBootRom.BootOnChip"/>.
    /// </summary>
    public static CompiledNativeMicrokernel BuildBootImage(
        NativeBootSigningKeyPair signingKey,
        ulong bootRollbackEpoch = 1,
        IReadOnlyList<HnbiAssetPayload>? assets = null)
    {
        ArgumentNullException.ThrowIfNull(signingKey);

        var compiled = VerdandiCompiler.CompileProject(
            KernelAndStdlibModules,
            options: new CompilerOptions(ValidateOutput: true),
            entryNamespace: BootServiceNamespace,
            linkSingleContainer: false);

        if (compiled.HasErrors)
        {
            var summary = string.Join(Environment.NewLine, compiled.Diagnostics.Select(static d => $"{d.Code} ({d.SourcePath}:{d.Line}): {d.Message}"));
            throw new InvalidOperationException($"Native microkernel compilation failed:{Environment.NewLine}{summary}");
        }

        var tcb = NativeTcbCatalog.CoreBundle;
        var linkInputs = new List<LbcModuleInput>(compiled.TopologicalOrder.Count + 1)
        {
            new(NativeTcbCatalog.TcbModuleName, tcb.Container, tcb.ContentHash, LbcBundleKind.TcbLasm),
        };
        var bundles = ImmutableArray.CreateBuilder<HnbiBundlePayload>(compiled.TopologicalOrder.Count + 2);
        bundles.Add(new HnbiBundlePayload(HnbiBundleKind.TcbLasm, tcb.LbcBytes, tcb.ContentHash));

        foreach (var ns in compiled.TopologicalOrder)
        {
            var mod = compiled.Modules[ns];
            // Enforce unprivileged IsaValidator on every non-TCB Verdandi module.
            var val = IsaValidator.Validate(mod.Container!, new ValidationOptions(VerifyContentHashes: true, AllowPrivilegedCapConstruction: false));
            if (!val.IsSuccess)
            {
                var summary = string.Join("; ", val.Diagnostics.Select(static d => $"{d.Code}: {d.Message}"));
                throw new InvalidOperationException($"Unprivileged Verdandi module '{ns}' failed IsaValidator: {summary}");
            }

            linkInputs.Add(new LbcModuleInput(ns, mod.Container!, mod.ContainerHash, LbcBundleKind.VerdandiService));
            bundles.Add(new HnbiBundlePayload(HnbiBundleKind.VerdandiService, mod.LbcBytes, mod.ContainerHash));
        }

        // Also build a linked container exporting all boot-service entrypoints for single-bundle execution.
        var linked = LbcLinker.LinkSingleContainer(
            linkInputs,
            options: new LbcLinkOptions(
                RootTemplateNames:
                [
                    "BootMain",
                    "RunStage2ServiceBringUp",
                    "QueryHardwareBootState",
                    "ExerciseBufferCapDma",
                    "ExerciseCapAttenuation",
                    "ExerciseAttenuatedDeviceSend",
                    "ExerciseDoubleAttenuate",
                ],
                EntryModuleName: BootServiceNamespace,
                EliminateDeadTemplates: true,
                ValidateOutput: true,
                AllowPrivilegedCapConstruction: false));

        if (linked.HasErrors || linked.Container is null)
        {
            var summary = string.Join(Environment.NewLine, linked.Diagnostics.Select(static d => $"{d.Code}: {d.Message}"));
            throw new InvalidOperationException($"Native microkernel link failed:{Environment.NewLine}{summary}");
        }

        var linkedBundleHash = linked.ContainerHash;
        bundles.Add(new HnbiBundlePayload(HnbiBundleKind.VerdandiService, linked.LbcBytes, linkedBundleHash));

        var multiBundles = bundles.MoveToImmutable();
        var rootBudget = new HbmfBudgetSlice(
            StepsPerEpoch: 1_000_000,
            MaxNodeSlots: 32_768,
            MaxBufferBytes: 64UL * 1024 * 1024,
            MaxActors: 64,
            MaxMailboxMsgs: 256,
            PriorityClass: 0,
            TilePlacement: 0,
            TileMask: ulong.MaxValue);

        var services = ImmutableArray.Create(
            new HbmfServiceEntry("RootMicrokernel", linkedBundleHash, rootBudget, DeviceGrantsMask: 0x0003u, RestartPolicy: 0, PriorityClass: 0),
            new HbmfServiceEntry("CapTableService", compiled.Modules[CapTableNamespace].ContainerHash, rootBudget with { StepsPerEpoch = 100_000, PriorityClass = 0, TileMask = 0x0000_0000_0000_000Eu }, DeviceGrantsMask: 0, RestartPolicy: 0, PriorityClass: 0),
            new HbmfServiceEntry("SchedulerService", compiled.Modules[SchedulerNamespace].ContainerHash, rootBudget with { StepsPerEpoch = 100_000, PriorityClass = 0, TileMask = 0x0000_0000_0000_000Eu }, DeviceGrantsMask: 0, RestartPolicy: 0, PriorityClass: 0),
            new HbmfServiceEntry("CompartmentService", compiled.Modules[CompartmentNamespace].ContainerHash, rootBudget with { StepsPerEpoch = 100_000, PriorityClass = 0, TileMask = 0x0000_0000_0000_000Eu }, DeviceGrantsMask: 0, RestartPolicy: 0, PriorityClass: 0),
            new HbmfServiceEntry("SupervisorService", compiled.Modules[SupervisorNamespace].ContainerHash, rootBudget with { StepsPerEpoch = 100_000, PriorityClass = 0, TileMask = 0x0000_0000_0000_000Eu }, DeviceGrantsMask: 0, RestartPolicy: 0, PriorityClass: 0));

        var manifest = new HbmfBootManifest(bootRollbackEpoch, services);
        var hnbiBytes = NativeBootImageCodec.BuildSignedBootImage(manifest, multiBundles, assets ?? [], signingKey);
        return new CompiledNativeMicrokernel(compiled, linked, multiBundles, manifest, hnbiBytes);
    }

    private static string LoadEmbedded(string resourceName)
    {
        var assembly = typeof(NativeMicrokernelCatalog).GetTypeInfo().Assembly;
        using var stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Missing embedded native microkernel source '{resourceName}'.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
