using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Text;
using Hermjoll.Network.CacheEngine.Cache;
using Hermjoll.Network.CacheEngine.Store;
using Hermjoll.Network.CacheEngine.Transport;
using Hermjoll.OS.IdentityPayments.Identity;
using Hermjoll.OS.IdentityPayments.Payments;
using Hermjoll.OS.Microkernel.Boot;
using Hermjoll.OS.Microkernel.Capabilities;
using Hermjoll.OS.Microkernel.Isolation;
using Hermjoll.OS.Persistence.Checkpoints;
using Hermjoll.OS.Persistence.ChipMem;
using Hermjoll.OS.Persistence.DiskNet;
using Laeradr.Isa.Codec;
using Laeradr.Isa.Model;
using Laeradr.Peripherals.Audio.Core;
using Laeradr.Peripherals.Audio.Mixer;
using Laeradr.Peripherals.Bus;
using Laeradr.Peripherals.Display;
using Laeradr.Peripherals.Input;
using Laeradr.Peripherals.Nic;
using Laeradr.Simulator;
using Laeradr.Simulator.Observability;
using Laeradr.Simulator.Tile;
using Verdandi.Compiler;

namespace Hermjoll.OS.Integration.Tests.Cluster;

internal sealed record VirtualOsNodeOptions(
    ulong HwAddr,
    INicLinkBackend LinkBackend,
    INetworkClock? NetworkClock = null,
    INetworkRng? NetworkRng = null,
    IFaultInjector? ChipFaultInjector = null,
    IKernelFaultInjector? KernelFaultInjector = null,
    IPersistenceFaultInjector? PersistenceFaultInjector = null,
    SigAlg FlipIdentityAlgorithm = SigAlg.Ed25519,
    SigAlg BootSigningAlgorithm = SigAlg.HybridEd25519MlDsa65,
    SigAlg IdentitySigningAlgorithm = SigAlg.Ed25519,
    SigningKeyPair? FlipIdentityKey = null,
    SigningKeyPair? BootRootKey = null,
    FlipPeerConfig? FlipConfig = null,
    TieredCacheConfig? CacheConfig = null,
    IContentStore? CustomStore = null,
    string? PersistentDirectory = null,
    bool UseDiskBacking = false,
    bool DeletePersistentDirectoryOnDispose = true,
    IStorageQuotaPolicy? QuotaPolicy = null,
    Func<IdentityService, PaymentService, PrincipalId, PrincipalId, NodeId, IStorageQuotaPolicy?>? QuotaPolicyFactory = null,
    IdentityService? SharedIdentityService = null,
    ISettlementAdapter? SettlementAdapter = null,
    bool AutoUnlockVault = true,
    bool ProvisionDefaultPrincipal = true,
    string VaultPassphrase = "hermjoll-os-node-passphrase",
    int MeshWidth = 4,
    int MeshHeight = 4,
    ushort EdgeTileId = 0,
    ushort NicMtu = NicConstants.DefaultMtu,
    ReplayLog? ReplayInput = null,
    ulong BootRollbackEpoch = 1,
    ulong LastSealedRollbackEpoch = 0,
    int RetainLatestCheckpoints = 8,
    long T1RamMaxBytes = 16 * 1024 * 1024,
    long DeltaJournalMaxBytes = DeltaJournal.DefaultMaxBytes,
    string Name = "OsNode");

/// <summary>
/// Full headless HermjollOS simulated node booting the entire production stack on a simulated
/// Laeradr chip (<c>1x1</c> or <c>4x4</c>):
/// <list type="bullet">
///   <item><see cref="ChipSimulator"/>, <see cref="PeripheralBus"/>, <see cref="DisplayEdgeActor"/>,
///   <see cref="KeyboardEdgeActor"/>, <see cref="PointerEdgeActor"/>, <see cref="ImuEdgeActor"/>,
///   <see cref="NicEdgeActor"/>, and <see cref="AudioDspEdgeActor"/> (<see cref="VirtualAudioClockBackend"/>).</item>
///   <item>Verified 5-stage <see cref="KernelBoot"/> spawning core Stage-2 services from real compiled
///   Verdandi <c>.vrd</c> -&gt; <c>.lbc</c> <c>CodeBundle</c>s with strictly attenuated capabilities.</item>
///   <item><see cref="OsNicFlipUnderlay"/> + <see cref="FlipPeerNode"/> + <see cref="TieredRegionStore"/>
///   + <see cref="ChipMemPager"/> + <see cref="DeltaJournal"/> + <see cref="PersistenceManager"/>.</item>
///   <item><see cref="IdentityService"/> (Argon2id local vault gate) + <see cref="PaymentService"/>.</item>
/// </list>
/// </summary>
internal sealed class VirtualOsNode : IDisposable
{
    private const string DefaultServiceVerdandiSource = """
        func Main yields i32
            ret 20 + 22
        end
        """;

