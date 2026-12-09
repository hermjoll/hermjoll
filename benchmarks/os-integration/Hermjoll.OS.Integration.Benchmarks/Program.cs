using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.InteropServices;
using Hermjoll.Benchmarks.Harness;
using Hermjoll.Network.CacheEngine.Cache;
using Hermjoll.Network.CacheEngine.Store;
using Hermjoll.Network.CacheEngine.Transport;
using Hermjoll.OS.IdentityPayments.Identity;
using Hermjoll.OS.IdentityPayments.Payments;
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
using Laeradr.Peripherals.Nic;
using Laeradr.Simulator.Interconnect;
using Laeradr.Simulator.Memory;
using Laeradr.Simulator.Observability;
using Laeradr.Simulator.Tile;

namespace Hermjoll.OS.Integration.Benchmarks;

internal static class Program
{
    public static int Main()
    {
        var ipcAudioBench = new CompartmentIpcAndAudioBenchmark();
        using var persistBench = new ClusterPersistenceCheckpointBenchmark();
        using var idPayQuotaBench = new IdentityPaymentQuotaSyncBenchmark();
        var membraneBench = new MembraneRevocationCascadeBenchmark();

        IScalingBenchmark[] benchmarks =
        [
            ipcAudioBench,
            persistBench,
            idPayQuotaBench,
            membraneBench,
        ];

        var results = ScalingBenchmarkRunner.RunAll(benchmarks);
        Console.WriteLine(ScalingBenchmarkRunner.FormatMarkdownTable(results));

        if (!results.All(static r => r.Passed))
        {
            Console.Error.WriteLine("One or more 1x -> 8x OS integration scaling benchmarks exceeded their ceiling.");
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

    private static RegionImage CreateBenchRegionImage(byte regionId, int seed, int slotCount = 4)
    {
        var slots = new NodeSlot[slotCount];
        var raw = MemoryMarshal.AsBytes(slots.AsSpan());
        for (var i = 0; i < slotCount; i++)
        {
            var off = i * NodeSlot.ByteSize;
            raw[off] = (byte)NodeKind.ImmI32;
            raw[off + 1] = (byte)(regionId << 2);
            BinaryPrimitives.WriteUInt16LittleEndian(raw.Slice(off + 2, 2), (ushort)(i + 1));
            BinaryPrimitives.WriteUInt32LittleEndian(raw.Slice(off + 4, 4), PortValue.UnwiredRaw);
            BinaryPrimitives.WriteUInt64LittleEndian(raw.Slice(off + 8, 8), (ulong)((seed * 31) + i));
        }

        return new RegionImage(
            regionId,
            sourceTileId: 0,
            MemoryTier.TileSram,
            PlacementHint.None,
            baseSlotOffset: 0,
            slots,
            [],
            [],
            interactions: (ulong)seed,
            residencySteps: 10,
            spillCount: 0);
    }

    private static ContentHash StoreMinimalValidCodeBundle(IContentStore store)
    {
        var node = new NodeDescriptor(NodeKind.Era, AuxCount: 0, SubOpOrLabel: 0, Payload: 0);
        var wire = new Wire(new PortRef(IsRoot: true, Index: 0, PortSlot.Principal), new PortRef(IsRoot: false, Index: 0, PortSlot.Principal));
        var draft = new NetTemplate(
            Name: "BenchApp",
            ContentHash: ContentHash.Zero,
            RootPortCount: 1,
            Seam: new SeamMetadata(BoundaryWidth: 1, EstimatedWork: 1, EstimatedSlots: 1, PlacementHint.None),
            Nodes: ImmutableArray.Create(node),
            Wires: ImmutableArray.Create(wire),
            ActivePairs: ImmutableArray<ActivePair>.Empty);
        var hashed = draft with { ContentHash = LbcCodec.ComputeTemplateHash(draft) };
        var container = new LaeradrContainer(LbcFormat.CurrentVersion, 0, [], ImmutableArray.Create(hashed), [], 0);
        var lbc = LbcCodec.Encode(container).Value!;
        var bundle = HermjollObject.CreateCodeBundle([], lbc);
        store.Put(bundle);
        return bundle.Hash;
    }

    private sealed class ResettableContentStore : IContentStore
    {
        private readonly Dictionary<ContentHash, HermjollObject> _objects;
        private long _totalBytes;

        public ResettableContentStore(int initialCapacity = 256)
        {
            _objects = new Dictionary<ContentHash, HermjollObject>(initialCapacity);
        }

        public int Count => _objects.Count;

        public long TotalBytes => _totalBytes;

        public void Reset()
        {
            _objects.Clear();
            _totalBytes = 0;
        }

        public bool Contains(ContentHash hash) => _objects.ContainsKey(hash);

        public bool TryGet(ContentHash hash, [NotNullWhen(true)] out HermjollObject? obj) =>
            _objects.TryGetValue(hash, out obj);

        public HermjollObject GetRequired(ContentHash hash) => _objects[hash];

        public ContentHash Put(HermjollObject obj)
        {
            ArgumentNullException.ThrowIfNull(obj);
            if (_objects.TryAdd(obj.Hash, obj))
            {
                _totalBytes += obj.EnvelopeByteLength;
            }

            return obj.Hash;
        }

        public ContentHash PutVerified(ReadOnlySpan<byte> rawEnvelope, ContentHash? expectedHash = null)
        {
            var obj = HermjollObjectCodec.Decode(rawEnvelope, expectedHash);
            return Put(obj);
        }

        public bool Remove(ContentHash hash)
        {
            if (_objects.Remove(hash, out var existing))
            {
                _totalBytes -= existing.EnvelopeByteLength;
                return true;
            }

            return false;
        }

        public IReadOnlyCollection<ContentHash> EnumerateHashes() => [.. _objects.Keys];
    }

    private sealed class SwappableQuotaPolicy : IStorageQuotaPolicy
    {
        public IStorageQuotaPolicy Inner { get; set; } = new DefaultStorageQuotaPolicy();

        public QuotaDecision PrecheckPush(NodeId peerNodeId, ContentHash contentHash, int byteSize, ulong requestedLeaseTicks, ReadOnlySpan<byte> paymentToken = default, long inFlightReservedBytes = 0) =>
            Inner.PrecheckPush(peerNodeId, contentHash, byteSize, requestedLeaseTicks, paymentToken, inFlightReservedBytes);

        public QuotaDecision AdmitPush(NodeId peerNodeId, ContentHash contentHash, int byteSize, ulong requestedLeaseTicks, ReadOnlySpan<byte> paymentToken = default) =>
            Inner.AdmitPush(peerNodeId, contentHash, byteSize, requestedLeaseTicks, paymentToken);

        public QuotaDecision AdmitFetch(NodeId peerNodeId, ContentHash contentHash, int byteSize, ReadOnlySpan<byte> paymentToken = default) =>
            Inner.AdmitFetch(peerNodeId, contentHash, byteSize, paymentToken);

        public void RecordStored(NodeId peerNodeId, int byteSize) => Inner.RecordStored(peerNodeId, byteSize);

        public void RecordReleased(NodeId peerNodeId, int byteSize) => Inner.RecordReleased(peerNodeId, byteSize);
    }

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
            uint creditRefillBatch = 8)
        {
            _bus = bus;
            _nicCap = nicCap;
            _sinkActorId = sinkActorId;
            _creditRefillBatch = creditRefillBatch;

            var infoResp = _bus.Send(_nicCap, NicCommandIds.GetNicInfo);
            var info = NicInfo.Decode(infoResp.PayloadBytes.Span);
            ActiveMtu = info.ActiveMtu;
            LocalEndpoint = FormatEndpoint(info.HwAddr);
            _packetBufferBytes = BufferCapTable.AlignUp64(info.ActiveMtu);

            var sinkCap = _bus.RegisterSink(_sinkActorId, onEvent: OnEvent);
            _bus.Send(_nicCap, PeripheralCommandIds.Subscribe, PeripheralBus.PackSubscribeArg(NicStreamMask.All, initialCredits), sinkCap.ToBytes());

            for (var i = 0; i < rxPoolSize; i++)
            {
                var rxCap = AllocatePacketBuffer();
                var bytes = rxCap.ToBytes();
                _rxCapBytes[rxCap.BufferId] = bytes;
                _allocatedRxBuffers.Add(rxCap);
                _bus.Send(_nicCap, NicCommandIds.PostRxBuffer, payload: bytes);
            }

            for (var i = 0; i < txPoolSize; i++)
            {
                var txCap = AllocatePacketBuffer();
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
            var dstAddr = ulong.Parse(destination.Address, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            Transmit(dstAddr, datagram);
        }

        public void Broadcast(ReadOnlySpan<byte> datagram) => Transmit(NicConstants.BroadcastAddress, datagram);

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

        private BufferCap AllocatePacketBuffer()
        {
            var alloc = _bus.Send(_nicCap, NicCommandIds.AllocPacketBuffer, argument: _packetBufferBytes);
            BufferCap.TryReadFrom(alloc.PayloadBytes.Span, out var cap);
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
                var cap = AllocatePacketBuffer();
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

    /// <summary>
    /// 1. Scaling cross-compartment IPC messages and Audio DSP mixing quanta through
    /// <see cref="CompartmentManager"/> + <see cref="AudioDspEdgeActor"/> + <see cref="AudioInputCap"/> + <see cref="AudioTapCap"/>.
    /// </summary>
    private sealed class CompartmentIpcAndAudioBenchmark : IScalingBenchmark
    {
        private sealed record BenchState(
            CompartmentManager Microkernel,
            ulong CompAId,
            ulong CompBId,
            CapabilityTable CapTableA,
            uint IpcHandleA,
            PeripheralBus Bus,
            AudioDspEdgeActor AudioDsp,
            AudioInputCap InputCap,
            AudioTapCap TapCap,
            BufferCap InputBuffer,
            BufferCap TapBuffer,
            byte[] PcmBytes,
            byte[] IpcPayload);

        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "os-int-compartment-ipc-and-audio",
            BaseSize: 32,
            WarmupIterations: 5,
            MeasuredIterations: 11);

        public object Prepare(int size)
        {
            var clock = new ClockEdgeActor();
            var actorDir = new ActorDirectory();
            var bus = new PeripheralBus(actorDir, clock, enableReplayRecording: false);
            var audioBackend = new VirtualAudioClockBackend(createDefaultEndpoints: true);
            var audioDsp = new AudioDspEdgeActor(bus.Directory.AllocatePeripheralActorId(), bus.Buffers, clock, audioBackend);
            (_, var audioAdminCap) = AttachAndClaim(bus, audioDsp);

            var outResp = bus.Send(audioAdminCap, AudioDspCommand.CreateNode, payload: new CreateNodeRequest(AudioNodeKind.OutputBus, 2, SampleFormat.Float32Planar, VirtualAudioClockBackend.DefaultOutputEndpointId).Encode());
            AudioNodeInfo.TryDecode(outResp.PayloadBytes.Span, out var outInfo);

            var inResp = bus.Send(audioAdminCap, AudioDspCommand.CreateNode, payload: new CreateNodeRequest(AudioNodeKind.InputStream, 2, SampleFormat.Float32Planar).Encode());
            AudioNodeInfo.TryDecode(inResp.PayloadBytes.Span, out var inInfo);

            var tapResp = bus.Send(audioAdminCap, AudioDspCommand.CreateNode, payload: new CreateNodeRequest(AudioNodeKind.TapNode, 2, SampleFormat.Float32Planar, outInfo.NodeId, TapPoint.PostLimiter).Encode());
            AudioNodeInfo.TryDecode(tapResp.PayloadBytes.Span, out var tapInfo);

            bus.Send(audioAdminCap, AudioDspCommand.SetRoute, payload: new SetRouteRequest(inInfo.NodeId, outInfo.NodeId, GainLinear: 0.75f, Pan: 0.0f, RampFrames: 0).Encode());

            var inputCap = new AudioInputCap(bus, audioDsp, audioAdminCap, inInfo.NodeId, inInfo.Generation);
            var tapCap = new AudioTapCap(bus, audioDsp, audioAdminCap, tapInfo.NodeId, tapInfo.Generation, allowRawBuffers: true);

            const uint frames = AudioDspConstants.DefaultQuantumFrames;
            BufferCap.TryReadFrom(inputCap.AllocAudioBuffer(frames, 2, SampleFormat.Float32Planar).PayloadBytes.Span, out var inBuf);
            BufferCap.TryReadFrom(tapCap.AllocAudioBuffer(frames, 2, SampleFormat.Float32Planar).PayloadBytes.Span, out var tapBuf);

            AudioSampleConverter.TryComputeBufferLayout(frames, 2, SampleFormat.Float32Planar, out var strideUlong, out _);
            var strideBytes = (int)strideUlong;
            var pcmBytes = new byte[strideBytes * 2];
            for (var f = 0; f < frames; f++)
            {
                var sample = MathF.Sin(2.0f * MathF.PI * 440.0f * f / AudioDspConstants.DefaultSampleRateHz) * 0.5f;
                BinaryPrimitives.WriteSingleLittleEndian(pcmBytes.AsSpan(f * 4, 4), sample);
                BinaryPrimitives.WriteSingleLittleEndian(pcmBytes.AsSpan(strideBytes + (f * 4), 4), sample);
            }

            var store = new InMemoryContentStore();
            var codeHash = StoreMinimalValidCodeBundle(store);
            var rootBudget = new BudgetSlice(1_000_000, 65_536, 16 * 1024 * 1024, 128, 1024, PriorityClass.RealtimeUi, TilePlacement.AutoSpread);
            var microkernel = new CompartmentManager(rootBudget, store, actorDir, clock, bus, chipTileCount: 4);

            var childBudget = new BudgetSlice(50_000, 1_024, 1024 * 1024, 8, 512, PriorityClass.RealtimeUi, TilePlacement.AutoSpread);
            var spA = microkernel.SpawnCompartment(new SpawnRequest(0, codeHash, 0, childBudget, RestartPolicy.OneForOne, [], "AudioProducer", LoadIntoSimulator: false)).Value!;
            var spB = microkernel.SpawnCompartment(new SpawnRequest(0, codeHash, 0, childBudget, RestartPolicy.OneForOne, [], "UiVisualizer", LoadIntoSimulator: false)).Value!;
            microkernel.TryGetCompartment(spA.CompartmentId, out var compA);
            microkernel.TryGetCompartment(spB.CompartmentId, out var compB);

            var ipcHandle = compA!.Capabilities.Insert(OsCap.FromHardware(new CapabilityToken(compB!.PrimaryActorId, compB.Generation, CapPermissions.Send | CapPermissions.Write), OsResourceKind.Actor, "ToVisualizer"));
            var ipcPayload = new byte[32];
            ipcPayload[0] = 0x5A;

            return new BenchState(microkernel, spA.CompartmentId, spB.CompartmentId, compA.Capabilities, ipcHandle, bus, audioDsp, inputCap, tapCap, inBuf, tapBuf, pcmBytes, ipcPayload);
        }

        public long Run(int size, object? state)
        {
            var s = (BenchState)state!;
            const uint frames = AudioDspConstants.DefaultQuantumFrames;
            var ctx = new CaveatEvaluationContext(ClockTicks: 1_000);
            var inBuf = s.InputBuffer;
            var tapBuf = s.TapBuffer;
            long checksum = 0;

            for (var i = 0; i < size; i++)
            {
                if (s.CapTableA.Authorize(s.IpcHandleA, CapPermissions.Send, ctx) == CapErrorCodes.None)
                {
                    s.Microkernel.SendMessage(s.CompBId, s.CompAId, opcode: 0x2001, s.IpcPayload);
                    if (s.Microkernel.TryDequeueMessage(s.CompBId, out var msg))
                    {
                        checksum += msg.Payload.Length;
                    }
                }

                s.Bus.Buffers.TryWriteComputeBytes(inBuf, 0, s.PcmBytes, out _);
                var subIn = s.InputCap.SubmitInputBuffer(inBuf, frames, 2, SampleFormat.Float32Planar);
                var subTap = s.TapCap.PostTapBuffer(tapBuf, frames, 2, SampleFormat.Float32Planar);

                s.AudioDsp.TryGetBufferPromise(subIn.ScalarResult, out var inPromise);
                s.AudioDsp.TryGetBufferPromise(subTap.ScalarResult, out var tapPromise);

                checksum += (long)s.AudioDsp.ProcessQuantum(advanceClock: true);

                if (inPromise is { IsCompleted: true })
                {
                    inBuf = inPromise.Value.Buffer;
                }

                if (tapPromise is { IsCompleted: true })
                {
                    tapBuf = tapPromise.Value.Buffer;
                    checksum += tapPromise.Value.FramesTransferred;
                }
            }

            return checksum;
        }
    }

    /// <summary>
    /// 2. Scaling dirty regions, "HCHK"/"HDLT" checkpoint + CRC-32C delta recovery, and multi-node T2/T3 sync
    /// over real <see cref="VirtualSwitchBackend"/> + <see cref="NicEdgeActor"/> + <see cref="FlipPeerNode"/>.
    /// </summary>
    private sealed class ClusterPersistenceCheckpointBenchmark : IScalingBenchmark, IDisposable
    {
        private const int RegionsPerCompartment = 2;

        private sealed record BenchState(
            PeripheralBus BusA,
            uint NicDevA,
            PeripheralBus BusB,
            uint NicDevB,
            BenchNicFlipUnderlay UnderlayA,
            BenchNicFlipUnderlay UnderlayB,
            FlipPeerNode NodeA,
            FlipPeerNode NodeB,
            ResettableContentStore StoreA,
            ResettableContentStore StoreB,
            FlipSession SessionAToB,
            VirtualNetworkClock NetClock,
            SigningKeyPair Signer,
            byte[] StorageKey,
            RegionImage[] Images,
            MergeChoice[] Merges) : IDisposable
        {
            public void Dispose()
            {
                NodeA.Dispose();
                NodeB.Dispose();
                UnderlayA.Dispose();
                UnderlayB.Dispose();
                BusA.DetachPeripheral(NicDevA);
                BusB.DetachPeripheral(NicDevB);
            }
        }

        private readonly List<BenchState> _states = [];

        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "os-int-cluster-persistence-checkpoint",
            BaseSize: 8,
            WarmupIterations: 4,
            MeasuredIterations: 9);

        public object Prepare(int size)
        {
            var netClock = new VirtualNetworkClock(10_000);
            var rng = new DeterministicNetworkRng(0x5100UL + (ulong)size);
            var vswitch = new VirtualSwitchBackend();

            PeripheralBus? busA = null;
            PeripheralBus? busB = null;
            uint nicDevA = 0;
            uint nicDevB = 0;
            BenchNicFlipUnderlay? underlayA = null;
            BenchNicFlipUnderlay? underlayB = null;
            FlipPeerNode? nodeA = null;
            FlipPeerNode? nodeB = null;
            try
            {
                var clockA = new ClockEdgeActor();
                busA = new PeripheralBus(new ActorDirectory(), clockA, enableReplayRecording: false);
                var nicA = new NicEdgeActor(busA.Directory.AllocatePeripheralActorId(), 0x0000_9001_0000_0001UL, busA.Buffers, clockA, vswitch, edgeTileId: 0, maxCredits: 1024);
                (nicDevA, var nicCapA) = AttachAndClaim(busA, nicA);
                underlayA = new BenchNicFlipUnderlay(busA, nicCapA, sinkActorId: 84_001);

                var clockB = new ClockEdgeActor();
                busB = new PeripheralBus(new ActorDirectory(), clockB, enableReplayRecording: false);
                var nicB = new NicEdgeActor(busB.Directory.AllocatePeripheralActorId(), 0x0000_9001_0000_0002UL, busB.Buffers, clockB, vswitch, edgeTileId: 1, maxCredits: 1024);
                (nicDevB, var nicCapB) = AttachAndClaim(busB, nicB);
                underlayB = new BenchNicFlipUnderlay(busB, nicCapB, sinkActorId: 84_002);

                var storeA = new ResettableContentStore(initialCapacity: Math.Max(64, size * 4));
                var storeB = new ResettableContentStore(initialCapacity: Math.Max(64, size * 4));
                var signer = SigningKeyPair.Generate(SigAlg.Ed25519);
                nodeA = new FlipPeerNode(underlayA, signer, storeA, netClock, rng);
                nodeB = new FlipPeerNode(underlayB, SigningKeyPair.Generate(SigAlg.Ed25519), storeB, netClock, rng);
                var session = nodeA.ConnectAsync(underlayB.LocalEndpoint).GetAwaiter().GetResult();

                var key = new byte[ReadCap.KeyByteLength];
                key[0] = 0x42;

                var images = new RegionImage[size];
                var merges = new MergeChoice[size];
                Span<byte> seedBuf = stackalloc byte[8];
                for (var i = 0; i < size; i++)
                {
                    images[i] = CreateBenchRegionImage((byte)(i % RegionsPerCompartment), seed: i + 1, slotCount: 4);
                    BinaryPrimitives.WriteInt64LittleEndian(seedBuf, i + 1);
                    merges[i] = new MergeChoice((uint)(i + 1), (ulong)(i + 1), 1u, ContentHash.ComputeSha256(seedBuf));
                }

                var state = new BenchState(busA, nicDevA, busB, nicDevB, underlayA, underlayB, nodeA, nodeB, storeA, storeB, session, netClock, signer, key, images, merges);
                _states.Add(state);

                busA = null;
                busB = null;
                underlayA = null;
                underlayB = null;
                nodeA = null;
                nodeB = null;
                return state;
            }
            finally
            {
                nodeB?.Dispose();
                nodeA?.Dispose();
                underlayB?.Dispose();
                underlayA?.Dispose();
                if (busB is not null && nicDevB != 0)
                {
                    busB.DetachPeripheral(nicDevB);
                }

                if (busA is not null && nicDevA != 0)
                {
                    busA.DetachPeripheral(nicDevA);
                }
            }
        }

        public long Run(int size, object? state)
        {
            var s = (BenchState)state!;
            s.StoreA.Reset();
            s.StoreB.Reset();

            var compCount = size / RegionsPerCompartment;
            var regionStore = new TieredRegionStore(
                s.StoreA,
                new PinSet(),
                new SignedRootTable(),
                s.NodeA,
                cacheConfig: new TieredCacheConfig(T1RamMaxBytes: 64 * 1024, T2DiskUnpinnedMaxBytes: 128 * 1024),
                clock: s.NetClock);
            var pager = new ChipMemPager(t1RamMaxBytes: 64 * 1024);
            var delta = new DeltaJournal(maxBytes: 64 * 1024);
            var persistence = new PersistenceManager(pager, regionStore, delta, s.Signer);

            long checksum = 0;
            FlipSession[] peers = [s.SessionAToB];
            for (var c = 0; c < compCount; c++)
            {
                var compId = (ulong)(c + 1);
                persistence.RegisterCompartment(new PersistentCompartmentConfig(
                    CompartmentId: compId,
                    CodeBundleHash: ContentHash.Zero,
                    MaxNodeSlots: 128,
                    StorageKey: s.StorageKey,
                    Signer: s.Signer,
                    NamespaceTag: (uint)compId,
                    EncryptRegions: true));

                var baseIdx = c * RegionsPerCompartment;
                for (byte r = 0; r < RegionsPerCompartment; r++)
                {
                    pager.RegisterRegion(compId, r, 0, 4, PinClass.ReplicatedNet, isResidentT0: true, isDirty: true, liveImage: s.Images[baseIdx + r], targetReplicationFactor: 2);
                    delta.AppendMergeChoice(compId, s.Merges[baseIdx + r]);
                }

                var recoveredDelta = delta.ReadAndRecover(compId, afterSeq: 0, truncateTornTail: false);
                var chk = persistence.TriggerCheckpointAsync(compId, replicateToT3: true, replicationPeers: peers).GetAwaiter().GetResult();
                checksum += chk.Value!.DirtyRegionCount + recoveredDelta.Value!.Records.Length;
            }

            return checksum + s.StoreB.Count;
        }

        public void Dispose()
        {
            for (var i = 0; i < _states.Count; i++)
            {
                _states[i].Dispose();
            }

            _states.Clear();
        }
    }

    /// <summary>
    /// 3. Scaling PQ voucher issuance/redemption and <see cref="MicropaymentStorageQuotaPolicy"/>-gated T3
    /// storage replication across nodes over real <see cref="VirtualSwitchBackend"/> + <see cref="NicEdgeActor"/>.
    /// </summary>
    private sealed class IdentityPaymentQuotaSyncBenchmark : IScalingBenchmark, IDisposable
    {
        private sealed record BenchState(
            PeripheralBus BusA,
            uint NicDevA,
            PeripheralBus BusB,
            uint NicDevB,
            BenchNicFlipUnderlay UnderlayA,
            BenchNicFlipUnderlay UnderlayB,
            FlipPeerNode NodeA,
            FlipPeerNode NodeB,
            ResettableContentStore StoreB,
            SwappableQuotaPolicy QuotaHolder,
            FlipSession SessionAToB,
            VirtualNetworkClock NetClock,
            IdentityService Identity,
            PrincipalId PayerId,
            PrincipalId ProviderId,
            PriceQuote StorageQuote,
            HermjollObject[] Objects,
            byte[] ChannelNonce) : IDisposable
        {
            public void Dispose()
            {
                NodeA.Dispose();
                NodeB.Dispose();
                UnderlayA.Dispose();
                UnderlayB.Dispose();
                BusA.DetachPeripheral(NicDevA);
                BusB.DetachPeripheral(NicDevB);
                Identity.Dispose();
            }
        }

        private readonly List<BenchState> _states = [];

        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "os-int-identity-payment-quota-sync",
            BaseSize: 16,
            WarmupIterations: 4,
            MeasuredIterations: 9);

        public object Prepare(int size)
        {
            var netClock = new VirtualNetworkClock(10_000);
            var rng = new DeterministicNetworkRng(0x6200UL + (ulong)size);
            var vswitch = new VirtualSwitchBackend();

            IdentityService? identity = null;
            PeripheralBus? busA = null;
            PeripheralBus? busB = null;
            uint nicDevA = 0;
            uint nicDevB = 0;
            BenchNicFlipUnderlay? underlayA = null;
            BenchNicFlipUnderlay? underlayB = null;
            FlipPeerNode? nodeA = null;
            FlipPeerNode? nodeB = null;
            try
            {
                // Unlock Argon2id local vault strictly inside Prepare so Run() measures pure size-proportional work!
                identity = new IdentityService(netClock, rng);
                var pass = "bench-id-pay-pass"u8;
                var (owner, _) = identity.InitializeLocalVault(pass, Argon2IdParameters.FastInteractive);
                identity.UnlockDeviceVault(AuthFactorKind.Passphrase, pass, owner);

                var dom = identity.CreateDomain(autoIntroPolicy: AutoIntroPolicy.Deny, sigAlg: SigAlg.Ed25519, vaultOwner: owner).Value!.DomainId;
                var payer = identity.CreatePersona(dom, sigAlg: SigAlg.Ed25519, vaultOwner: owner).Value!.PersonaId;
                var provider = identity.CreatePersona(dom, sigAlg: SigAlg.Ed25519, vaultOwner: owner).Value!.PersonaId;

                var tmpPayments = new PaymentService(identity, new InMemorySettlementAdapter(disputeWindowTicks: 0), netClock, rng);
                var quote = tmpPayments.CreateSignedPriceQuote(
                    provider,
                    MeteredResourceKind.StoragePinEpoch,
                    CurrencyIds.EnergyCredit,
                    unitSize: 1024,
                    pricePerUnitMicrounits: 20,
                    validUntilTicks: 500_000_000,
                    vaultOwner: owner).Value!;

                var clockA = new ClockEdgeActor();
                busA = new PeripheralBus(new ActorDirectory(), clockA, enableReplayRecording: false);
                var nicA = new NicEdgeActor(busA.Directory.AllocatePeripheralActorId(), 0x0000_9002_0000_0001UL, busA.Buffers, clockA, vswitch, edgeTileId: 0, maxCredits: 1024);
                (nicDevA, var nicCapA) = AttachAndClaim(busA, nicA);
                underlayA = new BenchNicFlipUnderlay(busA, nicCapA, sinkActorId: 85_001);

                var clockB = new ClockEdgeActor();
                busB = new PeripheralBus(new ActorDirectory(), clockB, enableReplayRecording: false);
                var nicB = new NicEdgeActor(busB.Directory.AllocatePeripheralActorId(), 0x0000_9002_0000_0002UL, busB.Buffers, clockB, vswitch, edgeTileId: 1, maxCredits: 1024);
                (nicDevB, var nicCapB) = AttachAndClaim(busB, nicB);
                underlayB = new BenchNicFlipUnderlay(busB, nicCapB, sinkActorId: 85_002);

                var storeA = new InMemoryContentStore();
                var storeB = new ResettableContentStore(initialCapacity: Math.Max(64, size * 2));
                var quotaHolder = new SwappableQuotaPolicy();

                nodeA = new FlipPeerNode(underlayA, SigningKeyPair.Generate(SigAlg.Ed25519), storeA, netClock, rng);
                nodeB = new FlipPeerNode(underlayB, SigningKeyPair.Generate(SigAlg.Ed25519), storeB, netClock, rng, quotaPolicy: quotaHolder);
                var session = nodeA.ConnectAsync(underlayB.LocalEndpoint).GetAwaiter().GetResult();

                var objects = new HermjollObject[size];
                var buf = new byte[512];
                for (var i = 0; i < size; i++)
                {
                    rng.Fill(buf);
                    objects[i] = HermjollObject.CreateRawLeaf(buf);
                }

                var nonce = new byte[16];
                nonce[0] = 0x33;

                var state = new BenchState(busA, nicDevA, busB, nicDevB, underlayA, underlayB, nodeA, nodeB, storeB, quotaHolder, session, netClock, identity, payer, provider, quote, objects, nonce);
                _states.Add(state);

                identity = null;
                busA = null;
                busB = null;
                underlayA = null;
                underlayB = null;
                nodeA = null;
                nodeB = null;
                return state;
            }
            finally
            {
                nodeB?.Dispose();
                nodeA?.Dispose();
                underlayB?.Dispose();
                underlayA?.Dispose();
                if (busB is not null && nicDevB != 0)
                {
                    busB.DetachPeripheral(nicDevB);
                }

                if (busA is not null && nicDevA != 0)
                {
                    busA.DetachPeripheral(nicDevA);
                }

                identity?.Dispose();
            }
        }

        public long Run(int size, object? state)
        {
            var s = (BenchState)state!;
            s.StoreB.Reset();

            var deposit = (ulong)size * 100UL;
            var adapter = new InMemorySettlementAdapter(disputeWindowTicks: 0);
            adapter.FundAccount(s.PayerId, CurrencyIds.EnergyCredit, deposit);
            var payments = new PaymentService(s.Identity, adapter, s.NetClock);
            var policy = new MicropaymentStorageQuotaPolicy(s.ProviderId, s.Identity, payments, s.StorageQuote);
            s.QuotaHolder.Inner = policy;

            var chan = payments.OpenChannel(s.PayerId, s.ProviderId, CurrencyIds.EnergyCredit, deposit, 500_000_000, s.ChannelNonce).Value!;
            var (payCap, _) = payments.MintPaymentCap(s.PayerId, CurrencyIds.EnergyCredit, deposit).Value;

            long checksum = 0;
            for (var i = 0; i < size; i++)
            {
                var obj = s.Objects[i];
                var v = payments.AuthorizeSpend(payCap, chan.ChannelId, s.StorageQuote, units: 1, obj.Hash).Value!;
                var pushRes = s.NodeA.PushBlockAsync(s.SessionAToB, obj, requestedLeaseTicks: 60_000, paymentToken: v.Encode()).GetAwaiter().GetResult();
                if (pushRes.Decision == QuotaDecisionKind.Allow && pushRes.Receipt is not null)
                {
                    checksum += pushRes.Receipt.ByteSize;
                }
            }

            return checksum + s.StoreB.Count;
        }

        public void Dispose()
        {
            for (var i = 0; i < _states.Count; i++)
            {
                _states[i].Dispose();
            }

            _states.Clear();
        }
    }

    /// <summary>
    /// 4. Scaling attenuated capabilities across nested membranes + O(1) atomic cascade revocation and confinement checks.
    /// </summary>
    private sealed class MembraneRevocationCascadeBenchmark : IScalingBenchmark
    {
        private const int GroupSize = 8;

        private sealed record BenchState(
            ActorDirectory Actors,
            OsCap[] BaseCaps,
            ImmutableArray<Caveat> Caveats);

        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "os-int-membrane-revocation-cascade",
            BaseSize: 32,
            WarmupIterations: 5,
            MeasuredIterations: 11);

        public object Prepare(int size)
        {
            var actors = new ActorDirectory();
            var baseCaps = new OsCap[size];
            for (var i = 0; i < size; i++)
            {
                var actorId = (uint)(20_000 + i);
                actors.RegisterActor(actorId, hostTileId: 0, initialGeneration: 1);
                var tok = new CapabilityToken(actorId, 1, CapPermissions.All, IsCapabilityTagged: true);
                baseCaps[i] = OsCap.FromHardware(tok, OsResourceKind.Actor, $"Svc-{i}");
            }

            var caveats = ImmutableArray.Create(
                Caveat.CreateNotAfter(1_000_000UL),
                Caveat.CreateMaxUses(4UL));

            return new BenchState(actors, baseCaps, caveats);
        }

        public long Run(int size, object? state)
        {
            var s = (BenchState)state!;
            var table = new CapabilityTable(s.Actors);
            var ctx = new CaveatEvaluationContext(ClockTicks: 100);
            var groupCount = size / GroupSize;
            Span<uint> groupHandles = stackalloc uint[GroupSize];
            long checksum = 0;

            for (var g = 0; g < groupCount; g++)
            {
                var baseIdx = g * GroupSize;
                for (var k = 0; k < GroupSize; k++)
                {
                    var rootH = table.Insert(s.BaseCaps[baseIdx + k]);
                    var atten = table.Attenuate(rootH, CapPermissions.Send | CapPermissions.Read | CapPermissions.Attenuate, s.Caveats);
                    groupHandles[k] = atten.Value.AttenuatedHandle;
                }

                // Nest outer membrane -> inner membrane wrapping all 8 attenuated capabilities.
                var outer = table.WrapInMembrane(groupHandles);
                var inner = table.WrapInMembrane(outer.Value.WrappedHandles);

                for (var k = 0; k < GroupSize; k++)
                {
                    if (table.Authorize(inner.Value.WrappedHandles[k], CapPermissions.Send, ctx) == CapErrorCodes.None)
                    {
                        checksum++;
                    }
                }

                // Single atomic O(1) outer revocation cascades through inner membrane to all 8 capabilities!
                outer.Value.RevokeHandle.Revoke();

                for (var k = 0; k < GroupSize; k++)
                {
                    if (table.Authorize(inner.Value.WrappedHandles[k], CapPermissions.Send, ctx) == CapErrorCodes.Revoked)
                    {
                        checksum++;
                    }
                }
            }

            return checksum;
        }
    }
}
