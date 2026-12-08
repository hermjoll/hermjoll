using System.Collections.Immutable;
using Hermjoll.Network.CacheEngine.Cache;
using Hermjoll.Network.CacheEngine.Store;
using Hermjoll.Network.CacheEngine.Transport;
using Laeradr.Isa.Codec;
using Laeradr.Isa.Model;
using Laeradr.Peripherals.Bus;
using Laeradr.Peripherals.Display;
using Laeradr.Peripherals.Input;
using Laeradr.Peripherals.Nic;
using Laeradr.Simulator;
using Laeradr.Simulator.Observability;
using Laeradr.Simulator.Tile;

namespace Hermjoll.HardwareNetwork.Tests.VirtualNet;

internal sealed record VirtualHardwareNodeOptions(
    ulong HwAddr,
    INicLinkBackend LinkBackend,
    INetworkClock? NetworkClock = null,
    INetworkRng? NetworkRng = null,
    IFaultInjector? FaultInjector = null,
    SigAlg IdentityAlgorithm = SigAlg.Ed25519,
    FlipPeerConfig? FlipConfig = null,
    TieredCacheConfig? CacheConfig = null,
    IContentStore? CustomStore = null,
    IStorageQuotaPolicy? QuotaPolicy = null,
    int MeshWidth = 4,
    int MeshHeight = 4,
    ushort EdgeTileId = 0,
    ushort NicMtu = NicConstants.DefaultMtu,
    ReplayLog? ReplayInput = null,
    string Name = "Node");

/// <summary>
/// Full simulated Laeradr machine combining <see cref="ChipSimulator"/>, <see cref="PeripheralBus"/>,
/// Display, Keyboard, Pointer, 6-Axis IMU, <see cref="NicEdgeActor"/>, <see cref="NicFlipUnderlay"/>,
/// <see cref="FlipPeerNode"/>, <see cref="TieredCacheEngine"/>, and <see cref="ReplicationManager"/>.
/// </summary>
internal sealed class VirtualHardwareNode : IDisposable
{
    private static readonly LaeradrContainer IdleContainer = CreateIdleContainer();

    private bool _disposed;

    public VirtualHardwareNode(VirtualHardwareNodeOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.LinkBackend);

        Name = options.Name;
        HwAddr = options.HwAddr;
        NetworkClock = options.NetworkClock ?? new VirtualNetworkClock();
        NetworkRng = options.NetworkRng ?? new DeterministicNetworkRng(options.HwAddr ^ 0x9E37_79B9_7F4A_7C15UL);

        var simConfig = new SimulatorConfig(
            MeshWidth: options.MeshWidth,
            MeshHeight: options.MeshHeight,
            ReplayInput: options.ReplayInput,
            FaultInjector: options.FaultInjector);
        Chip = new ChipSimulator(IdleContainer, simConfig);
        Bus = new PeripheralBus(Chip, replayInput: options.ReplayInput, directoryEdgeTileId: 0);

        Display = new DisplayEdgeActor(
            Bus.Directory.AllocatePeripheralActorId(),
            Bus.Buffers,
            Bus.Clock,
            edgeTileId: options.EdgeTileId,
            name: $"{options.Name}.Display");
        (DisplayDeviceId, DisplayCap) = AttachAndClaim(Display);

        Keyboard = new KeyboardEdgeActor(
            Bus.Directory.AllocatePeripheralActorId(),
            Bus.Clock,
            edgeTileId: options.EdgeTileId,
            name: $"{options.Name}.Keyboard");
        (KeyboardDeviceId, KeyboardCap) = AttachAndClaim(Keyboard);

        Pointer = new PointerEdgeActor(
            Bus.Directory.AllocatePeripheralActorId(),
            Bus.Clock,
            edgeTileId: options.EdgeTileId,
            name: $"{options.Name}.Pointer");
        (PointerDeviceId, PointerCap) = AttachAndClaim(Pointer);

        Imu = new ImuEdgeActor(
            Bus.Directory.AllocatePeripheralActorId(),
            Bus.Clock,
            edgeTileId: options.EdgeTileId,
            name: $"{options.Name}.Imu6Axis");
        (ImuDeviceId, ImuCap) = AttachAndClaim(Imu);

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
        (NicDeviceId, NicCap) = AttachAndClaim(Nic);