    private static readonly ConcurrentDictionary<string, (byte[] LbcBytes, uint EntryTemplateIndex)> CompiledCache = new(StringComparer.Ordinal);
    private static readonly LaeradrContainer IdleContainer = CreateIdleContainer();

    private readonly bool _ownsIdentityService;
    private readonly bool _deletePersistentDirOnDispose;
    private CapabilityToken? _displayAdminCap;
    private CapabilityToken? _audioDspAdminCap;
    private bool _disposed;

    public VirtualOsNode(VirtualOsNodeOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.LinkBackend);

        Options = options;
        Name = options.Name;
        HwAddr = options.HwAddr;
        NetworkClock = options.NetworkClock ?? new VirtualNetworkClock(initialMilliseconds: 10_000);
        NetworkRng = options.NetworkRng ?? new DeterministicNetworkRng(options.HwAddr ^ 0x9E37_79B9_7F4A_7C15UL);
        _deletePersistentDirOnDispose = options.DeletePersistentDirectoryOnDispose;

        // 1. Storage & durable journals (in-memory or disk-backed for power-loss/bit-flip/cold-restart tests).
        if (!string.IsNullOrWhiteSpace(options.PersistentDirectory) || options.UseDiskBacking)
        {
            PersistentDirectory = string.IsNullOrWhiteSpace(options.PersistentDirectory)
                ? Path.Combine(Path.GetTempPath(), $"hermjoll-os-int-{Guid.NewGuid():N}")
                : Path.GetFullPath(options.PersistentDirectory);
            Directory.CreateDirectory(PersistentDirectory);
            DiskStore = new DiskContentStore(Path.Combine(PersistentDirectory, "t2"));
            T2Store = options.CustomStore ?? DiskStore;
            SignedRootJournalPath = Path.Combine(PersistentDirectory, "roots.hsrj");
            DeltaJournalPath = Path.Combine(PersistentDirectory, "delta.hdlt");
        }
        else
        {
            T2Store = options.CustomStore ?? new InMemoryContentStore();
        }

        // 2. Simulated Laeradr chip + PeripheralBus + all hardware edge-tile actors (including Audio DSP 0x0007).
        var simConfig = new SimulatorConfig(
            MeshWidth: options.MeshWidth,
            MeshHeight: options.MeshHeight,
            ReplayInput: options.ReplayInput,
            FaultInjector: options.ChipFaultInjector);
        Chip = new ChipSimulator(IdleContainer, simConfig);
        Bus = new PeripheralBus(Chip, replayInput: options.ReplayInput, directoryEdgeTileId: 0);

        Display = new DisplayEdgeActor(
            Bus.Directory.AllocatePeripheralActorId(),
            Bus.Buffers,
            Bus.Clock,
            edgeTileId: options.EdgeTileId,
            name: $"{options.Name}.Display");
        DisplayDeviceId = Bus.AttachPeripheral(Display).DeviceId;

        Keyboard = new KeyboardEdgeActor(
            Bus.Directory.AllocatePeripheralActorId(),
            Bus.Clock,
            edgeTileId: options.EdgeTileId,
            name: $"{options.Name}.Keyboard");
        KeyboardDeviceId = Bus.AttachPeripheral(Keyboard).DeviceId;

        Pointer = new PointerEdgeActor(
            Bus.Directory.AllocatePeripheralActorId(),
            Bus.Clock,
            edgeTileId: options.EdgeTileId,
            name: $"{options.Name}.Pointer");
        PointerDeviceId = Bus.AttachPeripheral(Pointer).DeviceId;

