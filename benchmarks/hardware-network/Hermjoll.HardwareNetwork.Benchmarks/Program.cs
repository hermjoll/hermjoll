using System.Collections.Concurrent;
using System.Globalization;
using Hermjoll.Benchmarks.Harness;
using Hermjoll.Network.CacheEngine.Cache;
using Hermjoll.Network.CacheEngine.Store;
using Hermjoll.Network.CacheEngine.Transport;
using Laeradr.Isa.Model;
using Laeradr.Peripherals.Bus;
using Laeradr.Peripherals.Display;
using Laeradr.Peripherals.Input;
using Laeradr.Peripherals.Nic;
using Laeradr.Simulator.Interconnect;
using Laeradr.Simulator.Observability;

namespace Hermjoll.HardwareNetwork.Benchmarks;

internal static class Program
{
    public static int Main()
    {
        using var fetchBench = new NicFlipFetchBenchmark();
        var ioBench = new E2eIoPipelineBenchmark();
        using var routingBench = new ClusterRoutingScaleBenchmark();

        IScalingBenchmark[] benchmarks =
        [
            fetchBench,
            ioBench,
            routingBench,
        ];

        var results = ScalingBenchmarkRunner.RunAll(benchmarks);
        Console.WriteLine(ScalingBenchmarkRunner.FormatMarkdownTable(results));

        if (!results.All(static r => r.Passed))
        {
            Console.Error.WriteLine("One or more 1x -> 8x hardware-network scaling benchmarks exceeded their ceiling.");
            return 1;
        }

        return 0;
    }

    private static (uint DeviceId, CapabilityToken Cap) AttachAndClaim(PeripheralBus bus, IPeripheralEdgeActor actor)
    {
        var desc = bus.AttachPeripheral(actor);
        var claim = bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, argument: desc.DeviceId);
        if (!claim.Succeeded || !CapabilityToken.TryReadFrom(claim.PayloadBytes.Span, out var cap))
        {
            throw new InvalidOperationException($"Failed to claim peripheral '{actor.Name}': 0x{claim.ErrorCode:X4}.");
        }

