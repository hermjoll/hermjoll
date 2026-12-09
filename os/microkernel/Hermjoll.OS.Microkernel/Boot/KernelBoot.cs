using Hermjoll.Network.CacheEngine.Store;
using Hermjoll.OS.Microkernel.Capabilities;
using Hermjoll.OS.Microkernel.Isolation;
using Laeradr.Isa.Codec;
using Laeradr.Isa.Model;
using Laeradr.Isa.Validator;
using Laeradr.Peripherals.Bus;
using Laeradr.Simulator.Tile;

namespace Hermjoll.OS.Microkernel.Boot;

/// <summary>
/// Result of a successful 5-stage deterministic verified boot.
/// </summary>
public sealed class BootResult
{
    internal BootResult(
        CompartmentManager compartmentManager,
        BootManifest verifiedManifest,
        ulong sealedRollbackEpoch,
        DeviceManifest hardwareManifest,
        IReadOnlyDictionary<string, SpawnResult> services,
        CapabilityToken kernelDirectoryCap,
        ulong directorySubscriptionId,
        uint kernelSinkActorId)
    {
        CompartmentManager = compartmentManager;
        VerifiedManifest = verifiedManifest;
        SealedRollbackEpoch = sealedRollbackEpoch;
        HardwareManifest = hardwareManifest;
        Services = services;
        KernelDirectoryCap = kernelDirectoryCap;
        DirectorySubscriptionId = directorySubscriptionId;
        KernelSinkActorId = kernelSinkActorId;
    }

    public CompartmentManager CompartmentManager { get; }

    public BootManifest VerifiedManifest { get; }

    public ulong SealedRollbackEpoch { get; }

    public DeviceManifest HardwareManifest { get; }

    public IReadOnlyDictionary<string, SpawnResult> Services { get; }

    /// <summary>
    /// Root DeviceDirectory capability retained exclusively by KernelBoot for crash recovery / ReclaimAndReset
    /// (never granted to any user-space compartment).
    /// </summary>
    internal CapabilityToken KernelDirectoryCap { get; }

    public ulong DirectorySubscriptionId { get; }

    public uint KernelSinkActorId { get; }

    /// <summary>
    /// Reclaims and resets a claimed hardware device using KernelBoot's retained DeviceDirectory admin authority.
    /// </summary>
    public KernelResult<CapabilityToken> ReclaimAndResetDevice(uint deviceId)
    {
        if (CompartmentManager.PeripheralBus is null)
        {
            return KernelResult.Fail<CapabilityToken>(KernelErrorCodes.BootVerificationFailed);
        }

        var response = CompartmentManager.PeripheralBus.Send(
            KernelDirectoryCap,
            PeripheralCommandIds.ReclaimAndReset,
            argument: deviceId,
            senderActorId: KernelSinkActorId);

        if (!response.Succeeded || !CapabilityToken.TryReadFrom(response.PayloadBytes.Span, out var freshCap))
        {
            return KernelResult.Fail<CapabilityToken>(response.ErrorCode);
        }

        return KernelResult.Ok(freshCap);
    }
}

/// <summary>
/// Deterministic 5-stage verified microkernel bootstrap (SPEC-HERMJOLLOS-MICROKERNEL-ABI Section 1.2).
/// Stage 0: Claims DeviceDirectory (Subscribe-then-ListDevices) and Clock without colliding with edge peripherals.
/// Stage 1: Verifies ContentHash + PQ-signed BootManifest against BootTrustAnchor, anti-rollback epoch, and IsaValidator on all CodeBundles.
/// Stage 2: Spawns core user-space services in topological order with strictly attenuated caps and carved BudgetSlices.
/// Stage 3: Retains raw DeviceDirectory admin authority solely inside KernelBoot (zero user services hold it).
/// Stage 4: Transitions to live RootCompartmentManager steady state.
/// Any Stage 1 / Stage 2 failure cleanly rolls back DeviceDirectory subscription, sink, and partial actors so
/// subsequent valid boots succeed cleanly on the same PeripheralBus.
/// </summary>
public static class KernelBoot
{
    public const uint KernelBootActorId = 2;
    private const uint FallbackKernelSinkActorIdBase = 65_537;

    public const string PersistenceManagerServiceName = "PersistenceManager";
    public const string CacheDaemonServiceName = "CacheDaemon";
    public const string FlipRouterServiceName = "FlipRouter";
    public const string IdentityServiceName = "IdentityService";
    public const string PaymentServiceName = "PaymentService";
    public const string AudioServiceName = "AudioService";
    public const string WorkspaceCompositorServiceName = "WorkspaceCompositor";