        if (options.NicMtu != NicConstants.DefaultMtu)
        {
            var cfgResp = Bus.Send(
                NicCap,
                NicCommandIds.ConfigureNic,
                payload: new NicConfig(options.NicMtu, NicConfig.KeepPromiscuous, InlineRxThreshold: 0).Encode());
            if (!cfgResp.Succeeded)
            {
                throw new InvalidOperationException($"Failed to configure NIC MTU {options.NicMtu}: error 0x{cfgResp.ErrorCode:X4}.");
            }
        }

        Underlay = new NicFlipUnderlay(Bus, NicCap, sinkActorId: 70_000, rxPoolSize: 32, initialTxPoolSize: 4, initialCredits: 256, creditRefillBatch: 32);

        Identity = SigningKeyPair.Generate(options.IdentityAlgorithm);
        Store = options.CustomStore ?? new InMemoryContentStore();
        PinSet = new PinSet();
        SignedRoots = new SignedRootTable();
        FlipNode = new FlipPeerNode(
            Underlay,
            Identity,
            Store,
            NetworkClock,
            NetworkRng,
            options.FlipConfig,
            options.QuotaPolicy,
            SignedRoots);
        Cache = new TieredCacheEngine(
            Store,
            PinSet,
            SignedRoots,
            FlipNode,
            options.CacheConfig,
            NetworkClock);
        Replication = new ReplicationManager(FlipNode, PinSet, NetworkClock);
    }

    public string Name { get; }

    public ulong HwAddr { get; }

    public INetworkClock NetworkClock { get; }

    public INetworkRng NetworkRng { get; }

    public ChipSimulator Chip { get; }

    public PeripheralBus Bus { get; }

    public DisplayEdgeActor Display { get; }

    public uint DisplayDeviceId { get; }

    public CapabilityToken DisplayCap { get; }

    public KeyboardEdgeActor Keyboard { get; }

    public uint KeyboardDeviceId { get; }

    public CapabilityToken KeyboardCap { get; }

    public PointerEdgeActor Pointer { get; }

    public uint PointerDeviceId { get; }

    public CapabilityToken PointerCap { get; }

    public ImuEdgeActor Imu { get; }

    public uint ImuDeviceId { get; }

    public CapabilityToken ImuCap { get; }

    public NicEdgeActor Nic { get; }

    public uint NicDeviceId { get; }

    public CapabilityToken NicCap { get; }

    public NicFlipUnderlay Underlay { get; }

    public SigningKeyPair Identity { get; }

    public IContentStore Store { get; }

    public PinSet PinSet { get; }

    public SignedRootTable SignedRoots { get; }

    public FlipPeerNode FlipNode { get; }

    public TieredCacheEngine Cache { get; }

    public ReplicationManager Replication { get; }

    public UnderlayEndpoint L2Endpoint => Underlay.LocalEndpoint;

    public bool DetachNic(ushort reason = HardwareErrorCodes.DeviceDisconnected) =>
        Bus.DetachPeripheral(NicDeviceId, reason);

    public static (SimulationResult Result, SimValue ReturnValue) ExecuteContainer(
        LaeradrContainer container,
        int meshWidth = 4,
        int meshHeight = 4,
        ReplayLog? replayInput = null)
    {
        ArgumentNullException.ThrowIfNull(container);
        var cfg = new SimulatorConfig(
            MeshWidth: meshWidth,
            MeshHeight: meshHeight,
            ReplayInput: replayInput);
        var sim = new ChipSimulator(container, cfg);
        sim.LoadEntry(tileId: 0, regionId: 0);
        var result = sim.Run();
        var entryTemplate = container.Templates[(int)container.EntryTemplateIndex!.Value];
        var returnRootIndex = entryTemplate.RootPortCount >= 2 ? 1u : 0u;
        var returnValue = sim.ReadRootValue(returnRootIndex, tileId: 0);
        return (result, returnValue);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        FlipNode.Dispose();
        Underlay.Dispose();
        DetachNic();
    }

    private (uint DeviceId, CapabilityToken Cap) AttachAndClaim(IPeripheralEdgeActor peripheral)
    {
        var desc = Bus.AttachPeripheral(peripheral);
        var claimResp = Bus.Send(Bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, argument: desc.DeviceId);
        if (!claimResp.Succeeded || !CapabilityToken.TryReadFrom(claimResp.PayloadBytes.Span, out var cap))
        {
            throw new InvalidOperationException($"Failed to claim peripheral '{peripheral.Name}': error 0x{claimResp.ErrorCode:X4}.");
        }

        return (desc.DeviceId, cap);
    }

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
