using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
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
using Hermjoll.OS.UxShell.Renderer;
using Hermjoll.OS.UxShell.Scene;
using Hermjoll.OS.UxShell.Shell;
using Laeradr.Isa.Codec;
using Laeradr.Isa.Model;
using Laeradr.Isa.Validator;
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
using Verdandi.Interpreter;
using Verdandi.Interpreter.Eval;
using Verdandi.Interpreter.Ir;

namespace Hermjoll.SystemAcceptance.Tests.Showcase;

/// <summary>
/// Configuration for booting a complete single-node full-stack Hermjoll machine spanning all 6 rings
/// (<c>R0</c>–<c>R5</c>): Verdandi frontend/interpreter/compiler, Laeradr ISA + chip simulator,
/// hardware edge-tile peripherals (Display, Keyboard, Pointer, IMU, Audio DSP, NIC), FLIP networking,
/// HermjollOS microkernel, orthogonal persistence, identity/micropayments, and 3D UX Shell.
/// </summary>
internal sealed record FullStackMachineOptions(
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
    string? PersistentDirectory = null,
    bool UseDiskBacking = false,
    bool DeletePersistentDirectoryOnDispose = true,
    IStorageQuotaPolicy? QuotaPolicy = null,
    Func<IdentityService, PaymentService, PrincipalId, PrincipalId, NodeId, IStorageQuotaPolicy?>? QuotaPolicyFactory = null,
    IdentityService? SharedIdentityService = null,
    ISettlementAdapter? SettlementAdapter = null,
    bool AutoUnlockVault = true,
    string VaultPassphrase = "hermjoll-capstone-vault-passphrase",
    int MeshWidth = 4,
    int MeshHeight = 4,
    ushort EdgeTileId = 0,
    ushort NicMtu = NicConstants.DefaultMtu,
    ulong BootRollbackEpoch = 1,
    ulong LastSealedRollbackEpoch = 0,
    string Name = "HermjollMachine",
    string DomainLabel = "atelier");

/// <summary>
/// Full verification report for compiling and executing a real Verdandi <c>.vrd</c> application through
/// <c>Verdandi.Interpreter</c>, <c>Verdandi.Compiler</c>, <c>IsaValidator</c>, <c>LbcCodec</c>, and
/// both <c>1x1</c> and <c>4x4</c> <c>ChipSimulator</c> tile grids.
/// </summary>
internal sealed record VerdandiAppExecutionReport(
    CompileResult CompileResult,
    EvalResult InterpreterResult,
    SimulationResult Sim1x1Result,
    SimulationResult Sim4x4Result,
    SimValue Sim1x1Value,
    SimValue Sim4x4Value,
    ContentHash BundleHash,
    uint EntryTemplateIndex,
    int LbcByteLength,
    int DecodedIntegerValue,
    bool InterpreterMatches1x1,
    bool Grid1x1Matches4x4);