    public static KernelResult<BootResult> Boot(
        PeripheralBus peripheralBus,
        IContentStore contentStore,
        ContentHash signedManifestHash,
        BootTrustAnchor trustAnchor,
        BudgetSlice rootBudget,
        ulong lastSealedRollbackEpoch = 0,
        IKernelFaultInjector? faultInjector = null,
        int chipTileCount = 16,
        bool loadServicesIntoSimulator = true)
    {
        ArgumentNullException.ThrowIfNull(peripheralBus);
        ArgumentNullException.ThrowIfNull(contentStore);
        ArgumentNullException.ThrowIfNull(trustAnchor);

        var injector = faultInjector ?? NullKernelFaultInjector.Instance;
        var dirCap = peripheralBus.RootDirectoryCap;

        // Allocate a non-colliding sink actor ID so we NEVER clobber an edge peripheral at actorId = 2!
        var kernelSinkActorId = SelectNonCollidingSinkActorId(peripheralBus);
        ulong? activeSubscriptionId = null;
        CompartmentManager? createdManager = null;
        var spawnedServices = new Dictionary<string, SpawnResult>(StringComparer.Ordinal);

        KernelResult<BootResult> FailWithRollback()
        {
            if (createdManager is not null)
            {
                foreach (var spawned in spawnedServices.Values)
                {
                    createdManager.TerminateCompartment(spawned.ControlCap, spawned.CompartmentId);
                }

                createdManager.ShutdownRootOnFailedBoot();
            }

            if (activeSubscriptionId is not null)
            {
                _ = peripheralBus.Send(
                    dirCap,
                    PeripheralCommandIds.Unsubscribe,
                    argument: DeviceDirectoryStreamMask.All,
                    senderActorId: kernelSinkActorId);
            }

            peripheralBus.TerminateSink(kernelSinkActorId);
            return KernelResult.Fail<BootResult>(KernelErrorCodes.BootVerificationFailed);
        }

        // =========================================================================
        // Stage 0 — Hardware Claim: race-free Subscribe-then-ListDevices on actor 0
        // =========================================================================
        var kernelSinkCap = peripheralBus.RegisterSink(kernelSinkActorId, hostTileId: 0);

        var subResp = peripheralBus.Send(
            dirCap,
            PeripheralCommandIds.Subscribe,
            argument: PeripheralBus.PackSubscribeArg(DeviceDirectoryStreamMask.All, credits: 64),
            payload: kernelSinkCap.ToBytes(),
            senderActorId: kernelSinkActorId);
        if (!subResp.Succeeded)
        {
            return FailWithRollback();
        }

        var subscriptionId = subResp.ScalarResult;
        activeSubscriptionId = subscriptionId;

        var listResp = peripheralBus.Send(
            dirCap,
            PeripheralCommandIds.ListDevices,
            senderActorId: kernelSinkActorId);
        if (!listResp.Succeeded)
        {
            return FailWithRollback();
        }

        var hardwareManifest = DeviceManifest.Decode(listResp.PayloadBytes.Span);

        // =========================================================================
        // Stage 1 — Fail-closed BootManifest ContentHash, PQ Signature, Anti-Rollback & IsaValidator
        // =========================================================================
        if (!contentStore.TryGet(signedManifestHash, out var signedRootObj))
        {
            return FailWithRollback();
        }

        // Apply optional deterministic InjectBootTamper hook against raw signed envelope bytes
        // AND unconditionally verify envelope ContentHash matches signedManifestHash!
        var rawRootBytes = signedRootObj.RawEnvelope.ToArray();
        if (injector.InjectBootTamper(rawRootBytes, isCodeBundle: false))
        {
            try
            {
                signedRootObj = HermjollObjectCodec.Decode(rawRootBytes, expectedHash: signedManifestHash);
            }
            catch (StoreException)
            {
                return FailWithRollback();
            }
        }
        else if (HermjollObjectCodec.ComputeHash(signedRootObj.RawEnvelope.Span) != signedManifestHash)
        {
            return FailWithRollback();
        }

        if (signedRootObj.Header.Kind != ObjectKind.SignedRoot
            || signedRootObj.IsEncrypted
            || signedRootObj.SignedRoot is null
            || signedRootObj.Links.Length == 0)
        {
            return FailWithRollback();
        }

        if (!HermjollObjectCodec.VerifySignedRootSignature(signedRootObj))
        {
            return FailWithRollback();
        }

        if (!trustAnchor.IsTrusted(signedRootObj.SignedRoot.Header.SigAlg, signedRootObj.SignedRoot.PublicKey.Span))
        {
            return FailWithRollback();
        }

        var manifestLeafHash = signedRootObj.Links.Span[0];
        if (!contentStore.TryGet(manifestLeafHash, out var manifestLeafObj)
            || manifestLeafObj.Header.Kind != ObjectKind.RawLeaf
            || manifestLeafObj.IsEncrypted)
        {
            return FailWithRollback();
        }

        if (HermjollObjectCodec.ComputeHash(manifestLeafObj.RawEnvelope.Span) != manifestLeafHash)
        {
            return FailWithRollback();
        }

        if (!BootManifest.TryDecodePayload(manifestLeafObj.Payload.Span, out var manifest, out _))
        {
            return FailWithRollback();
        }

        // Anti-rollback protection: boot_rollback_epoch must be monotonic >= lastSealedRollbackEpoch.
        if (manifest.BootRollbackEpoch < lastSealedRollbackEpoch)
        {
            return FailWithRollback();
        }

        // Pre-validate EVERY listed service's CodeBundle via ContentHash + LbcCodec + IsaValidator
        // AND pre-check budget headroom (including Root's own primary actor) before claiming devices or spawning!
        var seenNames = new HashSet<string>(StringComparer.Ordinal);
        var simulatedRootAccounting = new BudgetAccounting(rootBudget) { LocalUsedActors = 1 };
        var validatedEntryIndices = new uint[manifest.Entries.Length];

        for (var i = 0; i < manifest.Entries.Length; i++)
        {
            var entry = manifest.Entries[i];
            if (!seenNames.Add(entry.ServiceName))
            {
                return FailWithRollback();
            }

            if (entry.InitialBudget.PriorityClass != entry.PriorityClass)
            {
                return FailWithRollback();
            }

            if (!contentStore.TryGet(entry.CodeBundleHash, out var bundleObj)
                || bundleObj.Header.Kind != ObjectKind.CodeBundle
                || bundleObj.IsEncrypted)
            {
                return FailWithRollback();
            }

            var rawBundleBytes = bundleObj.RawEnvelope.ToArray();
            if (injector.InjectBootTamper(rawBundleBytes, isCodeBundle: true))
            {
                try
                {
                    bundleObj = HermjollObjectCodec.Decode(rawBundleBytes, expectedHash: entry.CodeBundleHash);
                }
                catch (StoreException)
                {
                    return FailWithRollback();
                }
            }
            else if (HermjollObjectCodec.ComputeHash(bundleObj.RawEnvelope.Span) != entry.CodeBundleHash)
            {
                return FailWithRollback();
            }

            var decodedLbc = LbcCodec.Decode(bundleObj.Payload.Span);
            if (!decodedLbc.IsSuccess || decodedLbc.Value is null || decodedLbc.Value.Templates.Length == 0)
            {
                return FailWithRollback();
            }

            var isaValidation = IsaValidator.Validate(decodedLbc.Value, ValidationOptions.Default);
            if (!isaValidation.IsSuccess)
            {
                return FailWithRollback();
            }

            var budgetCheck = BudgetSlice.ValidateCarveOut(
                simulatedRootAccounting.Total,
                simulatedRootAccounting.UncommittedAvailable,
                entry.InitialBudget,
                chipTileCount,
                out var normalizedBudget);
            if (budgetCheck != KernelErrorCodes.None || normalizedBudget.MaxActors == 0)
            {
                return FailWithRollback();
            }

            var entryIndex = decodedLbc.Value.EntryTemplateIndex ?? 0u;
            if (entryIndex >= (uint)decodedLbc.Value.Templates.Length)
            {
                return FailWithRollback();
            }

            simulatedRootAccounting.CarveOut(normalizedBudget);
            validatedEntryIndices[i] = entryIndex;
        }

        // =========================================================================
        // Stage 2 — Core User-Space Service Instantiation (Atomic Before Hardware Claim)
        // Spawn all Stage-2 compartments BEFORE claiming hardware devices so any Stage-2
        // failure (e.g. simulator MaxNodeSlots QuotaExceeded) leaves zero devices claimed!
        // =========================================================================
        createdManager = new CompartmentManager(
            rootBudget,
            contentStore,
            actorDirectory: peripheralBus.Simulator?.Actors,
            clockActor: peripheralBus.Clock,
            peripheralBus: peripheralBus,
            faultInjector: injector,
            chipTileCount: chipTileCount);

        var servicePrimaryCaps = new Dictionary<string, CapabilityToken>(StringComparer.Ordinal);
        var spawnedCompartments = new Compartment[manifest.Entries.Length];

        for (var i = 0; i < manifest.Entries.Length; i++)
        {
            var entry = manifest.Entries[i];
            var spawnRes = createdManager.SpawnCompartment(new SpawnRequest(
                ParentCompartmentId: CompartmentManager.RootCompartmentId,
                CodeBundleHash: entry.CodeBundleHash,
                EntryTemplateIndex: validatedEntryIndices[i],
                Budget: entry.InitialBudget,
                Policy: entry.RestartPolicy,
                InitialCaps: [],
                Label: entry.ServiceName,
                LoadIntoSimulator: loadServicesIntoSimulator));

            if (!spawnRes.Succeeded || spawnRes.Value is null || !createdManager.TryGetCompartment(spawnRes.Value.CompartmentId, out var spawnedComp))
            {
                return FailWithRollback();
            }

            spawnedServices[entry.ServiceName] = spawnRes.Value;
            spawnedCompartments[i] = spawnedComp;
        }

        // All Stage-2 compartments spawned cleanly -> now claim hardware devices and seed
        // strictly attenuated hardware & topological inter-service capabilities!
        var claimedByKind = ClaimHardwareDevices(peripheralBus, dirCap, hardwareManifest, kernelSinkActorId);

        for (var i = 0; i < manifest.Entries.Length; i++)
        {
            var entry = manifest.Entries[i];
            var comp = spawnedCompartments[i];
            var initialCaps = BuildServiceInitialCaps(entry, claimedByKind, servicePrimaryCaps);
            for (var c = 0; c < initialCaps.Count; c++)
            {
                comp.Capabilities.Insert(initialCaps[c]);
            }

            servicePrimaryCaps[entry.ServiceName] = new CapabilityToken(
                comp.PrimaryActorId,
                comp.Generation,
                CapPermissions.Send | CapPermissions.Receive | CapPermissions.Read | CapPermissions.Write | CapPermissions.Attenuate,
                IsCapabilityTagged: true);
        }

        // =========================================================================
        // Stages 3 & 4 — Hardware Root Attenuation & Steady State Transition
        // =========================================================================
        return KernelResult.Ok(new BootResult(
            createdManager,
            manifest,
            manifest.BootRollbackEpoch,
            hardwareManifest,
            spawnedServices,
            dirCap,
            subscriptionId,
            kernelSinkActorId));
    }