        return (desc.DeviceId, cap);
    }

    /// <summary>
    /// Lightweight zero-leak <see cref="IFlipUnderlay"/> bridging <see cref="PeripheralBus"/> +
    /// <see cref="NicEdgeActor"/> <see cref="BufferCap"/> pools for separate-tree benchmarks.
    /// </summary>
    private sealed class BenchNicFlipUnderlay : IFlipUnderlay
    {
        private sealed class TxSlot
        {
            public TxSlot(BufferCap buffer)
            {
                Buffer = buffer;
                RequestBytes = new byte[TransmitBufferRequest.ByteSize];
            }

            public BufferCap Buffer { get; }

            public byte[] RequestBytes { get; }
        }

        private readonly PeripheralBus _bus;
        private readonly CapabilityToken _nicCap;
        private readonly uint _sinkActorId;
        private readonly ulong _packetBufferBytes;
        private readonly uint _creditRefillBatch;
        private readonly Stack<TxSlot> _txPool = new();
        private readonly List<BufferCap> _allocatedTxBuffers = [];
        private readonly List<BufferCap> _allocatedRxBuffers = [];
        private readonly ConcurrentDictionary<uint, byte[]> _rxCapBytes = new();
        private uint _consumedCredits;
        private int _disposed;

        public BenchNicFlipUnderlay(
            PeripheralBus bus,
            CapabilityToken nicCap,
            uint sinkActorId,
            int rxPoolSize = 32,
            int txPoolSize = 4,
            uint initialCredits = 512,
            uint creditRefillBatch = 64)
        {
            _bus = bus;
            _nicCap = nicCap;
            _sinkActorId = sinkActorId;
            _creditRefillBatch = creditRefillBatch;

            var infoResp = _bus.Send(_nicCap, NicCommandIds.GetNicInfo);
            if (!infoResp.Succeeded)
            {
                throw new InvalidOperationException($"Failed to query NIC info: 0x{infoResp.ErrorCode:X4}.");
            }

            var info = NicInfo.Decode(infoResp.PayloadBytes.Span);
            ActiveMtu = info.ActiveMtu;
            LocalEndpoint = FormatEndpoint(info.HwAddr);
            _packetBufferBytes = BufferCapTable.AlignUp64(info.ActiveMtu);

            var sinkCap = _bus.RegisterSink(_sinkActorId, onEvent: OnEvent);
            var subResp = _bus.Send(
                _nicCap,
                PeripheralCommandIds.Subscribe,
                PeripheralBus.PackSubscribeArg(NicStreamMask.All, initialCredits),
                sinkCap.ToBytes());
            if (!subResp.Succeeded)
            {
                _bus.TerminateSink(_sinkActorId);
                throw new InvalidOperationException($"Failed to subscribe to NIC streams: 0x{subResp.ErrorCode:X4}.");
            }

            for (var i = 0; i < rxPoolSize; i++)
            {
                var rxCap = AllocatePacketBufferOrThrow();
                var bytes = rxCap.ToBytes();
                _rxCapBytes[rxCap.BufferId] = bytes;
                _allocatedRxBuffers.Add(rxCap);
                var postResp = _bus.Send(_nicCap, NicCommandIds.PostRxBuffer, payload: bytes);
                if (!postResp.Succeeded)
                {
                    throw new InvalidOperationException($"Failed to post RX BufferCap {rxCap.BufferId}: 0x{postResp.ErrorCode:X4}.");
                }
            }

            for (var i = 0; i < txPoolSize; i++)
            {
                var txCap = AllocatePacketBufferOrThrow();
                _allocatedTxBuffers.Add(txCap);
                _txPool.Push(new TxSlot(txCap));
            }
        }

        public UnderlayEndpoint LocalEndpoint { get; }

        public int ActiveMtu { get; }

        public event EventHandler<DatagramReceivedEventArgs>? DatagramReceived;

        public static UnderlayEndpoint FormatEndpoint(ulong hwAddr) =>
            new(hwAddr.ToString("X16", CultureInfo.InvariantCulture), NicProtocolTags.Flip, IsL2: true);

        public void Send(UnderlayEndpoint destination, ReadOnlySpan<byte> datagram)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            var dstAddr = ulong.Parse(destination.Address, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            Transmit(dstAddr, datagram);
        }

        public void Broadcast(ReadOnlySpan<byte> datagram)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            Transmit(NicConstants.BroadcastAddress, datagram);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _bus.Send(_nicCap, PeripheralCommandIds.Unsubscribe, NicStreamMask.All);
            _bus.TerminateSink(_sinkActorId);
            _bus.Send(_nicCap, NicCommandIds.DrainRxBuffers, argument: 0);

            for (var i = 0; i < _allocatedRxBuffers.Count; i++)
            {
                _bus.Send(_nicCap, NicCommandIds.FreePacketBuffer, payload: _allocatedRxBuffers[i].ToBytes());
            }

            _allocatedRxBuffers.Clear();

            for (var i = 0; i < _allocatedTxBuffers.Count; i++)
            {
                _bus.Send(_nicCap, NicCommandIds.FreePacketBuffer, payload: _allocatedTxBuffers[i].ToBytes());
            }

            _allocatedTxBuffers.Clear();
            _txPool.Clear();
        }

        private BufferCap AllocatePacketBufferOrThrow()
        {
            var alloc = _bus.Send(_nicCap, NicCommandIds.AllocPacketBuffer, argument: _packetBufferBytes);
            if (!alloc.Succeeded || !BufferCap.TryReadFrom(alloc.PayloadBytes.Span, out var cap))
            {
                throw new InvalidOperationException($"Failed to allocate NIC packet buffer: 0x{alloc.ErrorCode:X4}.");
            }

            return cap;
        }

        private void Transmit(ulong dstAddr, ReadOnlySpan<byte> datagram)
        {
            TxSlot slot;
            if (_txPool.Count > 0)
            {
                slot = _txPool.Pop();
            }
            else
            {
                var cap = AllocatePacketBufferOrThrow();
                _allocatedTxBuffers.Add(cap);
                slot = new TxSlot(cap);
            }

            try
            {
                _bus.Buffers.TryWriteComputeBytes(slot.Buffer, 0, datagram, out _);
                slot.Buffer.WriteTo(slot.RequestBytes.AsSpan(0, BufferCap.ByteSize));
                new TxMeta(dstAddr, NicProtocolTags.Flip, 0, (ushort)datagram.Length)
                    .WriteTo(slot.RequestBytes.AsSpan(BufferCap.ByteSize, TxMeta.ByteSize));
                _bus.Send(_nicCap, NicCommandIds.TransmitBuffer, payload: slot.RequestBytes);
            }
            finally
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    _bus.Send(_nicCap, NicCommandIds.FreePacketBuffer, payload: slot.Buffer.ToBytes());
                }
                else
                {
                    _txPool.Push(slot);
                }
            }
        }

        private void OnEvent(PushedHardwareEvent evt)
        {
            _bus.TryDequeueSinkEvent(_sinkActorId, out _);

            if (evt.EventTag != NicEventTag.RxBufferFrame)
            {
                return;
            }

            var rx = RxBufferFrameEvent.Decode(evt.Payload.Span);
            var len = rx.Header.PayloadLength;
            var copy = len == 0 ? [] : new byte[len];
            if (len > 0)
            {
                _bus.Buffers.TryReadComputeBytes(rx.Buffer, 0, copy, out _);
            }

            var capBytes = _rxCapBytes.GetOrAdd(rx.Buffer.BufferId, static (_, c) => c.ToBytes(), rx.Buffer);
            if (Volatile.Read(ref _disposed) != 0)
            {
                _bus.Send(_nicCap, NicCommandIds.FreePacketBuffer, payload: capBytes);
                return;
            }

            _bus.Send(_nicCap, NicCommandIds.PostRxBuffer, payload: capBytes);

            _consumedCredits++;
            if (_consumedCredits >= _creditRefillBatch)
            {
                var grant = _consumedCredits;
                _consumedCredits = 0;
                _bus.Send(_nicCap, PeripheralCommandIds.GrantCredits, PeripheralBus.PackSubscribeArg(NicStreamMask.All, grant));
            }

            if (rx.Header.ProtocolTag == NicProtocolTags.Flip)
            {
                DatagramReceived?.Invoke(this, new DatagramReceivedEventArgs(FormatEndpoint(rx.Header.SrcAddr), copy));
            }
        }
    }

    private sealed class NicFlipFetchBenchmark : IScalingBenchmark, IDisposable
    {
        private sealed record BenchState(
            PeripheralBus ServerBus,
            uint ServerNicDeviceId,
            PeripheralBus ClientBus,
            uint ClientNicDeviceId,
            FlipPeerNode ServerNode,
            FlipPeerNode ClientNode,
            BenchNicFlipUnderlay ServerUnderlay,
            BenchNicFlipUnderlay ClientUnderlay,
            VirtualSwitchBackend Switch,
            VirtualNetworkClock NetClock,
            ContentHash[] BlockHashes) : IDisposable
        {
            public void Dispose()
            {
                ClientNode.Dispose();
                ServerNode.Dispose();
                ClientUnderlay.Dispose();
                ServerUnderlay.Dispose();
                ClientBus.DetachPeripheral(ClientNicDeviceId);
                ServerBus.DetachPeripheral(ServerNicDeviceId);
            }
        }

        private readonly List<BenchState> _states = [];

        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "hw-net-nic-flip-fetch",
            BaseSize: 24,
            WarmupIterations: 5,
            MeasuredIterations: 11);

        public object Prepare(int size)
        {
            var netClock = new VirtualNetworkClock();
            var rng = new DeterministicNetworkRng((ulong)size + 1001UL);
            var vswitch = new VirtualSwitchBackend();

            PeripheralBus? srvBus = null;
            PeripheralBus? cliBus = null;
            uint srvNicDeviceId = 0;
            uint cliNicDeviceId = 0;
            BenchNicFlipUnderlay? srvUnderlay = null;
            BenchNicFlipUnderlay? cliUnderlay = null;
            FlipPeerNode? serverNode = null;
            FlipPeerNode? clientNode = null;
            try
            {
                var srvClock = new ClockEdgeActor();
                srvBus = new PeripheralBus(new ActorDirectory(), srvClock, enableReplayRecording: false);
                var srvNic = new NicEdgeActor(srvBus.Directory.AllocatePeripheralActorId(), 0x0000_0001_0000_0001UL, srvBus.Buffers, srvClock, vswitch, edgeTileId: 0, maxCredits: 1024);
                (srvNicDeviceId, var srvCap) = AttachAndClaim(srvBus, srvNic);
                srvUnderlay = new BenchNicFlipUnderlay(srvBus, srvCap, sinkActorId: 80_001);

                var cliClock = new ClockEdgeActor();
                cliBus = new PeripheralBus(new ActorDirectory(), cliClock, enableReplayRecording: false);
                var cliNic = new NicEdgeActor(cliBus.Directory.AllocatePeripheralActorId(), 0x0000_0001_0000_0002UL, cliBus.Buffers, cliClock, vswitch, edgeTileId: 1, maxCredits: 1024);
                (cliNicDeviceId, var cliCap) = AttachAndClaim(cliBus, cliNic);
                cliUnderlay = new BenchNicFlipUnderlay(cliBus, cliCap, sinkActorId: 80_002);

                var serverStore = new InMemoryContentStore();
                var hashes = new ContentHash[size];
                var buf = new byte[4096];
                for (var i = 0; i < size; i++)
                {
                    rng.Fill(buf);
                    var obj = HermjollObject.CreateRawLeaf(buf);
                    hashes[i] = serverStore.Put(obj);
                }

                serverNode = new FlipPeerNode(srvUnderlay, SigningKeyPair.Generate(SigAlg.Ed25519), serverStore, netClock, rng);
                clientNode = new FlipPeerNode(cliUnderlay, SigningKeyPair.Generate(SigAlg.Ed25519), new InMemoryContentStore(), netClock, rng);
                clientNode.ConnectAsync(srvUnderlay.LocalEndpoint).GetAwaiter().GetResult();

                var state = new BenchState(
                    srvBus,
                    srvNicDeviceId,
                    cliBus,
                    cliNicDeviceId,
                    serverNode,
                    clientNode,
                    srvUnderlay,
                    cliUnderlay,
                    vswitch,
                    netClock,
                    hashes);
                _states.Add(state);

                srvBus = null;
                cliBus = null;
                srvUnderlay = null;
                cliUnderlay = null;
                serverNode = null;
                clientNode = null;
                return state;
            }
            finally
            {
                clientNode?.Dispose();
                serverNode?.Dispose();
                cliUnderlay?.Dispose();
                srvUnderlay?.Dispose();
                if (cliBus is not null && cliNicDeviceId != 0)
                {
                    cliBus.DetachPeripheral(cliNicDeviceId);
                }

                if (srvBus is not null && srvNicDeviceId != 0)
                {
                    srvBus.DetachPeripheral(srvNicDeviceId);
                }
            }
        }

        public void Dispose()
        {
            for (var i = 0; i < _states.Count; i++)
            {
                _states[i].Dispose();
            }

            _states.Clear();
        }

        public long Run(int size, object? state)
        {
            var s = (BenchState)state!;
            var budgetBytes = Math.Max(16_384L, (long)size * 8192L);
            var cache = new TieredCacheEngine(
                new InMemoryContentStore(),
                networkNode: s.ClientNode,
                config: new TieredCacheConfig(T1RamMaxBytes: budgetBytes, T2DiskUnpinnedMaxBytes: budgetBytes, PrefetchWindow: 0),
                clock: s.NetClock);

            long checksum = 0;
            for (var i = 0; i < size; i++)
            {
                var fetched = cache.GetAsync(s.BlockHashes[i]).GetAwaiter().GetResult();
                if (fetched is not null)
                {
                    checksum ^= (long)fetched.Hash.Word0;
                }
            }

            return checksum + cache.NetworkFetchCount;
        }
    }

    private sealed class E2eIoPipelineBenchmark : IScalingBenchmark
    {
        private sealed record BenchState(
            ClockEdgeActor Clock,
            PeripheralBus Bus,
            DisplayEdgeActor Display,
            KeyboardEdgeActor Keyboard,
            PointerEdgeActor Pointer,
            ImuEdgeActor Imu,
            CapabilityToken DisplayCap,
            CapabilityToken KeyboardCap,
            CapabilityToken PointerCap,
            CapabilityToken ImuCap,
            BufferCap FbCap,
            uint Stride,
            byte[] PresentPayload,
            uint SinkActorId);

        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "hw-net-e2e-io-pipeline",
            BaseSize: 32,
            WarmupIterations: 5,
            MeasuredIterations: 11);

        public object Prepare(int size)
        {
            var clock = new ClockEdgeActor();
            var bus = new PeripheralBus(new ActorDirectory(), clock, enableReplayRecording: false);

            const uint sinkId = 81_000;
            var sinkCap = bus.RegisterSink(sinkId);
            var sinkBytes = sinkCap.ToBytes();

            var display = new DisplayEdgeActor(bus.Directory.AllocatePeripheralActorId(), bus.Buffers, clock, maxCredits: 1024);
            var kbd = new KeyboardEdgeActor(bus.Directory.AllocatePeripheralActorId(), clock, maxCredits: 4096);
            var ptr = new PointerEdgeActor(bus.Directory.AllocatePeripheralActorId(), clock, maxCredits: 4096);
            var imu = new ImuEdgeActor(bus.Directory.AllocatePeripheralActorId(), clock, maxCredits: 4096);

            (_, var dCap) = AttachAndClaim(bus, display);
            (_, var kCap) = AttachAndClaim(bus, kbd);
            (_, var pCap) = AttachAndClaim(bus, ptr);
            (_, var iCap) = AttachAndClaim(bus, imu);

            bus.Send(kCap, PeripheralCommandIds.Subscribe, PeripheralBus.PackSubscribeArg(KeyboardStreamMask.KeyEvents, 2048), sinkBytes);
            bus.Send(pCap, PeripheralCommandIds.Subscribe, PeripheralBus.PackSubscribeArg(PointerStreamMask.All, 2048), sinkBytes);
            bus.Send(iCap, PeripheralCommandIds.Subscribe, PeripheralBus.PackSubscribeArg(ImuStreamMask.Samples, 2048), sinkBytes);
            bus.Send(iCap, InputCommandIds.ConfigureImu, payload: new ImuConfig(SampleRateHz: 200, AccelRangeG: 8, GyroRangeDps: 1000).Encode());

            const uint width = 128;
            const uint height = 128;
            bus.Send(dCap, DisplayCommandIds.SetMode, payload: new SetModeRequest(width, height, 60_000, PixelFormat.Rgba8888Srgb).Encode());
            var stride = DisplayMode.ComputeAlignedStride(width, PixelFormat.Rgba8888Srgb);
            var fbAlloc = bus.Send(dCap, DisplayCommandIds.AllocFramebuffer, payload: new AllocFramebufferRequest(width, height, PixelFormat.Rgba8888Srgb).Encode());
            BufferCap.TryReadFrom(fbAlloc.PayloadBytes.Span, out var fbCap);

            var dirty = new DirtyRect(16, 16, 32, 32);
            var presentPayload = new PresentBufferRequest(
                fbCap,
                width,
                height,
                stride,
                PixelFormat.Rgba8888Srgb,
                PresentMode.VSync,
                HasDirtyRect: true,
                dirty).Encode();

            return new BenchState(clock, bus, display, kbd, ptr, imu, dCap, kCap, pCap, iCap, fbCap, stride, presentPayload, sinkId);
        }

        public long Run(int size, object? state)
        {
            var s = (BenchState)state!;
            var stride = (int)s.Stride;
            long sink = 0;

            for (var i = 0; i < size; i++)
            {
                s.Clock.Advance(4);
                s.Keyboard.InjectKeyEvent((ushort)(0x04 + (i & 0x0F)), (i & 1) == 0 ? KeyAction.Down : KeyAction.Up, KeyModifiers.None, (uint)('A' + (i & 0x0F)));
                s.Pointer.InjectMotionAbs((uint)(16 + (i & 31)), (uint)(16 + ((i * 3) & 31)));
                s.Pointer.InjectButton(0, (i & 1) == 0);
                s.Imu.SetSensorState(0.25f, -0.15f, ImuEdgeActor.StandardGravityMps2, 0.1f, -0.05f, 0.02f);
                s.Imu.TickSample();

                byte shade = 0;
                while (s.Bus.TryDequeueSinkEvent(s.SinkActorId, out var evt))
                {
                    switch (evt.EventTag)
                    {
                        case InputEventKinds.KeyEvent:
                            shade ^= (byte)KeyEvent.Decode(evt.Payload.Span).HidUsage;
                            break;
                        case InputEventKinds.PointerMotionAbs:
                            shade ^= (byte)PointerMotionAbsEvent.Decode(evt.Payload.Span).X;
                            break;
                        case InputEventKinds.PointerButton:
                            shade ^= (byte)(PointerButtonEvent.Decode(evt.Payload.Span).IsDown ? 0x55 : 0xAA);
                            break;
                        case InputEventKinds.ImuSample:
                            shade ^= (byte)(int)(ImuSampleEvent.Decode(evt.Payload.Span).Az * 10f);
                            break;
                    }

                    sink++;
                }

                if (s.Bus.Buffers.TryGetComputeSpan(s.FbCap, requireWrite: true, out var span, out _))
                {
                    for (var y = 16; y < 48; y++)
                    {
                        span.Slice((y * stride) + (16 * 4), 32 * 4).Fill(shade);
                    }
                }

                s.Bus.Send(s.DisplayCap, DisplayCommandIds.PresentBuffer, payload: s.PresentPayload);
                if (s.Display.TriggerVBlank())
                {
                    sink += s.Display.FrontBufferSpan[(16 * stride) + (16 * 4)];
                }

                if ((i & 31) == 31)
                {
                    s.Bus.Send(s.KeyboardCap, PeripheralCommandIds.GrantCredits, PeripheralBus.PackSubscribeArg(KeyboardStreamMask.KeyEvents, 64));
                    s.Bus.Send(s.PointerCap, PeripheralCommandIds.GrantCredits, PeripheralBus.PackSubscribeArg(PointerStreamMask.All, 128));
                    s.Bus.Send(s.ImuCap, PeripheralCommandIds.GrantCredits, PeripheralBus.PackSubscribeArg(ImuStreamMask.Samples, 64));
                }
            }

            return sink;
        }
    }

    private sealed class ClusterRoutingScaleBenchmark : IScalingBenchmark, IDisposable
    {
        private sealed record BenchState(
            PeripheralBus[] Buses,
            uint[] NicDeviceIds,
            FlipPeerNode[] Nodes,
            BenchNicFlipUnderlay[] Underlays,
            FlipPeerNode Sender,
            FlipSession[] RemoteSessions,
            FlipAddr SenderActorAddr,
            FlipAddr[] TargetActorAddrs,
            ContentHash[][] PeerHashes,
            byte[] MessagePayload) : IDisposable
        {
            public void Dispose()
            {
                for (var i = 0; i < Nodes.Length; i++)
                {
                    Nodes[i]?.Dispose();
                }

                for (var i = 0; i < Underlays.Length; i++)
                {
                    Underlays[i]?.Dispose();
                }

                for (var i = 0; i < Buses.Length; i++)
                {
                    if (Buses[i] is not null && NicDeviceIds[i] != 0)
                    {
                        Buses[i].DetachPeripheral(NicDeviceIds[i]);
                    }
                }
            }
        }

        private readonly List<BenchState> _states = [];

        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "hw-net-cluster-routing-scale",
            BaseSize: 32,
            WarmupIterations: 5,
            MeasuredIterations: 11);

        public object Prepare(int size)
        {
            const int nodeCount = 4;
            var netClock = new VirtualNetworkClock();
            var rng = new DeterministicNetworkRng((ulong)size + 2002UL);
            var vswitch = new VirtualSwitchBackend();

            var buses = new PeripheralBus[nodeCount];
            var nicDeviceIds = new uint[nodeCount];
            var nodes = new FlipPeerNode[nodeCount];
            var underlays = new BenchNicFlipUnderlay[nodeCount];
            var endpoints = new UnderlayEndpoint[nodeCount];
            var peerHashes = new ContentHash[nodeCount - 1][];
            var targetAddrs = new FlipAddr[nodeCount - 1];
            var ownershipTransferred = false;

            try
            {
                for (var i = 0; i < nodeCount; i++)
                {
                    var clock = new ClockEdgeActor();
                    var bus = new PeripheralBus(new ActorDirectory(), clock, enableReplayRecording: false);
                    buses[i] = bus;
                    var nic = new NicEdgeActor(
                        bus.Directory.AllocatePeripheralActorId(),
                        0x0000_0002_0000_0001UL + (ulong)i,
                        bus.Buffers,
                        clock,
                        vswitch,
                        edgeTileId: (ushort)i,
                        maxCredits: 1024);
                    (nicDeviceIds[i], var cap) = AttachAndClaim(bus, nic);
                    var underlay = new BenchNicFlipUnderlay(bus, cap, sinkActorId: (uint)(82_000 + i));
                    underlays[i] = underlay;
                    endpoints[i] = underlay.LocalEndpoint;

                    var store = new InMemoryContentStore();
                    if (i > 0)
                    {
                        var hashes = new ContentHash[4];
                        for (var h = 0; h < 4; h++)
                        {
                            var leaf = HermjollObject.CreateRawLeaf(BitConverter.GetBytes((i * 100) + h));
                            hashes[h] = store.Put(leaf);
                        }

                        peerHashes[i - 1] = hashes;
                    }

                    nodes[i] = new FlipPeerNode(underlay, SigningKeyPair.Generate(SigAlg.Ed25519), store, netClock, rng);
                    if (i > 0)
                    {
                        var actorKey = SigningKeyPair.Generate(SigAlg.Ed25519);
                        targetAddrs[i - 1] = nodes[i].RegisterActor(actorKey, routeEpoch: 1, static _ => { });
                    }
                }

                var sender = nodes[0];
                var senderKey = SigningKeyPair.Generate(SigAlg.Ed25519);
                var senderAddr = FlipAddr.Derive(senderKey.Algorithm, senderKey.PublicKey.Span);

                var sessions = new FlipSession[nodeCount - 1];
                for (var r = 0; r < nodeCount - 1; r++)
                {
                    sessions[r] = sender.ConnectAsync(endpoints[r + 1]).GetAwaiter().GetResult();
                    sender.LocateActorAsync(targetAddrs[r]).GetAwaiter().GetResult();
                }

                var msgPayload = new byte[64];
                rng.Fill(msgPayload);

                var state = new BenchState(buses, nicDeviceIds, nodes, underlays, sender, sessions, senderAddr, targetAddrs, peerHashes, msgPayload);
                _states.Add(state);
                ownershipTransferred = true;
                return state;
            }
            finally
            {
                if (!ownershipTransferred)
                {
                    for (var i = 0; i < nodeCount; i++)
                    {
                        nodes[i]?.Dispose();
                        underlays[i]?.Dispose();
                        if (buses[i] is not null && nicDeviceIds[i] != 0)
                        {
                            buses[i].DetachPeripheral(nicDeviceIds[i]);
                        }
                    }
                }
            }
        }

        public void Dispose()
        {
            for (var i = 0; i < _states.Count; i++)
            {
                _states[i].Dispose();
            }

            _states.Clear();
        }

        public long Run(int size, object? state)
        {
            var s = (BenchState)state!;
            long sink = 0;
            var peerCount = s.RemoteSessions.Length;

            for (var i = 0; i < size; i++)
            {
                var p = i % peerCount;
                var delivered = s.Sender.SendActorMessageAsync(s.TargetActorAddrs[p], s.SenderActorAddr, s.MessagePayload)
                    .GetAwaiter()
                    .GetResult();
                var mask = s.Sender.HaveQueryAsync(s.RemoteSessions[p], s.PeerHashes[p])
                    .GetAwaiter()
                    .GetResult();
                sink += (delivered ? 1L : 0L) + mask;
            }

            return sink;
        }
    }
}