        Imu = new ImuEdgeActor(
            Bus.Directory.AllocatePeripheralActorId(),
            Bus.Clock,
            edgeTileId: options.EdgeTileId,
            name: $"{options.Name}.Imu6Axis");
        ImuDeviceId = Bus.AttachPeripheral(Imu).DeviceId;

        Nic = new NicEdgeActor(
            Bus.Directory.AllocatePeripheralActorId(),
            options.HwAddr,
            Bus.Buffers,
            Bus.Clock,
            options.LinkBackend,
            edgeTileId: options.EdgeTileId,
            name: $"{options.Name}.Nic",
            maxRxPool: 64,
            maxTxInFlight: 64,
            maxCredits: 512);
        NicDeviceId = Bus.AttachPeripheral(Nic).DeviceId;

        AudioBackend = new VirtualAudioClockBackend(createDefaultEndpoints: true);
        AudioDsp = new AudioDspEdgeActor(
            Bus.Directory.AllocatePeripheralActorId(),
            Bus.Buffers,
            Bus.Clock,
            AudioBackend,
            edgeTileId: options.EdgeTileId,
            name: $"{options.Name}.AudioDsp");
        AudioDspDeviceId = Bus.AttachPeripheral(AudioDsp).DeviceId;

        // 3. Compile real Verdandi .vrd -> .lbc service bundle and execute 5-stage verified KernelBoot!
        var (svcCodeHash, _, _) = CompileAndStoreVerdandi(DefaultServiceVerdandiSource);
        ServiceCodeBundleHash = svcCodeHash;

        BootRootKey = options.BootRootKey ?? SigningKeyPair.Generate(options.BootSigningAlgorithm);
        BootTrustAnchor = new BootTrustAnchor(BootRootKey);

        var rootBudget = CreateGenerousRootBudget();
        var svcBudget = new BudgetSlice(4_096, 2_048, 256 * 1024, 16, 64, PriorityClass.Interactive, TilePlacement.AutoSpread);
        var uiBudget = new BudgetSlice(8_192, 4_096, 1024 * 1024, 16, 64, PriorityClass.RealtimeUi, TilePlacement.AutoSpread);

        var manifest = new BootManifest(
            BootManifest.CurrentVersion,
            Flags: 0,
            BootRollbackEpoch: options.BootRollbackEpoch,
            [
                new BootServiceEntry(KernelBoot.PersistenceManagerServiceName, svcCodeHash, svcBudget, BootDeviceGrants.Clock | BootDeviceGrants.LocalStorage, RestartPolicy.OneForOne, PriorityClass.Interactive),
                new BootServiceEntry(KernelBoot.FlipRouterServiceName, svcCodeHash, svcBudget, BootDeviceGrants.Clock | BootDeviceGrants.NetworkInterface, RestartPolicy.OneForOne, PriorityClass.Interactive),
                new BootServiceEntry(KernelBoot.IdentityServiceName, svcCodeHash, svcBudget, BootDeviceGrants.Clock, RestartPolicy.OneForOne, PriorityClass.Interactive),
                new BootServiceEntry(KernelBoot.PaymentServiceName, svcCodeHash, svcBudget, BootDeviceGrants.Clock, RestartPolicy.OneForOne, PriorityClass.Interactive),
                new BootServiceEntry(KernelBoot.AudioServiceName, svcCodeHash, uiBudget, BootDeviceGrants.Clock | BootDeviceGrants.AudioDsp, RestartPolicy.OneForOne, PriorityClass.RealtimeUi),
                new BootServiceEntry(KernelBoot.WorkspaceCompositorServiceName, svcCodeHash, uiBudget, BootDeviceGrants.Display | BootDeviceGrants.Keyboard | BootDeviceGrants.Pointer | BootDeviceGrants.Imu, RestartPolicy.OneForOne, PriorityClass.RealtimeUi),
            ]);

