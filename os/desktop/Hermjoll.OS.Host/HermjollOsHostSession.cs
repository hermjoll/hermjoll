using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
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
using Hermjoll.OS.UxShell.Input;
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

namespace Hermjoll.OS.Host;

/// <summary>
/// Live interactive HermjollOS host runtime uniting all 6 rings (<c>R0</c>–<c>R5</c>) on a real
/// Laeradr 4x4 <see cref="ChipSimulator"/>, <see cref="PeripheralBus"/>, real cross-process
/// <see cref="UdpEncapBackend"/> + <see cref="NicEdgeActor"/> + <see cref="FlipPeerNode"/>
/// (1-RTT PQ X25519+ML-KEM-768 sessions), <see cref="KernelBoot"/>, orthogonal persistence,
/// Argon2id Vault Gate, and <see cref="HermjollUxShell"/> 3D Gallery Compositor.
/// Shared by both <c>Hermjoll.Desktop</c> and <c>Laeradr.Workbench</c> ("Boot HermjollOS" mode).
/// </summary>
public sealed class HermjollOsHostSession : IDisposable
{
    public const string DefaultKernelServiceVerdandiSource = """
        func Main yields i32
            ret 20 + 22
        end
        """;

    public const string DefaultDemoAppVerdandiSource = """
        func Main yields i32
            let a = 6 * 7
            ret a + 58
        end
        """;

    private static ReadOnlySpan<byte> DiscoveryMagic => "HDP2"u8;
    private const byte DiscoveryKindHello = 1;
    private const byte DiscoveryKindReply = 2;

    private static ReadOnlySpan<byte> PeerAppMagic => "HPM1"u8;
    private const byte PeerAppKindChat = 1;
    private const byte PeerAppKindSignedNote = 2;

    private static readonly ConcurrentDictionary<string, (byte[] LbcBytes, uint EntryTemplateIndex)> CompiledCache = new(StringComparer.Ordinal);
    private static readonly LaeradrContainer IdleContainer = CreateIdleContainer();

    private readonly Lock _sessionLock = new();
    private readonly ConcurrentDictionary<NodeId, ConnectedPeerInfo> _peers = new();
    private readonly ConcurrentDictionary<NodeId, Task> _inFlightHandshakes = new();
    private readonly HashSet<string> _savedPeerEndPoints = new(StringComparer.Ordinal);
    private readonly HashSet<ContentHash> _pinnedHashes = [];
    private readonly List<PeerFeedEntry> _peerFeed = [];
    private readonly StringBuilder _lockedPassphraseBuffer = new();

    private readonly ulong _systemStatusCompartmentId;
    private readonly ulong _guideCompartmentId;
    private readonly ulong _journalCompartmentId;
    private readonly ulong _contactsCompartmentId;
    private readonly ulong _liveCodeCompartmentId;
    private readonly ulong _personaPickerCompartmentId;
    private readonly SigningKeyPair _shellActorKey;
    private readonly List<PersistedPersonaEntry> _additionalPersonas = [];
    private readonly LaeradrContainer _kernelBootServiceContainer;

    private string _lastVerdandiResultSummary = "Not run yet (click Run Verdandi App)";
    private string _lastVerdandiSource = DefaultDemoAppVerdandiSource;
    private long _lastDiscoveryBroadcastMs;
    private long _lastDiskSaveMs;
    private ulong _signedNoteEpoch = 1;
    private ulong _clockMs = 20_000;
    private bool _bootServiceExecutedOnChip;
    private bool _surfacesDirty = true;
    private bool _frameDirty = true;
    private bool _diskDirty;
    private ulong? _activeDragCompId;
    private float _dragGrabOffsetThetaDeg;
    private float _dragGrabOffsetYMeters;
    private GallerySlot _dragLastSlot;
    private long _lastRenderedUtcJdn;
    private ulong _lastRenderedUtcWholeSec;
    private int _disposed;