/// <summary>
/// Zero-mock full-stack Hermjoll machine uniting all 12 production libraries across Rings <c>R0</c>–<c>R5</c>.
/// </summary>
internal sealed class FullStackHermjollMachine : IDisposable
{
    internal const string DefaultKernelServiceVerdandiSource = """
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

    public FullStackHermjollMachine(FullStackMachineOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.LinkBackend);

        Options = options;
        Name = options.Name;
        HwAddr = options.HwAddr;
        NetworkClock = options.NetworkClock ?? new VirtualNetworkClock(initialMilliseconds: 20_000);
        NetworkRng = options.NetworkRng ?? new DeterministicNetworkRng(options.HwAddr ^ 0x9E37_79B9_7F4A_7C15UL);
        _deletePersistentDirOnDispose = options.DeletePersistentDirectoryOnDispose;

        try
        {
            // 1. Storage & durable journals (in-memory or disk-backed for cold-restart & bit-flip self-heal).
            if (!string.IsNullOrWhiteSpace(options.PersistentDirectory) || options.UseDiskBacking)
            {
                PersistentDirectory = string.IsNullOrWhiteSpace(options.PersistentDirectory)
                    ? Path.Combine(Path.GetTempPath(), $"hermjoll-sys-acc-{Guid.NewGuid():N}")
                    : Path.GetFullPath(options.PersistentDirectory);
                Directory.CreateDirectory(PersistentDirectory);
                DiskStore = new DiskContentStore(Path.Combine(PersistentDirectory, "t2"));
                T2Store = DiskStore;
                SignedRootJournalPath = Path.Combine(PersistentDirectory, "roots.hsrj");
                DeltaJournalPath = Path.Combine(PersistentDirectory, "delta.hdlt");
            }
            else
            {
                T2Store = new InMemoryContentStore();
            }

            // 2. Laeradr ChipSimulator + PeripheralBus + all hardware edge-tile peripherals (including Audio DSP 0x0007).
            var simConfig = new SimulatorConfig(
                MeshWidth: options.MeshWidth,
                MeshHeight: options.MeshHeight,
                FaultInjector: options.ChipFaultInjector);
            Chip = new ChipSimulator(IdleContainer, simConfig);
            Bus = new PeripheralBus(Chip, directoryEdgeTileId: 0);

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

            // 3. Compile real Verdandi service bundle & execute verified 2-stage PQ KernelBoot!
            var (svcCodeHash, _, _) = CompileAndStoreVerdandi(DefaultKernelServiceVerdandiSource);
            ServiceCodeBundleHash = svcCodeHash;

            BootRootKey = options.BootRootKey ?? SigningKeyPair.Generate(options.BootSigningAlgorithm);
            BootTrustAnchor = new BootTrustAnchor(BootRootKey);

            var rootBudget = CreateGenerousRootBudget();
            var manifest = BuildStandardBootManifest(svcCodeHash, options.BootRollbackEpoch);
            var signedManifest = manifest.SignAndStore(
                BootRootKey,
                T2Store,
                seqEpoch: options.BootRollbackEpoch,
                clockTicks: Math.Max(1UL, NetworkClock.NowTicks));
            InitialBootManifestHash = signedManifest.Hash;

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
                throw new InvalidOperationException($"Verified KernelBoot failed on '{options.Name}': 0x{bootRes.ErrorCode:X4}.");
            }

            Boot = bootRes.Value;
            Microkernel = Boot.CompartmentManager;

            // 4. Reclaim NIC capability cleanly for FullStackNicFlipUnderlay.
            var reclaimedNic = Boot.ReclaimAndResetDevice(NicDeviceId);
            if (!reclaimedNic.Succeeded)
            {
                throw new InvalidOperationException($"Failed to reclaim NIC on '{options.Name}': 0x{reclaimedNic.ErrorCode:X4}.");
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
                    throw new InvalidOperationException($"Failed to configure NIC MTU on '{options.Name}': 0x{cfgResp.ErrorCode:X4}.");
                }
            }

            Underlay = new FullStackNicFlipUnderlay(
                Bus,
                NicCap,
                sinkActorId: 79_500,
                rxPoolSize: 32,
                initialTxPoolSize: 4,
                initialCredits: 256,
                creditRefillBatch: 32);

            // 5. IdentityService (Argon2id Vault Gate) + Domain/Persona provisioning + PaymentService.
            FlipIdentity = options.FlipIdentityKey ?? SigningKeyPair.Generate(options.FlipIdentityAlgorithm);
            FlipNodeId = NodeId.Derive(FlipIdentity.Algorithm, FlipIdentity.PublicKey.Span);

            var passBytes = Encoding.UTF8.GetBytes(options.VaultPassphrase);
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
                (VaultOwner, SealedVaultBlob) = Identity.InitializeLocalVault(
                    passBytes,
                    Argon2IdParameters.FastInteractive);
                // Temporarily unlock strictly for initial first-boot Domain/Persona provisioning, then honor AutoUnlockVault.
                var initUnlock = Identity.UnlockDeviceVault(AuthFactorKind.Passphrase, passBytes, VaultOwner);
                if (!initUnlock.Succeeded)
                {
                    throw new InvalidOperationException($"Failed initial vault unlock on '{options.Name}': 0x{initUnlock.ErrorCode:X4}.");
                }
            }

            SettlementAdapter = options.SettlementAdapter ?? new InMemorySettlementAdapter();
            Payments = new PaymentService(Identity, SettlementAdapter, NetworkClock, NetworkRng);

            var domRes = Identity.CreateDomain(
                autoIntroPolicy: AutoIntroPolicy.AllowMembersToContact,
                sigAlg: options.IdentitySigningAlgorithm,
                vaultOwner: VaultOwner);
            if (!domRes.Succeeded || domRes.Value is null)
            {
                throw new InvalidOperationException($"Failed to create Domain on '{options.Name}': 0x{domRes.ErrorCode:X4}.");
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
                throw new InvalidOperationException($"Failed to create Persona on '{options.Name}': 0x{persRes.ErrorCode:X4}.");
            }

            DefaultPersonaId = persRes.Value.PersonaId;
            var enrollRes = Identity.EnrollDevice(
                DefaultPersonaId,
                FlipNodeId,
                deviceLeaseTicks: 10_000_000UL,
                signingSubkeyLeaseTicks: 5_000_000UL,
                sigAlg: options.IdentitySigningAlgorithm,
                vaultOwner: VaultOwner);
            if (enrollRes.Succeeded)
            {
                DefaultDeviceInfo = enrollRes.Value;
            }

            // If configured to start Locked (e.g. First-Boot Pre-3D Vault Lock acceptance scenario), lock now!
            if (!options.AutoUnlockVault && _ownsIdentityService)
            {
                Identity.LockDeviceVault(VaultOwner);
            }

            CryptographicOperations.ZeroMemory(passBytes);

            // 6. FLIP networking + T0/T1/T2/T3 orthogonal persistence coordinator.
            PinSet = new PinSet();
            SignedRoots = new SignedRootTable();
            QuotaPolicy = options.QuotaPolicy
                ?? options.QuotaPolicyFactory?.Invoke(Identity, Payments, DefaultDomainId, DefaultPersonaId, FlipNodeId);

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

            Pager = new ChipMemPager(16 * 1024 * 1024, options.PersistenceFaultInjector);
            DeltaJournal = new DeltaJournal(DeltaJournalPath, DeltaJournal.DefaultMaxBytes, options.PersistenceFaultInjector);
            Persistence = new PersistenceManager(
                Pager,
                RegionStore,
                DeltaJournal,
                defaultSigner: FlipIdentity,
                compartmentManager: Microkernel,
                clockProvider: () => Bus.Clock.CurrentTicks,
                retainLatestCheckpoints: 8);

            // 7. HermjollOS 3D Spatial UX Shell wired directly to ALL live hardware & OS services!
            Shell = new HermjollUxShell(
                Identity,
                VaultOwner,
                DefaultPersonaId,
                DefaultDomainId,
                primaryPersonaPetname: options.Name,
                primaryDomainLabel: options.DomainLabel,
                display: Display,
                bufferTable: Bus.Buffers,
                audioDsp: AudioDsp,
                imu: Imu,
                paymentService: Payments,
                persistenceManager: Persistence,
                compartmentManager: Microkernel);

            // Populate System Status with live discovered hardware from DeviceDirectory & KernelBoot.
            foreach (var dev in Boot.HardwareManifest.Devices)
            {
                Shell.SystemStatus.UpdateDeviceStatus(
                    dev.DeviceId.ToString(CultureInfo.InvariantCulture),
                    dev.Name,
                    dev.DeviceKind,
                    DeviceState.Claimed,
                    Bus.Clock.CurrentTicks);
            }

            Shell.SystemLog.Append(
                Bus.Clock.CurrentTicks,
                LogSeverity.Info,
                "KernelBoot",
                $"Verified 2-stage boot complete ({Boot.Services.Count} Stage-2 services, {options.MeshWidth}x{options.MeshHeight} tiles).");

            // 8. A/B BootManifest upgrade controller initialized with Slot A = initial verified BootManifest.
            TcbUpgradeController = new TcbAbUpgradeController(
                this,
                new TcbBootSlotRecord(
                    BootSlot.SlotA,
                    InitialBootManifestHash,
                    ServiceCodeBundleHash,
                    options.BootRollbackEpoch,
                    Math.Max(1UL, NetworkClock.NowTicks)));
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public FullStackMachineOptions Options { get; }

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

    public ContentHash InitialBootManifestHash { get; }

    public SigningKeyPair BootRootKey { get; }

    public BootTrustAnchor BootTrustAnchor { get; }

    public BootResult Boot { get; }

    public CompartmentManager Microkernel { get; }

    public FullStackNicFlipUnderlay Underlay { get; }

    public SigningKeyPair FlipIdentity { get; }

    public NodeId FlipNodeId { get; }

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

    public HermjollUxShell Shell { get; }

    public TcbAbUpgradeController TcbUpgradeController { get; }

    public UnderlayEndpoint L2Endpoint => Underlay.LocalEndpoint;

    /// <summary>
    /// Compiles real Verdandi <c>.vrd</c> source through <c>Verdandi.Frontend</c> + <c>Verdandi.Compiler</c>,
    /// validates via <c>IsaValidator</c> + <c>LbcCodec</c>, and stores its <c>CodeBundle</c> in <see cref="T2Store"/>.
    /// </summary>
    public (ContentHash BundleHash, uint EntryTemplateIndex, HermjollObject Bundle) CompileAndStoreVerdandi(string verdandiSource)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(verdandiSource);
        var (lbcBytes, entryIdx) = CompiledCache.GetOrAdd(verdandiSource, static src =>
        {
            var compiled = VerdandiCompiler.Compile(src, new CompilerOptions(EmitDisassembly: false, ValidateOutput: true));
            if (compiled.HasErrors || compiled.Container is null)
            {
                var diag = string.Join("; ", compiled.Diagnostics.Select(static d => d.Message));
                throw new InvalidOperationException($"Verdandi compilation failed: {diag}");
            }

            var preVal = IsaValidator.Validate(compiled.Container);
            if (!preVal.IsSuccess)
            {
                throw new InvalidOperationException("IsaValidator failed on compiled container.");
            }

            var decoded = LbcCodec.Decode(compiled.LbcBytes.Span);
            if (!decoded.IsSuccess || decoded.Value is null || !IsaValidator.Validate(decoded.Value).IsSuccess)
            {
                throw new InvalidOperationException("LbcCodec round-trip validation failed.");
            }

            return (compiled.LbcBytes.ToArray(), compiled.Container.EntryTemplateIndex ?? 0u);
        });

        var bundle = HermjollObject.CreateCodeBundle([], lbcBytes);
        T2Store.Put(bundle);
        return (bundle.Hash, entryIdx, bundle);
    }

    /// <summary>
    /// Compiles a real Verdandi <c>.vrd</c> app, verifies differential equivalence against
    /// <see cref="VerdandiInterpreter.CompileAndRun"/>, executes the validated <c>.lbc</c> container on
    /// BOTH <c>1x1</c> and <c>4x4</c> <see cref="ChipSimulator"/> tile grids, and stores the <c>CodeBundle</c>.
    /// </summary>
    public VerdandiAppExecutionReport CompileVerifyAndExecuteVerdandiApp(string verdandiSource)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(verdandiSource);

        // 1. Reference interpreter execution.
        var interpResult = VerdandiInterpreter.CompileAndRun(verdandiSource, entryFunction: "Main");

        // 2. Compile Verdandi -> .lbc -> IsaValidator -> LbcCodec decode -> IsaValidator.
        var compileResult = VerdandiCompiler.Compile(verdandiSource, new CompilerOptions(EmitDisassembly: false, ValidateOutput: true));
        if (compileResult.HasErrors || compileResult.Container is null || compileResult.LbcBytes.IsEmpty)
        {
            var diag = string.Join("; ", compileResult.Diagnostics.Select(static d => $"{d.Code}: {d.Message}"));
            throw new InvalidOperationException($"Verdandi compilation failed: {diag}");
        }

        var preVal = IsaValidator.Validate(compileResult.Container);
        if (!preVal.IsSuccess)
        {
            throw new InvalidOperationException("Pre-codec IsaValidator failed.");
        }

        var decodeRes = LbcCodec.Decode(compileResult.LbcBytes.Span);
        if (!decodeRes.IsSuccess || decodeRes.Value is null || !IsaValidator.Validate(decodeRes.Value).IsSuccess)
        {
            throw new InvalidOperationException("LbcCodec decode or post-codec validation failed.");
        }

        var container = decodeRes.Value;
        var entryIdx = container.EntryTemplateIndex ?? 0u;
        var entryTemplate = container.Templates[(int)entryIdx];
        var returnRootIdx = entryTemplate.RootPortCount >= 2 ? 1u : 0u;

        // 3. Execute on 1x1 and 4x4 Laeradr ChipSimulator grids!
        var (res1x1, val1x1) = ExecuteContainerOnGrid(container, 1, 1, returnRootIdx);
        var (res4x4, val4x4) = ExecuteContainerOnGrid(container, 4, 4, returnRootIdx);

        // 4. Store content-addressed CodeBundle in T2Store.
        var bundle = HermjollObject.CreateCodeBundle([], compileResult.LbcBytes.ToArray());
        T2Store.Put(bundle);

        // 5. Exact differential value comparison (Interpreter vs 1x1 vs 4x4).
        var decodedInt = val1x1.Kind == SimValueKind.I32 ? val1x1.AsI32() : 0;
        var interpMatches = res1x1.ReachedNormalForm
            && interpResult.RuntimeError is null
            && interpResult.UnhandledEffect is null
            && interpResult.Value is IntValue iv
            && val1x1.Kind == SimValueKind.I32
            && iv.Value == val1x1.AsI32();
        var gridMatches = res1x1.ReachedNormalForm && res4x4.ReachedNormalForm && val1x1.StructurallyEquals(val4x4);

        return new VerdandiAppExecutionReport(
            compileResult,
            interpResult,
            res1x1,
            res4x4,
            val1x1,
            val4x4,
            bundle.Hash,
            entryIdx,
            compileResult.LbcBytes.Length,
            decodedInt,
            interpMatches,
            gridMatches);
    }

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

    /// <summary>
    /// Persists the active Gallery scene graph (<c>"HGAL"</c> binary format) directly into <see cref="T2Store"/>
    /// and returns its immutable content-addressed <see cref="ContentHash"/>.
    /// </summary>
    public ContentHash PersistActiveGallerySnapshot()
    {
        var bytes = Shell.SceneGraph.SerializeState();
        var obj = HermjollObject.CreateRawLeaf(bytes);
        return T2Store.Put(obj);
    }

    /// <summary>
    /// Restores a previously persisted <c>"HGAL"</c> Gallery snapshot from <see cref="T2Store"/> into
    /// <see cref="Shell"/>'s active <see cref="GallerySceneGraph"/>.
    /// </summary>
    public UxResult<GalleryState> RestoreGallerySnapshot(ContentHash hgalHash)
    {
        if (!T2Store.TryGet(hgalHash, out var obj))
        {
            return UxResult.Fail<GalleryState>(UxErrorCodes.NotFound, "Persisted HGAL snapshot not found in T2 store.");
        }

        var decoded = GallerySceneGraph.DeserializeState(obj.Payload.Span);
        if (decoded.Succeeded && decoded.Value is not null)
        {
            Shell.SceneGraph.BindState(decoded.Value);
        }

        return decoded;
    }

    public ulong StepAudioQuantum(bool advanceClock = true) => AudioDsp.ProcessQuantum(advanceClock);

    /// <summary>
    /// Simulates an abrupt power-loss &amp; cold restart against the exact same durable disk store,
    /// <c>roots.hsrj</c>, and <c>delta.hdlt</c>.
    /// </summary>
    public FullStackHermjollMachine ColdRestart(Func<FullStackMachineOptions, FullStackMachineOptions>? customize = null)
    {
        if (string.IsNullOrWhiteSpace(PersistentDirectory))
        {
            throw new InvalidOperationException("ColdRestart requires UseDiskBacking = true.");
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
        };
        if (customize is not null)
        {
            nextOptions = customize(nextOptions);
        }

        return new FullStackHermjollMachine(nextOptions);
    }

    public void Dispose() => DisposeCore(_deletePersistentDirOnDispose);

    private void DisposeCore(bool deletePersistentDirectory)
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        FlipNode?.Dispose();
        Underlay?.Dispose();
        if (Bus is not null && NicDeviceId != 0)
        {
            Bus.DetachPeripheral(NicDeviceId, HardwareErrorCodes.DeviceDisconnected);
        }

        if (Bus is not null && AudioDspDeviceId != 0)
        {
            Bus.DetachPeripheral(AudioDspDeviceId, HardwareErrorCodes.DeviceDisconnected);
        }

        if (_ownsIdentityService)
        {
            Identity?.Dispose();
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
                // Best-effort temp cleanup.
            }
        }
    }

    internal static BootManifest BuildStandardBootManifest(ContentHash svcCodeHash, ulong rollbackEpoch)
    {
        var svcBudget = new BudgetSlice(4_096, 2_048, 256 * 1024, 16, 64, PriorityClass.Interactive, TilePlacement.AutoSpread);
        var uiBudget = new BudgetSlice(8_192, 4_096, 1024 * 1024, 16, 64, PriorityClass.RealtimeUi, TilePlacement.AutoSpread);

        return new BootManifest(
            BootManifest.CurrentVersion,
            Flags: 0,
            BootRollbackEpoch: rollbackEpoch,
            [
                new BootServiceEntry(KernelBoot.PersistenceManagerServiceName, svcCodeHash, svcBudget, BootDeviceGrants.Clock | BootDeviceGrants.LocalStorage, RestartPolicy.OneForOne, PriorityClass.Interactive),
                new BootServiceEntry(KernelBoot.FlipRouterServiceName, svcCodeHash, svcBudget, BootDeviceGrants.Clock | BootDeviceGrants.NetworkInterface, RestartPolicy.OneForOne, PriorityClass.Interactive),
                new BootServiceEntry(KernelBoot.IdentityServiceName, svcCodeHash, svcBudget, BootDeviceGrants.Clock, RestartPolicy.OneForOne, PriorityClass.Interactive),
                new BootServiceEntry(KernelBoot.PaymentServiceName, svcCodeHash, svcBudget, BootDeviceGrants.Clock, RestartPolicy.OneForOne, PriorityClass.Interactive),
                new BootServiceEntry(KernelBoot.AudioServiceName, svcCodeHash, uiBudget, BootDeviceGrants.Clock | BootDeviceGrants.AudioDsp, RestartPolicy.OneForOne, PriorityClass.RealtimeUi),
                new BootServiceEntry(KernelBoot.WorkspaceCompositorServiceName, svcCodeHash, uiBudget, BootDeviceGrants.Display | BootDeviceGrants.Keyboard | BootDeviceGrants.Pointer | BootDeviceGrants.Imu, RestartPolicy.OneForOne, PriorityClass.RealtimeUi),
            ]);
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

    internal static LaeradrContainer CreateIdleContainer()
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

    private static (SimulationResult Result, SimValue Value) ExecuteContainerOnGrid(
        LaeradrContainer container,
        int meshWidth,
        int meshHeight,
        uint returnRootIndex)
    {
        var sim = new ChipSimulator(
            container,
            new SimulatorConfig(
                MeshWidth: meshWidth,
                MeshHeight: meshHeight,
                SlotsPerTile: 65_536,
                ActiveQueueCapacity: 8_192,
                MaxSteps: 500_000,
                ValidateContainer: true));
        sim.LoadEntry(tileId: 0, regionId: 0);
        var res = sim.Run(500_000);
        var val = sim.ReadRootValue(returnRootIndex, tileId: 0);
        return (res, val);
    }
}

/// <summary>
/// Deterministic multi-machine cluster connecting <c>N</c> <see cref="FullStackHermjollMachine"/> instances
/// over a shared <see cref="VirtualSwitchBackend"/>, shared <see cref="VirtualNetworkClock"/>, and FLIP transport.
/// </summary>
internal sealed class FullStackCluster : IDisposable
{
    public const ulong BaseHwAddr = 0x0000_484A_0000_0001UL;

    private readonly List<FullStackHermjollMachine> _machines;
    private readonly bool _ownsSharedIdentity;
    private bool _disposed;

    public FullStackCluster(
        int machineCount,
        SigAlg identitySigningAlgorithm = SigAlg.Ed25519,
        ushort nicMtu = NicConstants.DefaultMtu,
        int meshWidth = 4,
        int meshHeight = 4,
        bool shareIdentityService = false,
        ISettlementAdapter? sharedSettlementAdapter = null,
        Func<int, FullStackMachineOptions, FullStackMachineOptions>? customizeMachine = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(machineCount, 1);

        Clock = new VirtualNetworkClock(initialMilliseconds: 20_000);
        Rng = new DeterministicNetworkRng(0x5235_3033_CAFE_BABEUL);
        Switch = new VirtualSwitchBackend();
        SharedSettlementAdapter = sharedSettlementAdapter;
        _machines = new List<FullStackHermjollMachine>(machineCount);

        try
        {
            if (shareIdentityService)
            {
                SharedIdentity = new IdentityService(Clock, Rng);
                _ownsSharedIdentity = true;
                var pass = "cluster-capstone-vault"u8;
                var (owner, _) = SharedIdentity.InitializeLocalVault(pass, Argon2IdParameters.FastInteractive);
                var unlock = SharedIdentity.UnlockDeviceVault(AuthFactorKind.Passphrase, pass, owner);
                if (!unlock.Succeeded)
                {
                    throw new InvalidOperationException($"Failed to unlock shared cluster vault: 0x{unlock.ErrorCode:X4}.");
                }
            }

            for (var i = 0; i < machineCount; i++)
            {
                var baseOpts = new FullStackMachineOptions(
                    HwAddr: BaseHwAddr + (ulong)i,
                    LinkBackend: Switch,
                    NetworkClock: Clock,
                    NetworkRng: Rng,
                    IdentitySigningAlgorithm: identitySigningAlgorithm,
                    SharedIdentityService: SharedIdentity,
                    SettlementAdapter: sharedSettlementAdapter,
                    MeshWidth: meshWidth,
                    MeshHeight: meshHeight,
                    EdgeTileId: (ushort)(i % Math.Max(1, meshWidth * meshHeight)),
                    NicMtu: nicMtu,
                    Name: $"Machine{(char)('A' + i)}");

                var finalOpts = customizeMachine is not null ? customizeMachine(i, baseOpts) : baseOpts;
                _machines.Add(new FullStackHermjollMachine(finalOpts));
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public VirtualNetworkClock Clock { get; }

    public DeterministicNetworkRng Rng { get; }

    public VirtualSwitchBackend Switch { get; }

    public IdentityService? SharedIdentity { get; }

    public ISettlementAdapter? SharedSettlementAdapter { get; }

    public IReadOnlyList<FullStackHermjollMachine> Machines => _machines;

    public FullStackHermjollMachine this[int index] => _machines[index];

    public void ReplaceMachine(int index, FullStackHermjollMachine replacement)
    {
        ArgumentNullException.ThrowIfNull(replacement);
        _machines[index] = replacement;
    }

    public void Partition(IEnumerable<int> groupA, IEnumerable<int> groupB) =>
        Switch.Partition(
            groupA.Select(i => _machines[i].HwAddr),
            groupB.Select(i => _machines[i].HwAddr));

    public void Heal() => Switch.Heal();

    public async Task<FlipSession> ConnectAsync(int fromIndex, int toIndex)
    {
        var connectTask = _machines[fromIndex].FlipNode.ConnectAsync(_machines[toIndex].L2Endpoint);
        DrainCluster(() => connectTask.IsCompleted, maxSteps: 200, stepMs: 25);
        return await connectTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
    }

    public async Task<FlipSession[][]> ConnectFullMeshAsync()
    {
        var n = _machines.Count;
        var sessions = new FlipSession[n][];
        for (var i = 0; i < n; i++)
        {
            sessions[i] = new FlipSession[n];
            for (var j = 0; j < n; j++)
            {
                if (i != j)
                {
                    sessions[i][j] = await ConnectAsync(i, j).ConfigureAwait(false);
                }
            }
        }

        return sessions;
    }

    public async Task<T> RunWithDrainAsync<T>(Task<T> task, int maxSteps = 250, long stepMs = 20)
    {
        ArgumentNullException.ThrowIfNull(task);
        DrainCluster(() => task.IsCompleted, maxSteps: maxSteps, stepMs: stepMs);
        return await task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
    }

    public int StepCluster(long advanceMs = 15)
    {
        if (advanceMs > 0)
        {
            Clock.AdvanceMilliseconds(advanceMs);
        }

        var activity = Switch.StepSwitch();
        for (var i = 0; i < _machines.Count; i++)
        {
            var m = _machines[i];
            if (advanceMs > 0)
            {
                m.Bus.Clock.Advance((ulong)advanceMs);
            }

            activity += m.Bus.AdvanceDelayedCommands();
            m.FlipNode.Tick();
        }

        return activity;
    }

    public int DrainCluster(Func<bool>? stopWhen = null, int maxSteps = 250, long stepMs = 25)
    {
        var totalSteps = 0;
        for (var step = 0; step < maxSteps; step++)
        {
            if (stopWhen is not null && stopWhen())
            {
                return totalSteps;
            }

            var activity = StepCluster(stepMs);
            totalSteps++;

            if (stopWhen is not null && stopWhen())
            {
                return totalSteps;
            }

            if (activity == 0 && Switch.PendingDelayedCount > 0)
            {
                Switch.FlushPending();
            }
            else if (stopWhen is null && activity == 0 && Switch.PendingDelayedCount == 0)
            {
                break;
            }
        }

        return totalSteps;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_machines is not null)
        {
            for (var i = 0; i < _machines.Count; i++)
            {
                _machines[i]?.Dispose();
            }
        }

        if (_ownsSharedIdentity)
        {
            SharedIdentity?.Dispose();
        }
    }
}

/// <summary>
/// Bridges a real <see cref="NicEdgeActor"/> (via <see cref="PeripheralBus"/>, linear <see cref="BufferCap"/> pools,
/// and credit-gated events) directly into <see cref="IFlipUnderlay"/>.
/// </summary>
internal sealed class FullStackNicFlipUnderlay : IFlipUnderlay
{
    private sealed class TxSlot(BufferCap buffer)
    {
        public BufferCap Buffer { get; } = buffer;

        public byte[] RequestBytes { get; } = new byte[TransmitBufferRequest.ByteSize];
    }

    private readonly PeripheralBus _bus;
    private readonly CapabilityToken _nicCap;
    private readonly uint _sinkActorId;
    private readonly ulong _hwAddr;
    private readonly ulong _packetBufferBytes;
    private readonly uint _creditRefillBatch;

    private readonly Lock _txLock = new();
    private readonly Lock _rxRefillLock = new();
    private readonly Stack<TxSlot> _txPool = new();
    private readonly List<BufferCap> _allocatedTxBuffers = [];
    private readonly List<BufferCap> _allocatedRxBuffers = [];
    private readonly ConcurrentDictionary<uint, byte[]> _rxCapWireBytes = new();

    private uint _consumedCredits;
    private long _txFramesSent;
    private long _rxFramesDelivered;
    private int _disposed;

    public FullStackNicFlipUnderlay(
        PeripheralBus bus,
        CapabilityToken nicCap,
        uint sinkActorId,
        int rxPoolSize = 32,
        int initialTxPoolSize = 4,
        uint initialCredits = 256,
        uint creditRefillBatch = 32)
    {
        _bus = bus;
        _nicCap = nicCap;
        _sinkActorId = sinkActorId;

        var infoResp = _bus.Send(_nicCap, NicCommandIds.GetNicInfo);
        var info = NicInfo.Decode(infoResp.PayloadBytes.Span);
        _hwAddr = info.HwAddr;
        ActiveMtu = info.ActiveMtu;
        LocalEndpoint = FormatL2Endpoint(_hwAddr);
        _packetBufferBytes = BufferCapTable.AlignUp64(info.ActiveMtu);
        _creditRefillBatch = Math.Max(1U, Math.Min(creditRefillBatch, initialCredits / 2U > 0U ? initialCredits / 2U : 1U));

        var sinkCap = _bus.RegisterSink(_sinkActorId, onEvent: OnHardwareEvent);
        var subResp = _bus.Send(
            _nicCap,
            PeripheralCommandIds.Subscribe,
            PeripheralBus.PackSubscribeArg(NicStreamMask.All, initialCredits),
            sinkCap.ToBytes());
        if (!subResp.Succeeded)
        {
            throw new InvalidOperationException($"NIC Subscribe failed: 0x{subResp.ErrorCode:X4}.");
        }

        var effectiveRx = Math.Min(rxPoolSize, info.MaxRxPool);
        for (var i = 0; i < effectiveRx; i++)
        {
            var rxCap = AllocatePacketBuffer();
            var encodedCap = rxCap.ToBytes();
            _rxCapWireBytes[rxCap.BufferId] = encodedCap;
            _allocatedRxBuffers.Add(rxCap);
            _bus.Send(_nicCap, NicCommandIds.PostRxBuffer, payload: encodedCap);
        }

        var effectiveTx = Math.Min(initialTxPoolSize, info.MaxTxInFlight);
        for (var i = 0; i < effectiveTx; i++)
        {
            var txCap = AllocatePacketBuffer();
            _allocatedTxBuffers.Add(txCap);
            _txPool.Push(new TxSlot(txCap));
        }
    }

    public UnderlayEndpoint LocalEndpoint { get; }

    public int ActiveMtu { get; }

    public long TxFramesSent => Interlocked.Read(ref _txFramesSent);

    public long RxFramesDelivered => Interlocked.Read(ref _rxFramesDelivered);

    public event EventHandler<DatagramReceivedEventArgs>? DatagramReceived;

    public static UnderlayEndpoint FormatL2Endpoint(ulong hwAddr) =>
        new(hwAddr.ToString("X16", CultureInfo.InvariantCulture), NicProtocolTags.Flip, IsL2: true);

    public void Send(UnderlayEndpoint destination, ReadOnlySpan<byte> datagram)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var dstAddr = ulong.Parse(destination.Address, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        TransmitFrame(dstAddr, datagram);
    }

    public void Broadcast(ReadOnlySpan<byte> datagram)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        TransmitFrame(NicConstants.BroadcastAddress, datagram);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _bus.Send(_nicCap, PeripheralCommandIds.Unsubscribe, NicStreamMask.All);
        _bus.TerminateSink(_sinkActorId);

        lock (_rxRefillLock)
        {
            _bus.Send(_nicCap, NicCommandIds.DrainRxBuffers, argument: 0);
            for (var i = 0; i < _allocatedRxBuffers.Count; i++)
            {
                _bus.Send(_nicCap, NicCommandIds.FreePacketBuffer, payload: _allocatedRxBuffers[i].ToBytes());
            }

            _allocatedRxBuffers.Clear();
        }

        lock (_txLock)
        {
            for (var i = 0; i < _allocatedTxBuffers.Count; i++)
            {
                _bus.Send(_nicCap, NicCommandIds.FreePacketBuffer, payload: _allocatedTxBuffers[i].ToBytes());
            }

            _allocatedTxBuffers.Clear();
            _txPool.Clear();
        }
    }

    private void TransmitFrame(ulong dstAddr, ReadOnlySpan<byte> datagram)
    {
        TxSlot slot;
        lock (_txLock)
        {
            slot = _txPool.Count > 0 ? _txPool.Pop() : AllocateFreshTxSlot();
        }

        var returnToPool = false;
        try
        {
            if (!_bus.Buffers.TryWriteComputeBytes(slot.Buffer, 0, datagram, out _))
            {
                return;
            }

            var meta = new TxMeta(dstAddr, NicProtocolTags.Flip, 0, (ushort)datagram.Length);
            slot.Buffer.WriteTo(slot.RequestBytes.AsSpan(0, BufferCap.ByteSize));
            meta.WriteTo(slot.RequestBytes.AsSpan(BufferCap.ByteSize, TxMeta.ByteSize));

            var resp = _bus.Send(_nicCap, NicCommandIds.TransmitBuffer, payload: slot.RequestBytes);
            if (resp.Succeeded)
            {
                returnToPool = true;
                var txResult = TxResult.Decode(resp.PayloadBytes.Span);
                if (txResult.Status == TxStatus.Sent)
                {
                    Interlocked.Increment(ref _txFramesSent);
                }
            }
        }
        finally
        {
            lock (_txLock)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    _bus.Send(_nicCap, NicCommandIds.FreePacketBuffer, payload: slot.Buffer.ToBytes());
                }
                else if (returnToPool)
                {
                    _txPool.Push(slot);
                }
            }
        }
    }

    private TxSlot AllocateFreshTxSlot()
    {
        var cap = AllocatePacketBuffer();
        _allocatedTxBuffers.Add(cap);
        return new TxSlot(cap);
    }

    private BufferCap AllocatePacketBuffer()
    {
        var resp = _bus.Send(_nicCap, NicCommandIds.AllocPacketBuffer, argument: _packetBufferBytes);
        if (!resp.Succeeded || !BufferCap.TryReadFrom(resp.PayloadBytes.Span, out var cap))
        {
            throw new InvalidOperationException($"AllocPacketBuffer failed: 0x{resp.ErrorCode:X4}.");
        }

        return cap;
    }

    private void OnHardwareEvent(PushedHardwareEvent evt)
    {
        _bus.TryDequeueSinkEvent(_sinkActorId, out _);
        if (evt.EventTag == NicEventTag.RxBufferFrame)
        {
            var rxEvt = RxBufferFrameEvent.Decode(evt.Payload.Span);
            var payloadLen = rxEvt.Header.PayloadLength;
            var frameCopy = payloadLen == 0 ? [] : new byte[payloadLen];
            var readOk = payloadLen == 0 || _bus.Buffers.TryReadComputeBytes(rxEvt.Buffer, 0, frameCopy, out _);

            var capBytes = _rxCapWireBytes.GetOrAdd(rxEvt.Buffer.BufferId, static (_, c) => c.ToBytes(), rxEvt.Buffer);
            uint toGrant = 0;
            lock (_rxRefillLock)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    _bus.Send(_nicCap, NicCommandIds.FreePacketBuffer, payload: capBytes);
                    return;
                }

                _bus.Send(_nicCap, NicCommandIds.PostRxBuffer, payload: capBytes);
                _consumedCredits++;
                if (_consumedCredits >= _creditRefillBatch)
                {
                    toGrant = _consumedCredits;
                    _consumedCredits = 0;
                }
            }

            if (toGrant > 0 && Volatile.Read(ref _disposed) == 0)
            {
                _bus.Send(_nicCap, PeripheralCommandIds.GrantCredits, PeripheralBus.PackSubscribeArg(NicStreamMask.All, toGrant));
            }

            if (readOk && Volatile.Read(ref _disposed) == 0 && rxEvt.Header.ProtocolTag == NicProtocolTags.Flip)
            {
                Interlocked.Increment(ref _rxFramesDelivered);
                DatagramReceived?.Invoke(this, new DatagramReceivedEventArgs(FormatL2Endpoint(rxEvt.Header.SrcAddr), frameCopy));
            }
        }
    }
}