        var signedManifest = manifest.SignAndStore(BootRootKey, T2Store, seqEpoch: options.BootRollbackEpoch, clockTicks: Math.Max(1UL, NetworkClock.NowTicks));
        var bootRes = KernelBoot.Boot(
            Bus,
            T2Store,
            signedManifest.Hash,
            BootTrustAnchor,
            rootBudget,
            lastSealedRollbackEpoch: options.LastSealedRollbackEpoch,
            faultInjector: options.KernelFaultInjector,
            chipTileCount: options.MeshWidth * options.MeshHeight,
            loadServicesIntoSimulator: true);
        if (!bootRes.Succeeded || bootRes.Value is null)
        {
            throw new InvalidOperationException($"Verified KernelBoot failed on '{options.Name}': error 0x{bootRes.ErrorCode:X4}.");
        }

        Boot = bootRes.Value;
        Microkernel = Boot.CompartmentManager;

        // 4. Claim/configure NIC capability cleanly via Boot.ReclaimAndResetDevice for OsNicFlipUnderlay.
        //    (First snapshot Stage-2 boot inventories so tests can verify initial least-privilege claims.)
        var bootInventories = new Dictionary<string, ImmutableArray<CapDescriptor>>(StringComparer.Ordinal);
        foreach (var (svcName, spawn) in Boot.Services)
        {
            if (Microkernel.TryGetCompartment(spawn.CompartmentId, out var svcComp))
            {
                bootInventories[svcName] = svcComp.InspectPort.ReadCapabilityInventory();
            }
        }

        InitialBootServiceInventories = bootInventories;

        var reclaimedNic = Boot.ReclaimAndResetDevice(NicDeviceId);
        if (!reclaimedNic.Succeeded)
        {
            throw new InvalidOperationException($"Failed to obtain NIC cap after boot on '{options.Name}': 0x{reclaimedNic.ErrorCode:X4}.");
        }

        NicCap = reclaimedNic.Value;
        if (options.NicMtu != NicConstants.DefaultMtu)
        {
            var cfgResp = Bus.Send(
                NicCap,
                NicCommandIds.ConfigureNic,
                payload: new NicConfig(options.NicMtu, NicConfig.KeepPromiscuous, InlineRxThreshold: 0).Encode());
            if (!cfgResp.Succeeded)
            {
                throw new InvalidOperationException($"Failed to configure NIC MTU {options.NicMtu} on '{options.Name}': 0x{cfgResp.ErrorCode:X4}.");
            }
        }

        Underlay = new OsNicFlipUnderlay(
            Bus,
            NicCap,
            sinkActorId: 79_000,
            rxPoolSize: 32,
            initialTxPoolSize: 4,
            initialCredits: 256,
            creditRefillBatch: 32);

        // 5. IdentityService (Argon2id LocalVaultGate) + PaymentService.
        FlipIdentity = options.FlipIdentityKey ?? SigningKeyPair.Generate(options.FlipIdentityAlgorithm);
        var flipNodeId = NodeId.Derive(FlipIdentity.Algorithm, FlipIdentity.PublicKey.Span);

        if (options.SharedIdentityService is not null)
        {
            Identity = options.SharedIdentityService;
            _ownsIdentityService = false;
            VaultOwner = Identity.DefaultVaultOwner;
        }
        else
        {
            Identity = new IdentityService(NetworkClock, NetworkRng);
            _ownsIdentityService = true;
            var passBytes = Encoding.UTF8.GetBytes(options.VaultPassphrase);
            (VaultOwner, SealedVaultBlob) = Identity.InitializeLocalVault(
                passBytes,
                Argon2IdParameters.FastInteractive);
            if (options.AutoUnlockVault)
            {
                var unlock = Identity.UnlockDeviceVault(AuthFactorKind.Passphrase, passBytes, VaultOwner);
                if (!unlock.Succeeded)
                {
                    throw new InvalidOperationException($"Failed to unlock node vault on '{options.Name}': 0x{unlock.ErrorCode:X4}.");
                }
            }
        }

        SettlementAdapter = options.SettlementAdapter ?? new InMemorySettlementAdapter();
        Payments = new PaymentService(Identity, SettlementAdapter, NetworkClock, NetworkRng);

