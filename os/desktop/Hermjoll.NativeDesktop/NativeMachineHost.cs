using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Hermjoll.Native.Tcb;
using Laeradr.Isa.Codec;
using Laeradr.Isa.Model;
using Laeradr.Isa.Validator;
using Laeradr.Peripherals.Audio.Core;
using Laeradr.Peripherals.Audio.Mixer;
using Laeradr.Peripherals.Bus;
using Laeradr.Peripherals.Display;
using Laeradr.Peripherals.Input;
using Laeradr.Peripherals.Nic;
using Laeradr.Peripherals.Storage;
using Laeradr.Simulator;
using Laeradr.Simulator.Observability;
using Laeradr.Simulator.Scaled;
using Laeradr.Simulator.Tile;
using Org.BouncyCastle.Crypto.Digests;
using Org.BouncyCastle.Crypto.Prng;
using Org.BouncyCastle.Security;

namespace Hermjoll.NativeDesktop;

/// <summary>
/// Hardware machine configuration for <see cref="NativeMachineHost"/>.
/// Strictly hardware silicon &amp; edge-tile parameters — zero OS policy!
/// </summary>
public sealed record NativeMachineConfig(
    ChipProfileKind Profile = ChipProfileKind.HighScale,
    string? DiskImagePath = null,
    ulong DiskBlockCount = 1024,
    INicLinkBackend? NicBackend = null,
    int UdpPort = 0,
    ulong NicHwAddr = NativeMachineHost.DefaultNicHwAddr,
    ulong? DeterministicEntropySeed = null,
    Func<JulianDate>? UtcClockSource = null,
    uint InitialWidth = 1920,
    uint InitialHeight = 1080,
    bool EnableReplayRecording = false,
    ReplayLog? ReplayInput = null,
    bool EnableAutoUdpDiscovery = false,
    IReadOnlyList<string>? BootstrapPeers = null,
    IReadOnlyList<string>? RelayEndPoints = null);

/// <summary>
/// Pure hardware silicon &amp; edge-tile machine host (ADR-002 Section 3.1/3.2, SPEC-OS-NATIVE-BOOT Section 3.1).
/// Emulates ONLY the scaled Laeradr <see cref="ChipSimulator"/>, <see cref="PeripheralBus"/>,
/// all 9 hardware edge-tile peripherals, Boot ROM reset loader (<see cref="NativeBootRom"/>),
/// hardware DMA RAM slabs, raw HID/NIC/resize event registers, and an isolated unprivileged hardware <c>.lbc</c>
/// execution coprocessor slot. Contains ZERO C# OS logic, ZERO Verdandi compiler, and ZERO OS UI chrome.
/// </summary>
public sealed class NativeMachineHost : IDisposable
{
    public const byte EventKeyDown = 1;
    public const byte EventKeyUp = 2;
    public const byte EventPointerDown = 3;
    public const byte EventPointerMove = 4;
    public const byte EventPointerUp = 5;
    public const byte EventPointerWheel = 6;
    public const byte EventViewportResize = 7;
    public const byte EventHardwareTrigger = 8;

    public const int DefaultLocalDiscoveryPortStart = 4318;
    public const int DefaultLocalDiscoveryPortEnd = 4325;
    public const ulong DefaultNicHwAddr = 0x0248_4A00_0000_0001UL;

    private const uint SharedDmaOwnerActorId = 0;
    private const ulong SharedDmaQuotaBytes = 128UL * 1024 * 1024;
    private const uint OsRamBytes = 65_536;
    private const uint H3dcCmdBytes = 524_288;
    private const uint EventBufBytes = 16_384;
    private const int EventAuxBaseOffset = 4_096;
    private const int MaxAuxPayloadBytes = 4_096;
    private const uint VaultDmaBytes = 16_384;
    private const uint LbcOutBytes = 8_192;
    private const uint NetTxBytes = 4_096;
    private const uint NetRxBytes = 4_096;
    private const uint NetCryptoBytes = 8_192;
    private const int MaxQueuedEventsPerTick = 64;
    private const int MaxPendingNicRxFrames = 256;
    private const int MaxNicRxFramesPerTick = 4;
    private const int NicRxSlotBytes = 1024;
    private const string RuntimeServiceName = "HermjollOsRuntime";

    private readonly record struct RawHwEvent(
        byte Kind,
        int A0,
        int A1,
        int A2,
        int A3,
        int A4,
        ulong U64Arg,
        byte[]? AuxPayload);

    private readonly record struct RawNicRxFrame(
        ulong SrcHwAddr,
        ushort ProtocolTag,
        byte[] Payload);

    private const ushort EntropyEdgeTileId = 1;
    private const ushort DiskEdgeTileId = 2;
    private const ushort CryptoEdgeTileId = 3;

    private readonly Lock _hostLock = new();
    private readonly Lock _nicCallbackLock = new();
    private readonly List<RawHwEvent> _pendingEvents = new(MaxQueuedEventsPerTick);
    private readonly ConcurrentQueue<RawNicRxFrame> _pendingNicRx = new();
    private ReplayLog? _lastChipReplayLog;
    private readonly UdpEncapBackend? _ownedUdpBackend;
    private readonly CapabilityToken _nicCap;
    private readonly uint _nicSinkActorId;

    private NativeBootResult? _bootResult;
    private ushort _osRuntimeBundleId;
    private uint _coldBootTemplateIndex;
    private uint _tickTemplateIndex;
    private uint _bufferCapTagId;
    private BufferCap _osRamCap;
    private BufferCap _fbCap;
    private BufferCap _h3dcCap;
    private BufferCap _eventCap;
    private BufferCap _vaultDmaCap;
    private BufferCap _lbcOutCap;
    private BufferCap _netTxCap;
    private BufferCap _netRxCap;
    private BufferCap _netCryptoCap;
    private bool _dmaBuffersAllocated;
    private uint _tickSeq;
    private int _pendingNicRxCount;
    private volatile bool _disposed;

