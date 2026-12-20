using System.Collections.Immutable;
using System.Reflection;
using Hermjoll.Native.Apps;
using Hermjoll.Native.Identity;
using Hermjoll.Native.Microkernel;
using Hermjoll.Native.Network;
using Hermjoll.Native.Payments;
using Hermjoll.Native.Persistence;
using Hermjoll.Native.Tcb;
using Hermjoll.Native.UxShell;
using Laeradr.Isa.Codec;
using Laeradr.Isa.Model;
using Laeradr.Isa.Validator;
using Verdandi.Compiler;
using Verdandi.Compiler.Linking;
using Verdandi.Stdlib;

namespace Hermjoll.Native.BootImage;

/// <summary>
/// Complete compiled, linked, validated, and PQ-signed native HermjollOS <c>"HNBI"</c> v1 boot image.
/// </summary>
public sealed record BuiltNativeBootImage(
    ReadOnlyMemory<byte> SignedHnbiBytes,
    NativeBootTrustAnchor TrustAnchor,
    HbmfBootManifest Manifest,
    ImmutableArray<HnbiBundlePayload> Bundles,
    ImmutableArray<HnbiAssetPayload> Assets,
    ContentHash RuntimeBundleHash,
    LaeradrContainer LinkedRuntimeContainer);

/// <summary>
/// Offline build pipeline compiling 100% of native HermjollOS (<c>Verdandi.Stdlib</c>,
/// <c>Hermjoll.Native.Microkernel</c>, <c>Hermjoll.Native.Persistence</c>, <c>Hermjoll.Native.Network</c>,
/// <c>Hermjoll.Native.Identity</c>, <c>Hermjoll.Native.Payments</c>, <c>Hermjoll.Native.UxShell</c>,
/// <c>Hermjoll.Native.Apps</c>, and <c>boot/os_runtime</c>), validating every non-TCB bundle strictly with
/// unprivileged <see cref="IsaValidator"/> (<c>AllowPrivilegedCapConstruction = false</c>), embedding
/// immutable Noto <c>HVGF</c> font assets, and signing a canonical <c>"HNBI"</c>/<c>"HBMF"</c> boot image
/// with Hybrid Ed25519 + ML-DSA-65 (ADR-002 + SPEC-OS-NATIVE-BOOT Section 2.1).
/// </summary>
public static class NativeOsBootImageBuilder
{
    public const string RuntimeServiceName = "HermjollOsRuntime";
    public const string BootHwBridgeNamespace = "boot/hw_bridge";
    public const string OsRuntimeNamespace = "boot/os_runtime";
    public const string NotoSansAssetId = "NotoSans-Hermjoll.hvgf";
    public const string NotoSansMonoAssetId = "NotoSansMono-Hermjoll.hvgf";
    public const string NotoSansSdfAtlasAssetId = "NotoSans-SdfAtlas.hsdf";
    public const string NotoSansMonoSdfAtlasAssetId = "NotoSansMono-SdfAtlas.hsdf";

    private static readonly Lazy<string> LazyBootHwBridge = new(() => LoadEmbedded("Hermjoll.Native.BootImage.Sources.os_hw_bridge.vrd"));
    private static readonly Lazy<string> LazyOsRuntime = new(() => LoadEmbedded("Hermjoll.Native.BootImage.Sources.os_runtime.vrd"));

    public static string BootHwBridgeSource => LazyBootHwBridge.Value;

    public static string OsRuntimeSource => LazyOsRuntime.Value;

    public static IReadOnlyList<VerdandiSourceModule> AllNativeOsModules =>
    [
        .. VerdandiStdlibCatalog.AllModules,
        .. NativeMicrokernelCatalog.KernelModules,
        .. NativePersistenceCatalog.PersistenceModules,
        .. NativeNetworkCatalog.NetworkModules,
        .. NativeIdentityCatalog.IdentityModules,
        .. NativePaymentsCatalog.PaymentModules,
        .. NativeUxShellCatalog.UxShellModules,
        .. NativeAppsCatalog.AppModules,
        new VerdandiSourceModule(BootHwBridgeNamespace, BootHwBridgeSource, "os_hw_bridge.vrd", AllowExternLasm: true, LbcBundleKind.VerdandiService),
        new VerdandiSourceModule(OsRuntimeNamespace, OsRuntimeSource, "os_runtime.vrd", AllowExternLasm: false, LbcBundleKind.VerdandiService),
    ];