    public HermjollOsHostSession(HermjollOsHostOptions? options = null)
    {
        Options = options ?? new HermjollOsHostOptions();

        try
        {
            // 1. Open persistent disk directory (if configured) and detect cold boot from existing machine disk state.
            MachineDiskState? loadedDiskState = null;
            SealedVaultBlob? loadedVaultBlob = null;
            if (!string.IsNullOrWhiteSpace(Options.DataDirectory))
            {
                PersistentDirectory = Path.GetFullPath(Options.DataDirectory);
                Directory.CreateDirectory(PersistentDirectory);
                DiskStore = new DiskContentStore(Path.Combine(PersistentDirectory, "t2"));
                T2Store = DiskStore;
                SignedRootJournalPath = Path.Combine(PersistentDirectory, "roots.hsrj");
                DeltaJournalPath = Path.Combine(PersistentDirectory, "delta.hdlt");

                if (MachineDiskState.TryLoad(PersistentDirectory, out loadedDiskState, out loadedVaultBlob) &&
                    loadedDiskState is not null &&
                    loadedVaultBlob is not null)
                {
                    IsColdBootFromDisk = true;
                }
            }
            else
            {
                T2Store = new InMemoryContentStore();
            }

            BootCount = loadedDiskState is not null ? loadedDiskState.BootCount + 1 : 1;
            BootRollbackEpoch = loadedDiskState is not null ? Math.Max(1UL, loadedDiskState.BootRollbackEpoch) : 1UL;
            DomainLabel = !string.IsNullOrWhiteSpace(loadedDiskState?.DomainLabel)
                ? loadedDiskState.DomainLabel
                : Options.DomainLabel;

            // 2. Bind real cross-process UDP encapsulation backend (reusing persisted port when free if ListenPort == 0).
            var listenIp = Options.ListenAddress ?? IPAddress.Loopback;
            var preferredPort = Options.ListenPort > 0
                ? Options.ListenPort
                : (loadedDiskState?.LastListenPort ?? 0);
            UdpBackend = BindUdpBackend(listenIp, Options.ListenPort, preferredPort);
            LocalUdpEndPoint = UdpBackend.LocalEndPoint;
            MachineName = !string.IsNullOrWhiteSpace(Options.MachineName)
                ? Options.MachineName.Trim()
                : (!string.IsNullOrWhiteSpace(loadedDiskState?.MachineName)
                    ? loadedDiskState.MachineName
                    : $"Hermjoll-{LocalUdpEndPoint.Port}");

            if (Options.AutoDiscoverLocalhostPorts)
            {
                for (var port = HermjollOsHostOptions.DefaultDiscoveryPortStart;
                     port <= HermjollOsHostOptions.DefaultDiscoveryPortEnd;
                     port++)
                {
                    if (port != LocalUdpEndPoint.Port)
                    {
                        UdpBackend.AddBootstrapEndPoint(new IPEndPoint(IPAddress.Loopback, port));
                    }
                }
            }

            if (loadedDiskState?.SavedPeerEndPoints is not null)
            {
                for (var i = 0; i < loadedDiskState.SavedPeerEndPoints.Count; i++)
                {
                    var epText = loadedDiskState.SavedPeerEndPoints[i];
                    if (HermjollOsHostOptions.TryParseEndPoint(epText, out var savedEp) &&
                        !savedEp.Equals(LocalUdpEndPoint))
                    {
                        _savedPeerEndPoints.Add(savedEp.ToString());
                        UdpBackend.AddBootstrapEndPoint(savedEp);
                    }
                }
            }

            if (Options.BootstrapPeers is not null)
            {
                for (var i = 0; i < Options.BootstrapPeers.Count; i++)
                {
                    var ep = Options.BootstrapPeers[i];
                    if (!ep.Equals(LocalUdpEndPoint))
                    {
                        _savedPeerEndPoints.Add(ep.ToString());
                        UdpBackend.AddBootstrapEndPoint(ep);
                    }
                }
            }

            // 3. Reload persisted machine cryptographic identity or generate fresh keys on first boot.
            FlipIdentity = loadedDiskState is not null
                ? loadedDiskState.FlipIdentity.ToKeyPair()
                : SigningKeyPair.Generate(SigAlg.Ed25519);
            FlipNodeId = NodeId.Derive(FlipIdentity.Algorithm, FlipIdentity.PublicKey.Span);
            HwAddr = DeriveUnicastHwAddr(FlipNodeId);

            // 4. Fresh volatile silicon: brand-new Laeradr 4x4 ChipSimulator + PeripheralBus + hardware peripherals.
            Chip = new ChipSimulator(
                IdleContainer,
                new SimulatorConfig(
                    MeshWidth: Options.MeshWidth,
                    MeshHeight: Options.MeshHeight));
            Bus = new PeripheralBus(Chip, directoryEdgeTileId: 0, enableReplayRecording: false);
            Bus.Clock.SetUtcSource(
                static () => JulianDate.FromDateTimeOffset(DateTimeOffset.UtcNow),
                ClockStatus.RtcValid | ClockStatus.HostBacked);

            Display = new DisplayEdgeActor(
                Bus.Directory.AllocatePeripheralActorId(),
                Bus.Buffers,
                Bus.Clock,
                edgeTileId: 0,
                name: $"{MachineName}.Display");
            if (Options.DisplayWidth != DisplayEdgeActor.DefaultWidth ||
                Options.DisplayHeight != DisplayEdgeActor.DefaultHeight)
            {
                Display.SetDynamicViewportSize((uint)Math.Max(320, Options.DisplayWidth), (uint)Math.Max(200, Options.DisplayHeight));
            }

            DisplayDeviceId = Bus.AttachPeripheral(Display).DeviceId;

            Keyboard = new KeyboardEdgeActor(
                Bus.Directory.AllocatePeripheralActorId(),
                Bus.Clock,
                edgeTileId: 0,
                name: $"{MachineName}.Keyboard");
            KeyboardDeviceId = Bus.AttachPeripheral(Keyboard).DeviceId;

            PointerDevice = new PointerEdgeActor(
                Bus.Directory.AllocatePeripheralActorId(),
                Bus.Clock,
                edgeTileId: 0,
                name: $"{MachineName}.Pointer");
            PointerDeviceId = Bus.AttachPeripheral(PointerDevice).DeviceId;

            Imu = new ImuEdgeActor(
                Bus.Directory.AllocatePeripheralActorId(),
                Bus.Clock,
                edgeTileId: 0,
                name: $"{MachineName}.Imu6Axis");
            ImuDeviceId = Bus.AttachPeripheral(Imu).DeviceId;

            Nic = new NicEdgeActor(
                Bus.Directory.AllocatePeripheralActorId(),
                HwAddr,
                Bus.Buffers,
                Bus.Clock,
                UdpBackend,
                edgeTileId: 0,
                name: $"{MachineName}.Nic",
                maxRxPool: 64,
                maxTxInFlight: 64,
                maxCredits: 512);
            NicDeviceId = Bus.AttachPeripheral(Nic).DeviceId;

            AudioVirtualBackend = new VirtualAudioClockBackend(createDefaultEndpoints: true);
            AudioHostBridge = new HostAudioBridgeBackend(AudioVirtualBackend);
            AudioDsp = new AudioDspEdgeActor(
                Bus.Directory.AllocatePeripheralActorId(),
                Bus.Buffers,
                Bus.Clock,
                AudioHostBridge,
                edgeTileId: 0,
                name: $"{MachineName}.AudioDsp");
            AudioDspDeviceId = Bus.AttachPeripheral(AudioDsp).DeviceId;

            // 5. Compile/store Stage-2 kernel service bundle & run verified Hybrid-PQ KernelBoot against persistent BootRootKey.
            var (svcHash, _, svcBundle) = CompileAndStoreVerdandi(DefaultKernelServiceVerdandiSource);
            ServiceCodeBundleHash = svcHash;
            var decodedBootSvc = LbcCodec.Decode(svcBundle.Payload.Span);
            _kernelBootServiceContainer = decodedBootSvc.IsSuccess && decodedBootSvc.Value is not null
                ? decodedBootSvc.Value
                : IdleContainer;
            BootRootKey = loadedDiskState is not null
                ? loadedDiskState.BootRootKey.ToKeyPair()
                : SigningKeyPair.Generate(SigAlg.HybridEd25519MlDsa65);
            var bootAnchor = new BootTrustAnchor(BootRootKey);

            var manifest = BuildStandardBootManifest(svcHash, rollbackEpoch: BootRollbackEpoch);
            var signedManifest = manifest.SignAndStore(BootRootKey, T2Store, seqEpoch: BootRollbackEpoch, clockTicks: BootCount);
            InitialBootManifestHash = signedManifest.Hash;

            var bootRes = KernelBoot.Boot(
                Bus,
                T2Store,
                signedManifest.Hash,
                bootAnchor,
                CreateGenerousRootBudget(),
                lastSealedRollbackEpoch: 0,
                chipTileCount: Options.MeshWidth * Options.MeshHeight,
                loadServicesIntoSimulator: true);
            if (!bootRes.Succeeded || bootRes.Value is null)
            {
                throw new InvalidOperationException($"Verified KernelBoot failed on '{MachineName}': 0x{bootRes.ErrorCode:X4}.");
            }

            Boot = bootRes.Value;
            Microkernel = Boot.CompartmentManager;

            // 6. Reclaim NIC capability cleanly for live NicFlipUnderlay -> FlipPeerNode.
            var reclaimedNic = Boot.ReclaimAndResetDevice(NicDeviceId);
            if (!reclaimedNic.Succeeded)
            {
                throw new InvalidOperationException($"NIC reclaim failed: 0x{reclaimedNic.ErrorCode:X4}.");
            }

            NicCap = reclaimedNic.Value;
            Underlay = new NicFlipUnderlay(Bus, NicCap, sinkActorId: 79_500);
            Underlay.LinkDiscoveryFrameReceived += OnLinkDiscoveryFrameReceived;

            // 7. IdentityService (Argon2id Vault Gate): three-tier hierarchy
            //    Machine Domain -> Personal Domain -> User Personas (cold-reloaded OR provisioned on first boot).
            Identity = new IdentityService(SystemNetworkClock.Instance, CryptoNetworkRng.Instance);
            var passBytes = Encoding.UTF8.GetBytes(Options.VaultPassphrase);
            try
            {
                if (loadedDiskState is not null && loadedVaultBlob is not null)
                {
                    SealedVaultBlob = loadedVaultBlob;
                    VaultOwner = Identity.RestoreSealedVault(loadedVaultBlob);
                    DefaultDomainId = ContentHash.TryParseHex(loadedDiskState.DefaultDomainIdHex, out var domHash)
                        ? new PrincipalId(domHash)
                        : VaultOwner;
                    MachineDomainId = !string.IsNullOrWhiteSpace(loadedDiskState.MachineDomainIdHex) &&
                                      ContentHash.TryParseHex(loadedDiskState.MachineDomainIdHex, out var machDomHash)
                        ? new PrincipalId(machDomHash)
                        : DefaultDomainId;
                    DefaultPersonaId = ContentHash.TryParseHex(loadedDiskState.DefaultPersonaIdHex, out var persHash)
                        ? new PrincipalId(persHash)
                        : VaultOwner;
                    SecondaryPersonaId = !string.IsNullOrWhiteSpace(loadedDiskState.SecondaryPersonaIdHex) &&
                                         ContentHash.TryParseHex(loadedDiskState.SecondaryPersonaIdHex, out var secPersHash)
                        ? new PrincipalId(secPersHash)
                        : PrincipalId.Zero;

                    if (loadedDiskState.AdditionalPersonas is not null)
                    {
                        for (var i = 0; i < loadedDiskState.AdditionalPersonas.Count; i++)
                        {
                            _additionalPersonas.Add(loadedDiskState.AdditionalPersonas[i]);
                        }
                    }

                    if (!Options.StartLocked)
                    {
                        // Unlock against the real persisted Argon2id vault; wrong passphrase stays safely Locked!
                        _ = Identity.UnlockDeviceVault(AuthFactorKind.Passphrase, passBytes, VaultOwner);
                    }
                }
                else
                {
                    (VaultOwner, SealedVaultBlob) = Identity.InitializeLocalVault(passBytes, Argon2IdParameters.FastInteractive);
                    var initUnlock = Identity.UnlockDeviceVault(AuthFactorKind.Passphrase, passBytes, VaultOwner);
                    if (!initUnlock.Succeeded)
                    {
                        throw new InvalidOperationException($"Initial vault unlock failed: 0x{initUnlock.ErrorCode:X4}.");
                    }

                    // Tier 1: Machine Domain ({MachineName}.machine) owning hardware peripherals, system logs & admin caps.
                    var machineDomRes = Identity.CreateDomain(
                        autoIntroPolicy: AutoIntroPolicy.Deny,
                        sigAlg: SigAlg.Ed25519,
                        vaultOwner: VaultOwner);
                    if (!machineDomRes.Succeeded || machineDomRes.Value is null)
                    {
                        throw new InvalidOperationException($"CreateDomain(Machine) failed: 0x{machineDomRes.ErrorCode:X4}.");
                    }

                    MachineDomainId = machineDomRes.Value.DomainId;

                    // Tier 2: Personal Domain (DomainLabel) owning sovereign user journals, galleries & enrolled devices.
                    var domRes = Identity.CreateDomain(
                        autoIntroPolicy: AutoIntroPolicy.AllowMembersToContact,
                        sigAlg: SigAlg.Ed25519,
                        vaultOwner: VaultOwner);
                    if (!domRes.Succeeded || domRes.Value is null)
                    {
                        throw new InvalidOperationException($"CreateDomain(Personal) failed: 0x{domRes.ErrorCode:X4}.");
                    }

                    DefaultDomainId = domRes.Value.DomainId;

                    // Tier 3: Primary user Persona + secondary starter Persona ("Work") inside Personal Domain.
                    var persRes = Identity.CreatePersona(
                        DefaultDomainId,
                        ContactPolicy.AllowDirectAndSharedDomain,
                        SigAlg.Ed25519,
                        selfClaimName: MachineName,
                        vaultOwner: VaultOwner);
                    if (!persRes.Succeeded || persRes.Value is null)
                    {
                        throw new InvalidOperationException($"CreatePersona(Primary) failed: 0x{persRes.ErrorCode:X4}.");
                    }

                    DefaultPersonaId = persRes.Value.PersonaId;
                    _ = Identity.EnrollDevice(
                        DefaultPersonaId,
                        FlipNodeId,
                        deviceLeaseTicks: 10_000_000UL,
                        signingSubkeyLeaseTicks: 5_000_000UL,
                        sigAlg: SigAlg.Ed25519,
                        vaultOwner: VaultOwner);

                    var workRes = Identity.CreatePersona(
                        DefaultDomainId,
                        ContactPolicy.AllowDirectAndSharedDomain,
                        SigAlg.Ed25519,
                        selfClaimName: "Work",
                        vaultOwner: VaultOwner);
                    if (!workRes.Succeeded || workRes.Value is null)
                    {
                        throw new InvalidOperationException($"CreatePersona(Work) failed: 0x{workRes.ErrorCode:X4}.");
                    }

                    SecondaryPersonaId = workRes.Value.PersonaId;
                    _additionalPersonas.Add(new PersistedPersonaEntry(
                        SecondaryPersonaId.Value.ToString(),
                        DefaultDomainId.Value.ToString(),
                        "Work",
                        DomainLabel,
                        InitialBalanceMicroJoules: 100_000L));

                    if (Options.StartLocked)
                    {
                        Identity.LockDeviceVault(VaultOwner);
                    }
                }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(passBytes);
            }

            SettlementAdapter = new InMemorySettlementAdapter();
            Payments = new PaymentService(Identity, SettlementAdapter, SystemNetworkClock.Instance, CryptoNetworkRng.Instance);

            // 8. Real FLIP peer node + T0/T1/T2/T3 orthogonal persistence (replays roots.hsrj automatically).
            PinSet = new PinSet();
            SignedRoots = new SignedRootTable();
            FlipNode = new FlipPeerNode(
                Underlay,
                FlipIdentity,
                T2Store,
                SystemNetworkClock.Instance,
                CryptoNetworkRng.Instance,
                new FlipPeerConfig(),
                new DefaultStorageQuotaPolicy(clock: SystemNetworkClock.Instance),
                SignedRoots);

            // Fresh volatile shell actor key per boot (clean causal sequence start while machine FlipNodeId/HwAddr persist!).
            _shellActorKey = SigningKeyPair.Generate(SigAlg.Ed25519);
            LocalShellActorAddr = FlipNode.RegisterActor(_shellActorKey, routeEpoch: BootCount, OnPeerActorMessageReceived);

            RegionStore = new TieredRegionStore(
                T2Store,
                PinSet,
                SignedRoots,
                FlipNode,
                clock: SystemNetworkClock.Instance,
                signedRootJournalPath: SignedRootJournalPath);
            Pager = new ChipMemPager(16 * 1024 * 1024);
            DeltaJournal = new DeltaJournal(DeltaJournalPath);
            Persistence = new PersistenceManager(
                Pager,
                RegionStore,
                DeltaJournal,
                defaultSigner: FlipIdentity,
                compartmentManager: Microkernel,
                clockProvider: () => Bus.Clock.CurrentTicks,
                retainLatestCheckpoints: 8);

            // Re-pin persisted T2 object hashes & restore monotonic SignedNoteEpoch, PeerFeed, and Verdandi state.
            if (loadedDiskState is not null)
            {
                _signedNoteEpoch = Math.Max(1UL, loadedDiskState.SignedNoteEpoch);
                _lastVerdandiSource = string.IsNullOrWhiteSpace(loadedDiskState.LastVerdandiSource)
                    ? DefaultDemoAppVerdandiSource
                    : loadedDiskState.LastVerdandiSource;
                _lastVerdandiResultSummary = string.IsNullOrWhiteSpace(loadedDiskState.LastVerdandiResultSummary)
                    ? "Not run yet (click Run Verdandi App)"
                    : loadedDiskState.LastVerdandiResultSummary;

                for (var i = 0; i < loadedDiskState.PinnedHashHexes.Count; i++)
                {
                    if (ContentHash.TryParseHex(loadedDiskState.PinnedHashHexes[i], out var pinHash) && T2Store.Contains(pinHash))
                    {
                        PinSet.Pin(new PinRecord(pinHash, PinKind.LocalPersistent), T2Store);
                        _pinnedHashes.Add(pinHash);
                    }
                }

                for (var i = 0; i < loadedDiskState.PeerFeed.Count; i++)
                {
                    _peerFeed.Add(loadedDiskState.PeerFeed[i].ToEntry());
                }
            }

            // 9. HermjollOS 3D Spatial UX Shell wired directly to ALL live hardware & OS services.
            Shell = new HermjollUxShell(
                Identity,
                VaultOwner,
                DefaultPersonaId,
                DefaultDomainId,
                primaryPersonaPetname: MachineName,
                primaryDomainLabel: DomainLabel,
                display: Display,
                bufferTable: Bus.Buffers,
                audioDsp: AudioDsp,
                imu: Imu,
                paymentService: Payments,
                persistenceManager: Persistence,
                compartmentManager: Microkernel);
            Shell.Clock = Bus.Clock;
            Shell.ShowUtcClockHud = true;

            // Seed initial EnergyCredit balances and register all Personal Domain Personas in PersonaPicker.
            Shell.RoyaltyEngine.SetInitialBalance(DefaultPersonaId, 250_000L);
            var registeredSecondary = false;
            for (var i = 0; i < _additionalPersonas.Count; i++)
            {
                var p = _additionalPersonas[i];
                if (!ContentHash.TryParseHex(p.PersonaIdHex, out var pHash))
                {
                    continue;
                }

                var pid = new PrincipalId(pHash);
                var domId = ContentHash.TryParseHex(p.DomainIdHex, out var dHash)
                    ? new PrincipalId(dHash)
                    : DefaultDomainId;
                var label = string.IsNullOrWhiteSpace(p.DomainLabel) ? DomainLabel : p.DomainLabel;
                var petname = string.IsNullOrWhiteSpace(p.Petname) ? $"Persona-{i + 2}" : p.Petname;
                Shell.PersonaPicker.RegisterPersona(pid, domId, petname, label);
                Shell.RoyaltyEngine.SetInitialBalance(pid, p.InitialBalanceMicroJoules);
                if (pid == SecondaryPersonaId)
                {
                    registeredSecondary = true;
                }
            }

            if (!SecondaryPersonaId.IsZero && !registeredSecondary)
            {
                Shell.PersonaPicker.RegisterPersona(SecondaryPersonaId, DefaultDomainId, "Work", DomainLabel);
                Shell.RoyaltyEngine.SetInitialBalance(SecondaryPersonaId, 100_000L);
            }

            foreach (var dev in Boot.HardwareManifest.Devices)
            {
                Shell.SystemStatus.UpdateDeviceStatus(
                    dev.DeviceId.ToString(CultureInfo.InvariantCulture),
                    dev.Name,
                    dev.DeviceKind,
                    DeviceState.Claimed,
                    Bus.Clock.CurrentTicks);
            }

            if (loadedDiskState is not null)
            {
                Shell.Theme = loadedDiskState.ThemeKind switch
                {
                    ThemeKind.DarkDrafting => ThemeTokenSet.DarkDrafting,
                    ThemeKind.HighContrast => ThemeTokenSet.HighContrast,
                    _ => ThemeTokenSet.LightAtelier,
                };
                Shell.Accessibility = Shell.Accessibility with { HighContrast = loadedDiskState.ThemeKind == ThemeKind.HighContrast };
            }

            // Restore persisted "HGAL" 3D Gallery snapshot from T2Store if present, otherwise seed fresh Gallery compartments.
            var restoredGalleryFromDisk = false;
            if (loadedDiskState is not null &&
                !string.IsNullOrWhiteSpace(loadedDiskState.ActiveGallerySnapshotHashHex) &&
                ContentHash.TryParseHex(loadedDiskState.ActiveGallerySnapshotHashHex, out var hgalHash) &&
                T2Store.TryGet(hgalHash, out var hgalObj) &&
                hgalObj is not null)
            {
                var decodedGallery = GallerySceneGraph.DeserializeState(hgalObj.Payload.Span);
                if (decodedGallery.Succeeded && decodedGallery.Value is not null)
                {
                    // Upgrade legacy 1.8m / 36-45 deg / landscape persisted galleries to large-radius portrait Atelier proportions.
                    if (MathF.Abs(decodedGallery.Value.CylinderRadiusMeters - 1.8f) < 0.05f)
                    {
                        decodedGallery.Value.CylinderRadiusMeters = GalleryState.DefaultCylinderRadiusMeters;
                    }

                    if (MathF.Abs(decodedGallery.Value.SlotAngularWidthDeg - 36f) < 0.01f ||
                        MathF.Abs(decodedGallery.Value.SlotAngularWidthDeg - 45f) < 0.01f)
                    {
                        decodedGallery.Value.SlotAngularWidthDeg = GalleryState.DefaultSlotAngularWidthDeg;
                    }

                    if (MathF.Abs(decodedGallery.Value.CameraFovDeg - 76f) < 0.01f)
                    {
                        decodedGallery.Value.CameraFovDeg = GalleryState.DefaultCameraFovDeg;
                    }

                    foreach (var restoredComp in decodedGallery.Value.Compartments.Values)
                    {
                        if ((restoredComp.SurfaceWidthPx == 420 && restoredComp.SurfaceHeightPx == 280) ||
                            (restoredComp.SurfaceWidthPx == 560 && restoredComp.SurfaceHeightPx == 420))
                        {
                            restoredComp.SurfaceWidthPx = DesktopCompartmentWidthPx;
                            restoredComp.SurfaceHeightPx = DesktopCompartmentHeightPx;
                        }
                    }

                    Shell.SceneGraph.BindState(decodedGallery.Value);
                    Shell.GalleryRegistry.SyncNextCompartmentId(decodedGallery.Value);
                    _systemStatusCompartmentId = loadedDiskState.SystemStatusCompartmentId;
                    _guideCompartmentId = loadedDiskState.GuideCompartmentId;
                    _journalCompartmentId = loadedDiskState.JournalCompartmentId;
                    _contactsCompartmentId = loadedDiskState.ContactsCompartmentId;
                    _liveCodeCompartmentId = loadedDiskState.LiveCodeCompartmentId;
                    _personaPickerCompartmentId = loadedDiskState.PersonaPickerCompartmentId;
                    if (_personaPickerCompartmentId == 0 ||
                        !Shell.SceneGraph.State.Compartments.ContainsKey(_personaPickerCompartmentId))
                    {
                        _personaPickerCompartmentId = SpawnAppCompartment(
                            "Persona Picker",
                            "hermjoll/utility/persona-picker",
                            new GallerySlot(Row: 2, ColIndex: 0),
                            owningPersonaId: PrincipalId.Zero,
                            owningDomainId: MachineDomainId);
                    }

                    restoredGalleryFromDisk = true;
                }
            }

            if (!restoredGalleryFromDisk)
            {
                var gallery = Shell.GalleryRegistry.ActiveGallery;
                var sysComp = gallery.Compartments.Values.First(static c => c.AppKind == "hermjoll/utility/system-status");
                var guideComp = gallery.Compartments.Values.First(static c => c.AppKind == "hermjoll/utility/guide");
                sysComp.SurfaceWidthPx = DesktopCompartmentWidthPx;
                sysComp.SurfaceHeightPx = DesktopCompartmentHeightPx;
                guideComp.SurfaceWidthPx = DesktopCompartmentWidthPx;
                guideComp.SurfaceHeightPx = DesktopCompartmentHeightPx;
                _systemStatusCompartmentId = sysComp.CompartmentId;
                _guideCompartmentId = guideComp.CompartmentId;

                Shell.SceneGraph.TryPlaceCompartment(guideComp, new GallerySlot(Row: 1, ColIndex: -1), allowDisplace: true);
                Shell.SceneGraph.TryPlaceCompartment(sysComp, new GallerySlot(Row: 1, ColIndex: 0), allowDisplace: true);

                _journalCompartmentId = SpawnAppCompartment("Journal & Mesh", "hermjoll/app/journal", new GallerySlot(Row: 1, ColIndex: 1));
                _contactsCompartmentId = SpawnAppCompartment("Contacts & Peers", "hermjoll/app/contacts", new GallerySlot(Row: 1, ColIndex: 2));
                var liveCodeOwner = !SecondaryPersonaId.IsZero ? SecondaryPersonaId : DefaultPersonaId;
                _liveCodeCompartmentId = SpawnAppCompartment(
                    "Live Verdandi Code",
                    "hermjoll/app/live-code",
                    new GallerySlot(Row: 0, ColIndex: 0),
                    owningPersonaId: liveCodeOwner,
                    owningDomainId: DefaultDomainId);
                _personaPickerCompartmentId = SpawnAppCompartment(
                    "Persona Picker",
                    "hermjoll/utility/persona-picker",
                    new GallerySlot(Row: 2, ColIndex: 0),
                    owningPersonaId: PrincipalId.Zero,
                    owningDomainId: MachineDomainId);
            }

            Shell.SystemLog.Append(
                Bus.Clock.CurrentTicks,
                LogSeverity.Info,
                "KernelBoot",
                IsColdBootFromDisk
                    ? $"Cold-booted {MachineName} from disk (boot #{BootCount}, {T2Store.Count} T2 objs, {_peerFeed.Count} feed entries, {_savedPeerEndPoints.Count} saved peers)."
                    : $"HermjollOS first boot on {MachineName} ({LocalUdpEndPoint}, {Options.MeshWidth}x{Options.MeshHeight} tiles).");

            if (Shell.VaultGate.IsUnlocked)
            {
                EnsurePersistedDomainsRestoredLocked();
                EnsureKernelBootServiceExecutedOnChipLocked();
                Shell.Focus.FocusExplicitly(new FocusTarget(FocusTargetKind.Compartment, _systemStatusCompartmentId));
            }

            RepaintAllCompartmentSurfacesLocked();
            LastFrameReport = RenderFrameLocked();

            if (!string.IsNullOrWhiteSpace(PersistentDirectory))
            {
                SaveDiskStateLocked();
            }

            BroadcastDiscoveryHello();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public HermjollOsHostOptions Options { get; }

    public string MachineName { get; }

    public string DomainLabel { get; }

    public bool IsColdBootFromDisk { get; }

    public ulong BootCount { get; }

    public ulong BootRollbackEpoch { get; }

    public IPEndPoint LocalUdpEndPoint { get; }

    public UdpEncapBackend UdpBackend { get; }

    public string? PersistentDirectory { get; }

    public string? SignedRootJournalPath { get; }

    public string? DeltaJournalPath { get; }

    public DiskContentStore? DiskStore { get; }

    public IContentStore T2Store { get; }

    public SigningKeyPair FlipIdentity { get; }

    public NodeId FlipNodeId { get; }

    public ulong HwAddr { get; }

    public FlipAddr LocalShellActorAddr { get; }

    public ChipSimulator Chip { get; }

    public PeripheralBus Bus { get; }

    public DisplayEdgeActor Display { get; }

    public uint DisplayDeviceId { get; }

    public KeyboardEdgeActor Keyboard { get; }

    public uint KeyboardDeviceId { get; }

    public PointerEdgeActor PointerDevice { get; }

    public uint PointerDeviceId { get; }

    public ImuEdgeActor Imu { get; }

    public uint ImuDeviceId { get; }

    public NicEdgeActor Nic { get; }

    public uint NicDeviceId { get; }

    public CapabilityToken NicCap { get; }

    public VirtualAudioClockBackend AudioVirtualBackend { get; }

    public HostAudioBridgeBackend AudioHostBridge { get; }

    public AudioDspEdgeActor AudioDsp { get; }

    public uint AudioDspDeviceId { get; }

    public ContentHash ServiceCodeBundleHash { get; }

    public ContentHash InitialBootManifestHash { get; }

    public SigningKeyPair BootRootKey { get; }

    public BootResult Boot { get; }

    public CompartmentManager Microkernel { get; }

    public NicFlipUnderlay Underlay { get; }

    public IdentityService Identity { get; }

    public PrincipalId VaultOwner { get; }

    public SealedVaultBlob? SealedVaultBlob { get; }

    public PrincipalId MachineDomainId { get; }

    public string MachineDomainLabel => $"{MachineName}.machine";

    public PrincipalId PersonalDomainId => DefaultDomainId;

    public PrincipalId DefaultDomainId { get; }

    public PrincipalId DefaultPersonaId { get; }

    public PrincipalId SecondaryPersonaId { get; }

    public ulong PersonaPickerCompartmentId => _personaPickerCompartmentId;

    public ISettlementAdapter SettlementAdapter { get; }

    public PaymentService Payments { get; }

    public PinSet PinSet { get; }

    public SignedRootTable SignedRoots { get; }

    public FlipPeerNode FlipNode { get; }

    public TieredRegionStore RegionStore { get; }

    public ChipMemPager Pager { get; }

    public DeltaJournal DeltaJournal { get; }

    public PersistenceManager Persistence { get; }

    public HermjollUxShell Shell { get; }

    public RenderedFrameReport LastFrameReport { get; private set; }

    public bool IsVaultUnlocked => Shell.VaultGate.IsUnlocked;

    public string LastVerdandiResultSummary => _lastVerdandiResultSummary;

    public string? LastControlActionSummary { get; private set; }

    public int ConnectedPeerCount => _peers.Count;

    public event EventHandler? StateChanged;

    public IReadOnlyList<ConnectedPeerInfo> SnapshotPeers()
    {
        var list = new List<ConnectedPeerInfo>(_peers.Count);
        foreach (var peer in _peers.Values)
        {
            var hasSession = FlipNode.TryGetSession(peer.NodeId, out var session) && session is not null;
            list.Add(peer with
            {
                HasFlipSession = hasSession,
                SessionSuite = hasSession ? session!.SuiteId : peer.SessionSuite,
            });
        }

        list.Sort(static (a, b) => string.CompareOrdinal(a.MachineName, b.MachineName));
        return list;
    }

    public IReadOnlyList<PeerFeedEntry> SnapshotPeerFeed()
    {
        lock (_sessionLock)
        {
            return [.. _peerFeed];
        }
    }

    public string GetStatusSummary()
    {
        var peers = SnapshotPeers();
        var pqCount = peers.Count(static p => p.HasFlipSession);
        var lockLabel = IsVaultUnlocked ? "Unlocked" : "Vault Locked";
        return $"{MachineName} | UDP {LocalUdpEndPoint} | {lockLabel} | Peers: {peers.Count} ({pqCount} PQ-FLIP) | NIC TX/RX: {Underlay.TxFramesSent}/{Underlay.RxFramesDelivered}";
    }

    /// <summary>
    /// Attempts to unlock the local Argon2id device vault and reveal the 3D spatial Gallery.
    /// </summary>
    public bool TryUnlockVault(string passphrase, out string message)
    {
        ArgumentNullException.ThrowIfNull(passphrase);
        lock (_sessionLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                message = "Session has been disposed.";
                return false;
            }

            if (Shell.VaultGate.IsUnlocked)
            {
                message = "Vault is already unlocked.";
                return true;
            }

            var res = Shell.VaultGate.TryUnlock(passphrase);
            if (!res.Succeeded)
            {
                message = $"Unlock failed (0x{res.ErrorCode:X4}): {res.Message}";
                return false;
            }

            _lockedPassphraseBuffer.Clear();
            EnsurePersistedDomainsRestoredLocked();
            EnsureKernelBootServiceExecutedOnChipLocked();
            Shell.Focus.FocusExplicitly(new FocusTarget(FocusTargetKind.Compartment, _systemStatusCompartmentId));
            Shell.SystemLog.Append(Bus.Clock.CurrentTicks, LogSeverity.Info, "VaultGate", "Device Vault unlocked via Argon2id.");
            _surfacesDirty = true;
            _frameDirty = true;
            RepaintAllCompartmentSurfacesLocked();
            LastFrameReport = RenderFrameLocked();
            message = "Vault unlocked — 3D Gallery active.";
        }

        RaiseStateChanged();
        return true;
    }

    /// <summary>
    /// Immediately locks the device vault, zeroizing all cached compositor surfaces and returning to Pre-3D Lock screen.
    /// </summary>
    public void LockVault()
    {
        lock (_sessionLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            Shell.SceneGraph.CancelSlotDrag();
            _activeDragCompId = null;
            Shell.VaultGate.LockNow(
                Shell.SceneGraph,
                Shell.AudioDsp,
                Shell.GalleryRegistry,
                Shell.Compositor,
                Shell.Focus,
                Shell.DragAndDrop,
                Shell.GuideOverlayCap);
            _lockedPassphraseBuffer.Clear();
            Shell.SystemLog.Append(Bus.Clock.CurrentTicks, LogSeverity.Info, "VaultGate", "Device Vault locked & surfaces zeroized.");
            _frameDirty = true;
            LastFrameReport = RenderFrameLocked();
        }

        RaiseStateChanged();
    }

    /// <summary>
    /// Periodic live tick (called from Avalonia DispatcherTimer ~30 Hz or headless test loops).
    /// Advances FLIP timers, broadcasts discovery beacons, steps microkernel/clock, and repaints when dirty.
    /// </summary>
    public void Tick(long elapsedMs = 33)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var step = Math.Max(1L, elapsedMs);
        var shouldRaise = false;

        lock (_sessionLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            _clockMs += (ulong)step;
            Bus.Clock.Advance((ulong)step);
            Bus.AdvanceDelayedCommands();
            FlipNode.Tick();

            // Step real interaction-net cycles on the 4x4 ChipSimulator whenever active work is queued.
            if (Chip.HasPendingWork)
            {
                var steppedCycles = 0;
                for (var c = 0; c < 8 && Chip.HasPendingWork; c++)
                {
                    if (Chip.StepCycle(out _))
                    {
                        steppedCycles++;
                    }
                    else
                    {
                        break;
                    }
                }

                if (steppedCycles > 0)
                {
                    _surfacesDirty = true;
                    _frameDirty = true;
                }
            }

            // Repaint once per whole UTC second so the 3D UTC Clock HUD & System Status stay live.
            if (Shell.VaultGate.IsUnlocked)
            {
                var utcNow = Bus.Clock.ReadUtcJulianDate().UtcJulianDate;
                var wholeSec = utcNow.DayFractionNs / JulianDate.NanosecondsPerSecond;
                if (utcNow.JulianDayNumber != _lastRenderedUtcJdn || wholeSec != _lastRenderedUtcWholeSec)
                {
                    _lastRenderedUtcJdn = utcNow.JulianDayNumber;
                    _lastRenderedUtcWholeSec = wholeSec;
                    _surfacesDirty = true;
                    _frameDirty = true;
                }
            }

            // Periodic L2 peer discovery beacon every 2 seconds so peers launched at any time find each other!
            var nowMs = SystemNetworkClock.Instance.NowMilliseconds;
            if (nowMs - _lastDiscoveryBroadcastMs >= 2_000)
            {
                _lastDiscoveryBroadcastMs = nowMs;
                BroadcastDiscoveryHello();
            }

            if (_diskDirty && !string.IsNullOrWhiteSpace(PersistentDirectory) && nowMs - _lastDiskSaveMs >= 1_500)
            {
                SaveDiskStateLocked();
                _lastDiskSaveMs = nowMs;
                _diskDirty = false;
            }

            if (_surfacesDirty)
            {
                RepaintAllCompartmentSurfacesLocked();
                _surfacesDirty = false;
                _frameDirty = true;
            }

            if (_frameDirty)
            {
                LastFrameReport = RenderFrameLocked();
                _frameDirty = false;
                shouldRaise = true;
            }
        }

        if (shouldRaise)
        {
            RaiseStateChanged();
        }
    }