    public NativeMachineHost(NativeMachineConfig? config = null)
    {
        Config = config ?? new NativeMachineConfig();

        try
        {
            var simConfig = SimulatorConfig.FromProfile(
                Config.Profile,
                maxSteps: 60_000_000,
                enableSpilling: false,
                validateContainer: true,
                allowPrivilegedBootCaps: false,
                replayInput: Config.ReplayInput);

            Chip = new ChipSimulator(NativeTcbCatalog.CoreBundle.Container, simConfig);
            Chip.ClockActor.SetUtcSource(
                Config.UtcClockSource ?? (static () => JulianDate.FromDateTimeOffset(DateTimeOffset.UtcNow)));

            // PeripheralBus host setup commands (ClaimDevice/Subscribe/AllocPacketBuffer) are always deterministic;
            // on-chip non-deterministic hardware I/O (Entropy/Disk/Crypto) is replayed directly by ChipSimulator's TileEngine.
            Bus = new PeripheralBus(
                Chip,
                replayInput: null,
                directoryEdgeTileId: 0,
                enableReplayRecording: false);

            // Attach ALL 9 hardware edge-tile peripherals.
            // [0x0000] DeviceDirectory & [0x0001] Clock are built into PeripheralBus / ChipSimulator.
            // [0x0002] Display (H3DC v1 CommandList + DynamicResize + DirtyRect + Mailbox + Hotplug)
            Display = new DisplayEdgeActor(
                Bus.Directory.AllocatePeripheralActorId(),
                Bus.Buffers,
                Chip.ClockActor,
                edgeTileId: 0,
                name: "PrimaryDisplay",
                features: DisplayFeatures.CommandList
                    | DisplayFeatures.DynamicResize
                    | DisplayFeatures.DirtyRect
                    | DisplayFeatures.Mailbox
                    | DisplayFeatures.HotplugConnector);
            var dispDesc = Bus.AttachPeripheral(Display);
            _ = Bus.Send(Bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, dispDesc.DeviceId);

            var clampedW = ClampViewportDimension(Config.InitialWidth, 320, 1920);
            var clampedH = ClampViewportDimension(Config.InitialHeight, 240, 1080);
            if (!Display.SetDynamicViewportSize(clampedW, clampedH))
            {
                throw new InvalidOperationException($"Failed to set initial display viewport {clampedW}x{clampedH}.");
            }

            // [0x0003] Keyboard + Pointer + 6-Axis IMU
            Keyboard = new KeyboardEdgeActor(Bus.Directory.AllocatePeripheralActorId(), Chip.ClockActor, edgeTileId: 0);
            PointerDevice = new PointerEdgeActor(Bus.Directory.AllocatePeripheralActorId(), Chip.ClockActor, edgeTileId: 0);
            Imu = new ImuEdgeActor(Bus.Directory.AllocatePeripheralActorId(), Chip.ClockActor, edgeTileId: 0);
            var kbdDesc = Bus.AttachPeripheral(Keyboard);
            var ptrDesc = Bus.AttachPeripheral(PointerDevice);
            var imuDesc = Bus.AttachPeripheral(Imu);
            _ = Bus.Send(Bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, kbdDesc.DeviceId);
            _ = Bus.Send(Bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, ptrDesc.DeviceId);
            _ = Bus.Send(Bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, imuDesc.DeviceId);

            // [0x0004] Network Interface (VirtualSwitchBackend or real UDP UdpEncapBackend)
            ArgumentOutOfRangeException.ThrowIfNegative(Config.UdpPort);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(Config.UdpPort, 65535);
            if (Config.NicHwAddr == 0
                || Config.NicHwAddr == NicConstants.BroadcastAddress
                || (Config.NicHwAddr & NicConstants.MulticastBitMask) != 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(config),
                    $"Config.NicHwAddr (0x{Config.NicHwAddr:X16}) must be a non-zero unicast hardware address.");
            }

            INicLinkBackend nicBackend;
            var effectiveNicHwAddr = Config.NicHwAddr;
            List<IReadOnlyList<IPEndPoint>>? resolvedRelayGroups = null;
            if (Config.NicBackend is not null)
            {
                nicBackend = Config.NicBackend;
            }
            else if (Config.UdpPort > 0
                || Config.EnableAutoUdpDiscovery
                || Config.BootstrapPeers is { Count: > 0 }
                || Config.RelayEndPoints is { Count: > 0 })
            {
                List<IReadOnlyList<IPEndPoint>>? resolvedPeerGroups = null;
                var requiresNonLoopbackOrIpv6 = Config.UdpPort > 0;
                if (Config.BootstrapPeers is { Count: > 0 })
                {
                    resolvedPeerGroups = new List<IReadOnlyList<IPEndPoint>>(Config.BootstrapPeers.Count);
                    foreach (var rawPeer in Config.BootstrapPeers)
                    {
                        var group = NativeDesktopOptions.ResolvePeerEndPoints(rawPeer, preferredFamily: null);
                        resolvedPeerGroups.Add(group);
                        foreach (var peerEp in group)
                        {
                            if (peerEp.AddressFamily == AddressFamily.InterNetworkV6 || !IsLoopbackAddress(peerEp.Address))
                            {
                                requiresNonLoopbackOrIpv6 = true;
                            }
                        }
                    }
                }

                if (Config.RelayEndPoints is { Count: > 0 })
                {
                    resolvedRelayGroups = new List<IReadOnlyList<IPEndPoint>>(Config.RelayEndPoints.Count);
                    foreach (var rawRelay in Config.RelayEndPoints)
                    {
                        var group = NativeDesktopOptions.ResolvePeerEndPoints(rawRelay, preferredFamily: null);
                        resolvedRelayGroups.Add(group);
                        foreach (var relayEp in group)
                        {
                            if (relayEp.AddressFamily == AddressFamily.InterNetworkV6 || !IsLoopbackAddress(relayEp.Address))
                            {
                                requiresNonLoopbackOrIpv6 = true;
                            }
                        }
                    }
                }

                var preferEphemeralPort = Config.UdpPort == 0 && !Config.EnableAutoUdpDiscovery && Config.RelayEndPoints is { Count: > 0 };
                _ownedUdpBackend = preferEphemeralPort
                    ? BindSingleUdpPort(0, requiresNonLoopbackOrIpv6)
                    : BindOwnedUdpBackend(Config.UdpPort, requiresNonLoopbackOrIpv6);
                if (Config.EnableAutoUdpDiscovery)
                {
                    for (var port = DefaultLocalDiscoveryPortStart; port <= DefaultLocalDiscoveryPortEnd; port++)
                    {
                        _ownedUdpBackend.AddBootstrapEndPoint(new IPEndPoint(IPAddress.Loopback, port));
                    }
                }

                if (resolvedPeerGroups is not null)
                {
                    foreach (var group in resolvedPeerGroups)
                    {
                        if (_ownedUdpBackend.IsDualMode)
                        {
                            foreach (var peerEp in group)
                            {
                                _ownedUdpBackend.AddBootstrapEndPoint(peerEp);
                            }
                        }
                        else
                        {
                            var added = false;
                            foreach (var peerEp in group)
                            {
                                if (peerEp.AddressFamily == _ownedUdpBackend.LocalEndPoint.AddressFamily)
                                {
                                    _ownedUdpBackend.AddBootstrapEndPoint(peerEp);
                                    added = true;
                                }
                            }

                            if (!added && group.Count > 0)
                            {
                                // Fail closed with ArgumentException when a peer only resolves to an incompatible family.
                                _ownedUdpBackend.AddBootstrapEndPoint(group[0]);
                            }
                        }
                    }
                }

                if (effectiveNicHwAddr == DefaultNicHwAddr)
                {
                    effectiveNicHwAddr = DeriveUniqueUdpNicHwAddr(_ownedUdpBackend.LocalEndPoint.Port, Config.DeterministicEntropySeed);
                }

                nicBackend = _ownedUdpBackend;
            }
            else
            {
                nicBackend = new VirtualSwitchBackend();
            }

            EffectiveNicHwAddr = effectiveNicHwAddr;

            Nic = new NicEdgeActor(
                Bus.Directory.AllocatePeripheralActorId(),
                effectiveNicHwAddr,
                Bus.Buffers,
                Chip.ClockActor,
                nicBackend,
                edgeTileId: 0);

            if (_ownedUdpBackend is not null && resolvedRelayGroups is not null)
            {
                foreach (var group in resolvedRelayGroups)
                {
                    if (_ownedUdpBackend.IsDualMode)
                    {
                        foreach (var relayEp in group)
                        {
                            _ownedUdpBackend.AddRelayEndPoint(relayEp);
                        }
                    }
                    else
                    {
                        var added = false;
                        foreach (var relayEp in group)
                        {
                            if (relayEp.AddressFamily == _ownedUdpBackend.LocalEndPoint.AddressFamily)
                            {
                                _ownedUdpBackend.AddRelayEndPoint(relayEp);
                                added = true;
                            }
                        }

                        if (!added && group.Count > 0)
                        {
                            // Fail closed with ArgumentException when a relay only resolves to an incompatible family.
                            _ownedUdpBackend.AddRelayEndPoint(group[0]);
                        }
                    }
                }
            }
            var nicDesc = Bus.AttachPeripheral(Nic);
            var nicClaimResp = Bus.Send(Bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, nicDesc.DeviceId);
            if (!nicClaimResp.Succeeded || !CapabilityToken.TryReadFrom(nicClaimResp.PayloadBytes.Span, out _nicCap))
            {
                throw new InvalidOperationException("Failed to claim NicEdgeActor from DeviceDirectory.");
            }

            // Subscribe raw hardware L2 RX ring sink and pre-post 8 hardware RX buffers.
            _nicSinkActorId = 70_000u + (uint)(effectiveNicHwAddr & 0xFFFFu);
            var sinkCap = Bus.RegisterSink(_nicSinkActorId, onEvent: OnNicHardwareEvent);
            _ = Bus.Send(_nicCap, PeripheralCommandIds.Subscribe, PeripheralBus.PackSubscribeArg(NicStreamMask.RxFrames, 256), sinkCap.ToBytes());
            for (var i = 0; i < 8; i++)
            {
                var allocRx = Bus.Send(_nicCap, NicCommandIds.AllocPacketBuffer, 4096);
                if (allocRx.Succeeded && BufferCap.TryReadFrom(allocRx.PayloadBytes.Span, out var rxCap))
                {
                    _ = Bus.Send(_nicCap, NicCommandIds.PostRxBuffer, payload: rxCap.ToBytes());
                }
            }

            // [0x0005] Entropy on dedicated perimeter edge tile 1 (supports IReplayableEdgeTileActor deterministic replay)
            Entropy = new EntropyEdgeActor(
                Bus.Directory.AllocatePeripheralActorId(),
                Bus.Buffers,
                edgeTileId: EntropyEdgeTileId,
                deterministicSeed: Config.DeterministicEntropySeed);
            var entDesc = Bus.AttachPeripheral(Entropy);
            _ = Bus.Send(Bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, entDesc.DeviceId);

            // [0x0006] Raw 4 KiB Block Disk (.hdsk file-backed or in-memory) on dedicated perimeter edge tile 2
            Disk = !string.IsNullOrWhiteSpace(Config.DiskImagePath)
                ? DiskEdgeActor.OpenFile(
                    Bus.Directory.AllocatePeripheralActorId(),
                    Bus.Buffers,
                    Config.DiskImagePath,
                    blockCount: Config.DiskBlockCount,
                    edgeTileId: DiskEdgeTileId)
                : new DiskEdgeActor(
                    Bus.Directory.AllocatePeripheralActorId(),
                    Bus.Buffers,
                    blockCount: Config.DiskBlockCount,
                    edgeTileId: DiskEdgeTileId);
            var diskDesc = Bus.AttachPeripheral(Disk);
            _ = Bus.Send(Bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, diskDesc.DeviceId);

            // [0x0007] Audio DSP (virtual headless audio clock backend)
            AudioBackend = new VirtualAudioClockBackend(createDefaultEndpoints: true);
            AudioDsp = new AudioDspEdgeActor(
                Bus.Directory.AllocatePeripheralActorId(),
                Bus.Buffers,
                Chip.ClockActor,
                AudioBackend,
                edgeTileId: 0);
            var audioDesc = Bus.AttachPeripheral(AudioDsp);
            _ = Bus.Send(Bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, audioDesc.DeviceId);

            // [0x0008] Stateless Hardware Crypto Engine
            SecureRandom? deterministicCryptoRng = null;
            if (Config.DeterministicEntropySeed is ulong seed)
            {
                var gen = new DigestRandomGenerator(new Sha256Digest());
                gen.AddSeedMaterial(unchecked((long)seed));
                deterministicCryptoRng = new SecureRandom(gen);
            }

            Crypto = new CryptoEdgeActor(
                Bus.Directory.AllocatePeripheralActorId(),
                Bus.Buffers,
                edgeTileId: CryptoEdgeTileId,
                secureRandom: deterministicCryptoRng);
            var cryptoDesc = Bus.AttachPeripheral(Crypto);
            _ = Bus.Send(Bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, cryptoDesc.DeviceId);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public NativeMachineConfig Config { get; }

    public ChipSimulator Chip { get; }

    public PeripheralBus Bus { get; }

    public DisplayEdgeActor Display { get; }

    public KeyboardEdgeActor Keyboard { get; }

    public PointerEdgeActor PointerDevice { get; }

    public ImuEdgeActor Imu { get; }

    public NicEdgeActor Nic { get; }

    public UdpEncapBackend? UdpBackend => _ownedUdpBackend ?? Config.NicBackend as UdpEncapBackend;

    public int BoundUdpPort => UdpBackend?.LocalEndPoint.Port ?? 0;

    public ulong EffectiveNicHwAddr { get; }

    public EntropyEdgeActor Entropy { get; }

    public DiskEdgeActor Disk { get; }

    public VirtualAudioClockBackend AudioBackend { get; }

    public AudioDspEdgeActor AudioDsp { get; }

    public CryptoEdgeActor Crypto { get; }

    public NativeBootResult? BootResult => _bootResult;

    public bool IsBooted => _bootResult?.Succeeded == true;

    public ulong TotalOsInteractions { get; private set; }

    public bool LastLbcExecutionSucceeded { get; private set; }

    public long LastLbcExecutionResult { get; private set; }

    /// <summary>
    /// Exports the recorded hardware <see cref="ReplayLog"/> (MERGE choices + replayable Entropy/Disk/Crypto edge-tile I/O replies).
    /// </summary>
    public ReplayLog ExportReplayLog()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (_hostLock)
        {
            if (_lastChipReplayLog is null)
            {
                return ReplayLog.Empty;
            }

            var ioReplies = ImmutableArray.CreateBuilder<IoReply>();
            if (!_lastChipReplayLog.IoReplies.IsDefaultOrEmpty)
            {
                foreach (var reply in _lastChipReplayLog.IoReplies)
                {
                    if (reply.EdgeTileId is EntropyEdgeTileId or DiskEdgeTileId or CryptoEdgeTileId)
                    {
                        ioReplies.Add(reply);
                    }
                }
            }

            var merges = _lastChipReplayLog.MergeChoices.IsDefault
                ? ImmutableArray<MergeChoice>.Empty
                : _lastChipReplayLog.MergeChoices;
            return new ReplayLog(merges, ioReplies.ToImmutable());
        }
    }