    public static BuiltNativeBootImage BuildSignedImage(
        NativeBootSigningKeyPair? signingKey = null,
        ulong bootRollbackEpoch = 1,
        string? assetsDirectory = null)
    {
        var keyPair = signingKey ?? NativeBootSigningKeyPair.Generate();

        // 1. Compile ALL native Verdandi OS modules in topological order.
        var compiled = VerdandiCompiler.CompileProject(
            AllNativeOsModules,
            options: new CompilerOptions(ValidateOutput: true),
            entryNamespace: OsRuntimeNamespace,
            linkSingleContainer: false);

        if (compiled.HasErrors)
        {
            var summary = string.Join(
                Environment.NewLine,
                compiled.Diagnostics.Select(static d => $"{d.Code} ({d.SourcePath}:{d.Line}): {d.Message}"));
            throw new InvalidOperationException($"Native HermjollOS compilation failed:{Environment.NewLine}{summary}");
        }

        // 2. Validate EVERY compiled Verdandi module strictly unprivileged (AllowPrivilegedCapConstruction = false),
        //    and disambiguate any debug template name collisions across independent sealed subsystems
        //    (preserving exact SHA-256 content-addressed import pinning & template hashes).
        var tcb = NativeTcbCatalog.CoreBundle;
        var dmaBridge = NativeIdentityCatalog.DmaBridgeBundle;
        var uxIoBridge = NativeUxShellCatalog.IoBridgeBundle;
        var qualifiedModules = DisambiguateCrossSubsystemExportNames(
            compiled,
            [tcb.Container, dmaBridge.Container, uxIoBridge.Container]);
        var linkInputs = new List<LbcModuleInput>(compiled.TopologicalOrder.Count + 3)
        {
            new(NativeTcbCatalog.TcbModuleName, tcb.Container, tcb.ContentHash, LbcBundleKind.TcbLasm),
            dmaBridge,
            uxIoBridge,
        };

        foreach (var ns in compiled.TopologicalOrder)
        {
            var (container, containerHash) = qualifiedModules[ns];
            var val = IsaValidator.Validate(
                container,
                new ValidationOptions(VerifyContentHashes: true, AllowPrivilegedCapConstruction: false));
            if (!val.IsSuccess)
            {
                var summary = string.Join("; ", val.Diagnostics.Select(static d => $"{d.Code}: {d.Message}"));
                throw new InvalidOperationException($"Unprivileged module '{ns}' failed IsaValidator: {summary}");
            }

            linkInputs.Add(new LbcModuleInput(ns, container, containerHash, LbcBundleKind.VerdandiService));
        }

        // 3. Link complete native OS runtime bundle with zero privileged CAP literals.
        var linked = LbcLinker.LinkSingleContainer(
            linkInputs,
            options: new LbcLinkOptions(
                RootTemplateNames:
                [
                    "Main",
                    "OsColdBoot",
                    "OsProcessEventAndRender",
                    "BufferCap__Release",
                ],
                EntryModuleName: OsRuntimeNamespace,
                EliminateDeadTemplates: true,
                ValidateOutput: true,
                AllowPrivilegedCapConstruction: false));

        if (linked.HasErrors || linked.Container is null)
        {
            var summary = string.Join(Environment.NewLine, linked.Diagnostics.Select(static d => $"{d.Code}: {d.Message}"));
            throw new InvalidOperationException($"Native HermjollOS linking failed:{Environment.NewLine}{summary}");
        }

        var linkedVal = IsaValidator.Validate(
            linked.Container,
            new ValidationOptions(VerifyContentHashes: true, AllowPrivilegedCapConstruction: false));
        if (!linkedVal.IsSuccess)
        {
            var summary = string.Join("; ", linkedVal.Diagnostics.Select(static d => $"{d.Code}: {d.Message}"));
            throw new InvalidOperationException($"Linked HermjollOsRuntime bundle failed unprivileged IsaValidator: {summary}");
        }

        // 4. Assemble HNBI bundle table: Bundle 0 = Tier-0 TcbLasm, Bundle 1 = linked HermjollOsRuntime,
        //    plus verified per-subsystem bundles enumerated in HBMF.
        var runtimeHash = linked.ContainerHash;
        var microkernelMod = compiled.Modules[NativeMicrokernelCatalog.CompartmentNamespace];
        var persistMod = compiled.Modules[NativePersistenceCatalog.CheckpointNamespace];
        var flipMod = compiled.Modules[NativeNetworkCatalog.FlipRouterNamespace];
        var idMod = compiled.Modules[NativeIdentityCatalog.VaultGateNamespace];
        var uxMod = compiled.Modules[NativeUxShellCatalog.H3dcCompositorNamespace];
        var compilerMod = compiled.Modules[NativeAppsCatalog.VerdandiMiniCompilerNamespace];

        var bundles = ImmutableArray.Create(
            new HnbiBundlePayload(HnbiBundleKind.TcbLasm, tcb.LbcBytes, tcb.ContentHash),
            new HnbiBundlePayload(HnbiBundleKind.VerdandiService, linked.LbcBytes, runtimeHash),
            new HnbiBundlePayload(HnbiBundleKind.VerdandiService, microkernelMod.LbcBytes, microkernelMod.ContainerHash),
            new HnbiBundlePayload(HnbiBundleKind.VerdandiService, persistMod.LbcBytes, persistMod.ContainerHash),
            new HnbiBundlePayload(HnbiBundleKind.VerdandiService, flipMod.LbcBytes, flipMod.ContainerHash),
            new HnbiBundlePayload(HnbiBundleKind.VerdandiService, idMod.LbcBytes, idMod.ContainerHash),
            new HnbiBundlePayload(HnbiBundleKind.VerdandiService, uxMod.LbcBytes, uxMod.ContainerHash),
            new HnbiBundlePayload(HnbiBundleKind.App, compilerMod.LbcBytes, compilerMod.ContainerHash));

        // 5. Embed immutable Noto HVGF font assets directly into the signed HNBI asset directory.
        var assets = LoadFontAssets(assetsDirectory);

        // 6. Build canonical "HBMF" manifest & PQ-sign "HNBI" v1 boot image.
        var rootBudget = new HbmfBudgetSlice(
            StepsPerEpoch: 10_000_000,
            MaxNodeSlots: 65_536,
            MaxBufferBytes: 128UL * 1024 * 1024,
            MaxActors: 64,
            MaxMailboxMsgs: 512,
            PriorityClass: 0,
            TilePlacement: 0,
            TileMask: ulong.MaxValue);

        var services = ImmutableArray.Create(
            new HbmfServiceEntry(RuntimeServiceName, runtimeHash, rootBudget, DeviceGrantsMask: 0x01FFu, RestartPolicy: 0, PriorityClass: 0),
            new HbmfServiceEntry("RootMicrokernel", microkernelMod.ContainerHash, rootBudget with { StepsPerEpoch = 500_000, TileMask = 0x0000_0000_0000_000Fu }, DeviceGrantsMask: 0x0003u, RestartPolicy: 0, PriorityClass: 0),
            new HbmfServiceEntry("PersistenceDaemon", persistMod.ContainerHash, rootBudget with { StepsPerEpoch = 500_000, PriorityClass = 1, TileMask = 0x0000_0000_0000_00F0u }, DeviceGrantsMask: 0x0040u, RestartPolicy: 1, PriorityClass: 1),
            new HbmfServiceEntry("FlipRouter", flipMod.ContainerHash, rootBudget with { StepsPerEpoch = 500_000, PriorityClass = 1, TileMask = 0x0000_0000_0000_0F00u }, DeviceGrantsMask: 0x0130u, RestartPolicy: 1, PriorityClass: 1),
            new HbmfServiceEntry("IdentityAndPayments", idMod.ContainerHash, rootBudget with { StepsPerEpoch = 500_000, PriorityClass = 1, TileMask = 0x0000_0000_0000_F000u }, DeviceGrantsMask: 0x0160u, RestartPolicy: 1, PriorityClass: 1),
            new HbmfServiceEntry("UxShell", uxMod.ContainerHash, rootBudget with { StepsPerEpoch = 2_000_000, PriorityClass = 0, TileMask = 0x0000_0000_FFFF_0000u }, DeviceGrantsMask: 0x008Cu, RestartPolicy: 1, PriorityClass: 0),
            new HbmfServiceEntry("VerdandiMiniCompiler", compilerMod.ContainerHash, rootBudget with { StepsPerEpoch = 1_000_000, PriorityClass = 1, TileMask = 0xFFFF_0000_0000_0000u }, DeviceGrantsMask: 0x0000u, RestartPolicy: 2, PriorityClass: 1));

        var manifest = new HbmfBootManifest(bootRollbackEpoch, services);
        var hnbiBytes = NativeBootImageCodec.BuildSignedBootImage(manifest, bundles, assets, keyPair);
        var trustAnchor = keyPair.CreateTrustAnchor(lastSealedEpoch: bootRollbackEpoch);

        // Fail-closed round-trip self-check before returning.
        var verify = NativeBootImageCodec.VerifyAndParse(hnbiBytes, trustAnchor);
        if (!verify.Succeeded)
        {
            throw new InvalidOperationException($"Signed HNBI image failed self-verification: {verify.ErrorReason}");
        }

        return new BuiltNativeBootImage(
            SignedHnbiBytes: hnbiBytes,
            TrustAnchor: trustAnchor,
            Manifest: manifest,
            Bundles: bundles,
            Assets: assets,
            RuntimeBundleHash: runtimeHash,
            LinkedRuntimeContainer: linked.Container);
    }