        if (options.ProvisionDefaultPrincipal && Identity.GetVaultLockState(VaultOwner) == VaultLockState.Unlocked)
        {
            var domRes = Identity.CreateDomain(
                autoIntroPolicy: AutoIntroPolicy.AllowMembersToContact,
                sigAlg: options.IdentitySigningAlgorithm,
                vaultOwner: VaultOwner);
            if (!domRes.Succeeded || domRes.Value is null)
            {
                throw new InvalidOperationException($"Failed to create default Domain on '{options.Name}': 0x{domRes.ErrorCode:X4}.");
            }

            DefaultDomainId = domRes.Value.DomainId;
            var persRes = Identity.CreatePersona(
                DefaultDomainId,
                ContactPolicy.AllowDirectAndSharedDomain,
                options.IdentitySigningAlgorithm,
                selfClaimName: options.Name,
                vaultOwner: VaultOwner);
            if (!persRes.Succeeded || persRes.Value is null)
            {
                throw new InvalidOperationException($"Failed to create default Persona on '{options.Name}': 0x{persRes.ErrorCode:X4}.");
            }

            DefaultPersonaId = persRes.Value.PersonaId;
            var enrollRes = Identity.EnrollDevice(
                DefaultPersonaId,
                flipNodeId,
                deviceLeaseTicks: 10_000_000UL,
                signingSubkeyLeaseTicks: 5_000_000UL,
                sigAlg: options.IdentitySigningAlgorithm,
                vaultOwner: VaultOwner);
            if (enrollRes.Succeeded)
            {
                DefaultDeviceInfo = enrollRes.Value;
            }
        }

        // 6. FLIP networking + T0/T1/T2/T3 orthogonal persistence coordinator.
        PinSet = new PinSet();
        SignedRoots = new SignedRootTable();
        QuotaPolicy = options.QuotaPolicy
            ?? options.QuotaPolicyFactory?.Invoke(Identity, Payments, DefaultDomainId, DefaultPersonaId, flipNodeId);

        FlipNode = new FlipPeerNode(
            Underlay,
            FlipIdentity,
            T2Store,
            NetworkClock,
            NetworkRng,
            options.FlipConfig,
            QuotaPolicy,
            SignedRoots);

        RegionStore = new TieredRegionStore(
            T2Store,
            PinSet,
            SignedRoots,
            FlipNode,
            cacheConfig: options.CacheConfig,
            clock: NetworkClock,
            faultInjector: options.PersistenceFaultInjector,
            signedRootJournalPath: SignedRootJournalPath);