    private static uint SelectNonCollidingSinkActorId(PeripheralBus bus)
    {
        if (!bus.Directory.TryGetPeripheral(KernelBootActorId, out _, out _, out _)
            && (bus.Simulator is null || !bus.Simulator.Actors.TryGetActor(KernelBootActorId, out var entry) || entry is null || !entry.IsEdgeActor))
        {
            return KernelBootActorId;
        }

        // Use high kernel actor ID space (> MaxPeripheralActorId = 65535) so peripherals at 2..65535 are never clobbered.
        var candidate = FallbackKernelSinkActorIdBase;
        while (bus.Simulator is not null && bus.Simulator.Actors.TryGetActor(candidate, out _))
        {
            candidate++;
        }

        return candidate;
    }

    private static Dictionary<(DeviceKind Kind, InputSubKind SubKind), CapabilityToken> ClaimHardwareDevices(
        PeripheralBus bus,
        CapabilityToken dirCap,
        DeviceManifest manifest,
        uint senderActorId)
    {
        var claimed = new Dictionary<(DeviceKind, InputSubKind), CapabilityToken>();
        for (var i = 0; i < manifest.Devices.Count; i++)
        {
            var dev = manifest.Devices[i];
            if (dev.State == DeviceState.Detached || dev.DeviceKind == DeviceKind.DeviceDirectory)
            {
                continue;
            }

            var claimResp = bus.Send(
                dirCap,
                PeripheralCommandIds.ClaimDevice,
                argument: dev.DeviceId,
                senderActorId: senderActorId);

            if (claimResp.Succeeded && CapabilityToken.TryReadFrom(claimResp.PayloadBytes.Span, out var devCap))
            {
                var subKind = dev.DeviceKind == DeviceKind.InputAndSensors
                    ? (InputSubKind)(dev.Flags & 0xFFu)
                    : InputSubKind.None;
                claimed[(dev.DeviceKind, subKind)] = devCap;
            }
        }

        return claimed;
    }