    public static void WriteImageAndTrustAnchor(
        BuiltNativeBootImage built,
        string hnbiOutputPath,
        string trustAnchorOutputPath)
    {
        ArgumentNullException.ThrowIfNull(built);
        ArgumentException.ThrowIfNullOrWhiteSpace(hnbiOutputPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(trustAnchorOutputPath);

        EnsureParentDirectory(hnbiOutputPath);
        EnsureParentDirectory(trustAnchorOutputPath);

        File.WriteAllBytes(hnbiOutputPath, built.SignedHnbiBytes.ToArray());
        File.WriteAllBytes(trustAnchorOutputPath, built.TrustAnchor.EncodeForBootBuffer());
    }

    public static string LocateDefaultFontAssetsDirectory()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "os", "ux-shell", "Hermjoll.OS.UxShell", "Assets");
            if (File.Exists(Path.Combine(candidate, NotoSansAssetId)))
            {
                return candidate;
            }

            dir = dir.Parent;
        }

        var cwd = new DirectoryInfo(Environment.CurrentDirectory);
        while (cwd is not null)
        {
            var candidate = Path.Combine(cwd.FullName, "os", "ux-shell", "Hermjoll.OS.UxShell", "Assets");
            if (File.Exists(Path.Combine(candidate, NotoSansAssetId)))
            {
                return candidate;
            }

            cwd = cwd.Parent;
        }

        throw new FileNotFoundException($"Could not locate '{NotoSansAssetId}' in os/ux-shell/Hermjoll.OS.UxShell/Assets/.");
    }

    private static ImmutableArray<HnbiAssetPayload> LoadFontAssets(string? assetsDirectory)
    {
        var dir = string.IsNullOrWhiteSpace(assetsDirectory) ? LocateDefaultFontAssetsDirectory() : assetsDirectory;
        var builder = ImmutableArray.CreateBuilder<HnbiAssetPayload>(4);

        (string HvgfId, string HsdfId)[] fontPairs =
        [
            (NotoSansAssetId, NotoSansSdfAtlasAssetId),
            (NotoSansMonoAssetId, NotoSansMonoSdfAtlasAssetId),
        ];

        var loadedHvgfs = new List<(string HsdfId, byte[] HvgfBytes)>(fontPairs.Length);
        foreach (var (hvgfId, hsdfId) in fontPairs)
        {
            var path = Path.Combine(dir, hvgfId);
            if (!File.Exists(path))
            {
                throw new FileNotFoundException($"Required immutable HVGF font asset '{hvgfId}' not found at '{path}'.", path);
            }

            var bytes = File.ReadAllBytes(path);
            builder.Add(new HnbiAssetPayload(hvgfId, bytes, ContentHash.ComputeSha256(bytes)));
            loadedHvgfs.Add((hsdfId, bytes));
        }

        foreach (var (hsdfId, hvgfBytes) in loadedHvgfs)
        {
            var hsdfBytes = HsdfAtlasBaker.BakeFromHvgfBytes(hvgfBytes);
            builder.Add(new HnbiAssetPayload(hsdfId, hsdfBytes, ContentHash.ComputeSha256(hsdfBytes)));
        }

        return builder.MoveToImmutable();
    }

    private static void EnsureParentDirectory(string filePath)
    {
        var parent = Path.GetDirectoryName(Path.GetFullPath(filePath));
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }
    }

    private static Dictionary<string, (LaeradrContainer Container, ContentHash Hash)> DisambiguateCrossSubsystemExportNames(
        VerdandiProjectCompileResult compiled,
        ReadOnlySpan<LaeradrContainer> preSeededContainers)
    {
        var seenExportHashes = new Dictionary<string, ContentHash>(StringComparer.Ordinal);
        foreach (var preContainer in preSeededContainers)
        {
            foreach (var tpl in preContainer.Templates)
            {
                if (string.IsNullOrEmpty(tpl.Name) || tpl.Name.StartsWith("__", StringComparison.Ordinal))
                {
                    continue;
                }

                var tplHash = tpl.ContentHash != ContentHash.Zero ? tpl.ContentHash : LbcCodec.ComputeTemplateHash(tpl);
                seenExportHashes.TryAdd(tpl.Name, tplHash);
            }
        }
        var hashRemap = new Dictionary<ContentHash, ContentHash>();
        var result = new Dictionary<string, (LaeradrContainer, ContentHash)>(StringComparer.Ordinal);

        foreach (var ns in compiled.TopologicalOrder)
        {
            var mod = compiled.Modules[ns];
            var container = mod.Container!;
            var oldHash = mod.ContainerHash;
            var changed = false;

            // Update any SHA-256 pinned imports whose upstream module had a debug name disambiguated.
            var newImports = container.Imports;
            for (var i = 0; i < container.Imports.Length; i++)
            {
                var imp = container.Imports[i];
                if (imp.Hash != ContentHash.Zero && hashRemap.TryGetValue(imp.Hash, out var mappedHash))
                {
                    if (!changed)
                    {
                        var impBuilder = container.Imports.ToBuilder();
                        impBuilder[i] = imp with { Hash = mappedHash };
                        newImports = impBuilder.MoveToImmutable();
                        changed = true;
                    }
                    else
                    {
                        var impBuilder = newImports.ToBuilder();
                        impBuilder[i] = imp with { Hash = mappedHash };
                        newImports = impBuilder.MoveToImmutable();
                    }
                }
            }

            // Disambiguate any duplicate conflicting debug template names outside the root runtime module.
            var newTemplates = container.Templates;
            var nsTag = ns.Replace('/', '_');
            for (var t = 0; t < container.Templates.Length; t++)
            {
                var tpl = container.Templates[t];
                if (string.IsNullOrEmpty(tpl.Name) || tpl.Name.StartsWith("__", StringComparison.Ordinal))
                {
                    continue;
                }

                var tplHash = tpl.ContentHash != ContentHash.Zero ? tpl.ContentHash : LbcCodec.ComputeTemplateHash(tpl);
                if (seenExportHashes.TryGetValue(tpl.Name, out var prevHash)
                    && prevHash != tplHash
                    && !string.Equals(ns, OsRuntimeNamespace, StringComparison.Ordinal))
                {
                    var tplBuilder = newTemplates.ToBuilder();
                    tplBuilder[t] = tpl with { Name = $"__{nsTag}__{tpl.Name}" };
                    newTemplates = tplBuilder.MoveToImmutable();
                    changed = true;
                }
                else
                {
                    seenExportHashes[tpl.Name] = tplHash;
                }
            }

            if (changed)
            {
                var updated = container with { Imports = newImports, Templates = newTemplates };
                var enc = LbcCodec.Encode(updated);
                if (!enc.IsSuccess || enc.Value is null)
                {
                    throw new InvalidOperationException($"Failed to re-encode disambiguated module '{ns}'.");
                }

                var newHash = LbcCodec.ComputeContainerHash(enc.Value);
                hashRemap[oldHash] = newHash;
                result[ns] = (updated, newHash);
            }
            else
            {
                result[ns] = (container, oldHash);
            }
        }

        return result;
    }

    private static string LoadEmbedded(string resourceName)
    {
        var assembly = typeof(NativeOsBootImageBuilder).GetTypeInfo().Assembly;
        using var stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Missing embedded native boot runtime source '{resourceName}'.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