        Pager = new ChipMemPager(options.T1RamMaxBytes, options.PersistenceFaultInjector);
        DeltaJournal = new DeltaJournal(DeltaJournalPath, options.DeltaJournalMaxBytes, options.PersistenceFaultInjector);
        Persistence = new PersistenceManager(
            Pager,
            RegionStore,
            DeltaJournal,
            defaultSigner: FlipIdentity,
            compartmentManager: Microkernel,
            clockProvider: () => Bus.Clock.CurrentTicks,
            retainLatestCheckpoints: options.RetainLatestCheckpoints);
    }

    public VirtualOsNodeOptions Options { get; }

    public string Name { get; }

    public ulong HwAddr { get; }

    public INetworkClock NetworkClock { get; }

    public INetworkRng NetworkRng { get; }

    public string? PersistentDirectory { get; }

    public string? SignedRootJournalPath { get; }

    public string? DeltaJournalPath { get; }

    public DiskContentStore? DiskStore { get; }

    public IContentStore T2Store { get; }

    public ChipSimulator Chip { get; }

    public PeripheralBus Bus { get; }

    public DisplayEdgeActor Display { get; }

    public uint DisplayDeviceId { get; }

    public KeyboardEdgeActor Keyboard { get; }

    public uint KeyboardDeviceId { get; }

    public PointerEdgeActor Pointer { get; }

    public uint PointerDeviceId { get; }

    public ImuEdgeActor Imu { get; }

    public uint ImuDeviceId { get; }

    public NicEdgeActor Nic { get; }

    public uint NicDeviceId { get; }

    public CapabilityToken NicCap { get; }

    public VirtualAudioClockBackend AudioBackend { get; }

    public AudioDspEdgeActor AudioDsp { get; }

    public uint AudioDspDeviceId { get; }

    public ContentHash ServiceCodeBundleHash { get; }

    public SigningKeyPair BootRootKey { get; }

    public BootTrustAnchor BootTrustAnchor { get; }

    public BootResult Boot { get; }

    public CompartmentManager Microkernel { get; }

    public IReadOnlyDictionary<string, ImmutableArray<CapDescriptor>> InitialBootServiceInventories { get; }

    public OsNicFlipUnderlay Underlay { get; }

    public SigningKeyPair FlipIdentity { get; }

    public PinSet PinSet { get; }

    public SignedRootTable SignedRoots { get; }

    public IStorageQuotaPolicy? QuotaPolicy { get; }

    public FlipPeerNode FlipNode { get; }

    public TieredRegionStore RegionStore { get; }

    public ChipMemPager Pager { get; }

    public DeltaJournal DeltaJournal { get; }

    public PersistenceManager Persistence { get; }

    public IdentityService Identity { get; }

    public PrincipalId VaultOwner { get; }

    public SealedVaultBlob? SealedVaultBlob { get; }

    public PrincipalId DefaultDomainId { get; }

    public PrincipalId DefaultPersonaId { get; }

    public EnrolledDeviceInfo? DefaultDeviceInfo { get; }

    public ISettlementAdapter SettlementAdapter { get; }

    public PaymentService Payments { get; }

    public UnderlayEndpoint L2Endpoint => Underlay.LocalEndpoint;

    /// <summary>
    /// Compiles real Verdandi <c>.vrd</c> source through <c>Verdandi.Frontend</c> + <c>Verdandi.Compiler</c>,
    /// wraps the resulting <c>.lbc</c> bytes in a content-addressed <see cref="ObjectKind.CodeBundle"/>,
    /// and stores it in this node's <see cref="T2Store"/>.
    /// </summary>
    public (ContentHash BundleHash, uint EntryTemplateIndex, HermjollObject Bundle) CompileAndStoreVerdandi(string verdandiSource)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(verdandiSource);
        var (lbcBytes, entryIdx) = CompiledCache.GetOrAdd(verdandiSource, static src =>
        {
            var compiled = VerdandiCompiler.Compile(src);
            if (compiled.HasErrors || compiled.Container is null)
            {
                var diag = string.Join("; ", compiled.Diagnostics.Select(static d => d.Message));
                throw new InvalidOperationException($"Verdandi compilation failed: {diag}");
            }

            return (compiled.LbcBytes.ToArray(), compiled.Container.EntryTemplateIndex ?? 0u);
        });

        var bundle = HermjollObject.CreateCodeBundle([], lbcBytes);
        T2Store.Put(bundle);
        return (bundle.Hash, entryIdx, bundle);
    }

    /// <summary>
    /// Obtains root <c>DisplayCap</c> (<c>Admin</c>) via <see cref="BootResult.ReclaimAndResetDevice"/>
    /// for driver-level mode configuration and framebuffer allocation.
    /// </summary>
    public CapabilityToken EnsureDisplayAdminCap()
    {
        if (_displayAdminCap is CapabilityToken existing)
        {
            return existing;
        }

        var res = Boot.ReclaimAndResetDevice(DisplayDeviceId);
        if (!res.Succeeded)
        {
            throw new InvalidOperationException($"Failed to reclaim Display device {DisplayDeviceId}: 0x{res.ErrorCode:X4}.");
        }

        _displayAdminCap = res.Value;
        return res.Value;
    }

    /// <summary>
    /// Obtains root <c>AudioDspCap</c> (<c>Admin | Attenuate</c>) via <see cref="BootResult.ReclaimAndResetDevice"/>
    /// so the Audio Service can configure the DSP graph and mint attenuated <see cref="AudioInputCap"/> /
    /// <see cref="AudioTapCap"/> caretakers for compartments.
    /// </summary>
    public CapabilityToken EnsureAudioDspAdminCap()
    {
        if (_audioDspAdminCap is CapabilityToken existing)
        {
            return existing;
        }

        var res = Boot.ReclaimAndResetDevice(AudioDspDeviceId);
        if (!res.Succeeded)
        {
            throw new InvalidOperationException($"Failed to reclaim AudioDsp device {AudioDspDeviceId}: 0x{res.ErrorCode:X4}.");
        }

        _audioDspAdminCap = res.Value;
        return res.Value;
    }

    public ulong StepAudioQuantum(bool advanceClock = true) => AudioDsp.ProcessQuantum(advanceClock);

    public bool DetachAudioDsp(ushort reason = HardwareErrorCodes.DeviceDisconnected) =>
        Bus.DetachPeripheral(AudioDspDeviceId, reason);

    public bool DetachNic(ushort reason = HardwareErrorCodes.DeviceDisconnected) =>
        Bus.DetachPeripheral(NicDeviceId, reason);

    /// <summary>
    /// Simulates a sudden crash / cold restart: tears down this live node while preserving its durable
    /// <see cref="PersistentDirectory"/> on disk and boots a brand-new <see cref="VirtualOsNode"/> against
    /// the exact same T2 disk store, <c>roots.hsrj</c>, and <c>delta.hdlt</c>.
    /// </summary>
    public VirtualOsNode ColdRestart(Func<VirtualOsNodeOptions, VirtualOsNodeOptions>? customize = null)
    {
        if (string.IsNullOrWhiteSpace(PersistentDirectory))
        {
            throw new InvalidOperationException("ColdRestart requires a disk-backed VirtualOsNode (UseDiskBacking = true).");
        }

        var dir = PersistentDirectory;
        DisposeCore(deletePersistentDirectory: false);

        var nextOptions = Options with
        {
            PersistentDirectory = dir,
            UseDiskBacking = true,
            FlipIdentityKey = FlipIdentity,
            BootRootKey = BootRootKey,
            PersistenceFaultInjector = null,
            KernelFaultInjector = null,
            ChipFaultInjector = null,
            CustomStore = null,
        };
        if (customize is not null)
        {
            nextOptions = customize(nextOptions);
        }

        return new VirtualOsNode(nextOptions);
    }

    public void Dispose() => DisposeCore(_deletePersistentDirOnDispose);

    private void DisposeCore(bool deletePersistentDirectory)
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        FlipNode.Dispose();
        Underlay.Dispose();
        DetachNic();
        DetachAudioDsp();
        if (_ownsIdentityService)
        {
            Identity.Dispose();
        }

        if (deletePersistentDirectory && !string.IsNullOrWhiteSpace(PersistentDirectory))
        {
            try
            {
                if (Directory.Exists(PersistentDirectory))
                {
                    Directory.Delete(PersistentDirectory, recursive: true);
                }
            }
            catch (IOException)
            {
                // Best-effort cleanup of temp directory.
            }
        }
    }

    internal static BudgetSlice CreateGenerousRootBudget() => new(
        StepsPerEpoch: 250_000,
        MaxNodeSlots: 65_536,
        MaxBufferBytes: 32 * 1024 * 1024,
        MaxActors: 1_024,
        MaxMailboxMsgs: 512,
        PriorityClass: PriorityClass.RealtimeUi,
        TilePlacement: TilePlacement.AutoSpread,
        TileMask: 0);

    private static LaeradrContainer CreateIdleContainer()
    {
        var node = new NodeDescriptor(NodeKind.Era, AuxCount: 0, SubOpOrLabel: 0, Payload: 0);
        var wire = new Wire(new PortRef(IsRoot: true, Index: 0, PortSlot.Principal), new PortRef(IsRoot: false, Index: 0, PortSlot.Principal));
        var draft = new NetTemplate(
            Name: "IdleBoot",
            ContentHash: ContentHash.Zero,
            RootPortCount: 1,
            Seam: new SeamMetadata(BoundaryWidth: 1, EstimatedWork: 1, EstimatedSlots: 1, PlacementHint.None),
            Nodes: ImmutableArray.Create(node),
            Wires: ImmutableArray.Create(wire),
            ActivePairs: ImmutableArray<ActivePair>.Empty);
        var hashed = draft with { ContentHash = LbcCodec.ComputeTemplateHash(draft) };
        return new LaeradrContainer(
            FormatVersion: LbcFormat.CurrentVersion,
            FeatureFlags: 0,
            Imports: ImmutableArray<ImportEntry>.Empty,
            Templates: ImmutableArray.Create(hashed),
            ConstantChunks: ImmutableArray<ConstantChunk>.Empty,
            EntryTemplateIndex: 0);
    }
}