    private static List<OsCap> BuildServiceInitialCaps(
        BootServiceEntry entry,
        Dictionary<(DeviceKind Kind, InputSubKind SubKind), CapabilityToken> claimedDevices,
        Dictionary<string, CapabilityToken> spawnedServiceCaps)
    {
        var caps = new List<OsCap>();

        // Grant strictly attenuated hardware capabilities (NEVER Admin, NEVER DeviceDirectory).
        if ((entry.DeviceGrantsMask & BootDeviceGrants.Clock) != 0
            && claimedDevices.TryGetValue((DeviceKind.Clock, InputSubKind.None), out var clockCap)
            && clockCap.TryAttenuate(CapPermissions.Send | CapPermissions.Read, out var attenClock))
        {
            caps.Add(OsCap.FromHardware(attenClock, OsResourceKind.Clock, "Clock (RO)"));
        }

        if ((entry.DeviceGrantsMask & BootDeviceGrants.LocalStorage) != 0
            && claimedDevices.TryGetValue((DeviceKind.LocalStorage, InputSubKind.None), out var storageCap)
            && storageCap.TryAttenuate(CapPermissions.Send | CapPermissions.Read | CapPermissions.Write, out var attenStorage))
        {
            caps.Add(OsCap.FromHardware(attenStorage, OsResourceKind.StorageScope, "LocalStorage"));
        }

        if ((entry.DeviceGrantsMask & BootDeviceGrants.NetworkInterface) != 0
            && claimedDevices.TryGetValue((DeviceKind.NetworkInterface, InputSubKind.None), out var nicCap)
            && nicCap.TryAttenuate(CapPermissions.Send | CapPermissions.Receive | CapPermissions.Read | CapPermissions.Write, out var attenNic))
        {
            caps.Add(OsCap.FromHardware(attenNic, OsResourceKind.NetworkPeer, "NIC"));
        }

        if ((entry.DeviceGrantsMask & BootDeviceGrants.Display) != 0
            && claimedDevices.TryGetValue((DeviceKind.Display, InputSubKind.None), out var dispCap)
            && dispCap.TryAttenuate(CapPermissions.Send | CapPermissions.Read | CapPermissions.Write, out var attenDisp))
        {
            caps.Add(OsCap.FromHardware(attenDisp, OsResourceKind.DisplaySurface, "Display"));
        }

        if ((entry.DeviceGrantsMask & BootDeviceGrants.Keyboard) != 0
            && claimedDevices.TryGetValue((DeviceKind.InputAndSensors, InputSubKind.Keyboard), out var kbCap)
            && kbCap.TryAttenuate(CapPermissions.Send | CapPermissions.Receive | CapPermissions.Read, out var attenKb))
        {
            caps.Add(OsCap.FromHardware(attenKb, OsResourceKind.Device, "Keyboard"));
        }

        if ((entry.DeviceGrantsMask & BootDeviceGrants.Pointer) != 0
            && claimedDevices.TryGetValue((DeviceKind.InputAndSensors, InputSubKind.Pointer), out var ptrCap)
            && ptrCap.TryAttenuate(CapPermissions.Send | CapPermissions.Receive | CapPermissions.Read, out var attenPtr))
        {
            caps.Add(OsCap.FromHardware(attenPtr, OsResourceKind.Device, "Pointer"));
        }

        if ((entry.DeviceGrantsMask & BootDeviceGrants.Imu) != 0
            && claimedDevices.TryGetValue((DeviceKind.InputAndSensors, InputSubKind.Imu), out var imuCap)
            && imuCap.TryAttenuate(CapPermissions.Send | CapPermissions.Receive | CapPermissions.Read, out var attenImu))
        {
            caps.Add(OsCap.FromHardware(attenImu, OsResourceKind.Device, "IMU"));
        }

        if ((entry.DeviceGrantsMask & BootDeviceGrants.Entropy) != 0
            && claimedDevices.TryGetValue((DeviceKind.Entropy, InputSubKind.None), out var entCap)
            && entCap.TryAttenuate(CapPermissions.Send | CapPermissions.Read, out var attenEnt))
        {
            caps.Add(OsCap.FromHardware(attenEnt, OsResourceKind.Device, "Entropy"));
        }

        if ((entry.DeviceGrantsMask & BootDeviceGrants.AudioDsp) != 0
            && claimedDevices.TryGetValue((DeviceKind.AudioDsp, InputSubKind.None), out var audioCap)
            && audioCap.TryAttenuate(CapPermissions.Send | CapPermissions.Receive | CapPermissions.Read | CapPermissions.Write, out var attenAudio))
        {
            caps.Add(OsCap.FromHardware(attenAudio, OsResourceKind.Device, "AudioDsp"));
        }

        // Wire topological inter-service attenuated capabilities per SPEC-HERMJOLLOS-MICROKERNEL-ABI Stage 2.
        var persistenceCap = spawnedServiceCaps.TryGetValue(PersistenceManagerServiceName, out var pm)
            ? pm
            : spawnedServiceCaps.TryGetValue(CacheDaemonServiceName, out var cd)
                ? cd
                : (CapabilityToken?)null;

        if (entry.ServiceName.Equals(FlipRouterServiceName, StringComparison.Ordinal)
            && persistenceCap is CapabilityToken pmForFlip
            && pmForFlip.TryAttenuate(CapPermissions.Send | CapPermissions.Read | CapPermissions.Write, out var attenPmFlip))
        {
            caps.Add(OsCap.FromHardware(attenPmFlip, OsResourceKind.StorageScope, "CacheDaemon"));
        }
        else if (entry.ServiceName.Equals(IdentityServiceName, StringComparison.Ordinal))
        {
            if (persistenceCap is CapabilityToken pmForId
                && pmForId.TryAttenuate(CapPermissions.Send | CapPermissions.Read | CapPermissions.Write, out var attenPmId))
            {
                caps.Add(OsCap.FromHardware(attenPmId, OsResourceKind.StorageScope, "IdentityVault"));
            }

            if (spawnedServiceCaps.TryGetValue(FlipRouterServiceName, out var flipForId)
                && flipForId.TryAttenuate(CapPermissions.Send | CapPermissions.Receive, out var attenFlipId))
            {
                caps.Add(OsCap.FromHardware(attenFlipId, OsResourceKind.NetworkPeer, "FlipRouter"));
            }
        }
        else if (entry.ServiceName.Equals(PaymentServiceName, StringComparison.Ordinal))
        {
            if (spawnedServiceCaps.TryGetValue(IdentityServiceName, out var idForPay)
                && idForPay.TryAttenuate(CapPermissions.Send | CapPermissions.Read, out var attenIdPay))
            {
                caps.Add(OsCap.FromHardware(attenIdPay, OsResourceKind.Actor, "IdentitySigning"));
            }

            if (persistenceCap is CapabilityToken pmForPay
                && pmForPay.TryAttenuate(CapPermissions.Send | CapPermissions.Read | CapPermissions.Write, out var attenPmPay))
            {
                caps.Add(OsCap.FromHardware(attenPmPay, OsResourceKind.StorageScope, "PaymentLedger"));
            }

            if (spawnedServiceCaps.TryGetValue(FlipRouterServiceName, out var flipForPay)
                && flipForPay.TryAttenuate(CapPermissions.Send | CapPermissions.Receive, out var attenFlipPay))
            {
                caps.Add(OsCap.FromHardware(attenFlipPay, OsResourceKind.NetworkPeer, "FlipRouter"));
            }
        }
        else if (entry.ServiceName.Equals(WorkspaceCompositorServiceName, StringComparison.Ordinal))
        {
            if (spawnedServiceCaps.TryGetValue(IdentityServiceName, out var idForWs)
                && idForWs.TryAttenuate(CapPermissions.Send | CapPermissions.Read, out var attenIdWs))
            {
                caps.Add(OsCap.FromHardware(attenIdWs, OsResourceKind.Actor, "PersonaPicker"));
            }

            if (persistenceCap is CapabilityToken pmForWs
                && pmForWs.TryAttenuate(CapPermissions.Send | CapPermissions.Read | CapPermissions.Write, out var attenPmWs))
            {
                caps.Add(OsCap.FromHardware(attenPmWs, OsResourceKind.StorageScope, "WorkspaceRoots"));
            }
        }

        return caps;
    }
}