    /// <summary>
    /// Forces an immediate deterministic RGBA8888 software-compositor frame render into <see cref="Display"/>.
    /// </summary>
    public RenderedFrameReport RenderNow()
    {
        RenderedFrameReport report;
        lock (_sessionLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return LastFrameReport;
            }

            if (_surfacesDirty)
            {
                RepaintAllCompartmentSurfacesLocked();
                _surfacesDirty = false;
            }

            report = RenderFrameLocked();
            LastFrameReport = report;
            _frameDirty = false;
        }

        RaiseStateChanged();
        return report;
    }

    /// <summary>
    /// Steps the underlying Laeradr 4x4 <see cref="ChipSimulator"/> and microkernel scheduler.
    /// </summary>
    public void StepChipCycles(int cycles = 16)
    {
        lock (_sessionLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            for (var i = 0; i < cycles; i++)
            {
                Chip.StepCycle(out _);
            }

            Microkernel.RunSchedulingEpoch();
            _surfacesDirty = true;
            _frameDirty = true;
            RepaintAllCompartmentSurfacesLocked();
            LastFrameReport = RenderFrameLocked();
        }

        RaiseStateChanged();
    }

    /// <summary>
    /// Broadcasts an L2 <see cref="NicProtocolTags.LinkDiscovery"/> peer-hello frame through
    /// <see cref="NicEdgeActor"/> to all configured UDP bootstrap endpoints and known peers.
    /// </summary>
    public void BroadcastDiscoveryHello()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var payload = EncodeDiscoveryFrame(DiscoveryKindHello, hasSessionWithRecipient: false);
        Underlay.SendProtocolFrame(NicConstants.BroadcastAddress, NicProtocolTags.LinkDiscovery, payload);
    }

    /// <summary>
    /// Persists the machine's disk-only state (<c>machine.json</c>, <c>vault.hvl</c>, and latest
    /// <c>"HGAL"</c> 3D Gallery snapshot in <c>t2/</c>) atomically to <see cref="PersistentDirectory"/>.
    /// Volatile chip SRAM and RAM are intentionally NOT persisted.
    /// </summary>
    public bool SaveDiskState()
    {
        if (string.IsNullOrWhiteSpace(PersistentDirectory) || Volatile.Read(ref _disposed) != 0)
        {
            return false;
        }

        lock (_sessionLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return false;
            }

            SaveDiskStateLocked();
            _diskDirty = false;
            _lastDiskSaveMs = SystemNetworkClock.Instance.NowMilliseconds;
        }

        return true;
    }

    /// <summary>
    /// Adds a remote UDP peer endpoint (e.g. <c>127.0.0.1:4319</c> or a remote LAN IP), triggers L2 discovery,
    /// and completes a real 1-RTT Hybrid Post-Quantum FLIP handshake (<c>X25519 + ML-KEM-768</c>).
    /// </summary>
    public async Task<ConnectedPeerInfo?> ConnectPeerAsync(IPEndPoint remoteEndPoint, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(remoteEndPoint);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        UdpBackend.AddBootstrapEndPoint(remoteEndPoint);
        lock (_sessionLock)
        {
            if (!remoteEndPoint.Equals(LocalUdpEndPoint))
            {
                _savedPeerEndPoints.Add(remoteEndPoint.ToString());
                _diskDirty = true;
            }
        }

        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (DateTimeOffset.UtcNow < deadline && !cancellationToken.IsCancellationRequested)
        {
            BroadcastDiscoveryHello();

            // Check if a peer matching remoteEndPoint (or already discovered) is present.
            ConnectedPeerInfo? matched = null;
            foreach (var peer in _peers.Values)
            {
                if (peer.RemoteEndPoint is not null && peer.RemoteEndPoint.Equals(remoteEndPoint))
                {
                    matched = peer;
                    break;
                }
            }

            if (matched is not null)
            {
                // If the remote peer wins the deterministic initiator tie-break, give its incoming 1-RTT PQ handshake
                // a brief grace window so both sides do not race simultaneous HandshakeInit packets.
                if (!FlipNode.TryGetSession(matched.NodeId, out _) &&
                    string.CompareOrdinal(FlipNodeId.ToString(), matched.NodeId.ToString()) > 0)
                {
                    for (var waitStep = 0; waitStep < 6 && !FlipNode.TryGetSession(matched.NodeId, out _); waitStep++)
                    {
                        FlipNode.Tick();
                        await Task.Delay(40, cancellationToken).ConfigureAwait(false);
                    }
                }

                var session = await EnsureFlipSessionAsync(matched, cancellationToken).ConfigureAwait(false);
                if (session is not null)
                {
                    var updated = matched with
                    {
                        HasFlipSession = true,
                        SessionSuite = session.SuiteId,
                        LastSeenUtc = DateTimeOffset.UtcNow,
                    };
                    _peers[matched.NodeId] = updated;
                    MarkSurfacesDirty();
                    RaiseStateChanged();
                    return updated;
                }
            }

            FlipNode.Tick();
            await Task.Delay(60, cancellationToken).ConfigureAwait(false);
        }

        return null;
    }

    /// <summary>
    /// Sends a real encrypted FLIP <c>PingAsync</c> probe to a connected peer and records its round-trip latency.
    /// </summary>
    public async Task<long?> PingPeerAsync(NodeId peerNodeId, CancellationToken cancellationToken = default)
    {
        if (!_peers.TryGetValue(peerNodeId, out var peer))
        {
            return null;
        }

        var session = await EnsureFlipSessionAsync(peer, cancellationToken).ConfigureAwait(false);
        if (session is null)
        {
            return null;
        }

        var pingTask = FlipNode.PingAsync(session);
        var rtt = await WaitForFlipTaskAsync(pingTask, TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);

        _peers[peerNodeId] = peer with
        {
            HasFlipSession = true,
            SessionSuite = session.SuiteId,
            LastPingRttMs = rtt,
            LastSeenUtc = DateTimeOffset.UtcNow,
        };

        lock (_sessionLock)
        {
            Shell.SystemLog.Append(Bus.Clock.CurrentTicks, LogSeverity.Info, "FLIP", $"Ping to {peer.MachineName}: {rtt} ms ({session.SuiteId}).");
            _surfacesDirty = true;
            _frameDirty = true;
        }

        RaiseStateChanged();
        return rtt;
    }

    /// <summary>
    /// Sends a causally-ordered encrypted FLIP <see cref="ActorMessage"/> to a connected peer's HermjollOS shell.
    /// </summary>
    public async Task<bool> SendPeerMessageAsync(NodeId peerNodeId, string messageText, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(messageText);
        if (!_peers.TryGetValue(peerNodeId, out var peer))
        {
            return false;
        }

        var session = await EnsureFlipSessionAsync(peer, cancellationToken).ConfigureAwait(false);
        if (session is null)
        {
            return false;
        }

        // Cryptographically resolve peer's actor route via FLIP LOCATE -> HEREIS proof if not yet cached.
        if (!FlipNode.RouteTable.TryLookup(peer.ShellActorAddr, SystemNetworkClock.Instance.NowTicks, out _))
        {
            var locateTask = FlipNode.LocateActorAsync(peer.ShellActorAddr, unicastHint: NicFlipUnderlay.FormatL2Endpoint(peer.HwAddr));
            _ = await WaitForFlipTaskAsync(locateTask, TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
        }

        var payload = EncodePeerAppChat(MachineName, messageText.Trim());
        var sendTask = FlipNode.SendActorMessageAsync(peer.ShellActorAddr, LocalShellActorAddr, payload);
        var delivered = await WaitForFlipTaskAsync(sendTask, TimeSpan.FromSeconds(6), cancellationToken).ConfigureAwait(false);

        lock (_sessionLock)
        {
            _peerFeed.Add(new PeerFeedEntry(
                DateTimeOffset.UtcNow,
                peer.MachineName,
                IsOutbound: true,
                IsSignedNote: false,
                Title: "Message",
                Body: messageText.Trim()));
            Shell.SystemLog.Append(Bus.Clock.CurrentTicks, LogSeverity.Info, "FLIP", $"Sent ActorMessage to {peer.MachineName}: \"{messageText.Trim()}\".");
            _surfacesDirty = true;
            _frameDirty = true;
            _diskDirty = true;
        }

        RaiseStateChanged();
        return delivered;
    }

    /// <summary>
    /// Publishes a signed content-addressed <c>"HJOB"</c> Journal note in <see cref="T2Store"/>,
    /// pushes it over encrypted FLIP via <see cref="FlipPeerNode.PushBlockAsync"/> (receiving a signed
    /// <see cref="StorageReceipt"/>), and notifies the peer's shell actor so it verifies and displays the note.
    /// </summary>
    public async Task<(bool Succeeded, ContentHash NoteHash, QuotaDecisionKind QuotaDecision)> ShareSignedNoteAsync(
        NodeId peerNodeId,
        string title,
        string body,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        ArgumentException.ThrowIfNullOrWhiteSpace(body);

        if (!_peers.TryGetValue(peerNodeId, out var peer))
        {
            return (false, ContentHash.Zero, QuotaDecisionKind.Unauthorized);
        }

        var session = await EnsureFlipSessionAsync(peer, cancellationToken).ConfigureAwait(false);
        if (session is null)
        {
            return (false, ContentHash.Zero, QuotaDecisionKind.Unauthorized);
        }

        // 1. Create immutable content-addressed HJOB object + PQ/Ed25519 SignedRoot in local T2Store.
        var noteText = $"{title.Trim()}\n---\n{body.Trim()}";
        var noteObj = HermjollObject.CreateRawLeaf(Encoding.UTF8.GetBytes(noteText), schemaOrCodecTag: 0x4A4E_5431U);
        T2Store.Put(noteObj);
        PinSet.Pin(new PinRecord(noteObj.Hash, PinKind.LocalPersistent), T2Store);
        lock (_sessionLock)
        {
            _pinnedHashes.Add(noteObj.Hash);
            _diskDirty = true;
        }

        var seq = Interlocked.Increment(ref _signedNoteEpoch);
        var signedRoot = HermjollObject.CreateSignedRoot(
            noteObj.Hash,
            [],
            seq,
            Math.Max(1UL, Bus.Clock.CurrentTicks),
            FlipIdentity,
            namespaceTag: 0x4A4E_5431U);
        T2Store.Put(signedRoot);
        SignedRoots.TryIngest(signedRoot, T2Store);

        // 2. Push content-addressed block over encrypted FLIP session and verify StorageReceipt.
        var pushTask = FlipNode.PushBlockAsync(session, noteObj, requestedLeaseTicks: 600_000);
        var pushRes = await WaitForFlipTaskAsync(pushTask, TimeSpan.FromSeconds(6), cancellationToken).ConfigureAwait(false);

        if (pushRes.Decision != QuotaDecisionKind.Allow)
        {
            return (false, noteObj.Hash, pushRes.Decision);
        }

        // 3. Notify peer shell actor of the new verified HJOB note hash via cryptographic LOCATE -> HEREIS + ActorSend.
        if (!FlipNode.RouteTable.TryLookup(peer.ShellActorAddr, SystemNetworkClock.Instance.NowTicks, out _))
        {
            var locateTask = FlipNode.LocateActorAsync(peer.ShellActorAddr, unicastHint: NicFlipUnderlay.FormatL2Endpoint(peer.HwAddr));
            _ = await WaitForFlipTaskAsync(locateTask, TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
        }

        var notifyPayload = EncodePeerAppSignedNote(MachineName, title.Trim(), noteObj.Hash);
        var notifyTask = FlipNode.SendActorMessageAsync(peer.ShellActorAddr, LocalShellActorAddr, notifyPayload);
        var delivered = await WaitForFlipTaskAsync(notifyTask, TimeSpan.FromSeconds(6), cancellationToken).ConfigureAwait(false);

        lock (_sessionLock)
        {
            _peerFeed.Add(new PeerFeedEntry(
                DateTimeOffset.UtcNow,
                peer.MachineName,
                IsOutbound: true,
                IsSignedNote: true,
                Title: title.Trim(),
                Body: body.Trim(),
                ObjectHash: noteObj.Hash));
            Shell.SystemLog.Append(
                Bus.Clock.CurrentTicks,
                LogSeverity.Info,
                "FLIP",
                $"Shared HJOB note \"{title.Trim()}\" ({noteObj.Hash.ToString()[..12]}) to {peer.MachineName} ({pushRes.Decision}).");
            _surfacesDirty = true;
            _frameDirty = true;
        }

        RaiseStateChanged();
        return (delivered, noteObj.Hash, pushRes.Decision);
    }

    /// <summary>
    /// Compiles real Verdandi <c>.vrd</c> source through <see cref="VerdandiCompiler"/>, validates via
    /// <see cref="IsaValidator"/> and <see cref="LbcCodec"/>, executes on a real Laeradr <see cref="ChipSimulator"/>,
    /// stores its <c>CodeBundle</c> in <see cref="T2Store"/>, and updates the Live Code compartment.
    /// </summary>
    public (bool Succeeded, string Summary, ContentHash BundleHash) CompileAndRunVerdandiApp(string? verdandiSource = null)
    {
        var source = string.IsNullOrWhiteSpace(verdandiSource) ? _lastVerdandiSource : verdandiSource;
        _lastVerdandiSource = source;

        var compiled = VerdandiCompiler.Compile(source, new CompilerOptions(EmitDisassembly: false, ValidateOutput: true));
        if (compiled.HasErrors || compiled.Container is null || compiled.LbcBytes.IsEmpty)
        {
            var err = string.Join("; ", compiled.Diagnostics.Select(static d => $"{d.Code}: {d.Message}"));
            _lastVerdandiResultSummary = $"Compile error: {err}";
            MarkSurfacesDirty();
            return (false, _lastVerdandiResultSummary, ContentHash.Zero);
        }

        var decoded = LbcCodec.Decode(compiled.LbcBytes.Span);
        if (!decoded.IsSuccess || decoded.Value is null || !IsaValidator.Validate(decoded.Value).IsSuccess)
        {
            _lastVerdandiResultSummary = "ISA validation failed.";
            MarkSurfacesDirty();
            return (false, _lastVerdandiResultSummary, ContentHash.Zero);
        }

        var container = decoded.Value;
        var entryIdx = container.EntryTemplateIndex ?? 0u;
        var entryTemplate = container.Templates[(int)entryIdx];
        var returnRootIdx = entryTemplate.RootPortCount >= 2 ? 1u : 0u;

        var bundle = HermjollObject.CreateCodeBundle([], compiled.LbcBytes.ToArray());
        T2Store.Put(bundle);

        lock (_sessionLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return (false, "Session has been disposed.", ContentHash.Zero);
            }

            var opsBefore = GetTotalChipInteractionsLocked();
            Chip.LoadContainer(container, preserveCounters: true);
            Chip.LoadEntry(tileId: 0, regionId: 0);
            var runRes = Chip.Run(500_000);
            var val = Chip.ReadRootValue(returnRootIdx, tileId: 0);
            var renderedVal = val.Kind == SimValueKind.I32 ? val.AsI32().ToString(CultureInfo.InvariantCulture) : val.ToString();
            var runOps = runRes.TotalInteractions >= opsBefore
                ? runRes.TotalInteractions - opsBefore
                : runRes.TotalInteractions;

            _lastVerdandiResultSummary = $"Result={renderedVal} | {runOps} ops | {compiled.LbcBytes.Length} B | #{bundle.Hash.ToString()[..10]}";
            Shell.SystemLog.Append(
                Bus.Clock.CurrentTicks,
                LogSeverity.Info,
                "Verdandi",
                $"Compiled & ran .vrd on {Options.MeshWidth}x{Options.MeshHeight} chip: {_lastVerdandiResultSummary}");
            _surfacesDirty = true;
            _frameDirty = true;
            _diskDirty = true;
            RepaintAllCompartmentSurfacesLocked();
            _surfacesDirty = false;
            LastFrameReport = RenderFrameLocked();
            _frameDirty = false;
        }

        RaiseStateChanged();
        return (true, _lastVerdandiResultSummary, bundle.Hash);
    }

    /// <summary>
    /// Dynamically resizes the managed RGBA8888 <see cref="DisplayEdgeActor"/> viewport to match
    /// the host window's exact pixel bounds (clamped to <c>[320..3840] x [200..2160]</c>, even dimensions).
    /// </summary>
    public bool ResizeViewport(int width, int height)
    {
        var clampedW = Math.Clamp(width, 320, 3840) & ~1;
        var clampedH = Math.Clamp(height, 200, 2160) & ~1;
        if (clampedW < 320)
        {
            clampedW = 320;
        }

        if (clampedH < 200)
        {
            clampedH = 200;
        }

        var resized = false;
        lock (_sessionLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return false;
            }

            if (Display.ActiveMode.Width == (uint)clampedW && Display.ActiveMode.Height == (uint)clampedH)
            {
                return false;
            }

            if (!Display.SetDynamicViewportSize((uint)clampedW, (uint)clampedH))
            {
                return false;
            }

            _frameDirty = true;
            LastFrameReport = RenderFrameLocked();
            _frameDirty = false;
            resized = true;
        }

        if (resized)
        {
            RaiseStateChanged();
        }

        return resized;
    }

    /// <summary>
    /// Smoothly zooms the 3D Gallery camera horizontal FOV (smaller FOV = zoom in, larger FOV = zoom out).
    /// </summary>
    public void ZoomGallery(float deltaFovDeg)
    {
        if (!float.IsFinite(deltaFovDeg) || MathF.Abs(deltaFovDeg) <= 1e-5f)
        {
            return;
        }

        lock (_sessionLock)
        {
            if (Volatile.Read(ref _disposed) != 0 || !Shell.VaultGate.IsUnlocked)
            {
                return;
            }

            Shell.SceneGraph.ZoomBy(deltaFovDeg);
            Shell.LockGuard.BeginLayoutTransition(_clockMs, Shell.Accessibility.ReducedMotion);
            _frameDirty = true;
            _diskDirty = true;
            LastFrameReport = RenderFrameLocked();
            _frameDirty = false;
        }

        RaiseStateChanged();
    }

    /// <summary>
    /// Focuses and centers the interactive 3D Persona Picker compartment front-and-center in the Gallery.
    /// </summary>
    public bool FocusPersonaPicker() => FocusAndCenterCompartment(_personaPickerCompartmentId);

    /// <summary>
    /// Explicitly focuses a compartment and rotates the Gallery so it sits front-and-center.
    /// </summary>
    public bool FocusAndCenterCompartment(ulong compartmentId)
    {
        lock (_sessionLock)
        {
            if (Volatile.Read(ref _disposed) != 0 ||
                !Shell.VaultGate.IsUnlocked ||
                !Shell.SceneGraph.State.Compartments.TryGetValue(compartmentId, out var comp))
            {
                return false;
            }

            Shell.Focus.FocusExplicitly(new FocusTarget(FocusTargetKind.Compartment, compartmentId));
            comp.AttentionUrgency = AttentionUrgency.None;
            Shell.SceneGraph.CenterOnCompartment(compartmentId);
            if (Shell.SceneGraph.State.DeviceProfile == DeviceProfile.Phone)
            {
                Shell.SceneGraph.State.ActivePhoneCompartmentId = compartmentId;
                Shell.SceneGraph.State.PhoneOverviewMode = false;
            }

            _surfacesDirty = true;
            RepaintAllCompartmentSurfacesLocked();
            _surfacesDirty = false;
            _frameDirty = true;
            _diskDirty = true;
            LastFrameReport = RenderFrameLocked();
            _frameDirty = false;
        }

        RaiseStateChanged();
        return true;
    }

    /// <summary>
    /// Creates a real cryptographic Persona inside the user's Personal Domain, registers it in
    /// <see cref="HermjollUxShell.PersonaPicker"/> with a starter EnergyCredit balance, persists it in
    /// <see cref="MachineDiskState.AdditionalPersonas"/>, and repaints the Persona Picker compartment.
    /// </summary>
    public PrincipalId? CreateUserPersona(string? petname = null)
    {
        PrincipalId? created;
        lock (_sessionLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return null;
            }

            created = CreateUserPersonaLocked(petname, out _, out _);
            if (created is not null)
            {
                RepaintAllCompartmentSurfacesLocked();
                _surfacesDirty = false;
                LastFrameReport = RenderFrameLocked();
                _frameDirty = false;
            }
        }

        if (created is not null)
        {
            RaiseStateChanged();
        }

        return created;
    }

    public void RotateGallery(float deltaYawDeg)
    {
        OrbitAndPanGallery(deltaYawDeg, deltaYMeters: 0f);
    }

    /// <summary>
    /// Atomically rotates the Gallery camera around +Y (yaw) and translates it vertically along the Y axis
    /// (e.g., from middle-mouse drag) in a single render pass.
    /// </summary>
    public void OrbitAndPanGallery(float deltaYawDeg, float deltaYMeters)
    {
        var hasYaw = float.IsFinite(deltaYawDeg) && MathF.Abs(deltaYawDeg) > 1e-5f;
        var hasY = float.IsFinite(deltaYMeters) && MathF.Abs(deltaYMeters) > 1e-5f;
        if (!hasYaw && !hasY)
        {
            return;
        }

        lock (_sessionLock)
        {
            if (Volatile.Read(ref _disposed) != 0 || !Shell.VaultGate.IsUnlocked)
            {
                return;
            }

            if (hasYaw)
            {
                Shell.SceneGraph.RotateYaw(deltaYawDeg);
            }

            if (hasY)
            {
                Shell.SceneGraph.PanVertical(deltaYMeters);
            }

            Shell.LockGuard.BeginLayoutTransition(_clockMs, Shell.Accessibility.ReducedMotion);
            _frameDirty = true;
            _diskDirty = true;
            LastFrameReport = RenderFrameLocked();
            _frameDirty = false;
        }

        RaiseStateChanged();
    }

    public void SetDeviceProfile(DeviceProfile profile)
    {
        lock (_sessionLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            Shell.SceneGraph.State.DeviceProfile = profile;
            Shell.SceneGraph.State.Revision++;
            if (profile == DeviceProfile.Phone && Shell.SceneGraph.State.ActivePhoneCompartmentId is null)
            {
                Shell.SceneGraph.State.ActivePhoneCompartmentId = _systemStatusCompartmentId;
            }

            _surfacesDirty = true;
            _frameDirty = true;
            _diskDirty = true;
            RepaintAllCompartmentSurfacesLocked();
            LastFrameReport = RenderFrameLocked();
        }

        RaiseStateChanged();
    }

    public void SetTheme(ThemeTokenSet theme)
    {
        ArgumentNullException.ThrowIfNull(theme);
        lock (_sessionLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            Shell.Theme = theme;
            Shell.Accessibility = Shell.Accessibility with { HighContrast = theme.Kind == ThemeKind.HighContrast };
            _surfacesDirty = true;
            _frameDirty = true;
            _diskDirty = true;
            RepaintAllCompartmentSurfacesLocked();
            LastFrameReport = RenderFrameLocked();
        }

        RaiseStateChanged();
    }

    public void ToggleStructureOverlay()
    {
        lock (_sessionLock)
        {
            if (Volatile.Read(ref _disposed) != 0 || !Shell.VaultGate.IsUnlocked)
            {
                return;
            }

            Shell.KeyboardController.ToggleStructureOverlayLatch();
            _frameDirty = true;
            LastFrameReport = RenderFrameLocked();
        }

        RaiseStateChanged();
    }

    public void ToggleCompanionSheet(CompanionSheetKind kind)
    {
        lock (_sessionLock)
        {
            if (Volatile.Read(ref _disposed) != 0 || !Shell.VaultGate.IsUnlocked)
            {
                return;
            }

            var targetId = Shell.Focus.FocusedTarget.Kind == FocusTargetKind.Compartment
                ? Shell.Focus.FocusedTarget.TargetId
                : _systemStatusCompartmentId;

            ToggleCompanionSheetLocked(targetId, kind);

            _frameDirty = true;
            LastFrameReport = RenderFrameLocked();
        }

        RaiseStateChanged();
    }

    public void UpdateImuPose(double pitchDeg, double rollDeg, double yawDeg, double gx, double gy, double gz)
    {
        if (!double.IsFinite(pitchDeg) || !double.IsFinite(rollDeg) || !double.IsFinite(yawDeg) ||
            !double.IsFinite(gx) || !double.IsFinite(gy) || !double.IsFinite(gz))
        {
            return;
        }

        var yawF = (float)yawDeg;
        var gxF = (float)gx;
        var gyF = (float)gy;
        var gzF = (float)gz;
        if (!float.IsFinite(yawF) || !float.IsFinite(gxF) || !float.IsFinite(gyF) || !float.IsFinite(gzF))
        {
            return;
        }

        var pitchRad = pitchDeg * Math.PI / 180.0;
        var rollRad = rollDeg * Math.PI / 180.0;
        const float g = ImuEdgeActor.StandardGravityMps2;
        var ax = (float)(-g * Math.Sin(pitchRad));
        var ay = (float)(g * Math.Sin(rollRad) * Math.Cos(pitchRad));
        var az = (float)(g * Math.Cos(rollRad) * Math.Cos(pitchRad));
        if (!float.IsFinite(ax) || !float.IsFinite(ay) || !float.IsFinite(az))
        {
            return;
        }

        lock (_sessionLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            Imu.SetSensorState(ax, ay, az, gxF, gyF, gzF);

            if (Shell.VaultGate.IsUnlocked && Shell.SceneGraph.State.DeviceProfile == DeviceProfile.ArPassThrough)
            {
                Shell.SceneGraph.SetYaw(yawF);
                _frameDirty = true;
                LastFrameReport = RenderFrameLocked();
            }
            else if (Shell.VaultGate.IsUnlocked)
            {
                Shell.SceneGraph.SyncAudioDsp(AudioDsp, Imu);
            }
        }
    }

    /// <summary>
    /// Routes a live pointer click from the Avalonia viewport through <see cref="PointerEdgeActor"/>
    /// and <see cref="InputRouter.HitTestScreenPoint"/> into the 4-layer 3D Gallery, dispatching
    /// in-3D Compositor Chrome triggers and Content Well interactive controls.
    /// </summary>
    public RaycastHit HandlePointerClick(double normX, double normY)
    {
        if (!double.IsFinite(normX) || !double.IsFinite(normY))
        {
            return RaycastHit.Miss;
        }

        RaycastHit hit;
        var shouldRunVerdandi = false;
        lock (_sessionLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return RaycastHit.Miss;
            }

            LastControlActionSummary = null;
            var w = (int)Display.ActiveMode.Width;
            var h = (int)Display.ActiveMode.Height;
            var sx = (float)(Math.Clamp(normX, 0.0, 1.0) * w);
            var sy = (float)(Math.Clamp(normY, 0.0, 1.0) * h);

            var absX = (uint)Math.Clamp(Math.Round(Math.Clamp(normX, 0.0, 1.0) * PointerDevice.AbsMaxX), 0, PointerDevice.AbsMaxX);
            var absY = (uint)Math.Clamp(Math.Round(Math.Clamp(normY, 0.0, 1.0) * PointerDevice.AbsMaxY), 0, PointerDevice.AbsMaxY);
            PointerDevice.InjectMotionAbs(absX, absY);
            PointerDevice.InjectButton(0, isDown: true);
            PointerDevice.InjectButton(0, isDown: false);

            hit = Shell.InputRouter.HitTestScreenPoint(
                Shell.SceneGraph,
                sx,
                sy,
                w,
                h,
                Shell.VaultGate.LockState,
                attenuationCardActive: Shell.DragAndDrop.PendingAttenuation is not null,
                virtualKeyboardVisible: Shell.KeyboardController.IsVirtualKeyboardVisible);

            if (hit.Hit)
            {
                switch (hit.Layer)
                {
                    case ZLayer.ViewportHudLayer:
                        switch (hit.HudControl)
                        {
                            case HudControlKind.RotateLeftArrow:
                                Shell.SceneGraph.RotateYaw(-Shell.SceneGraph.State.SlotAngularWidthDeg);
                                LastControlActionSummary = "Rotated Gallery left.";
                                break;
                            case HudControlKind.RotateRightArrow:
                                Shell.SceneGraph.RotateYaw(Shell.SceneGraph.State.SlotAngularWidthDeg);
                                LastControlActionSummary = "Rotated Gallery right.";
                                break;
                            case HudControlKind.StructureOverlayButton:
                                Shell.KeyboardController.ToggleStructureOverlayLatch();
                                LastControlActionSummary = Shell.KeyboardController.IsStructureOverlayActive
                                    ? "Structure Overlay enabled."
                                    : "Structure Overlay disabled.";
                                break;
                            case HudControlKind.GallerySwitcher:
                                CycleGalleryLocked();
                                LastControlActionSummary = $"Switched to {Shell.GalleryRegistry.ActiveGallery.Name}.";
                                break;
                            case HudControlKind.UtcClockPill:
                                Shell.SceneGraph.State.CalendarDisplay = CalendarFormatters.NextDisplayKind(Shell.SceneGraph.State.CalendarDisplay);
                                Shell.SceneGraph.State.Revision++;
                                _surfacesDirty = true;
                                LastControlActionSummary = $"Clock calendar: {CalendarFormatters.GetDisplayName(Shell.SceneGraph.State.CalendarDisplay)}.";
                                break;
                        }

                        break;

                    case ZLayer.TransientSheetLayer:
                        for (var si = Shell.SceneGraph.State.TransientSheets.Count - 1; si >= 0; si--)
                        {
                            var sheet = Shell.SceneGraph.State.TransientSheets[si];
                            if (sheet.SheetId != hit.TargetId || !sheet.IsVisible)
                            {
                                continue;
                            }

                            if (TransientSheetChromeLayout.IsCloseButtonHit(sheet, hit.LocalU, hit.LocalV))
                            {
                                Shell.SceneGraph.CloseCompanionSheet(sheet.SheetId);
                                Shell.Focus.CloseSheetAndRestoreParent(sheet.SheetId, sheet.ParentCompartmentId, Shell.SceneGraph.State);
                                LastControlActionSummary = $"Closed {sheet.Title}.";
                            }
                            else
                            {
                                // Raise clicked sheet to the top of Layer 2 so overlapping sheets respond cleanly.
                                Shell.SceneGraph.BringCompanionSheetToFront(sheet.SheetId);
                                Shell.Focus.FocusExplicitly(new FocusTarget(FocusTargetKind.TransientSheet, sheet.SheetId));
                                LastControlActionSummary = $"Focused {sheet.Title} (click [X] or press Esc to close).";
                            }

                            break;
                        }

                        break;

                    case ZLayer.GalleryCylinderLayer:
                        var previouslyFocusedId = Shell.Focus.FocusedTarget.Kind == FocusTargetKind.Compartment
                            ? Shell.Focus.FocusedTarget.TargetId
                            : 0UL;

                        Shell.Focus.FocusExplicitly(new FocusTarget(FocusTargetKind.Compartment, hit.TargetId));
                        if (Shell.SceneGraph.State.Compartments.TryGetValue(hit.TargetId, out var comp))
                        {
                            comp.AttentionUrgency = AttentionUrgency.None;
                            if (Shell.SceneGraph.State.DeviceProfile == DeviceProfile.Phone)
                            {
                                Shell.SceneGraph.State.ActivePhoneCompartmentId = hit.TargetId;
                                Shell.SceneGraph.State.PhoneOverviewMode = false;
                            }

                            var ctrlHit = InputRouter.HitTestCompartmentControl(
                                comp,
                                hit.LocalU,
                                hit.LocalV,
                                CompartmentChromeLayout.DefaultHeaderHeightPx,
                                Shell.SceneGraph.State);

                            if (ctrlHit.Hit)
                            {
                                DispatchCompartmentControlLocked(comp, ctrlHit.Control, ref shouldRunVerdandi);
                            }
                            else if (previouslyFocusedId != hit.TargetId)
                            {
                                Shell.SceneGraph.CenterOnCompartment(hit.TargetId);
                                _diskDirty = true;
                                LastControlActionSummary = $"Focused & centered {comp.Title}.";
                            }
                        }

                        _surfacesDirty = true;
                        break;
                }

                if (_surfacesDirty)
                {
                    RepaintAllCompartmentSurfacesLocked();
                    _surfacesDirty = false;
                }

                _frameDirty = true;
                LastFrameReport = RenderFrameLocked();
                _frameDirty = false;
            }
        }

        if (shouldRunVerdandi)
        {
            var (_, summary, _) = CompileAndRunVerdandiApp();
            LastControlActionSummary = $"Verdandi on 4x4 chip: {summary}";
            return hit;
        }

        if (hit.Hit)
        {
            RaiseStateChanged();
        }

        return hit;
    }

    /// <summary>
    /// Attempts to begin an interactive 3D slot drag for the compartment under (<paramref name="normX"/>, <paramref name="normY"/>).
    /// Returns <c>false</c> if the press landed on a clickable chrome pill / content button, on a Layer 2/3 overlay,
    /// or while the Vault is locked.
    /// </summary>
    public bool TryBeginCompartmentDrag(double normX, double normY)
    {
        if (!double.IsFinite(normX) || !double.IsFinite(normY))
        {
            return false;
        }

        var started = false;
        lock (_sessionLock)
        {
            if (Volatile.Read(ref _disposed) != 0 ||
                !Shell.VaultGate.IsUnlocked ||
                Shell.DragAndDrop.PendingAttenuation is not null ||
                (Shell.SceneGraph.State.DeviceProfile == DeviceProfile.Phone && !Shell.SceneGraph.State.PhoneOverviewMode))
            {
                return false;
            }

            if (_activeDragCompId.HasValue)
            {
                Shell.SceneGraph.CancelSlotDrag();
                _activeDragCompId = null;
            }

            var w = (int)Display.ActiveMode.Width;
            var h = (int)Display.ActiveMode.Height;
            var sx = (float)(Math.Clamp(normX, 0.0, 1.0) * w);
            var sy = (float)(Math.Clamp(normY, 0.0, 1.0) * h);

            var hit = Shell.InputRouter.HitTestScreenPoint(
                Shell.SceneGraph,
                sx,
                sy,
                w,
                h,
                Shell.VaultGate.LockState,
                attenuationCardActive: false,
                virtualKeyboardVisible: Shell.KeyboardController.IsVirtualKeyboardVisible);

            if (!hit.Hit || hit.Layer != ZLayer.GalleryCylinderLayer ||
                !Shell.SceneGraph.State.Compartments.TryGetValue(hit.TargetId, out var comp))
            {
                return false;
            }

            // Do not hijack clicks on interactive buttons, toggles, or companion-sheet chrome pills into window drags.
            var ctrlHit = InputRouter.HitTestCompartmentControl(
                comp,
                hit.LocalU,
                hit.LocalV,
                CompartmentChromeLayout.DefaultHeaderHeightPx,
                Shell.SceneGraph.State);
            if (ctrlHit.Hit)
            {
                return false;
            }

            var ray = InputRouter.UnprojectScreenPoint(sx, sy, w, h, Shell.SceneGraph.State.CameraFovDeg);
            if (!Shell.SceneGraph.TryIntersectCylinderRay(ray, out var worldThetaDeg, out var worldYMeters))
            {
                return false;
            }

            var geom = Shell.SceneGraph.ComputeSlotGeometry(comp, Shell.SceneGraph.State.CameraFovDeg * 0.5f);
            _dragGrabOffsetThetaDeg = GallerySceneGraph.NormalizeDegrees(worldThetaDeg - geom.CenterThetaDeg);
            _dragGrabOffsetYMeters = worldYMeters - geom.CenterYMeters;
            _dragLastSlot = comp.Slot;

            var begin = Shell.SceneGraph.BeginSlotDrag(comp.CompartmentId);
            if (!begin.Succeeded)
            {
                return false;
            }

            _activeDragCompId = comp.CompartmentId;
            Shell.Focus.FocusExplicitly(new FocusTarget(FocusTargetKind.Compartment, comp.CompartmentId));
            LastControlActionSummary = $"Dragging {comp.Title} (Row {comp.Slot.Row}, Col {comp.Slot.ColIndex}) — drop to place, Esc/right-click to cancel.";
            _frameDirty = true;
            LastFrameReport = RenderFrameLocked();
            _frameDirty = false;
            started = true;
        }

        if (started)
        {
            RaiseStateChanged();
        }

        return started;
    }

    /// <summary>
    /// Updates an active 3D compartment slot drag preview as the pointer moves across the Gallery cylinder,
    /// displacing only impinged neighbors and snapping previously displaced neighbors back to their remembered slots.
    /// </summary>
    public bool UpdateCompartmentDrag(double normX, double normY)
    {
        if (!double.IsFinite(normX) || !double.IsFinite(normY))
        {
            return false;
        }

        var moved = false;
        lock (_sessionLock)
        {
            if (Volatile.Read(ref _disposed) != 0 || !_activeDragCompId.HasValue || !Shell.VaultGate.IsUnlocked)
            {
                return false;
            }

            var dragId = _activeDragCompId.Value;
            if (!Shell.SceneGraph.State.Compartments.TryGetValue(dragId, out var comp))
            {
                _activeDragCompId = null;
                return false;
            }

            var w = (int)Display.ActiveMode.Width;
            var h = (int)Display.ActiveMode.Height;
            var sx = (float)(Math.Clamp(normX, 0.0, 1.0) * w);
            var sy = (float)(Math.Clamp(normY, 0.0, 1.0) * h);
            var ray = InputRouter.UnprojectScreenPoint(sx, sy, w, h, Shell.SceneGraph.State.CameraFovDeg);
            if (!Shell.SceneGraph.TryIntersectCylinderRay(ray, out var worldThetaDeg, out var worldYMeters))
            {
                return false;
            }

            var candidate = Shell.SceneGraph.ComputeDragCandidateSlot(
                dragId,
                worldThetaDeg,
                worldYMeters,
                _dragGrabOffsetThetaDeg,
                _dragGrabOffsetYMeters);
            if (candidate == _dragLastSlot)
            {
                return false;
            }

            var preview = Shell.SceneGraph.UpdateSlotDragPreview(dragId, candidate);
            if (!preview.Succeeded)
            {
                return false;
            }

            _dragLastSlot = candidate;
            LastControlActionSummary = $"Dragging {comp.Title} -> Row {candidate.Row}, Col {candidate.ColIndex} (Esc/right-click to cancel).";
            _frameDirty = true;
            LastFrameReport = RenderFrameLocked();
            _frameDirty = false;
            moved = true;
        }

        if (moved)
        {
            RaiseStateChanged();
        }

        return moved;
    }

    /// <summary>
    /// Commits the active 3D compartment slot drag, persisting updated remembered slots.
    /// </summary>
    public bool CommitCompartmentDrag()
    {
        var committed = false;
        lock (_sessionLock)
        {
            if (Volatile.Read(ref _disposed) != 0 || !_activeDragCompId.HasValue)
            {
                return false;
            }

            var dragId = _activeDragCompId.Value;
            _activeDragCompId = null;
            var res = Shell.SceneGraph.CommitSlotDrag(dragId);
            if (res.Succeeded && Shell.SceneGraph.State.Compartments.TryGetValue(dragId, out var comp))
            {
                LastControlActionSummary = $"Moved {comp.Title} to Row {comp.Slot.Row}, Col {comp.Slot.ColIndex}.";
                _diskDirty = true;
                committed = true;
            }

            _frameDirty = true;
            LastFrameReport = RenderFrameLocked();
            _frameDirty = false;
        }

        if (committed)
        {
            RaiseStateChanged();
        }

        return committed;
    }

    /// <summary>
    /// Cancels an active 3D compartment slot drag and snaps all windows back to their baseline remembered slots.
    /// </summary>
    public bool CancelCompartmentDrag()
    {
        var cancelled = false;
        lock (_sessionLock)
        {
            if (Volatile.Read(ref _disposed) != 0 || !_activeDragCompId.HasValue)
            {
                return false;
            }

            _activeDragCompId = null;
            Shell.SceneGraph.CancelSlotDrag();
            LastControlActionSummary = "Cancelled compartment drag (restored remembered slots).";
            _frameDirty = true;
            LastFrameReport = RenderFrameLocked();
            _frameDirty = false;
            cancelled = true;
        }

        if (cancelled)
        {
            RaiseStateChanged();
        }

        return cancelled;
    }

    public void HandlePointerWheel(double deltaX, double deltaY)
    {
        if (Volatile.Read(ref _disposed) != 0 || !double.IsFinite(deltaX) || !double.IsFinite(deltaY))
        {
            return;
        }

        PointerDevice.InjectScroll((int)(deltaX * 120.0), (int)(deltaY * 120.0));

        if (Math.Abs(deltaX) > Math.Abs(deltaY))
        {
            if (Math.Abs(deltaX) >= 1e-4)
            {
                RotateGallery((float)(-deltaX * 6.0));
            }

            return;
        }

        if (Math.Abs(deltaY) >= 1e-4)
        {
            ZoomGallery((float)(-deltaY * 5.0));
        }
    }

    /// <summary>
    /// Routes a live keyboard event through <see cref="KeyboardEdgeActor"/> and <see cref="HermjollUxShell.DispatchKey"/>.
    /// When the Vault is locked, printable keystrokes accumulate in the isolated Vault Unlock buffer and Enter submits unlock.
    /// </summary>
    public KeyboardDispatchResult HandleKeyEvent(ushort hidUsage, KeyAction action, KeyModifiers modifiers, uint codepoint = 0)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return new KeyboardDispatchResult(KeyboardActionKind.None, default, StructureOverlayActive: false, Consumed: false);
        }

        Keyboard.InjectKeyEvent(hidUsage, action, modifiers, codepoint);

        KeyboardDispatchResult dispatch;
        var shouldRaise = false;
        lock (_sessionLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return new KeyboardDispatchResult(KeyboardActionKind.None, default, StructureOverlayActive: false, Consumed: false);
            }

            var evt = new KeyEvent(
                new InputEventHeader(Bus.Clock.CurrentTicks, 1UL, (ushort)KeyboardDeviceId, InputEventAttributes.None, 0U),
                hidUsage,
                action,
                modifiers,
                codepoint);
            dispatch = Shell.DispatchKey(evt, _clockMs);

            if (!Shell.VaultGate.IsUnlocked && action == KeyAction.Down)
            {
                if (hidUsage == 0x28) // HID Enter -> attempt Vault Unlock!
                {
                    var candidate = _lockedPassphraseBuffer.ToString();
                    _lockedPassphraseBuffer.Clear();
                    var res = Shell.VaultGate.TryUnlock(candidate);
                    if (res.Succeeded)
                    {
                        EnsurePersistedDomainsRestoredLocked();
                        EnsureKernelBootServiceExecutedOnChipLocked();
                        Shell.Focus.FocusExplicitly(new FocusTarget(FocusTargetKind.Compartment, _systemStatusCompartmentId));
                        _surfacesDirty = true;
                    }

                    shouldRaise = true;
                }
                else if (hidUsage == 0x2A && _lockedPassphraseBuffer.Length > 0) // HID Backspace
                {
                    _lockedPassphraseBuffer.Length--;
                }
                else if (codepoint >= 0x20 && codepoint <= 0x7E && _lockedPassphraseBuffer.Length < 128)
                {
                    _lockedPassphraseBuffer.Append((char)codepoint);
                }
            }
            else if (action == KeyAction.Down && hidUsage == 0x29 && _activeDragCompId.HasValue) // HID Escape -> cancel active compartment drag
            {
                _activeDragCompId = null;
                Shell.SceneGraph.CancelSlotDrag();
                LastControlActionSummary = "Cancelled compartment drag (restored remembered slots).";
                shouldRaise = true;
            }
            else if (action == KeyAction.Down && hidUsage == 0x29 && Shell.SceneGraph.State.TransientSheets.Count > 0) // HID Escape -> close topmost companion sheet
            {
                var topSheet = Shell.SceneGraph.State.TransientSheets[^1];
                Shell.SceneGraph.CloseCompanionSheet(topSheet.SheetId);
                Shell.Focus.CloseSheetAndRestoreParent(topSheet.SheetId, topSheet.ParentCompartmentId, Shell.SceneGraph.State);
                LastControlActionSummary = $"Closed {topSheet.Title}.";
                shouldRaise = true;
            }
            else if (dispatch.Consumed || dispatch.Action != KeyboardActionKind.None)
            {
                shouldRaise = true;
            }

            if (shouldRaise)
            {
                if (_surfacesDirty)
                {
                    RepaintAllCompartmentSurfacesLocked();
                    _surfacesDirty = false;
                }

                _frameDirty = true;
                LastFrameReport = RenderFrameLocked();
            }
        }

        if (shouldRaise)
        {
            RaiseStateChanged();
        }

        return dispatch;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        // Acquire _sessionLock so any in-flight Tick/mutator completes before tearing down shared resources.
        lock (_sessionLock)
        {
            // Flush persistent disk state cleanly on shutdown (leaving volatile chip SRAM & RAM unpersisted).
            if (!string.IsNullOrWhiteSpace(PersistentDirectory) && Shell is not null && T2Store is not null && FlipIdentity is not null && BootRootKey is not null)
            {
                try
                {
                    SaveDiskStateLocked();
                }
                catch (IOException)
                {
                    // Best-effort flush during shutdown.
                }
            }

            if (Underlay is not null)
            {
                Underlay.LinkDiscoveryFrameReceived -= OnLinkDiscoveryFrameReceived;
            }

            FlipNode?.Dispose();
            Underlay?.Dispose();
            if (Bus is not null && NicDeviceId != 0)
            {
                Bus.DetachPeripheral(NicDeviceId);
            }

            UdpBackend?.Dispose();
            Identity?.Dispose();
        }
    }

    private void SaveDiskStateLocked()
    {
        if (string.IsNullOrWhiteSpace(PersistentDirectory))
        {
            return;
        }

        // Persist latest "HGAL" 3D Gallery snapshot into T2Store as an immutable content-addressed object.
        var hgalBytes = Shell.SceneGraph.SerializeState();
        var hgalObj = HermjollObject.CreateRawLeaf(hgalBytes, schemaOrCodecTag: 0x4847_414CU);
        T2Store.Put(hgalObj);
        PinSet.Pin(new PinRecord(hgalObj.Hash, PinKind.LocalPersistent), T2Store);
        _pinnedHashes.Add(hgalObj.Hash);

        foreach (var peer in _peers.Values)
        {
            if (peer.RemoteEndPoint is not null && !peer.RemoteEndPoint.Equals(LocalUdpEndPoint))
            {
                _savedPeerEndPoints.Add(peer.RemoteEndPoint.ToString());
            }
        }

        var pinnedHexes = new List<string>(_pinnedHashes.Count);
        foreach (var h in _pinnedHashes)
        {
            pinnedHexes.Add(h.ToString());
        }

        var feedList = new List<PersistedPeerFeedEntry>(_peerFeed.Count);
        for (var i = 0; i < _peerFeed.Count; i++)
        {
            feedList.Add(PersistedPeerFeedEntry.FromEntry(_peerFeed[i]));
        }

        var manifest = new MachineDiskState(
            Version: MachineDiskState.CurrentVersion,
            MachineName: MachineName,
            DomainLabel: DomainLabel,
            LastListenPort: LocalUdpEndPoint.Port,
            VaultOwnerHex: VaultOwner.Value.ToString(),
            DefaultDomainIdHex: DefaultDomainId.Value.ToString(),
            DefaultPersonaIdHex: DefaultPersonaId.Value.ToString(),
            FlipIdentity: PersistedKeyPair.FromKeyPair(FlipIdentity),
            BootRootKey: PersistedKeyPair.FromKeyPair(BootRootKey),
            BootCount: BootCount,
            BootRollbackEpoch: BootRollbackEpoch,
            SignedNoteEpoch: Volatile.Read(ref _signedNoteEpoch),
            ActiveGallerySnapshotHashHex: hgalObj.Hash.ToString(),
            SystemStatusCompartmentId: _systemStatusCompartmentId,
            GuideCompartmentId: _guideCompartmentId,
            JournalCompartmentId: _journalCompartmentId,
            ContactsCompartmentId: _contactsCompartmentId,
            LiveCodeCompartmentId: _liveCodeCompartmentId,
            ThemeKind: Shell.Theme.Kind,
            PinnedHashHexes: pinnedHexes,
            SavedPeerEndPoints: [.. _savedPeerEndPoints],
            PeerFeed: feedList,
            LastVerdandiSource: _lastVerdandiSource,
            LastVerdandiResultSummary: _lastVerdandiResultSummary,
            MachineDomainIdHex: MachineDomainId.Value.ToString(),
            SecondaryPersonaIdHex: SecondaryPersonaId.IsZero ? null : SecondaryPersonaId.Value.ToString(),
            PersonaPickerCompartmentId: _personaPickerCompartmentId,
            AdditionalPersonas: [.. _additionalPersonas]);

        MachineDiskState.SaveAtomic(PersistentDirectory, manifest, SealedVaultBlob);
    }

    private void CycleGalleryLocked()
    {
        if (Shell.GalleryRegistry.Galleries.Count < 2)
        {
            var second = Shell.GalleryRegistry.CreateGallery("Secondary Gallery", DefaultPersonaId, DefaultDomainId, spawnDefaultGuide: true);
            Shell.SwitchGallery(second.GalleryId, _clockMs);
            return;
        }

        var ids = Shell.GalleryRegistry.Galleries.Keys.OrderBy(static id => id).ToArray();
        var currentIdx = Array.IndexOf(ids, Shell.GalleryRegistry.ActiveGalleryId);
        var nextId = ids[(currentIdx + 1) % ids.Length];
        Shell.SwitchGallery(nextId, _clockMs);
    }

    private const int DesktopCompartmentWidthPx = 390;
    private const int DesktopCompartmentHeightPx = 520;

    private ulong SpawnAppCompartment(
        string title,
        string appKind,
        GallerySlot slot,
        PrincipalId? owningPersonaId = null,
        PrincipalId? owningDomainId = null)
    {
        var id = Shell.GalleryRegistry.AllocateCompartmentId();
        var node = new CompartmentNode(
            id,
            title,
            owningPersonaId ?? DefaultPersonaId,
            owningDomainId ?? DefaultDomainId,
            slot,
            appKind,
            surfaceWidthPx: DesktopCompartmentWidthPx,
            surfaceHeightPx: DesktopCompartmentHeightPx);
        Shell.SceneGraph.TryPlaceCompartment(node, slot, allowDisplace: true);
        return id;
    }

    private void ToggleCompanionSheetLocked(ulong targetId, CompanionSheetKind kind)
    {
        var existing = Shell.SceneGraph.State.TransientSheets.FirstOrDefault(s => s.ParentCompartmentId == targetId && s.Kind == kind && s.IsVisible);
        if (existing is not null)
        {
            Shell.SceneGraph.CloseCompanionSheet(existing.SheetId);
            Shell.Focus.CloseSheetAndRestoreParent(existing.SheetId, targetId, Shell.SceneGraph.State);
        }
        else
        {
            var opened = Shell.SceneGraph.OpenCompanionSheet(
                targetId,
                kind,
                (int)Display.ActiveMode.Width,
                (int)Display.ActiveMode.Height);
            if (opened.Succeeded && opened.Value is not null)
            {
                RepaintCompanionSheetLocked(opened.Value);
                Shell.Focus.FocusExplicitly(new FocusTarget(FocusTargetKind.TransientSheet, opened.Value.SheetId));
            }
        }
    }

    private void DispatchCompartmentControlLocked(
        CompartmentNode comp,
        CompartmentControlRegion control,
        ref bool shouldRunVerdandi)
    {
        switch (control.Kind)
        {
            case CompartmentControlKind.ChromeNotesTrigger:
                ToggleCompanionSheetLocked(comp.CompartmentId, CompanionSheetKind.Notes);
                LastControlActionSummary = $"Toggled Notes sheet for {comp.Title}.";
                return;
            case CompartmentControlKind.ChromeLogTrigger:
                ToggleCompanionSheetLocked(comp.CompartmentId, CompanionSheetKind.Log);
                LastControlActionSummary = $"Toggled Log sheet for {comp.Title}.";
                return;
            case CompartmentControlKind.ChromeCodeTrigger:
                ToggleCompanionSheetLocked(comp.CompartmentId, CompanionSheetKind.Code);
                LastControlActionSummary = $"Toggled Code sheet for {comp.Title}.";
                return;
            case CompartmentControlKind.ChromeHistoryTrigger:
                ToggleCompanionSheetLocked(comp.CompartmentId, CompanionSheetKind.History);
                LastControlActionSummary = $"Toggled History sheet for {comp.Title}.";
                return;
            case CompartmentControlKind.ChromePersonaBadge:
                if (Shell.SceneGraph.State.Compartments.TryGetValue(_personaPickerCompartmentId, out var pickerComp))
                {
                    Shell.Focus.FocusExplicitly(new FocusTarget(FocusTargetKind.Compartment, _personaPickerCompartmentId));
                    pickerComp.AttentionUrgency = AttentionUrgency.None;
                    Shell.SceneGraph.CenterOnCompartment(_personaPickerCompartmentId);
                    _diskDirty = true;
                    LastControlActionSummary = "Focused Persona Picker.";
                }

                return;
        }

        if (string.Equals(control.ControlId, "run-verdandi", StringComparison.Ordinal))
        {
            shouldRunVerdandi = true;
            return;
        }

        if (string.Equals(control.ControlId, "step-chip", StringComparison.Ordinal))
        {
            for (var i = 0; i < 16; i++)
            {
                Chip.StepCycle(out _);
            }

            Microkernel.RunSchedulingEpoch();
            _surfacesDirty = true;
            LastControlActionSummary = $"Stepped 4x4 Chip 16 cycles ({GetTotalChipInteractionsLocked()} ops).";
            return;
        }

        if (string.Equals(control.ControlId, "persona:create", StringComparison.Ordinal))
        {
            var created = CreateUserPersonaLocked(null, out var createdName, out var createErr);
            LastControlActionSummary = created is not null
                ? $"Created Persona '{createdName}' in {DomainLabel}."
                : createErr ?? "Unable to create Persona.";
            return;
        }

        if (control.ControlId.StartsWith("persona:toggle:", StringComparison.Ordinal))
        {
            var pidText = !string.IsNullOrWhiteSpace(control.Payload)
                ? control.Payload
                : control.ControlId["persona:toggle:".Length..];
            if (ContentHash.TryParseHex(pidText, out var pidHash))
            {
                var targetPid = new PrincipalId(pidHash);
                if (!targetPid.IsZero)
                {
                    var nowVisible = Shell.PersonaPickerApp.TogglePersonaVisibility(targetPid, Shell.SceneGraph, AudioDsp, Shell.Focus);
                    var badge = Shell.PersonaPicker.BuildBadge(targetPid);
                    _surfacesDirty = true;
                    _diskDirty = true;
                    LastControlActionSummary = $"Persona {badge.Petname} {(nowVisible ? "shown in Gallery" : "filtered OFF")}.";
                }
            }

            return;
        }

        if (control.ControlId.StartsWith("persona:select:", StringComparison.Ordinal))
        {
            var pidText = !string.IsNullOrWhiteSpace(control.Payload)
                ? control.Payload
                : control.ControlId["persona:select:".Length..];
            if (ContentHash.TryParseHex(pidText, out var pidHash))
            {
                var targetPid = new PrincipalId(pidHash);
                if (!targetPid.IsZero)
                {
                    Shell.PersonaPickerApp.SetActiveCreationPersona(targetPid);
                    var badge = Shell.PersonaPicker.BuildBadge(targetPid);
                    _surfacesDirty = true;
                    _diskDirty = true;
                    LastControlActionSummary = $"Active creation Persona set to {badge.Petname}.";
                }
            }
        }
    }

    private PrincipalId? CreateUserPersonaLocked(string? petname, out string resolvedName, out string? errorMessage)
    {
        resolvedName = string.Empty;
        errorMessage = null;
        if (!Shell.VaultGate.IsUnlocked)
        {
            errorMessage = "Unable to create Persona while Vault is locked.";
            return null;
        }

        EnsurePersistedDomainsRestoredLocked();
        var nextIndex = _additionalPersonas.Count + 2;
        resolvedName = string.IsNullOrWhiteSpace(petname) ? $"Persona-{nextIndex}" : petname.Trim();
        var persRes = Identity.CreatePersona(
            DefaultDomainId,
            ContactPolicy.AllowDirectAndSharedDomain,
            SigAlg.Ed25519,
            selfClaimName: resolvedName,
            vaultOwner: VaultOwner);
        if (!persRes.Succeeded || persRes.Value is null)
        {
            errorMessage = $"Failed to create Persona '{resolvedName}' (0x{persRes.ErrorCode:X4}).";
            return null;
        }

        var createdId = persRes.Value.PersonaId;
        const long initialBalance = 50_000L;
        Shell.PersonaPicker.RegisterPersona(createdId, DefaultDomainId, resolvedName, DomainLabel);
        Shell.RoyaltyEngine.SetInitialBalance(createdId, initialBalance);
        Shell.PersonaPickerApp.SetActiveCreationPersona(createdId);
        _additionalPersonas.Add(new PersistedPersonaEntry(
            createdId.Value.ToString(),
            DefaultDomainId.Value.ToString(),
            resolvedName,
            DomainLabel,
            initialBalance));
        Shell.SystemLog.Append(Bus.Clock.CurrentTicks, LogSeverity.Info, "Identity", $"Created Persona '{resolvedName}' in domain '{DomainLabel}'.");
        _surfacesDirty = true;
        _frameDirty = true;
        _diskDirty = true;
        return createdId;
    }

    private void EnsurePersistedDomainsRestoredLocked()
    {
        if (!Shell.VaultGate.IsUnlocked)
        {
            return;
        }

        if (!MachineDomainId.IsZero)
        {
            _ = Identity.RestoreDomain(MachineDomainId, AutoIntroPolicy.Deny, SigAlg.Ed25519, VaultOwner);
        }

        if (!DefaultDomainId.IsZero)
        {
            _ = Identity.RestoreDomain(DefaultDomainId, AutoIntroPolicy.AllowMembersToContact, SigAlg.Ed25519, VaultOwner);
        }
    }

    private void EnsureKernelBootServiceExecutedOnChipLocked()
    {
        if (_bootServiceExecutedOnChip)
        {
            return;
        }

        _bootServiceExecutedOnChip = true;
        Chip.LoadContainer(_kernelBootServiceContainer, preserveCounters: true);
        Chip.LoadEntry(tileId: 0, regionId: 0);
        _ = Chip.Run(10_000);
        Microkernel.RunSchedulingEpoch();
        _surfacesDirty = true;
    }

    private ulong GetTotalChipInteractionsLocked()
    {
        ulong totalOps = 0;
        for (ushort t = 0; t < Chip.TileCount; t++)
        {
            totalOps += Chip.GetTile(t).GetCounters().TotalInteractions;
        }

        return totalOps;
    }

    private RenderedFrameReport RenderFrameLocked() => Shell.RenderFrame(triggerVBlank: true);

    private void RepaintAllCompartmentSurfacesLocked()
    {
        var state = Shell.SceneGraph.State;
        var peers = SnapshotPeers();
        var pqPeers = peers.Count(static p => p.HasFlipSession);
        var personaRows = Shell.PersonaPickerApp.BuildRows(state);
        var activePersonaCount = personaRows.Count(static r => r.IsVisibleInGallery);

        if (state.Compartments.TryGetValue(_systemStatusCompartmentId, out var sysNode))
        {
            var totalOps = GetTotalChipInteractionsLocked();
            var utcReading = Bus.Clock.ReadUtcJulianDate();
            var utcJd = utcReading.UtcJulianDate;
            _lastRenderedUtcJdn = utcJd.JulianDayNumber;
            _lastRenderedUtcWholeSec = utcJd.DayFractionNs / JulianDate.NanosecondsPerSecond;
            var utcFormatted = CalendarFormatters.Format(utcJd, state.CalendarDisplay);
            var lines = new List<string>
            {
                $"UTC:      {utcFormatted}",
                $"Machine:  {MachineDomainLabel}",
                $"Personal: {DomainLabel} ({activePersonaCount}/{personaRows.Length} active)",
                $"UDP:      {LocalUdpEndPoint}",
                $"Chip:     {Options.MeshWidth}x{Options.MeshHeight} tiles ({totalOps} ops)",
                $"FLIP:     {peers.Count} peers ({pqPeers} PQ) TX/RX {Underlay.TxFramesSent}/{Underlay.RxFramesDelivered}",
                $"T2:       {T2Store.Count} objs ({T2Store.TotalBytes} B)",
            };
            var diskTag = string.IsNullOrWhiteSpace(PersistentDirectory) ? "Ephemeral RAM" : $"Disk Boot #{BootCount}";
            var (sysWellW, sysWellH) = ComputeContentWellSize(sysNode);
            var (sysCmds, sysCtrls) = CompartmentSurfacePainter.BuildCardSurfaceWithControls(
                Shell.Font,
                Shell.Theme,
                "System Status",
                $"{MachineName} ({DomainLabel}) [{diskTag}]",
                lines,
                sysNode.AttentionUrgency,
                footerBadge: "Boot: Hybrid PQ Verified (Step Chip)",
                footerControlId: "step-chip",
                wellWidth: sysWellW,
                wellHeight: sysWellH);
            SetSurfaceCommands(sysNode, sysCmds, sysCtrls);
        }

        if (state.Compartments.TryGetValue(_guideCompartmentId, out var guideNode))
        {
            var lines = new List<string>
            {
                "Click a window to focus & center",
                "Drag a window to move its 3D slot",
                "Middle-drag: orbit & pan vertically",
                "Mouse wheel: zoom FOV in/out",
                "Alt: focused Semantic Overlay",
                "Ctrl+N/L/K/H: companion sheets",
                "Super+L: lock Argon2id Vault",
            };
            var (guideWellW, guideWellH) = ComputeContentWellSize(guideNode);
            SetSurfaceCommands(guideNode, CompartmentSurfacePainter.BuildCardSurface(
                Shell.Font,
                Shell.Theme,
                "HermjollOS Guide",
                "Curved 180 deg Spatial Gallery",
                lines,
                guideNode.AttentionUrgency,
                "TransientOverlayCap Exclusive",
                wellWidth: guideWellW,
                wellHeight: guideWellH));
        }

        if (state.Compartments.TryGetValue(_journalCompartmentId, out var journalNode))
        {
            var lines = new List<string>();
            if (_peerFeed.Count == 0)
            {
                lines.Add("No peer messages yet.");
                lines.Add("Start a 2nd Hermjoll instance");
                lines.Add("on localhost or click Connect");
                lines.Add("to exchange encrypted FLIP");
                lines.Add("messages and HJOB notes.");
            }
            else
            {
                var start = Math.Max(0, _peerFeed.Count - 10);
                for (var i = start; i < _peerFeed.Count; i++)
                {
                    var entry = _peerFeed[i];
                    var prefix = entry.IsOutbound ? ">" : "<";
                    var tag = entry.IsSignedNote ? "Note" : "Msg";
                    lines.Add($"{prefix}{entry.SenderName} [{tag}]: {entry.Body}");
                }
            }

            var (journalWellW, journalWellH) = ComputeContentWellSize(journalNode);
            SetSurfaceCommands(journalNode, CompartmentSurfacePainter.BuildCardSurface(
                Shell.Font,
                Shell.Theme,
                "Journal & Mesh",
                $"Feed entries: {_peerFeed.Count}",
                lines,
                journalNode.AttentionUrgency,
                journalNode.AttentionUrgency != AttentionUrgency.None ? "NEW PEER ACTIVITY!" : "Encrypted FLIP + HJOB",
                wellWidth: journalWellW,
                wellHeight: journalWellH));
        }

        if (state.Compartments.TryGetValue(_contactsCompartmentId, out var contactsNode))
        {
            var lines = new List<string>();
            if (peers.Count == 0)
            {
                lines.Add($"Listening on {LocalUdpEndPoint}");
                lines.Add("Scanning ports 4318..4325...");
                lines.Add("Or enter host:port in Peer bar");
            }
            else
            {
                for (var i = 0; i < Math.Min(peers.Count, 10); i++)
                {
                    var p = peers[i];
                    var st = p.HasFlipSession ? "PQ" : "L2";
                    var rtt = p.LastPingRttMs.HasValue ? $" {p.LastPingRttMs}ms" : string.Empty;
                    lines.Add($"{p.MachineName} [{st}{rtt}] {p.EndPointLabel}");
                }
            }

            var (contactsWellW, contactsWellH) = ComputeContentWellSize(contactsNode);
            SetSurfaceCommands(contactsNode, CompartmentSurfacePainter.BuildCardSurface(
                Shell.Font,
                Shell.Theme,
                "Contacts & Peers",
                $"Discovered: {peers.Count} ({pqPeers} PQ-FLIP)",
                lines,
                contactsNode.AttentionUrgency,
                "X25519 + ML-KEM-768 AEAD",
                wellWidth: contactsWellW,
                wellHeight: contactsWellH));
        }

        if (state.Compartments.TryGetValue(_liveCodeCompartmentId, out var codeNode))
        {
            var lines = new List<string>
            {
                "func Main yields i32",
                "    let a = 6 * 7",
                "    ret a + 58",
                "end",
                $"Out: {_lastVerdandiResultSummary}",
            };
            var (codeWellW, codeWellH) = ComputeContentWellSize(codeNode);
            var (codeCmds, codeCtrls) = CompartmentSurfacePainter.BuildCardSurfaceWithControls(
                Shell.Font,
                Shell.Theme,
                "Live Verdandi Code",
                "Verdandi -> .lbc -> Laeradr",
                lines,
                codeNode.AttentionUrgency,
                footerBadge: "Click Run Verdandi App",
                footerControlId: "run-verdandi",
                wellWidth: codeWellW,
                wellHeight: codeWellH);
            SetSurfaceCommands(codeNode, codeCmds, codeCtrls);
        }

        if (state.Compartments.TryGetValue(_personaPickerCompartmentId, out var pickerNode))
        {
            var (pickerWellW, pickerWellH) = ComputeContentWellSize(pickerNode);
            var (pickerCmds, pickerCtrls) = CompartmentSurfacePainter.BuildPersonaPickerSurface(
                Shell.Font,
                Shell.Theme,
                MachineDomainLabel,
                DomainLabel,
                personaRows,
                pickerNode.AttentionUrgency,
                wellWidth: pickerWellW,
                wellHeight: pickerWellH);
            SetSurfaceCommands(pickerNode, pickerCmds, pickerCtrls);
        }

        RepaintOpenCompanionSheetsLocked();
    }

    private static (int WellWidth, int WellHeight) ComputeContentWellSize(CompartmentNode node)
    {
        var (texW, texH) = CompartmentChromeLayout.ComputeClampedTextureSize(node.SurfaceWidthPx, node.SurfaceHeightPx);
        return (Math.Max(60, texW - 4), Math.Max(24, texH - CompartmentChromeLayout.DefaultHeaderHeightPx - 2));
    }

    private void RepaintOpenCompanionSheetsLocked()
    {
        var sheets = Shell.SceneGraph.State.TransientSheets;
        for (var i = 0; i < sheets.Count; i++)
        {
            if (sheets[i].IsVisible)
            {
                RepaintCompanionSheetLocked(sheets[i]);
            }
        }
    }

    private void RepaintCompanionSheetLocked(TransientSheetNode sheet)
    {
        var well = TransientSheetChromeLayout.GetContentWellRect(sheet.ScreenBounds);
        Shell.SceneGraph.State.Compartments.TryGetValue(sheet.ParentCompartmentId, out var parent);
        var parentTitle = parent?.Title ?? $"Compartment #{sheet.ParentCompartmentId}";

        string subtitle;
        var lines = new List<string>();
        switch (sheet.Kind)
        {
            case CompanionSheetKind.Notes:
                subtitle = $"Private Notes for {parentTitle} (persisted orthogonally)";
                if (parent is not null && parent.PrivateNotes.Count > 0)
                {
                    for (var i = 0; i < parent.PrivateNotes.Count; i++)
                    {
                        lines.Add($"- {parent.PrivateNotes[i]}");
                    }
                }
                else
                {
                    lines.Add($"No private notes recorded yet for {parentTitle}.");
                    lines.Add($"Owning Persona: {(parent is not null && !parent.OwningPersonaId.IsZero ? Shell.PersonaPicker.BuildBadge(parent.OwningPersonaId).Petname : "System")}");
                    lines.Add("Notes live on Layer 2 without bumping Gallery slots.");
                    lines.Add("Use Pin to Slot to promote notes into a compartment.");
                }

                break;

            case CompanionSheetKind.Log:
                subtitle = $"Live Machine System Log ({MachineName}.machine)";
                var logRes = Shell.SystemLog.QueryLog(Shell.DefaultSystemLogReadCap, new MetadataQuery());
                var logEntries = logRes.Succeeded && logRes.Value is not null ? logRes.Value : [];
                if (logEntries.Count == 0)
                {
                    lines.Add("No system log entries recorded yet.");
                }
                else
                {
                    var start = Math.Max(0, logEntries.Count - 10);
                    for (var i = start; i < logEntries.Count; i++)
                    {
                        lines.Add(logEntries[i].Title);
                    }
                }

                break;

            case CompanionSheetKind.Code:
                subtitle = $"Verdandi Viewer & Live Source ({parentTitle})";
                if (sheet.ParentCompartmentId == _liveCodeCompartmentId)
                {
                    var srcLines = _lastVerdandiSource.Split('\n');
                    for (var i = 0; i < srcLines.Length; i++)
                    {
                        lines.Add(srcLines[i].TrimEnd('\r'));
                    }

                    lines.Add(string.Empty);
                    lines.Add($"Last 4x4 Chip Run: {_lastVerdandiResultSummary}");
                }
                else
                {
                    lines.Add($"Compartment: {parentTitle} (#{sheet.ParentCompartmentId})");
                    lines.Add($"AppKind: {parent?.AppKind ?? "hermjoll/system"}");
                    lines.Add($"Chip: {Options.MeshWidth}x{Options.MeshHeight} Laeradr ({GetTotalChipInteractionsLocked()} ops)");
                    lines.Add($"Boot Bundle: #{ServiceCodeBundleHash.ToString()[..16]}");
                    lines.Add("Status: Live fork & A/B preview sandbox ready.");
                }

                break;

            case CompanionSheetKind.History:
                subtitle = $"Orthogonal Persistence & Timeline ({parentTitle})";
                lines.Add($"Disk Boot Count: #{BootCount} ({(string.IsNullOrWhiteSpace(PersistentDirectory) ? "Ephemeral RAM" : "Disk-backed")})");
                lines.Add($"Gallery Revision: {Shell.SceneGraph.State.Revision}");
                lines.Add($"T2 Content Store: {T2Store.Count} objects ({T2Store.TotalBytes} B)");
                lines.Add($"Pinned Hashes: {_pinnedHashes.Count}");
                lines.Add($"Signed Note Epoch: {_signedNoteEpoch}");
                lines.Add($"Peer Activity Entries: {_peerFeed.Count}");
                break;

            default:
                subtitle = sheet.Title;
                lines.Add($"Sheet #{sheet.SheetId} ({sheet.Kind})");
                break;
        }

        sheet.SurfaceCommandBytes = CompartmentSurfacePainter.BuildSheetSurface(
            Shell.Font,
            Shell.Theme,
            well.Width,
            well.Height,
            subtitle,
            lines,
            hintFooter: "Click [X] or press Esc to close");
        sheet.SurfaceRevision++;
    }

    private static void SetSurfaceCommands(
        CompartmentNode node,
        byte[] commands,
        ImmutableArray<CompartmentControlRegion> controls = default)
    {
        node.SurfaceCommandBytes = commands;
        node.InteractiveControls = controls.IsDefault ? [] : controls;
        node.SurfaceRevision++;
    }

    private void OnLinkDiscoveryFrameReceived(object? sender, LinkDiscoveryFrameEventArgs e)
    {
        if (Volatile.Read(ref _disposed) != 0 ||
            !TryDecodeDiscoveryFrame(
                e.Payload.Span,
                out var kind,
                out var peerHwAddr,
                out var peerNodeId,
                out var peerShellActor,
                out var peerBootCount,
                out var peerHasSessionWithUs,
                out var peerName))
        {
            return;
        }

        if (peerNodeId == FlipNodeId)
        {
            return;
        }

        _ = peerBootCount;
        UdpBackend.TryGetPeerEndPoint(e.SourceHwAddr, out var remoteEp);
        var hasSession = FlipNode.TryGetSession(peerNodeId, out var existingSession) && existingSession is not null;

        if (remoteEp is not null && !remoteEp.Equals(LocalUdpEndPoint))
        {
            lock (_sessionLock)
            {
                if (_savedPeerEndPoints.Add(remoteEp.ToString()))
                {
                    _diskDirty = true;
                }
            }
        }

        var info = _peers.AddOrUpdate(
            peerNodeId,
            _ => new ConnectedPeerInfo(
                peerNodeId,
                peerHwAddr,
                peerShellActor,
                peerName,
                remoteEp,
                hasSession,
                hasSession ? existingSession!.SuiteId : null,
                LastPingRttMs: null,
                DateTimeOffset.UtcNow),
            (_, prev) => prev with
            {
                HwAddr = peerHwAddr,
                ShellActorAddr = peerShellActor,
                MachineName = peerName,
                RemoteEndPoint = remoteEp ?? prev.RemoteEndPoint,
                HasFlipSession = hasSession,
                SessionSuite = hasSession ? existingSession!.SuiteId : null,
                LastSeenUtc = DateTimeOffset.UtcNow,
            });

        if (kind == DiscoveryKindHello)
        {
            // Reply unicast telling the peer whether we already hold a session for them (lets a cold-booted
            // peer immediately detect our stale pre-reboot session and replace it with a fresh 1-RTT PQ handshake!).
            var reply = EncodeDiscoveryFrame(DiscoveryKindReply, hasSessionWithRecipient: hasSession);
            Underlay.SendProtocolFrame(peerHwAddr, NicProtocolTags.LinkDiscovery, reply);
        }

        // Initiate a fresh 1-RTT PQ FLIP session when we have no session AND either:
        // (a) the remote peer reports holding a stale session for us (we just cold-booted!), OR
        // (b) our NodeId wins the deterministic tie-breaker.
        var shouldInitiateHandshake = !hasSession &&
            (peerHasSessionWithUs || string.CompareOrdinal(FlipNodeId.ToString(), peerNodeId.ToString()) < 0);

        if (shouldInitiateHandshake)
        {
            _ = _inFlightHandshakes.GetOrAdd(peerNodeId, key => Task.Run(async () =>
            {
                try
                {
                    await EnsureFlipSessionAsync(info, CancellationToken.None).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    // Transient handshake timeout retries cleanly on the next discovery tick.
                }
                catch (TransportException)
                {
                    // Transient transport error retries cleanly on the next discovery tick.
                }
                catch (OperationCanceledException)
                {
                    // Expected during session shutdown.
                }
                finally
                {
                    _inFlightHandshakes.TryRemove(key, out _);
                }
            }));
        }

        MarkSurfacesDirty();
        RaiseStateChanged();
    }

    private void OnPeerActorMessageReceived(ActorMessage message)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var span = message.Payload.Span;
        if (span.Length < 5 || !span[..4].SequenceEqual(PeerAppMagic))
        {
            return;
        }

        var kind = span[4];
        if (kind == PeerAppKindChat && TryDecodePeerAppChat(span, out var senderName, out var text))
        {
            lock (_sessionLock)
            {
                _peerFeed.Add(new PeerFeedEntry(
                    DateTimeOffset.UtcNow,
                    senderName,
                    IsOutbound: false,
                    IsSignedNote: false,
                    Title: "Message",
                    Body: text));

                if (Shell.SceneGraph.State.Compartments.TryGetValue(_journalCompartmentId, out var jComp))
                {
                    jComp.AttentionUrgency = AttentionUrgency.ActionRequired;
                }

                Shell.SystemLog.Append(Bus.Clock.CurrentTicks, LogSeverity.Info, "FLIP", $"Received FLIP message from {senderName}: \"{text}\".");
                _surfacesDirty = true;
                _frameDirty = true;
                _diskDirty = true;
            }

            RaiseStateChanged();
        }
        else if (kind == PeerAppKindSignedNote && TryDecodePeerAppSignedNote(span, out var noteSender, out var title, out var hash))
        {
            var bodyText = "(HJOB object verified)";
            if (T2Store.TryGet(hash, out var storedObj) && storedObj is not null)
            {
                var fullText = Encoding.UTF8.GetString(storedObj.Payload.Span);
                var sepIdx = fullText.IndexOf("\n---\n", StringComparison.Ordinal);
                bodyText = sepIdx >= 0 ? fullText[(sepIdx + 5)..] : fullText;
                PinSet.Pin(new PinRecord(hash, PinKind.LocalPersistent), T2Store);
            }

            lock (_sessionLock)
            {
                _pinnedHashes.Add(hash);
                _peerFeed.Add(new PeerFeedEntry(
                    DateTimeOffset.UtcNow,
                    noteSender,
                    IsOutbound: false,
                    IsSignedNote: true,
                    Title: title,
                    Body: bodyText,
                    ObjectHash: hash));

                if (Shell.SceneGraph.State.Compartments.TryGetValue(_journalCompartmentId, out var jComp))
                {
                    jComp.AttentionUrgency = AttentionUrgency.ActionRequired;
                }

                Shell.SystemLog.Append(
                    Bus.Clock.CurrentTicks,
                    LogSeverity.Info,
                    "FLIP",
                    $"Received verified HJOB note \"{title}\" ({hash.ToString()[..12]}) from {noteSender}.");
                _surfacesDirty = true;
                _frameDirty = true;
                _diskDirty = true;
            }

            RaiseStateChanged();
        }
    }

    private async Task<FlipSession?> EnsureFlipSessionAsync(ConnectedPeerInfo peer, CancellationToken cancellationToken)
    {
        if (FlipNode.TryGetSession(peer.NodeId, out var existing) && existing is not null)
        {
            return existing;
        }

        if (peer.RemoteEndPoint is not null)
        {
            UdpBackend.AddPeer(peer.HwAddr, peer.RemoteEndPoint);
        }

        var endpoint = NicFlipUnderlay.FormatL2Endpoint(peer.HwAddr);
        var connectTask = FlipNode.ConnectAsync(endpoint, expectedResponderNodeId: peer.NodeId);
        var session = await WaitForFlipTaskAsync(connectTask, TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);

        _peers[peer.NodeId] = peer with
        {
            HasFlipSession = true,
            SessionSuite = session.SuiteId,
            LastSeenUtc = DateTimeOffset.UtcNow,
        };

        lock (_sessionLock)
        {
            Shell.SystemLog.Append(
                Bus.Clock.CurrentTicks,
                LogSeverity.Info,
                "FLIP",
                $"Established 1-RTT PQ session with {peer.MachineName} ({session.SuiteId}).");
            _surfacesDirty = true;
            _frameDirty = true;
        }

        RaiseStateChanged();
        return session;
    }

    private async Task<T> WaitForFlipTaskAsync<T>(Task<T> task, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (!task.IsCompleted)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (DateTimeOffset.UtcNow >= deadline)
            {
                throw new TimeoutException($"FLIP operation timed out after {timeout.TotalSeconds:F1} s.");
            }

            FlipNode.Tick();
            var remaining = deadline - DateTimeOffset.UtcNow;
            var slice = remaining < TimeSpan.FromMilliseconds(50) ? remaining : TimeSpan.FromMilliseconds(50);
            if (slice > TimeSpan.Zero)
            {
                var delayTask = Task.Delay(slice, cancellationToken);
                _ = await Task.WhenAny(task, delayTask).ConfigureAwait(false);
            }
        }

        return await task.ConfigureAwait(false);
    }

    private void MarkSurfacesDirty()
    {
        lock (_sessionLock)
        {
            _surfacesDirty = true;
            _frameDirty = true;
        }
    }

    private void RaiseStateChanged() => StateChanged?.Invoke(this, EventArgs.Empty);

    private byte[] EncodeDiscoveryFrame(byte kind, bool hasSessionWithRecipient)
    {
        var nameBytes = Encoding.UTF8.GetBytes(MachineName);
        var nameLen = Math.Min(nameBytes.Length, 64);
        var buf = new byte[4 + 1 + 8 + NodeId.ByteLength + FlipAddr.ByteLength + 8 + 1 + 1 + nameLen];
        var offset = 0;
        DiscoveryMagic.CopyTo(buf.AsSpan(offset, 4));
        offset += 4;
        buf[offset++] = kind;
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(offset, 8), HwAddr);
        offset += 8;
        FlipNodeId.WriteTo(buf.AsSpan(offset, NodeId.ByteLength));
        offset += NodeId.ByteLength;
        LocalShellActorAddr.WriteTo(buf.AsSpan(offset, FlipAddr.ByteLength));
        offset += FlipAddr.ByteLength;
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(offset, 8), BootCount);
        offset += 8;
        buf[offset++] = hasSessionWithRecipient ? (byte)1 : (byte)0;
        buf[offset++] = (byte)nameLen;
        nameBytes.AsSpan(0, nameLen).CopyTo(buf.AsSpan(offset, nameLen));
        return buf;
    }

    private static bool TryDecodeDiscoveryFrame(
        ReadOnlySpan<byte> data,
        out byte kind,
        out ulong hwAddr,
        out NodeId nodeId,
        out FlipAddr shellActorAddr,
        out ulong bootCount,
        out bool hasSessionWithUs,
        out string machineName)
    {
        kind = 0;
        hwAddr = 0;
        nodeId = default;
        shellActorAddr = default;
        bootCount = 0;
        hasSessionWithUs = false;
        machineName = string.Empty;

        const int minLen = 4 + 1 + 8 + NodeId.ByteLength + FlipAddr.ByteLength + 8 + 1 + 1;
        if (data.Length < minLen || !data[..4].SequenceEqual(DiscoveryMagic))
        {
            return false;
        }

        var offset = 4;
        kind = data[offset++];
        if (kind is not (DiscoveryKindHello or DiscoveryKindReply))
        {
            return false;
        }

        hwAddr = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(offset, 8));
        offset += 8;
        nodeId = new NodeId(ContentHash.FromBytes(data.Slice(offset, NodeId.ByteLength)));
        offset += NodeId.ByteLength;
        shellActorAddr = new FlipAddr(ContentHash.FromBytes(data.Slice(offset, FlipAddr.ByteLength)));
        offset += FlipAddr.ByteLength;
        bootCount = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(offset, 8));
        offset += 8;
        hasSessionWithUs = data[offset++] != 0;
        var nameLen = data[offset++];
        if (offset + nameLen > data.Length)
        {
            return false;
        }

        machineName = nameLen == 0 ? $"Peer-{hwAddr:X8}" : Encoding.UTF8.GetString(data.Slice(offset, nameLen));
        return true;
    }

    private static byte[] EncodePeerAppChat(string senderName, string text)
    {
        var senderBytes = Encoding.UTF8.GetBytes(senderName);
        var textBytes = Encoding.UTF8.GetBytes(text);
        var sLen = Math.Min(senderBytes.Length, 64);
        var tLen = Math.Min(textBytes.Length, 512);

        var buf = new byte[5 + 1 + sLen + 2 + tLen];
        PeerAppMagic.CopyTo(buf.AsSpan(0, 4));
        buf[4] = PeerAppKindChat;
        buf[5] = (byte)sLen;
        senderBytes.AsSpan(0, sLen).CopyTo(buf.AsSpan(6, sLen));
        var off = 6 + sLen;
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(off, 2), (ushort)tLen);
        off += 2;
        textBytes.AsSpan(0, tLen).CopyTo(buf.AsSpan(off, tLen));
        return buf;
    }

    private static bool TryDecodePeerAppChat(ReadOnlySpan<byte> data, out string senderName, out string text)
    {
        senderName = string.Empty;
        text = string.Empty;
        if (data.Length < 8 || !data[..4].SequenceEqual(PeerAppMagic) || data[4] != PeerAppKindChat)
        {
            return false;
        }

        var sLen = data[5];
        if (6 + sLen + 2 > data.Length)
        {
            return false;
        }

        senderName = Encoding.UTF8.GetString(data.Slice(6, sLen));
        var off = 6 + sLen;
        var tLen = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(off, 2));
        off += 2;
        if (off + tLen > data.Length)
        {
            return false;
        }

        text = Encoding.UTF8.GetString(data.Slice(off, tLen));
        return true;
    }

    private static byte[] EncodePeerAppSignedNote(string senderName, string title, ContentHash hash)
    {
        var senderBytes = Encoding.UTF8.GetBytes(senderName);
        var titleBytes = Encoding.UTF8.GetBytes(title);
        var sLen = Math.Min(senderBytes.Length, 64);
        var tLen = Math.Min(titleBytes.Length, 128);

        var buf = new byte[5 + ContentHash.ByteLength + 1 + sLen + 1 + tLen];
        PeerAppMagic.CopyTo(buf.AsSpan(0, 4));
        buf[4] = PeerAppKindSignedNote;
        hash.WriteTo(buf.AsSpan(5, ContentHash.ByteLength));
        var off = 5 + ContentHash.ByteLength;
        buf[off++] = (byte)sLen;
        senderBytes.AsSpan(0, sLen).CopyTo(buf.AsSpan(off, sLen));
        off += sLen;
        buf[off++] = (byte)tLen;
        titleBytes.AsSpan(0, tLen).CopyTo(buf.AsSpan(off, tLen));
        return buf;
    }

    private static bool TryDecodePeerAppSignedNote(ReadOnlySpan<byte> data, out string senderName, out string title, out ContentHash hash)
    {
        senderName = string.Empty;
        title = string.Empty;
        hash = ContentHash.Zero;
        if (data.Length < 7 + ContentHash.ByteLength || !data[..4].SequenceEqual(PeerAppMagic) || data[4] != PeerAppKindSignedNote)
        {
            return false;
        }

        hash = ContentHash.FromBytes(data.Slice(5, ContentHash.ByteLength));
        var off = 5 + ContentHash.ByteLength;
        var sLen = data[off++];
        if (off + sLen + 1 > data.Length)
        {
            return false;
        }

        senderName = Encoding.UTF8.GetString(data.Slice(off, sLen));
        off += sLen;
        var tLen = data[off++];
        if (off + tLen > data.Length)
        {
            return false;
        }

        title = Encoding.UTF8.GetString(data.Slice(off, tLen));
        return true;
    }

    private (ContentHash BundleHash, uint EntryTemplateIndex, HermjollObject Bundle) CompileAndStoreVerdandi(string verdandiSource)
    {
        var (lbcBytes, entryIdx) = CompiledCache.GetOrAdd(verdandiSource, static src =>
        {
            var compiled = VerdandiCompiler.Compile(src, new CompilerOptions(EmitDisassembly: false, ValidateOutput: true));
            if (compiled.HasErrors || compiled.Container is null)
            {
                var diag = string.Join("; ", compiled.Diagnostics.Select(static d => d.Message));
                throw new InvalidOperationException($"Verdandi compilation failed: {diag}");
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

    private static UdpEncapBackend BindUdpBackend(IPAddress listenIp, int explicitPort, int preferredPort)
    {
        if (explicitPort > 0)
        {
            return new UdpEncapBackend(new IPEndPoint(listenIp, explicitPort));
        }

        if (preferredPort > 0)
        {
            try
            {
                return new UdpEncapBackend(new IPEndPoint(listenIp, preferredPort));
            }
            catch (SocketException)
            {
                // Persisted port currently in use — fall back to discovery port scan.
            }
        }

        for (var port = HermjollOsHostOptions.DefaultDiscoveryPortStart;
             port <= HermjollOsHostOptions.DefaultDiscoveryPortEnd;
             port++)
        {
            try
            {
                return new UdpEncapBackend(new IPEndPoint(listenIp, port));
            }
            catch (SocketException)
            {
                // Port in use by another Hermjoll instance — try next port in discovery range.
            }
        }

        return new UdpEncapBackend(new IPEndPoint(listenIp, 0));
    }

    private static ulong DeriveUnicastHwAddr(NodeId nodeId)
    {
        Span<byte> bytes = stackalloc byte[NodeId.ByteLength];
        nodeId.WriteTo(bytes);
        var raw = BinaryPrimitives.ReadUInt64LittleEndian(bytes[..8]);
        // Clear multicast bit and ensure non-zero, non-broadcast.
        raw &= ~NicConstants.MulticastBitMask;
        if (raw == 0 || raw == NicConstants.BroadcastAddress)
        {
            raw = 0x0000_4845_524D_1001UL;
        }

        return raw;
    }

    private static BootManifest BuildStandardBootManifest(ContentHash svcCodeHash, ulong rollbackEpoch)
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

    private static BudgetSlice CreateGenerousRootBudget() => new(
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