    /// <summary>
    /// Verifies and boots a PQ-signed <c>"HNBI"</c> v1 native OS boot image directly on simulated silicon
    /// via <see cref="NativeBootRom.BootOnChip"/> and executes its signed <c>OsColdBoot</c> entrypoint.
    /// Fails closed on any signature, hash, anti-rollback epoch, privilege validation, or missing entrypoint failure.
    /// </summary>
    public NativeBootResult BootFromSignedImage(ReadOnlySpan<byte> hnbiBytes, NativeBootTrustAnchor trustAnchor)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(trustAnchor);

        lock (_hostLock)
        {
            if (IsBooted)
            {
                return NativeBootResult.Fail("NativeMachineHost is already booted; reset requires a new silicon instance.");
            }

            var boot = NativeBootRom.BootOnChip(Chip, Bus, hnbiBytes, trustAnchor, useParallelBsp: true);
            if (!boot.Succeeded || boot.VerifiedImage is null)
            {
                _bootResult = boot;
                return boot;
            }

            HbmfServiceEntry? runtimeEntry = null;
            foreach (var svc in boot.VerifiedImage.Manifest.Services)
            {
                if (string.Equals(svc.ServiceName, RuntimeServiceName, StringComparison.Ordinal))
                {
                    runtimeEntry = svc;
                    break;
                }
            }

            if (runtimeEntry is null
                || !boot.RegisteredBundleIds.TryGetValue(runtimeEntry.CodeBundleHash, out var osBundleId))
            {
                var fail = NativeBootResult.Fail($"Verified HBMF manifest does not contain required '{RuntimeServiceName}' service bundle.");
                _bootResult = fail;
                return fail;
            }

            HnbiBundlePayload? runtimePayload = null;
            foreach (var b in boot.VerifiedImage.Bundles)
            {
                if (b.ContentHash == runtimeEntry.CodeBundleHash)
                {
                    runtimePayload = b;
                    break;
                }
            }

            if (runtimePayload is null)
            {
                var fail = NativeBootResult.Fail($"Runtime bundle {runtimeEntry.CodeBundleHash} missing from verified HNBI directory.");
                _bootResult = fail;
                return fail;
            }

            var decoded = LbcCodec.Decode(runtimePayload.LbcBytes.Span);
            if (!decoded.IsSuccess || decoded.Value is null)
            {
                var fail = NativeBootResult.Fail("Failed to decode verified runtime bundle.");
                _bootResult = fail;
                return fail;
            }

            var container = decoded.Value;
            if (!TryFindTemplateIndex(container, "OsColdBoot", out var coldIdx)
                || !TryFindTemplateIndex(container, "OsProcessEventAndRender", out var tickIdx)
                || !TryFindStructTagId(container, "BufferCap__Release", out var bufTagId))
            {
                var fail = NativeBootResult.Fail("Verified runtime bundle is missing required hardware ABI entrypoints.");
                _bootResult = fail;
                return fail;
            }

            _osRuntimeBundleId = osBundleId;
            _coldBootTemplateIndex = coldIdx;
            _tickTemplateIndex = tickIdx;
            _bufferCapTagId = bufTagId;

            try
            {
                FreeAllocatedDmaBuffers();
                _osRamCap = AllocateSharedDma(OsRamBytes);
                _fbCap = AllocateSharedDma((ulong)Display.ActiveMode.StrideBytes * Display.ActiveMode.Height);
                _h3dcCap = AllocateSharedDma(H3dcCmdBytes);
                _eventCap = AllocateSharedDma(EventBufBytes);
                _vaultDmaCap = AllocateSharedDma(VaultDmaBytes);
                _lbcOutCap = AllocateSharedDma(LbcOutBytes);
                _netTxCap = AllocateSharedDma(NetTxBytes);
                _netRxCap = AllocateSharedDma(NetRxBytes);
                _netCryptoCap = AllocateSharedDma(NetCryptoBytes);
                _dmaBuffersAllocated = true;

                _bootResult = boot;
                TotalOsInteractions = boot.BootInteractions;

                WriteHardwareDescriptorTable(eventCount: 0, nicRxCount: 0);
                _ = InvokeOsEntrypoint(_coldBootTemplateIndex, maxSteps: 120_000_000);
                return boot;
            }
            catch (InvalidOperationException ex)
            {
                FreeAllocatedDmaBuffers();
                var fail = NativeBootResult.Fail($"Native OS cold boot execution failed: {ex.Message}");
                _bootResult = fail;
                return fail;
            }
        }
    }

    /// <summary>
    /// Forwards a raw physical keyboard event to <see cref="KeyboardEdgeActor"/> and the hardware event register.
    /// </summary>
    public void InjectKeyEvent(uint keyCode, uint unicodeCodepoint, bool isPressed, uint modifiers = 0)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (_hostLock)
        {
            Keyboard.InjectKeyEvent(
                hidUsage: (ushort)(keyCode & 0xFFFFu),
                action: isPressed ? KeyAction.Down : KeyAction.Up,
                modifiers: (KeyModifiers)(modifiers & 0xFFu),
                utf8Codepoint: unicodeCodepoint);

            EnqueueHardwareEventLocked(new RawHwEvent(
                isPressed ? EventKeyDown : EventKeyUp,
                unchecked((int)keyCode),
                unchecked((int)unicodeCodepoint),
                unchecked((int)modifiers),
                0,
                0,
                0,
                null));
        }
    }

    /// <summary>
    /// Forwards a raw hardware pointer/mouse/wheel event to <see cref="PointerEdgeActor"/> and the hardware event register.
    /// </summary>
    public void InjectPointerEvent(
        byte kind,
        int x,
        int y,
        uint buttons = 0,
        int dx = 0,
        int dy = 0,
        int wheelDeltaY = 0)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (_hostLock)
        {
            if (kind == EventPointerMove)
            {
                PointerDevice.InjectMotionAbs((uint)Math.Max(0, x), (uint)Math.Max(0, y));
            }
            else if (kind == EventPointerWheel)
            {
                PointerDevice.InjectScroll(0, wheelDeltaY);
            }

            var arg2 = kind == EventPointerWheel ? wheelDeltaY : unchecked((int)buttons);
            EnqueueHardwareEventLocked(new RawHwEvent(kind, x, y, arg2, dx, dy, 0, null));
        }
    }

    /// <summary>
    /// Resizes <see cref="DisplayEdgeActor"/> (clamped to even-aligned [320..1920] x [240..1080]),
    /// reallocates the hardware framebuffer DMA buffer, and queues a raw hardware resize event.
    /// </summary>
    public bool ResizeDisplay(uint width, uint height)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (_hostLock)
        {
            var clampedW = ClampViewportDimension(width, 320, 1920);
            var clampedH = ClampViewportDimension(height, 240, 1080);
            if (!Display.SetDynamicViewportSize(clampedW, clampedH))
            {
                return false;
            }

            var requiredBytes = (ulong)Display.ActiveMode.StrideBytes * Display.ActiveMode.Height;
            if (_bootResult?.Succeeded == true && _fbCap.ByteLength < requiredBytes)
            {
                _ = Bus.Buffers.TryFree(_fbCap, SharedDmaOwnerActorId, out _);
                _fbCap = AllocateSharedDma(requiredBytes);
            }

            EnqueueHardwareEventLocked(new RawHwEvent(EventViewportResize, (int)clampedW, (int)clampedH, 0, 0, 0, 0, null));
            return true;
        }
    }

    /// <summary>
    /// Queues a generic raw hardware interrupt/signal record (and optional raw DMA payload bytes bound
    /// strictly to that event) into the hardware event register without interpreting any OS semantics.
    /// </summary>
    public void InjectHardwareSignal(
        int triggerCode,
        int arg0 = 0,
        int arg1 = 0,
        ulong u64Arg = 0,
        ReadOnlySpan<byte> auxPayload = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (_hostLock)
        {
            byte[]? payloadCopy = null;
            var effectiveArg0 = arg0;
            if (!auxPayload.IsEmpty)
            {
                var clampedLen = Math.Min(auxPayload.Length, MaxAuxPayloadBytes);
                payloadCopy = auxPayload[..clampedLen].ToArray();
                effectiveArg0 = clampedLen;
            }

            EnqueueHardwareEventLocked(new RawHwEvent(EventHardwareTrigger, triggerCode, effectiveArg0, arg1, 0, 0, u64Arg, payloadCopy));
        }
    }

    private void EnqueueHardwareEventLocked(RawHwEvent ev)
    {
        // Hardware HID motion coalescing: collapse consecutive pointer moves with identical button state
        // so high-rate mouse movement during drag never saturates the 64-event per-tick ring or drops PointerUp.
        if (ev.Kind == EventPointerMove)
        {
            if (_pendingEvents.Count > 0)
            {
                var last = _pendingEvents[^1];
                if (last.Kind == EventPointerMove && last.A2 == ev.A2)
                {
                    var sumDx = (int)Math.Clamp((long)last.A3 + ev.A3, -10_000L, 10_000L);
                    var sumDy = (int)Math.Clamp((long)last.A4 + ev.A4, -10_000L, 10_000L);
                    _pendingEvents[^1] = last with { A0 = ev.A0, A1 = ev.A1, A3 = sumDx, A4 = sumDy };
                    return;
                }
            }

            if (_pendingEvents.Count < MaxQueuedEventsPerTick)
            {
                _pendingEvents.Add(ev);
            }

            return;
        }

        if (_pendingEvents.Count >= MaxQueuedEventsPerTick)
        {
            for (var i = _pendingEvents.Count - 1; i >= 0; i--)
            {
                if (_pendingEvents[i].Kind == EventPointerMove)
                {
                    _pendingEvents.RemoveAt(i);
                    break;
                }
            }
        }

        if (_pendingEvents.Count < MaxQueuedEventsPerTick)
        {
            _pendingEvents.Add(ev);
        }
        else if ((ev.Kind == EventPointerUp || ev.Kind == EventPointerDown)
            && _pendingEvents.Count < MaxQueuedEventsPerTick * 4)
        {
            // Never drop EventPointerUp/Down even during a 64-event non-move burst (drained FIFO <= 64/tick).
            _pendingEvents.Add(ev);
        }
    }

    /// <summary>
    /// Runs one native OS hardware frame tick directly on <see cref="Chip"/> (<c>RunParallel</c>),
    /// draining queued raw HID/NIC/resize signals into <c>OsProcessEventAndRender</c>, and executes
    /// any validated unprivileged <c>.lbc</c> container placed in the hardware coprocessor buffer
    /// inside an isolated sandbox chip.
    /// </summary>
    public ulong StepFrameTick(long maxSteps = 120_000_000)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (_hostLock)
        {
            if (!IsBooted)
            {
                throw new InvalidOperationException("NativeMachineHost must be booted via BootFromSignedImage before stepping.");
            }

            _tickSeq++;

            var nicRxCount = StagePendingNicRxFrames();
            var evCount = StagePendingEvents();
            WriteHardwareDescriptorTable(evCount, nicRxCount);

            var interactions = InvokeOsEntrypoint(_tickTemplateIndex, maxSteps);
            ExecutePendingHardwareLbcSlot();
            return interactions;
        }
    }

    /// <summary>
    /// Reads raw bytes from the hardware <c>OsRam</c> DMA slab (for hardware-level diagnostics &amp; tests).
    /// </summary>
    public void ReadRamBytes(int offset, Span<byte> destination)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (_hostLock)
        {
            if (!Bus.Buffers.TryReadComputeBytes(_osRamCap, offset, destination, out var err))
            {
                throw new InvalidOperationException($"Failed to read OsRam[{offset}..+{destination.Length}] (err=0x{err:X4}).");
            }
        }
    }

    /// <summary>
    /// Reads raw bytes from the hardware <c>VaultDma</c> DMA slab (for hardware zeroization verification).
    /// </summary>
    public void ReadVaultDmaBytes(int offset, Span<byte> destination)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (_hostLock)
        {
            if (!Bus.Buffers.TryReadComputeBytes(_vaultDmaCap, offset, destination, out var err))
            {
                throw new InvalidOperationException($"Failed to read VaultDma[{offset}..+{destination.Length}] (err=0x{err:X4}).");
            }
        }
    }

    /// <summary>
    /// Reads raw bytes from the hardware <c>LbcOut</c> coprocessor DMA slab.
    /// </summary>
    public void ReadLbcCoprocessorBytes(int offset, Span<byte> destination)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (_hostLock)
        {
            if (!Bus.Buffers.TryReadComputeBytes(_lbcOutCap, offset, destination, out var err))
            {
                throw new InvalidOperationException($"Failed to read LbcOut[{offset}..+{destination.Length}] (err=0x{err:X4}).");
            }
        }
    }

    /// <summary>
    /// Writes raw bytes into the hardware <c>LbcOut</c> coprocessor DMA slab (for hardware coprocessor negative-control testing).
    /// </summary>
    public void WriteLbcCoprocessorBytes(int offset, ReadOnlySpan<byte> source)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (_hostLock)
        {
            if (!Bus.Buffers.TryWriteComputeBytes(_lbcOutCap, offset, source, out var err))
            {
                throw new InvalidOperationException($"Failed to write LbcOut[{offset}..+{source.Length}] (err=0x{err:X4}).");
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        // Dispose network backend first (outside _hostLock) so any background UDP RX thread exits cleanly!
        _ownedUdpBackend?.Dispose();

        lock (_hostLock)
        {
            lock (_nicCallbackLock)
            {
                Disk?.Dispose();
            }
        }
    }

    private BufferCap AllocateSharedDma(ulong bytes)
    {
        if (!Bus.Buffers.TryAllocate(
                SharedDmaOwnerActorId,
                bytes,
                CapPermissions.Read | CapPermissions.Write,
                SharedDmaQuotaBytes,
                out var cap,
                out var err))
        {
            throw new InvalidOperationException($"Failed to allocate {bytes}-byte hardware DMA buffer (err=0x{err:X4}).");
        }

        return cap;
    }

    private void FreeAllocatedDmaBuffers()
    {
        if (!_dmaBuffersAllocated)
        {
            return;
        }

        _ = Bus.Buffers.TryFree(_osRamCap, SharedDmaOwnerActorId, out _);
        _ = Bus.Buffers.TryFree(_fbCap, SharedDmaOwnerActorId, out _);
        _ = Bus.Buffers.TryFree(_h3dcCap, SharedDmaOwnerActorId, out _);
        _ = Bus.Buffers.TryFree(_eventCap, SharedDmaOwnerActorId, out _);
        _ = Bus.Buffers.TryFree(_vaultDmaCap, SharedDmaOwnerActorId, out _);
        _ = Bus.Buffers.TryFree(_lbcOutCap, SharedDmaOwnerActorId, out _);
        _ = Bus.Buffers.TryFree(_netTxCap, SharedDmaOwnerActorId, out _);
        _ = Bus.Buffers.TryFree(_netRxCap, SharedDmaOwnerActorId, out _);
        _ = Bus.Buffers.TryFree(_netCryptoCap, SharedDmaOwnerActorId, out _);
        _dmaBuffersAllocated = false;
    }

    private void OnNicHardwareEvent(PushedHardwareEvent evt)
    {
        if (_disposed || evt.EventTag != NicEventTag.RxBufferFrame)
        {
            return;
        }

        lock (_nicCallbackLock)
        {
            if (_disposed)
            {
                return;
            }

            var rxEvt = RxBufferFrameEvent.Decode(evt.Payload.Span);
            var maxSafeLen = Math.Min((int)Math.Min(rxEvt.Buffer.ByteLength, int.MaxValue), NicRxSlotBytes - 16);
            var payloadLen = Math.Min((int)rxEvt.Header.PayloadLength, maxSafeLen);
            var copy = payloadLen > 0 ? new byte[payloadLen] : [];
            var readOk = payloadLen == 0 || Bus.Buffers.TryReadComputeBytes(rxEvt.Buffer, 0, copy, out _);

            if (readOk && Interlocked.Increment(ref _pendingNicRxCount) <= MaxPendingNicRxFrames)
            {
                _pendingNicRx.Enqueue(new RawNicRxFrame(rxEvt.Header.SrcAddr, rxEvt.Header.ProtocolTag, copy));
            }
            else if (readOk)
            {
                Interlocked.Decrement(ref _pendingNicRxCount);
            }

            // Immediately recycle hardware RX buffer & replenish 1 RX credit.
            _ = Bus.Send(_nicCap, NicCommandIds.PostRxBuffer, payload: rxEvt.Buffer.ToBytes());
            _ = Bus.Send(_nicCap, PeripheralCommandIds.GrantCredits, 1);
        }
    }

    private uint StagePendingNicRxFrames()
    {
        uint staged = 0;
        var udp = UdpBackend;
        Span<byte> slotHeader = stackalloc byte[16];
        while (staged < MaxNicRxFramesPerTick && _pendingNicRx.TryDequeue(out var frame))
        {
            Interlocked.Decrement(ref _pendingNicRxCount);
            var slotOffset = (int)(staged * NicRxSlotBytes);
            var copyLen = Math.Min(frame.Payload.Length, NicRxSlotBytes - 16);
            var pathKind = udp is not null ? (ushort)udp.GetPeerPathKind(frame.SrcHwAddr) : (ushort)0;
            slotHeader.Clear();
            BinaryPrimitives.WriteUInt64LittleEndian(slotHeader[0..8], frame.SrcHwAddr);
            BinaryPrimitives.WriteUInt16LittleEndian(slotHeader[8..10], frame.ProtocolTag);
            BinaryPrimitives.WriteUInt16LittleEndian(slotHeader[10..12], (ushort)copyLen);
            BinaryPrimitives.WriteUInt16LittleEndian(slotHeader[12..14], pathKind);

            _ = Bus.Buffers.TryWriteComputeBytes(_netRxCap, slotOffset, slotHeader, out _);
            if (copyLen > 0)
            {
                _ = Bus.Buffers.TryWriteComputeBytes(_netRxCap, slotOffset + 16, frame.Payload.AsSpan(0, copyLen), out _);
            }

            staged++;
        }

        return staged;
    }

    private uint StagePendingEvents()
    {
        var auxCursor = EventAuxBaseOffset;
        var batchCount = Math.Min(_pendingEvents.Count, MaxQueuedEventsPerTick);
        Span<byte> rec = stackalloc byte[32];
        for (var i = 0; i < batchCount; i++)
        {
            var ev = _pendingEvents[i];
            var arg1 = ev.A1;
            var arg2 = ev.A2;
            if (ev.AuxPayload is { Length: > 0 } aux)
            {
                var remaining = (int)EventBufBytes - auxCursor;
                var copyLen = Math.Min(aux.Length, Math.Max(0, remaining));
                if (copyLen > 0)
                {
                    _ = Bus.Buffers.TryWriteComputeBytes(_eventCap, auxCursor, aux.AsSpan(0, copyLen), out _);
                    arg1 = copyLen;
                    arg2 = auxCursor;
                    auxCursor += (copyLen + 7) & ~7;
                }
                else
                {
                    arg1 = 0;
                    arg2 = 0;
                }
            }

            rec.Clear();
            rec[0] = ev.Kind;
            BinaryPrimitives.WriteInt32LittleEndian(rec[4..8], ev.A0);
            BinaryPrimitives.WriteInt32LittleEndian(rec[8..12], arg1);
            BinaryPrimitives.WriteInt32LittleEndian(rec[12..16], arg2);
            BinaryPrimitives.WriteInt32LittleEndian(rec[16..20], ev.A3);
            BinaryPrimitives.WriteInt32LittleEndian(rec[20..24], ev.A4);
            BinaryPrimitives.WriteUInt64LittleEndian(rec[24..32], ev.U64Arg);
            _ = Bus.Buffers.TryWriteComputeBytes(_eventCap, 256 + (i * 32), rec, out _);
        }

        if (batchCount > 0)
        {
            _pendingEvents.RemoveRange(0, batchCount);
        }

        return (uint)batchCount;
    }

    private void WriteHardwareDescriptorTable(uint eventCount, uint nicRxCount)
    {
        Span<byte> desc = stackalloc byte[256];
        desc.Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(desc[0..4], Display.ActiveMode.Width);
        BinaryPrimitives.WriteUInt32LittleEndian(desc[4..8], Display.ActiveMode.Height);

        WriteBufDesc(desc, 8, _osRamCap);
        WriteBufDesc(desc, 20, _bootResult!.BootRomBufferCap);
        WriteBufDesc(desc, 32, _fbCap);
        WriteBufDesc(desc, 44, _h3dcCap);
        WriteBufDesc(desc, 56, _eventCap);
        WriteBufDesc(desc, 68, _vaultDmaCap);
        WriteBufDesc(desc, 80, _lbcOutCap);
        WriteBufDesc(desc, 92, _netTxCap);
        WriteBufDesc(desc, 104, _netRxCap);
        WriteBufDesc(desc, 116, _netCryptoCap);

        BinaryPrimitives.WriteUInt32LittleEndian(desc[128..132], eventCount);
        BinaryPrimitives.WriteUInt32LittleEndian(desc[132..136], _tickSeq);
        BinaryPrimitives.WriteUInt64LittleEndian(desc[136..144], Nic.HwAddr);
        BinaryPrimitives.WriteUInt32LittleEndian(desc[144..148], nicRxCount);
        BinaryPrimitives.WriteUInt32LittleEndian(desc[148..152], (uint)Chip.TileCount);

        if (UdpBackend is { } udp)
        {
            var snap = udp.GetUnderlayStatusSnapshot();
            uint underlayFlags = 0;
            if (snap.ActiveRelayCount > 0)
            {
                underlayFlags |= 1u;
            }

            if (snap.ObservedReflexiveEndPoint is not null)
            {
                underlayFlags |= 2u;
            }

            if (snap.DirectPromotions > 0)
            {
                underlayFlags |= 4u;
            }

            if (snap.RelayedPeerCount > 0)
            {
                underlayFlags |= 8u;
            }

            var observedIpv4 = UdpRelayProtocol.TryExtractIPv4UInt32(snap.ObservedReflexiveEndPoint);
            var observedPort = (uint)(snap.ObservedReflexiveEndPoint?.Port ?? 0);
            var relayCountClamped = (uint)Math.Min(snap.ActiveRelayCount, ushort.MaxValue);
            BinaryPrimitives.WriteUInt32LittleEndian(desc[152..156], underlayFlags);
            BinaryPrimitives.WriteUInt32LittleEndian(desc[156..160], observedIpv4);
            BinaryPrimitives.WriteUInt32LittleEndian(desc[160..164], (relayCountClamped << 16) | (observedPort & 0xFFFFu));
            BinaryPrimitives.WriteUInt32LittleEndian(desc[164..168], (uint)Math.Min(snap.DirectPromotions, uint.MaxValue));
            BinaryPrimitives.WriteUInt32LittleEndian(desc[168..172], (uint)Math.Min(snap.RelayedFramesSent + snap.RelayedFramesReceived, uint.MaxValue));
            BinaryPrimitives.WriteUInt32LittleEndian(desc[172..176], (uint)Math.Min(snap.DirectFramesSent + snap.DirectFramesReceived, uint.MaxValue));
        }

        if (!Bus.Buffers.TryWriteComputeBytes(_eventCap, 0, desc, out var err))
        {
            throw new InvalidOperationException($"Failed to write hardware descriptor table (err=0x{err:X4}).");
        }
    }

    private ulong InvokeOsEntrypoint(uint templateIndex, long maxSteps)
    {
        var tile0 = Chip.GetTile(0);
        tile0.ResetTileGraph();

        var romCap = _bootResult!.BootRomBufferCap;
        var args = PackTuple(tile0, [
            Chip.CreateBufferCapability(0, _osRamCap.BufferId, _osRamCap.Generation, CapPermissions.Read | CapPermissions.Write),
            Chip.CreateBufferCapability(0, romCap.BufferId, romCap.Generation, CapPermissions.Read),
            Chip.CreateBufferCapability(0, _fbCap.BufferId, _fbCap.Generation, CapPermissions.Read | CapPermissions.Write),
            Chip.CreateBufferCapability(0, _h3dcCap.BufferId, _h3dcCap.Generation, CapPermissions.Read | CapPermissions.Write),
            Chip.CreateBufferCapability(0, _eventCap.BufferId, _eventCap.Generation, CapPermissions.Read | CapPermissions.Write),
            Chip.CreateBufferCapability(0, _vaultDmaCap.BufferId, _vaultDmaCap.Generation, CapPermissions.Read | CapPermissions.Write),
            Chip.CreateBufferCapability(0, _lbcOutCap.BufferId, _lbcOutCap.Generation, CapPermissions.Read | CapPermissions.Write),
            BuildBufferCapStructArg(tile0, _netTxCap),
            BuildBufferCapStructArg(tile0, _netRxCap),
            BuildBufferCapStructArg(tile0, _netCryptoCap),
            Chip.CreateBootCapability(0, Display.ActorId, CapPermissions.All),
            Chip.CreateBootCapability(0, Chip.ClockActor.ActorId, CapPermissions.All),
            Chip.CreateBootCapability(0, Disk.ActorId, CapPermissions.All),
            Chip.CreateBootCapability(0, Nic.ActorId, CapPermissions.All),
            Chip.CreateBootCapability(0, Crypto.ActorId, CapPermissions.All),
            Chip.CreateBootCapability(0, Entropy.ActorId, CapPermissions.All),
        ]);

        tile0.LoadBundleTemplate(
            _osRuntimeBundleId,
            templateIndex,
            [PortValue.FromSlot(args, PortSlot.Principal), PortValue.FromRoot(0)],
            regionId: 0);

        var prevTotal = TotalOsInteractions;
        var simRes = Chip.RunParallel(maxSteps: maxSteps, epochBatchSize: 128);
        if (Config.EnableReplayRecording)
        {
            _lastChipReplayLog = simRes.ReplayLog;
        }

        if (!simRes.ReachedNormalForm)
        {
            throw new InvalidOperationException(
                $"Native OS template #{templateIndex} did not reach normal form within {maxSteps:N0} steps (interactions={simRes.TotalInteractions:N0}).");
        }

        var rootVal = Chip.ReadRootValue(0, tileId: 0);
        if (rootVal.Kind == SimValueKind.Err)
        {
            throw new InvalidOperationException($"Native OS template #{templateIndex} trapped with hardware error: {rootVal}.");
        }

        TotalOsInteractions = simRes.TotalInteractions;
        return simRes.TotalInteractions >= prevTotal ? simRes.TotalInteractions - prevTotal : simRes.TotalInteractions;
    }

    /// <summary>
    /// Executes an unprivileged user-compiled <c>.lbc</c> container inside an EPHEMERAL, COMPLETELY ISOLATED
    /// sandbox <see cref="ChipSimulator"/> (zero attached peripherals, zero OS/TCB bundles, zero imports allowed,
    /// <c>AllowPrivilegedCapConstruction = false</c>) [C-3].
    /// </summary>
    private void ExecutePendingHardwareLbcSlot()
    {
        Span<byte> hdr = stackalloc byte[24];
        if (!Bus.Buffers.TryReadComputeBytes(_lbcOutCap, 0, hdr, out _))
        {
            return;
        }

        var execReqFlag = BinaryPrimitives.ReadUInt32LittleEndian(hdr[8..12]);
        if (execReqFlag != 1u)
        {
            return;
        }

        // Clear hardware execute-request flag immediately.
        Span<byte> zero4 = stackalloc byte[4];
        _ = Bus.Buffers.TryWriteComputeBytes(_lbcOutCap, 8, zero4, out _);

        var lbcLen = BinaryPrimitives.ReadUInt32LittleEndian(hdr[0..4]);
        if (lbcLen < 64u || lbcLen > LbcOutBytes - 64u)
        {
            WriteLbcCoprocessorOutcome(succeeded: false, scalarResult: 0);
            return;
        }

        var lbcBytes = new byte[lbcLen];
        if (!Bus.Buffers.TryReadComputeBytes(_lbcOutCap, 64, lbcBytes, out _))
        {
            WriteLbcCoprocessorOutcome(succeeded: false, scalarResult: 0);
            return;
        }

        // Fail-closed silicon decode + strictly unprivileged, self-contained validation (ZERO imports, ZERO NodeKind.Cap!).
        var decoded = LbcCodec.Decode(lbcBytes);
        if (!decoded.IsSuccess || decoded.Value is null)
        {
            WriteLbcCoprocessorOutcome(succeeded: false, scalarResult: 0);
            return;
        }

        var container = decoded.Value;
        var entryIdx = container.EntryTemplateIndex ?? 0u;
        if (!container.Imports.IsEmpty
            || container.Templates.IsEmpty
            || entryIdx >= (uint)container.Templates.Length)
        {
            WriteLbcCoprocessorOutcome(succeeded: false, scalarResult: 0);
            return;
        }

        var val = IsaValidator.Validate(
            container,
            new ValidationOptions(VerifyContentHashes: true, AllowPrivilegedCapConstruction: false));
        if (!val.IsSuccess)
        {
            WriteLbcCoprocessorOutcome(succeeded: false, scalarResult: 0);
            return;
        }

        var entryTpl = container.Templates[(int)entryIdx];
        if (entryTpl.RootPortCount is not (1 or 2))
        {
            WriteLbcCoprocessorOutcome(succeeded: false, scalarResult: 0);
            return;
        }

        // Execute strictly inside an ephemeral, isolated sandbox ChipSimulator with ZERO peripherals & ZERO OS/TCB bundles!
        var sandboxConfig = SimulatorConfig.FromProfile(
            ChipProfileKind.CompactTest,
            maxSteps: 2_000_000,
            enableSpilling: false,
            validateContainer: true,
            allowPrivilegedBootCaps: false);
        var sandboxChip = new ChipSimulator(container, sandboxConfig);
        var tile0 = sandboxChip.GetTile(0);
        tile0.ResetTileGraph();
        if (entryTpl.RootPortCount == 1)
        {
            tile0.LoadBundleTemplate(0, entryIdx, [PortValue.FromRoot(0)], regionId: 1);
        }
        else
        {
            var dummy = tile0.AllocateImmU32Node(0u);
            tile0.LoadBundleTemplate(0, entryIdx, [PortValue.FromSlot(dummy, PortSlot.Principal), PortValue.FromRoot(0)], regionId: 1);
        }

        var execRes = sandboxChip.RunParallel(maxSteps: 2_000_000, epochBatchSize: 64);
        if (!execRes.ReachedNormalForm)
        {
            WriteLbcCoprocessorOutcome(succeeded: false, scalarResult: 0);
            return;
        }

        var resultVal = sandboxChip.ReadRootValue(0, tileId: 0);
        switch (resultVal.Kind)
        {
            case SimValueKind.I32:
                WriteLbcCoprocessorOutcome(succeeded: true, scalarResult: resultVal.AsI32());
                break;
            case SimValueKind.I64:
                WriteLbcCoprocessorOutcome(succeeded: true, scalarResult: resultVal.AsI64());
                break;
            case SimValueKind.U32:
                WriteLbcCoprocessorOutcome(succeeded: true, scalarResult: resultVal.AsU32());
                break;
            case SimValueKind.U64:
                WriteLbcCoprocessorOutcome(succeeded: true, scalarResult: unchecked((long)resultVal.AsU64()));
                break;
            default:
                WriteLbcCoprocessorOutcome(succeeded: false, scalarResult: 0);
                break;
        }
    }

    private void WriteLbcCoprocessorOutcome(bool succeeded, long scalarResult)
    {
        LastLbcExecutionSucceeded = succeeded;
        LastLbcExecutionResult = scalarResult;
        Span<byte> status = stackalloc byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(status[0..4], succeeded ? 1u : 2u);
        BinaryPrimitives.WriteInt64LittleEndian(status[4..12], scalarResult);
        _ = Bus.Buffers.TryWriteComputeBytes(_lbcOutCap, 12, status, out _);
    }

    private int BuildBufferCapStructArg(TileEngine tile, BufferCap cap)
    {
        var rawCap = Chip.CreateBufferCapability(0, cap.BufferId, cap.Generation, cap.Permissions);
        var payload = PackTuple(tile, [rawCap, tile.AllocateImmU32Node((uint)cap.ByteLength)]);
        var tag = tile.AllocateTagNode(_bufferCapTagId);
        tile.LinkPorts(PortValue.FromSlot(tag, PortSlot.Aux0), PortValue.FromSlot(payload, PortSlot.Principal));
        return tag;
    }

    private static void WriteBufDesc(Span<byte> desc, int offset, BufferCap cap)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(desc.Slice(offset, 4), cap.BufferId);
        BinaryPrimitives.WriteUInt32LittleEndian(desc.Slice(offset + 4, 4), cap.Generation);
        BinaryPrimitives.WriteUInt32LittleEndian(desc.Slice(offset + 8, 4), (uint)cap.ByteLength);
    }

    private static UdpEncapBackend BindOwnedUdpBackend(int requestedPort, bool allowNonLoopbackOrIpv6)
    {
        if (requestedPort > 0)
        {
            return BindSingleUdpPort(requestedPort, allowNonLoopbackOrIpv6);
        }

        for (var port = DefaultLocalDiscoveryPortStart; port <= DefaultLocalDiscoveryPortEnd; port++)
        {
            try
            {
                return BindSingleUdpPort(port, allowNonLoopbackOrIpv6);
            }
            catch (SocketException ex) when (ex.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied)
            {
                // Port already bound by another local Hermjoll.NativeDesktop instance; try next discovery port.
            }
        }

        return BindSingleUdpPort(0, allowNonLoopbackOrIpv6);
    }

    private static UdpEncapBackend BindSingleUdpPort(int port, bool allowNonLoopbackOrIpv6)
    {
        if (!allowNonLoopbackOrIpv6)
        {
            return new UdpEncapBackend(new IPEndPoint(IPAddress.Loopback, port));
        }

        if (Socket.OSSupportsIPv6)
        {
            try
            {
                return new UdpEncapBackend(new IPEndPoint(IPAddress.IPv6Any, port), dualMode: true);
            }
            catch (SocketException ex) when (ex.SocketErrorCode is SocketError.AddressFamilyNotSupported or SocketError.ProtocolNotSupported or SocketError.OperationNotSupported)
            {
                // Fall back to IPv4 Any when IPv6 dual-mode is unavailable on this host.
            }
        }

        return new UdpEncapBackend(new IPEndPoint(IPAddress.Any, port));
    }

    private static bool IsLoopbackAddress(IPAddress address)
    {
        var normalized = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        return IPAddress.IsLoopback(normalized);
    }

    private static ulong DeriveUniqueUdpNicHwAddr(int boundPort, ulong? deterministicSeed)
    {
        ulong entropy;
        if (deterministicSeed is ulong seed)
        {
            // SplitMix64 mixing of seed and boundPort for deterministic replay/tests.
            var z = seed ^ ((ulong)(uint)boundPort * 0x9E37_79B9_7F4A_7C15UL) ^ 0xBF58_476D_1CE4_E5B9UL;
            z = (z ^ (z >> 30)) * 0xBF58_476D_1CE4_E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D0_49BB_1331_11EBUL;
            entropy = z ^ (z >> 31);
        }
        else
        {
            Span<byte> randomBytes = stackalloc byte[8];
            RandomNumberGenerator.Fill(randomBytes);
            entropy = BinaryPrimitives.ReadUInt64LittleEndian(randomBytes);
        }

        // Preserve locally-administered prefix (0x02) + EUI-48 locally-administered bit 41, keep
        // multicast bit 40 clear, mix 38 bits of per-instance entropy for cross-LAN uniqueness,
        // and place boundPort in bits 0..15 so local _nicSinkActorId stays collision-free.
        var lowEntropy24 = (entropy & 0x00FF_FFFFUL) << 16;
        var highEntropy8 = ((entropy >> 24) & 0xFFUL) << 48;
        var midByte = (((entropy >> 32) & 0x3FUL) << 2) | 0x02UL;
        return 0x0200_0000_0000_0000UL
            | highEntropy8
            | (midByte << 40)
            | lowEntropy24
            | ((ulong)(uint)boundPort & 0xFFFFUL);
    }

    private static uint ClampViewportDimension(uint value, uint min, uint max)
    {
        var clamped = Math.Clamp(value, min, max);
        return clamped & ~1u;
    }

    private static int PackTuple(TileEngine tile, ReadOnlySpan<int> slots)
    {
        var current = slots[^1];
        for (var i = slots.Length - 2; i >= 0; i--)
        {
            var con = tile.AllocateCombNode(0);
            tile.LinkPorts(PortValue.FromSlot(con, PortSlot.Aux0), PortValue.FromSlot(slots[i], PortSlot.Principal));
            tile.LinkPorts(PortValue.FromSlot(con, PortSlot.Aux1), PortValue.FromSlot(current, PortSlot.Principal));
            current = con;
        }

        return current;
    }

    private static bool TryFindTemplateIndex(LaeradrContainer container, string name, out uint index)
    {
        for (var i = 0; i < container.Templates.Length; i++)
        {
            if (string.Equals(container.Templates[i].Name, name, StringComparison.Ordinal))
            {
                index = (uint)i;
                return true;
            }
        }

        index = 0;
        return false;
    }

    private static bool TryFindStructTagId(LaeradrContainer container, string methodTemplateName, out uint tagId)
    {
        if (!TryFindTemplateIndex(container, methodTemplateName, out var idx))
        {
            tagId = 0;
            return false;
        }

        var tpl = container.Templates[(int)idx];
        foreach (var node in tpl.Nodes)
        {
            if (node.Kind == NodeKind.Tag)
            {
                tagId = (uint)node.Payload;
                return true;
            }
        }

        tagId = 0;
        return false;
    }
}
