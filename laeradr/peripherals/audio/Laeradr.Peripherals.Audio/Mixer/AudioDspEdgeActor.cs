using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using Laeradr.Isa.Model;
using Laeradr.Peripherals.Audio.Core;
using Laeradr.Peripherals.Bus;
using Laeradr.Simulator.Observability;
using Laeradr.Simulator.Tile;

namespace Laeradr.Peripherals.Audio.Mixer;

/// <summary>
/// Headless Audio DSP Edge-Tile Actor (<c>DeviceKind = 0x0007</c>, SPEC-HARDWARE-AUDIO-DSP).
/// Implements deterministic acyclic <c>M -&gt; N</c> audio mixing, smooth gain/pan/mute ramping,
/// 3D spatialization, BIBO-validated per-bus biquad EQ &amp; compressor, mandatory output safety
/// soft-limiter, linear <see cref="BufferCap"/> streaming rings, programmatic <c>AudioTapCap</c>
/// raw/metering taps, credit-gated event streams, and fail-closed hot-unplug / reset.
/// </summary>
public sealed class AudioDspEdgeActor : IPeripheralEdgeActor
{
    private const float Sqrt2 = 1.41421356f;

    private sealed class QueuedAudioBuffer
    {
        public QueuedAudioBuffer(
            ulong ticketId,
            AudioBufferSubmission submission,
            byte[] backingBytes,
            HardwarePromise<AudioBufferResult> promise)
        {
            TicketId = ticketId;
            Submission = submission;
            BackingBytes = backingBytes;
            Promise = promise;
        }

        public ulong TicketId { get; }

        public AudioBufferSubmission Submission { get; }

        public byte[] BackingBytes { get; }

        public HardwarePromise<AudioBufferResult> Promise { get; }

        public uint CurrentFrameOffset { get; set; }

        public AudioBufferStatusFlags AccumulatedFlags { get; set; }
    }

    private sealed class AudioNodeState
    {
        public AudioNodeState(
            uint nodeId,
            uint generation,
            AudioNodeKind kind,
            byte channelCount,
            SampleFormat sampleFormat,
            uint endpointOrTargetId,
            TapPoint tapPoint,
            byte queueDepth,
            AudioNodeFlags flags)
        {
            NodeId = nodeId;
            Generation = generation;
            Kind = kind;
            ChannelCount = channelCount;
            SampleFormat = sampleFormat;
            EndpointOrTargetId = endpointOrTargetId;
            TapPoint = tapPoint;
            QueueDepth = queueDepth;
            Flags = flags;

            if (kind != AudioNodeKind.TapNode)
            {
                PlanarBuffer = CreatePlanar(channelCount, AudioDspConstants.MaxQuantumFrames);
                LastSamples = new float[channelCount];
            }

            if (kind is AudioNodeKind.MixBus or AudioNodeKind.OutputBus)
            {
                FxStrip = new BusFxStrip();
            }
        }

        public uint NodeId { get; }

        public uint Generation { get; }

        public AudioNodeKind Kind { get; }

        public byte ChannelCount { get; }

        public SampleFormat SampleFormat { get; }

        public uint EndpointOrTargetId { get; }

        public TapPoint TapPoint { get; }

        public byte QueueDepth { get; }

        public AudioNodeFlags Flags { get; }

        public float[][]? PlanarBuffer { get; }

        public float[]? LastSamples { get; }

        public BusFxStrip? FxStrip { get; }

        public Queue<QueuedAudioBuffer> BufferQueue { get; } = new();

        public uint DroppedQuantaSinceLast { get; set; }

        public bool WasActive { get; set; }

        public bool LimiterEngagedLastQuantum { get; set; }

        public bool MeteringEnabled { get; set; }

        public ushort MeteringIntervalQuanta { get; set; }

        public bool MeteringIncludeSpectrum { get; set; }

        public ushort MeteringCountdown { get; set; }

        public bool HasPendingMeter { get; set; }

        public AudioMeterEvent PendingMeter { get; set; }

        public CreditSubscriptionStream? ScopedMeterSubscription { get; set; }

        public bool HasPendingScopedMeter { get; set; }

        public AudioMeterEvent PendingScopedMeter { get; set; }

        public AudioRouteState[] IncomingRoutes { get; set; } = [];

        public AudioNodeState[] PreFaderTaps { get; set; } = [];

        public AudioNodeState[] PostFaderTaps { get; set; } = [];

        public AudioNodeState[] PostLimiterTaps { get; set; } = [];

        public bool HasActiveOutgoingRoutes { get; set; }
    }

    private sealed class AudioRouteState
    {
        public AudioRouteState(
            uint routeId,
            uint generation,
            AudioNodeState src,
            AudioNodeState dst,
            float gainLinear,
            float pan,
            ushort rampFrames,
            SpatialMode spatialMode,
            bool muted)
        {
            RouteId = routeId;
            Generation = generation;
            Src = src;
            Dst = dst;
            TargetGain = gainLinear;
            CurrentGain = muted ? 0.0f : gainLinear;
            TargetPan = pan;
            CurrentPan = pan;
            RampRemainingFrames = rampFrames;
            SpatialMode = spatialMode;
            Muted = muted;
            SpatialSource = SpatialSourceParams.Default;
        }

        public uint RouteId { get; }

        public uint Generation { get; set; }

        public AudioNodeState Src { get; }

        public AudioNodeState Dst { get; }

        public float TargetGain { get; set; }

        public float CurrentGain { get; set; }

        public float TargetPan { get; set; }

        public float CurrentPan { get; set; }

        public int RampRemainingFrames { get; set; }

        public SpatialMode SpatialMode { get; set; }

        public bool Muted { get; set; }

        public bool Removing { get; set; }

        public SpatialSourceParams SpatialSource { get; set; }

        public AudioSpatialPanner? SpatialPanner { get; set; }
    }

    private readonly record struct StreamPush(
        CreditSubscriptionStream Stream,
        CreditSubscriptionStream.ReservedPush Push);

    private readonly record struct XRunKey(uint NodeId, XRunKind Kind) : IComparable<XRunKey>
    {
        public int CompareTo(XRunKey other)
        {
            var cmp = NodeId.CompareTo(other.NodeId);
            return cmp != 0 ? cmp : ((int)Kind).CompareTo((int)other.Kind);
        }
    }

    private sealed class PendingXRunState
    {
        public bool HasPending { get; set; }

        public ulong QuantumSeq { get; set; }

        public ulong ClockTicks { get; set; }

        public ulong AccumulatedCount { get; set; }
    }

    private sealed class PendingEndpointEventState
    {
        public bool HasPending { get; set; }

        public ushort EventTag { get; set; }

        public byte[]? Payload { get; set; }
    }

    private readonly Lock _sync = new();
    private readonly BufferCapTable _buffers;
    private readonly ClockEdgeActor _clock;
    private readonly IAudioHostBackend _backend;
    private readonly CreditSubscriptionStream _subscription;
    private readonly AudioMeterAnalyzer _meterAnalyzer;

    private readonly Dictionary<uint, AudioNodeState> _nodes = [];
    private readonly Dictionary<uint, uint> _nodeGenerations = [];
    private readonly Dictionary<(uint Src, uint Dst), AudioRouteState> _routes = [];
    private readonly Dictionary<ulong, HardwarePromise<AudioBufferResult>> _promisesByTicket = [];
    private readonly SortedDictionary<XRunKey, PendingXRunState> _pendingXRuns = [];
    private readonly SortedDictionary<uint, PendingEndpointEventState> _pendingEndpointEvents = [];
    private readonly List<AudioRouteState> _routesToDetachScratch = [];

    // Pre-computed topological / ordered evaluation arrays (rebuilt only on topology changes -> 0 alloc in ProcessQuantum).
    private AudioNodeState[] _inputNodes = [];
    private AudioNodeState[] _captureNodes = [];
    private AudioNodeState[] _topoBusNodes = [];
    private AudioNodeState[] _meteredNodes = [];

    private Func<CapabilityToken, PushedHardwareEvent, ushort>? _deliverCallback;

    private uint _sampleRateHz = AudioDspConstants.DefaultSampleRateHz;
    private ushort _quantumFrames = AudioDspConstants.DefaultQuantumFrames;
    private ushort _limiterCeilingMilli = AudioDspConstants.DefaultLimiterCeilingMilli;
    private ListenerPose _listenerPose = ListenerPose.Default;

    private uint _nextNodeId = 1;
    private uint _nextRouteId = 1;
    private ulong _nextTicketId = 1;

    private ulong _quantumSeq;
    private ulong _sampleFrameIndex;
    private ulong _quantaProcessed;
    private ulong _samplesProcessed;
    private ulong _underrunCount;
    private ulong _overrunCount;
    private ulong _sanitizedSamples;
    private ulong _limiterEngagements;

    private bool _hasPendingQuantumTick;
    private QuantumTickEvent _pendingQuantumTick;

    public AudioDspEdgeActor(
        uint actorId,
        BufferCapTable buffers,
        ClockEdgeActor clock,
        IAudioHostBackend backend,
        ushort edgeTileId = 0,
        string name = "AudioDsp0",
        AudioDspFeatureFlags features = AudioDspFeatureFlags.SupportsCapture
            | AudioDspFeatureFlags.SupportsSpatial3D
            | AudioDspFeatureFlags.SupportsBusFx
            | AudioDspFeatureFlags.SupportsPcmConversion
            | AudioDspFeatureFlags.SupportsInlineSpectrum
            | AudioDspFeatureFlags.SupportsHotplugEndpoints
            | AudioDspFeatureFlags.VirtualBackend,
        ushort maxInputs = AudioDspConstants.DefaultMaxInputs,
        ushort maxCaptures = AudioDspConstants.DefaultMaxCaptures,
        ushort maxMixBuses = AudioDspConstants.DefaultMaxMixBuses,
        ushort maxOutputs = AudioDspConstants.DefaultMaxOutputs,
        ushort maxTaps = AudioDspConstants.DefaultMaxTaps,
        ushort maxRoutes = AudioDspConstants.DefaultMaxRoutes,
        ushort maxQueueDepth = AudioDspConstants.MaxQueueDepth,
        ulong maxBufferBytes = AudioDspConstants.DefaultMaxBufferBytes,
        bool isHotPluggable = true,
        uint maxCredits = AudioDspConstants.DefaultMaxCredits)
    {
        ArgumentNullException.ThrowIfNull(buffers);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(backend);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxQueueDepth, AudioDspConstants.MinQueueDepth);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxQueueDepth, AudioDspConstants.MaxQueueDepth);

        ActorId = actorId;
        EdgeTileId = edgeTileId;
        Name = name;
        _buffers = buffers;
        _clock = clock;
        _backend = backend;
        Features = features;
        MaxInputs = maxInputs;
        MaxCaptures = maxCaptures;
        MaxMixBuses = maxMixBuses;
        MaxOutputs = maxOutputs;
        MaxTaps = maxTaps;
        MaxRoutes = maxRoutes;
        MaxQueueDepth = maxQueueDepth;
        MaxBufferBytes = maxBufferBytes;
        IsHotPluggable = isHotPluggable;

        _meterAnalyzer = new AudioMeterAnalyzer(_sampleRateHz);
        _subscription = new CreditSubscriptionStream(
            AudioStreamMask.All,
            maxCredits,
            isExclusive: false,
            ZeroCreditPolicy.Coalesce);
    }

    public uint ActorId { get; }

    public ushort EdgeTileId { get; }

    public string Name { get; }

    public DeviceKind DeviceKind => DeviceKind.AudioDsp;

    public AudioDspFeatureFlags Features { get; }

    public uint DescriptorFlags => (uint)Features;

    public bool IsHotPluggable { get; }

    public uint Revision => 1;

    public ulong MaxBufferBytes { get; }

    public uint DeviceId { get; set; }

    public uint Generation { get; set; } = 1;

    public DeviceState State { get; set; } = DeviceState.Unclaimed;

    public ushort MaxInputs { get; }

    public ushort MaxCaptures { get; }

    public ushort MaxMixBuses { get; }

    public ushort MaxOutputs { get; }

    public ushort MaxTaps { get; }

    public ushort MaxRoutes { get; }

    public ushort MaxQueueDepth { get; }

    public uint SampleRateHz => _sampleRateHz;

    public ushort QuantumFrames => _quantumFrames;

    public ushort LimiterCeilingMilli => _limiterCeilingMilli;

    public ulong QuantumSequence => _quantumSeq;

    public ulong SampleFrameIndex => _sampleFrameIndex;

    public CreditSubscriptionStream Subscription => _subscription;

    public int InFlightPromiseCount
    {
        get
        {
            lock (_sync)
            {
                return _promisesByTicket.Count;
            }
        }
    }

    public DspStats StatsSnapshot
    {
        get
        {
            lock (_sync)
            {
                return new DspStats(
                    _quantaProcessed,
                    _samplesProcessed,
                    _underrunCount,
                    _overrunCount,
                    _sanitizedSamples,
                    _limiterEngagements,
                    (uint)_nodes.Count,
                    (uint)_routes.Count);
            }
        }
    }

    public void AttachEventDelivery(Func<CapabilityToken, PushedHardwareEvent, ushort>? deliverCallback) =>
        _deliverCallback = deliverCallback;

    public bool TryGetBufferPromise(ulong ticketId, out HardwarePromise<AudioBufferResult>? promise)
    {
        lock (_sync)
        {
            return _promisesByTicket.TryGetValue(ticketId, out promise);
        }
    }

    /// <summary>
    /// O(1) validation helper used by attenuated node-scoped capabilities
    /// (<see cref="AudioInputCap"/>, <see cref="AudioCaptureCap"/>, <see cref="AudioTapCap"/>).
    /// </summary>
    public bool IsNodeGenerationValid(uint nodeId, uint generation, AudioNodeKind expectedKind)
    {
        lock (_sync)
        {
            return State != DeviceState.Detached
                && _nodes.TryGetValue(nodeId, out var node)
                && node.Generation == generation
                && node.Kind == expectedKind;
        }
    }

    /// <summary>
    /// Computes a deterministic SHA-256 hash over a node's most recently rendered planar quantum buffer.
    /// </summary>
    public bool TryComputeNodePlanarSha256(uint nodeId, out ContentHash hash)
    {
        lock (_sync)
        {
            if (!_nodes.TryGetValue(nodeId, out var node) || node.PlanarBuffer is null)
            {
                hash = default;
                return false;
            }

            var frames = _quantumFrames;
            var raw = new byte[node.ChannelCount * frames * 4];
            var offset = 0;
            for (var ch = 0; ch < node.ChannelCount; ch++)
            {
                var buf = node.PlanarBuffer[ch];
                for (var f = 0; f < frames; f++)
                {
                    BinaryPrimitives.WriteSingleLittleEndian(raw.AsSpan(offset, 4), buf[f]);
                    offset += 4;
                }
            }

            hash = ContentHash.ComputeSha256(raw);
            return true;
        }
    }

    public CapPermissions? GetRequiredPermissions(ulong commandOrTag) => commandOrTag switch
    {
        AudioDspCommand.GetDspInfo => CapPermissions.Send | CapPermissions.Read,
        AudioDspCommand.ListEndpoints => CapPermissions.Send | CapPermissions.Read,
        AudioDspCommand.ConfigureDsp => CapPermissions.Send | CapPermissions.Admin,
        AudioDspCommand.AllocAudioBuffer => CapPermissions.Send | CapPermissions.Write,
        AudioDspCommand.FreeAudioBuffer => CapPermissions.Send | CapPermissions.Write,
        AudioDspCommand.CreateNode => CapPermissions.Send | CapPermissions.Admin,
        AudioDspCommand.DestroyNode => CapPermissions.Send | CapPermissions.Admin,
        AudioDspCommand.SetRoute => CapPermissions.Send | CapPermissions.Admin,
        AudioDspCommand.RemoveRoute => CapPermissions.Send | CapPermissions.Admin,
        AudioDspCommand.SetSpatialSource => CapPermissions.Send | CapPermissions.Write,
        AudioDspCommand.SetListenerPose => CapPermissions.Send | CapPermissions.Write,
        AudioDspCommand.SetBusFx => CapPermissions.Send | CapPermissions.Admin,
        AudioDspCommand.SubmitInputBuffer => CapPermissions.Send | CapPermissions.Write,
        AudioDspCommand.PostCaptureBuffer => CapPermissions.Send | CapPermissions.Write,
        AudioDspCommand.PostTapBuffer => CapPermissions.Send | CapPermissions.Write,
        AudioDspCommand.ConfigureMetering => CapPermissions.Send | CapPermissions.Receive,
        AudioDspCommand.GetDspStats => CapPermissions.Send | CapPermissions.Read,
        PeripheralCommandIds.Subscribe => CapPermissions.Send | CapPermissions.Receive,
        PeripheralCommandIds.GrantCredits => CapPermissions.Send | CapPermissions.Receive,
        PeripheralCommandIds.Unsubscribe => CapPermissions.Send | CapPermissions.Receive,
        _ => null,
    };

    public EdgeIoResponse HandleMessage(EdgeIoRequest request)
    {
        switch (request.CommandOrTag)
        {
            case AudioDspCommand.GetDspInfo:
                return HandleGetDspInfo();

            case AudioDspCommand.ListEndpoints:
                return HandleListEndpoints();

            case AudioDspCommand.ConfigureDsp:
                return HandleConfigureDsp(request.Payload.Span);

            case AudioDspCommand.AllocAudioBuffer:
                return HandleAllocAudioBuffer(request.Payload.Span);

            case AudioDspCommand.FreeAudioBuffer:
                return HandleFreeAudioBuffer(request.Payload.Span);

            case AudioDspCommand.CreateNode:
                return HandleCreateNode(request.Payload.Span);

            case AudioDspCommand.DestroyNode:
                return HandleDestroyNode(request.Argument);

            case AudioDspCommand.SetRoute:
                return HandleSetRoute(request.Payload.Span);

            case AudioDspCommand.RemoveRoute:
                return HandleRemoveRoute(request.Payload.Span);

            case AudioDspCommand.SetSpatialSource:
                return HandleSetSpatialSource(request.Payload.Span);

            case AudioDspCommand.SetListenerPose:
                return HandleSetListenerPose(request.Payload.Span);

            case AudioDspCommand.SetBusFx:
                return HandleSetBusFx(request.Payload.Span);

            case AudioDspCommand.SubmitInputBuffer:
                return HandleEnqueueBuffer(request.Payload.Span, AudioNodeKind.InputStream);

            case AudioDspCommand.PostCaptureBuffer:
                return HandleEnqueueBuffer(request.Payload.Span, AudioNodeKind.CaptureStream);

            case AudioDspCommand.PostTapBuffer:
                return HandleEnqueueBuffer(request.Payload.Span, AudioNodeKind.TapNode);

            case AudioDspCommand.ConfigureMetering:
                return HandleConfigureMetering(request.Payload.Span);

            case AudioDspCommand.GetDspStats:
                {
                    var stats = StatsSnapshot;
                    return EdgeIoResponse.OkScalar(stats.QuantaProcessed, stats.Encode());
                }

            case PeripheralCommandIds.Subscribe:
                {
                    lock (_sync)
                    {
                        if (!_subscription.TrySubscribe(request.Argument, request.Payload.Span, out var subId, out var err))
                        {
                            return EdgeIoResponse.Fail(err);
                        }

                        // Clear any stale 0-credit coalesced state from a prior subscription so a replacement
                        // subscriber with initialCredits > 0 is never wedged behind old pending flags.
                        _hasPendingQuantumTick = false;
                        _pendingEndpointEvents.Clear();
                        _pendingXRuns.Clear();
                        foreach (var node in _nodes.Values)
                        {
                            node.HasPendingMeter = false;
                        }

                        var bytes = new byte[8];
                        BinaryPrimitives.WriteUInt64LittleEndian(bytes, subId);
                        return EdgeIoResponse.OkScalar(subId, bytes);
                    }
                }

            case PeripheralCommandIds.GrantCredits:
                return HandleGrantCredits(request.Argument);

            case PeripheralCommandIds.Unsubscribe:
                return HandleUnsubscribe(request.Argument);

            default:
                return EdgeIoResponse.Fail(HardwareErrorCodes.ContractViolation);
        }
    }

    /// <summary>
    /// Simulates physical jack plug/unplug on a fixed onboard DSP controller
    /// (<see cref="AudioDspFeatureFlags.SupportsHotplugEndpoints"/>), emitting or coalescing
    /// <c>EndpointConnected</c> / <c>EndpointDisconnected</c> on Stream Bit 2 while keeping the DSP alive.
    /// </summary>
    public bool NotifyEndpointConnectionChanged(uint endpointId, bool connected, ushort reason = 0)
    {
        if (!Features.HasFlag(AudioDspFeatureFlags.SupportsHotplugEndpoints))
        {
            return false;
        }

        CreditSubscriptionStream.ReservedPush? reserved = null;
        ushort tag;
        byte[] payload;

        lock (_sync)
        {
            if (State == DeviceState.Detached)
            {
                return false;
            }

            if (!_backend.TrySetEndpointConnected(endpointId, connected, out var desc))
            {
                return false;
            }

            var ticks = _clock.CurrentTicks;
            if (connected)
            {
                tag = AudioEventTag.EndpointConnected;
                var updatedDesc = desc with { Connected = true };
                payload = new EndpointConnectedEvent(ticks, updatedDesc).Encode();
            }
            else
            {
                uint affected = 0;
                foreach (var node in _nodes.Values)
                {
                    if ((node.Kind is AudioNodeKind.OutputBus or AudioNodeKind.CaptureStream)
                        && node.EndpointOrTargetId == endpointId)
                    {
                        affected++;
                    }
                }

                tag = AudioEventTag.EndpointDisconnected;
                payload = new EndpointDisconnectedEvent(ticks, endpointId, reason, affected).Encode();
            }

            if (!_subscription.IsStreamActive(AudioStreamMask.EndpointEvents))
            {
                return true;
            }

            if (!_pendingEndpointEvents.TryGetValue(endpointId, out var pending))
            {
                pending = new PendingEndpointEventState();
                _pendingEndpointEvents[endpointId] = pending;
            }

            if (_subscription.Credits == 0 || pending.HasPending)
            {
                pending.HasPending = true;
                pending.EventTag = tag;
                pending.Payload = payload;
                return true;
            }

            if (_subscription.TryReservePush(
                AudioStreamMask.EndpointEvents,
                tag,
                payload,
                ActorId,
                EdgeTileId,
                _deliverCallback,
                out var r))
            {
                reserved = r;
            }
        }

        if (reserved is CreditSubscriptionStream.ReservedPush push)
        {
            var result = push.Deliver();
            lock (_sync)
            {
                if (!_subscription.CompletePush(push, result, out var revoked)
                    && !revoked
                    && _subscription.IsStreamActive(AudioStreamMask.EndpointEvents))
                {
                    if (!_pendingEndpointEvents.TryGetValue(endpointId, out var pending))
                    {
                        pending = new PendingEndpointEventState();
                        _pendingEndpointEvents[endpointId] = pending;
                    }

                    pending.HasPending = true;
                    pending.EventTag = tag;
                    pending.Payload = payload;
                }
            }
        }

        return true;
    }

    internal EdgeIoResponse SubscribeScopedTapMetering(
        CapabilityToken capability,
        uint tapNodeId,
        uint nodeGeneration,
        CapabilityToken sinkCap,
        uint initialCredits)
    {
        lock (_sync)
        {
            var authErr = ValidateScopedTapCapabilityLocked(capability, tapNodeId, nodeGeneration, out var tap);
            if (authErr != 0)
            {
                return EdgeIoResponse.Fail(authErr);
            }

            var stream = new CreditSubscriptionStream(
                AudioStreamMask.Metering,
                _subscription.MaxCredits,
                isExclusive: false,
                ZeroCreditPolicy.Coalesce);

            var arg = PeripheralBus.PackSubscribeArg(AudioStreamMask.Metering, initialCredits);
            if (!stream.TrySubscribe(arg, sinkCap.ToBytes(), out var subId, out var err))
            {
                return EdgeIoResponse.Fail(err);
            }

            tap!.ScopedMeterSubscription = stream;
            tap.HasPendingScopedMeter = false;

            var bytes = new byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(bytes, subId);
            return EdgeIoResponse.OkScalar(subId, bytes);
        }
    }

    internal EdgeIoResponse GrantScopedTapMeteringCredits(
        CapabilityToken capability,
        uint tapNodeId,
        uint nodeGeneration,
        uint deltaCredits)
    {
        List<StreamPush>? pushes = null;
        uint credits;

        lock (_sync)
        {
            var authErr = ValidateScopedTapCapabilityLocked(capability, tapNodeId, nodeGeneration, out var tap);
            if (authErr != 0)
            {
                return EdgeIoResponse.Fail(authErr);
            }

            var stream = tap!.ScopedMeterSubscription;
            if (stream is null)
            {
                return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
            }

            var arg = PeripheralBus.PackSubscribeArg(AudioStreamMask.Metering, deltaCredits);
            if (!stream.TryGrantCredits(arg, out _, out var err))
            {
                return EdgeIoResponse.Fail(err);
            }

            if (tap.HasPendingScopedMeter
                && stream.IsStreamActive(AudioStreamMask.Metering)
                && stream.Credits > 0
                && stream.TryReservePush(
                    AudioStreamMask.Metering,
                    AudioEventTag.AudioMeterEvent,
                    tap.PendingScopedMeter.Encode(),
                    ActorId,
                    EdgeTileId,
                    _deliverCallback,
                    out var reserved))
            {
                tap.HasPendingScopedMeter = false;
                pushes = [new StreamPush(stream, reserved)];
            }

            credits = stream.Credits;
        }

        DeliverReservedPushes(pushes);

        lock (_sync)
        {
            if (_nodes.TryGetValue(tapNodeId, out var tap) && tap.ScopedMeterSubscription is not null)
            {
                credits = tap.ScopedMeterSubscription.Credits;
            }
        }

        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, credits);
        return EdgeIoResponse.OkScalar(credits, bytes);
    }

    internal EdgeIoResponse UnsubscribeScopedTapMetering(
        CapabilityToken capability,
        uint tapNodeId,
        uint nodeGeneration)
    {
        lock (_sync)
        {
            var authErr = ValidateScopedTapCapabilityLocked(capability, tapNodeId, nodeGeneration, out var tap);
            if (authErr != 0)
            {
                return EdgeIoResponse.Fail(authErr);
            }

            tap!.ScopedMeterSubscription?.Cancel();
            tap.ScopedMeterSubscription = null;
            tap.HasPendingScopedMeter = false;
            return EdgeIoResponse.OkScalar(0);
        }
    }

    internal void CancelScopedTapMetering(uint tapNodeId, uint nodeGeneration)
    {
        lock (_sync)
        {
            if (_nodes.TryGetValue(tapNodeId, out var tap)
                && tap.Kind == AudioNodeKind.TapNode
                && tap.Generation == nodeGeneration)
            {
                tap.ScopedMeterSubscription?.Cancel();
                tap.ScopedMeterSubscription = null;
                tap.HasPendingScopedMeter = false;
            }
        }
    }

    private ushort ValidateScopedTapCapabilityLocked(
        CapabilityToken capability,
        uint tapNodeId,
        uint nodeGeneration,
        out AudioNodeState? tap)
    {
        tap = null;
        if (State == DeviceState.Detached)
        {
            return HardwareErrorCodes.DeviceDisconnected;
        }

        if (!capability.IsCapabilityTagged
            || capability.TargetActorId != ActorId
            || capability.Generation != Generation)
        {
            return HardwareErrorCodes.Revoked;
        }

        if (!capability.HasPermissions(CapPermissions.Send | CapPermissions.Receive))
        {
            return HardwareErrorCodes.PermissionDenied;
        }

        if (!_nodes.TryGetValue(tapNodeId, out var node)
            || node.Kind != AudioNodeKind.TapNode
            || node.Generation != nodeGeneration)
        {
            return HardwareErrorCodes.Revoked;
        }

        tap = node;
        return 0;
    }

    /// <summary>
    /// Executes one deterministic real-time DSP quantum across all active inputs, captures, mix buses,
    /// output buses, 3D spatial panners, per-bus FX strips, output safety limiters, raw UI taps,
    /// and credit-gated event streams. Performs zero heap allocations on the hot mixing path.
    /// </summary>
    public ulong ProcessQuantum(bool advanceClock = true)
    {
        List<StreamPush>? pushesToDeliver = null;
        ulong seq;

        lock (_sync)
        {
            if (State == DeviceState.Detached)
            {
                return _quantumSeq;
            }

            var clockTicks = _clock.CurrentTicks;
            if (advanceClock)
            {
                _clock.Advance(1);
            }

            var frames = (int)_quantumFrames;
            var sampleRate = _sampleRateHz;
            var limiterCeiling = _limiterCeilingMilli * 0.001f;

            seq = ++_quantumSeq;
            _sampleFrameIndex += (ulong)frames;
            _quantaProcessed++;
            _samplesProcessed += (ulong)frames;

            // 1. Render software InputStreams in canonical ascending NodeId order
            for (var i = 0; i < _inputNodes.Length; i++)
            {
                ProcessInputNodeLocked(_inputNodes[i], frames, seq, clockTicks, ref pushesToDeliver);
            }

            // 2. Render hardware/virtual CaptureStreams in canonical ascending NodeId order
            for (var i = 0; i < _captureNodes.Length; i++)
            {
                ProcessCaptureNodeLocked(_captureNodes[i], frames, sampleRate, seq, clockTicks, ref pushesToDeliver);
            }

            // 3. Evaluate MixBuses and OutputBuses in deterministic topological order
            _routesToDetachScratch.Clear();
            for (var i = 0; i < _topoBusNodes.Length; i++)
            {
                ProcessBusNodeLocked(_topoBusNodes[i], frames, sampleRate, limiterCeiling, seq, clockTicks, ref pushesToDeliver);
            }

            // 4. Detach any routes whose graceful RemoveRoute ramp-down finished this quantum
            if (_routesToDetachScratch.Count > 0)
            {
                for (var i = 0; i < _routesToDetachScratch.Count; i++)
                {
                    var removed = _routesToDetachScratch[i];
                    _routes.Remove((removed.Src.NodeId, removed.Dst.NodeId));
                }

                _routesToDetachScratch.Clear();
                RebuildTopologyCacheLocked();
            }

            // 5. Evaluate metering for non-tap metered nodes in ascending NodeId order
            // (TapNode metering is evaluated at its exact TapPoint during CaptureTapsLocked)
            if (_meteredNodes.Length > 0)
            {
                for (var i = 0; i < _meteredNodes.Length; i++)
                {
                    var metered = _meteredNodes[i];
                    if (metered.Kind != AudioNodeKind.TapNode)
                    {
                        ProcessNodeMeteringLocked(metered, frames, sampleRate, seq, clockTicks, ref pushesToDeliver);
                    }
                }
            }

            // 6. Emit or coalesce QuantumTick (Stream Bit 0)
            EmitOrCoalesceQuantumTickLocked(seq, _sampleFrameIndex, clockTicks, (uint)_routes.Count, ref pushesToDeliver);
        }

        DeliverReservedPushes(pushesToDeliver);
        return seq;
    }

    /// <summary>
    /// Fail-closed reset/detach: aborts every in-flight <c>Later[AudioBufferResult]</c> promise across all
    /// inputs, captures, and taps with <paramref name="abortErrorCode"/>, cancels subscriptions, clears
    /// pending events and routing state, and reclaims all DMA buffers with zero leaked slots.
    /// </summary>
    public void ResetDevice(ushort abortErrorCode)
    {
        List<HardwarePromise<AudioBufferResult>>? toAbort = null;

        lock (_sync)
        {
            _subscription.Cancel();
            _hasPendingQuantumTick = false;
            _pendingXRuns.Clear();
            _pendingEndpointEvents.Clear();

            foreach (var node in _nodes.Values)
            {
                node.ScopedMeterSubscription?.Cancel();
                node.ScopedMeterSubscription = null;
                node.HasPendingScopedMeter = false;

                while (node.BufferQueue.Count > 0)
                {
                    var item = node.BufferQueue.Dequeue();
                    toAbort ??= [];
                    toAbort.Add(item.Promise);
                }

                _nodeGenerations[node.NodeId] = node.Generation + 1;
            }

            foreach (var promise in _promisesByTicket.Values)
            {
                toAbort ??= [];
                toAbort.Add(promise);
            }

            _promisesByTicket.Clear();
            _routes.Clear();
            _nodes.Clear();
            _inputNodes = [];
            _captureNodes = [];
            _topoBusNodes = [];
            _meteredNodes = [];
            _listenerPose = ListenerPose.Default;

            _buffers.ReclaimAllForDevice(ActorId);
        }

        if (toAbort is not null)
        {
            for (var i = 0; i < toAbort.Count; i++)
            {
                toAbort[i].TryFail(abortErrorCode);
            }
        }
    }

    private EdgeIoResponse HandleGetDspInfo()
    {
        lock (_sync)
        {
            var formatsMask = (ushort)(1 << 0);
            if (Features.HasFlag(AudioDspFeatureFlags.SupportsPcmConversion))
            {
                formatsMask |= (1 << 1) | (1 << 2);
            }

            var info = new DspInfo(
                _sampleRateHz,
                _quantumFrames,
                MaxInputs,
                MaxCaptures,
                MaxMixBuses,
                MaxOutputs,
                MaxTaps,
                MaxRoutes,
                MaxQueueDepth,
                formatsMask,
                Features,
                _limiterCeilingMilli);
            return EdgeIoResponse.OkScalar(_quantumSeq, info.Encode());
        }
    }

    private EdgeIoResponse HandleListEndpoints()
    {
        var endpoints = _backend.GetEndpoints();
        return EdgeIoResponse.OkScalar((ulong)endpoints.Count, AudioEndpointDescriptor.EncodeList(endpoints));
    }

    private EdgeIoResponse HandleConfigureDsp(ReadOnlySpan<byte> payload)
    {
        if (!DspConfig.TryDecode(payload, out var req))
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.ContractViolation);
        }

        List<HardwarePromise<AudioBufferResult>>? abortedOnQuantumChange = null;
        DspConfig confirmed;

        lock (_sync)
        {
            var nextRate = _sampleRateHz;
            if (req.SampleRateHz != 0)
            {
                if (!AudioDspConstants.IsValidSampleRate(req.SampleRateHz))
                {
                    return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
                }

                nextRate = req.SampleRateHz;
            }

            var nextQuantum = _quantumFrames;
            if (req.QuantumFrames != 0)
            {
                if (!AudioDspConstants.IsValidQuantumFrames(req.QuantumFrames))
                {
                    return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
                }

                nextQuantum = req.QuantumFrames;
            }

            var nextCeiling = _limiterCeilingMilli;
            if (req.LimiterCeilingMilli != 0)
            {
                if (req.LimiterCeilingMilli < AudioDspConstants.MinLimiterCeilingMilli
                    || req.LimiterCeilingMilli > AudioDspConstants.MaxLimiterCeilingMilli)
                {
                    return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
                }

                nextCeiling = req.LimiterCeilingMilli;
            }

            if (nextQuantum != _quantumFrames)
            {
                // Abort any queued buffers sized for the previous quantum so subsequent quanta
                // can never overrun BackingBytes, returning each BufferCap to compute ownership cleanly.
                foreach (var node in _nodes.Values)
                {
                    AbortNodeBuffersLocked(node, ref abortedOnQuantumChange);
                }
            }

            _sampleRateHz = nextRate;
            _quantumFrames = nextQuantum;
            _limiterCeilingMilli = nextCeiling;
            _meterAnalyzer.EnsureSampleRate(_sampleRateHz);

            confirmed = new DspConfig(_sampleRateHz, _quantumFrames, _limiterCeilingMilli);
        }

        if (abortedOnQuantumChange is not null)
        {
            for (var i = 0; i < abortedOnQuantumChange.Count; i++)
            {
                abortedOnQuantumChange[i].TryFail(HardwareErrorCodes.DeviceReset);
            }
        }

        return EdgeIoResponse.OkScalar(confirmed.SampleRateHz, confirmed.Encode());
    }

    private EdgeIoResponse HandleAllocAudioBuffer(ReadOnlySpan<byte> payload)
    {
        if (!AllocAudioBufferRequest.TryDecode(payload, out var req))
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.ContractViolation);
        }

        if (!IsSampleFormatSupported(req.SampleFormat))
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
        }

        if (!AudioSampleConverter.TryComputeBufferLayout(
            req.FrameCount,
            req.ChannelCount,
            req.SampleFormat,
            out _,
            out var requiredBytes))
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
        }

        if (!_buffers.TryAllocate(
            ActorId,
            requiredBytes,
            CapPermissions.Read | CapPermissions.Write,
            MaxBufferBytes,
            out var cap,
            out var err))
        {
            return EdgeIoResponse.Fail(err);
        }

        return EdgeIoResponse.OkScalar(cap.BufferId, cap.ToBytes());
    }

    private EdgeIoResponse HandleFreeAudioBuffer(ReadOnlySpan<byte> payload)
    {
        if (!BufferCap.TryReadFrom(payload, out var cap))
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.ContractViolation);
        }

        if (!_buffers.TryFree(cap, ActorId, out var err))
        {
            return EdgeIoResponse.Fail(err);
        }

        return EdgeIoResponse.OkScalar(0);
    }

    private EdgeIoResponse HandleCreateNode(ReadOnlySpan<byte> payload)
    {
        if (!CreateNodeRequest.TryDecode(payload, out var req))
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.ContractViolation);
        }

        if (req.ChannelCount < AudioDspConstants.MinChannels
            || req.ChannelCount > AudioDspConstants.MaxChannels
            || !IsSampleFormatSupported(req.SampleFormat))
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
        }

        if (req.TapPoint is not (TapPoint.PreFader or TapPoint.PostFader or TapPoint.PostLimiter))
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
        }

        var effectiveDepth = req.QueueDepth == 0 ? AudioDspConstants.DefaultQueueDepth : req.QueueDepth;
        if (effectiveDepth < AudioDspConstants.MinQueueDepth || effectiveDepth > MaxQueueDepth)
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
        }

        lock (_sync)
        {
            uint boundId = req.EndpointOrTargetId;

            switch (req.NodeKind)
            {
                case AudioNodeKind.InputStream:
                    if (CountNodesOfKindLocked(AudioNodeKind.InputStream) >= MaxInputs)
                    {
                        return EdgeIoResponse.Fail(HardwareErrorCodes.QueueFull);
                    }

                    break;

                case AudioNodeKind.CaptureStream:
                    if (!Features.HasFlag(AudioDspFeatureFlags.SupportsCapture))
                    {
                        return EdgeIoResponse.Fail(HardwareErrorCodes.ContractViolation);
                    }

                    if (CountNodesOfKindLocked(AudioNodeKind.CaptureStream) >= MaxCaptures)
                    {
                        return EdgeIoResponse.Fail(HardwareErrorCodes.QueueFull);
                    }

                    if (boundId == 0)
                    {
                        boundId = FindDefaultEndpointId(AudioEndpointDirection.Input);
                    }
                    else if (!_backend.TryGetEndpoint(boundId, out var capEp)
                        || capEp.Direction == AudioEndpointDirection.Output)
                    {
                        return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
                    }

                    break;

                case AudioNodeKind.MixBus:
                    if (CountNodesOfKindLocked(AudioNodeKind.MixBus) >= MaxMixBuses)
                    {
                        return EdgeIoResponse.Fail(HardwareErrorCodes.QueueFull);
                    }

                    break;

                case AudioNodeKind.OutputBus:
                    if (CountNodesOfKindLocked(AudioNodeKind.OutputBus) >= MaxOutputs)
                    {
                        return EdgeIoResponse.Fail(HardwareErrorCodes.QueueFull);
                    }

                    if (boundId == 0)
                    {
                        boundId = FindDefaultEndpointId(AudioEndpointDirection.Output);
                    }
                    else if (!_backend.TryGetEndpoint(boundId, out var outEp)
                        || outEp.Direction != AudioEndpointDirection.Output)
                    {
                        return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
                    }

                    break;

                case AudioNodeKind.TapNode:
                    if (CountNodesOfKindLocked(AudioNodeKind.TapNode) >= MaxTaps)
                    {
                        return EdgeIoResponse.Fail(HardwareErrorCodes.QueueFull);
                    }

                    if (!_nodes.TryGetValue(boundId, out var target)
                        || target.Kind == AudioNodeKind.TapNode
                        || req.ChannelCount != target.ChannelCount)
                    {
                        return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
                    }

                    break;

                default:
                    return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
            }

            var nodeId = _nextNodeId++;
            var gen = _nodeGenerations.TryGetValue(nodeId, out var prevGen) ? prevGen + 1 : 1U;
            _nodeGenerations[nodeId] = gen;

            var node = new AudioNodeState(
                nodeId,
                gen,
                req.NodeKind,
                req.ChannelCount,
                req.SampleFormat,
                boundId,
                req.TapPoint,
                effectiveDepth,
                req.Flags);
            _nodes[nodeId] = node;
            RebuildTopologyCacheLocked();

            var info = new AudioNodeInfo(nodeId, gen, effectiveDepth);
            return EdgeIoResponse.OkScalar(nodeId, info.Encode());
        }
    }

    private EdgeIoResponse HandleDestroyNode(ulong argument)
    {
        if (argument == 0 || argument > uint.MaxValue)
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
        }

        var nodeId = (uint)argument;
        List<HardwarePromise<AudioBufferResult>>? aborted = null;

        lock (_sync)
        {
            if (!_nodes.TryGetValue(nodeId, out var node))
            {
                return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
            }

            // Collect dependent TapNodes observing this node
            List<uint>? dependentTaps = null;
            foreach (var candidate in _nodes.Values)
            {
                if (candidate.Kind == AudioNodeKind.TapNode && candidate.EndpointOrTargetId == nodeId)
                {
                    dependentTaps ??= [];
                    dependentTaps.Add(candidate.NodeId);
                }
            }

            // Remove all incident routes
            List<(uint, uint)>? incidentRoutes = null;
            foreach (var kvp in _routes)
            {
                if (kvp.Key.Src == nodeId || kvp.Key.Dst == nodeId)
                {
                    incidentRoutes ??= [];
                    incidentRoutes.Add(kvp.Key);
                }
            }

            if (incidentRoutes is not null)
            {
                for (var i = 0; i < incidentRoutes.Count; i++)
                {
                    _routes.Remove(incidentRoutes[i]);
                }
            }

            node.ScopedMeterSubscription?.Cancel();
            node.ScopedMeterSubscription = null;
            node.HasPendingScopedMeter = false;
            AbortNodeBuffersLocked(node, ref aborted);
            _nodeGenerations[nodeId] = node.Generation + 1;
            _nodes.Remove(nodeId);
            ClearPendingXRunsForNodeLocked(nodeId);

            if (dependentTaps is not null)
            {
                for (var i = 0; i < dependentTaps.Count; i++)
                {
                    var tapId = dependentTaps[i];
                    if (_nodes.TryGetValue(tapId, out var tapNode))
                    {
                        tapNode.ScopedMeterSubscription?.Cancel();
                        tapNode.ScopedMeterSubscription = null;
                        tapNode.HasPendingScopedMeter = false;
                        AbortNodeBuffersLocked(tapNode, ref aborted);
                        _nodeGenerations[tapId] = tapNode.Generation + 1;
                        _nodes.Remove(tapId);
                        ClearPendingXRunsForNodeLocked(tapId);
                    }
                }
            }

            RebuildTopologyCacheLocked();
        }

        if (aborted is not null)
        {
            for (var i = 0; i < aborted.Count; i++)
            {
                aborted[i].TryFail(HardwareErrorCodes.Revoked);
            }
        }

        return EdgeIoResponse.OkScalar(0);
    }

    private EdgeIoResponse HandleSetRoute(ReadOnlySpan<byte> payload)
    {
        if (!SetRouteRequest.TryDecode(payload, out var req))
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.ContractViolation);
        }

        if (!float.IsFinite(req.GainLinear)
            || req.GainLinear < 0.0f
            || req.GainLinear > AudioDspConstants.MaxGainLinear
            || !float.IsFinite(req.Pan)
            || req.Pan < -1.0f
            || req.Pan > 1.0f
            || req.RampFrames > AudioDspConstants.MaxRampFrames)
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
        }

        if (req.SpatialMode is not (SpatialMode.Direct or SpatialMode.Spatial3D))
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
        }

        if (req.SpatialMode == SpatialMode.Spatial3D && !Features.HasFlag(AudioDspFeatureFlags.SupportsSpatial3D))
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.ContractViolation);
        }

        lock (_sync)
        {
            if (!_nodes.TryGetValue(req.SrcNodeId, out var src)
                || !_nodes.TryGetValue(req.DstNodeId, out var dst)
                || req.SrcNodeId == req.DstNodeId)
            {
                return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
            }

            if (src.Kind is not (AudioNodeKind.InputStream or AudioNodeKind.CaptureStream or AudioNodeKind.MixBus)
                || dst.Kind is not (AudioNodeKind.MixBus or AudioNodeKind.OutputBus))
            {
                return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
            }

            var key = (req.SrcNodeId, req.DstNodeId);
            if (_routes.TryGetValue(key, out var existing))
            {
                existing.TargetGain = req.GainLinear;
                existing.TargetPan = req.Pan;
                existing.Muted = req.Muted;
                existing.Removing = false;
                existing.RampRemainingFrames = req.RampFrames;
                if (req.RampFrames == 0)
                {
                    existing.CurrentGain = req.Muted ? 0.0f : req.GainLinear;
                    existing.CurrentPan = req.Pan;
                }

                existing.SpatialMode = req.SpatialMode;
                if (req.SpatialMode == SpatialMode.Spatial3D && existing.SpatialPanner is null)
                {
                    existing.SpatialPanner = new AudioSpatialPanner();
                }

                existing.Generation++;
                var updatedInfo = new RouteInfo(existing.RouteId, existing.Generation);
                return EdgeIoResponse.OkScalar(existing.RouteId, updatedInfo.Encode());
            }

            if (_routes.Count >= MaxRoutes)
            {
                return EdgeIoResponse.Fail(HardwareErrorCodes.QueueFull);
            }

            // Atomically validate acyclicity and max chain depth <= 4 BEFORE mutating _routes.
            if (!ValidateAcyclicAndDepthLocked(req.SrcNodeId, req.DstNodeId))
            {
                return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
            }

            var routeId = _nextRouteId++;
            var route = new AudioRouteState(
                routeId,
                generation: 1,
                src,
                dst,
                req.GainLinear,
                req.Pan,
                req.RampFrames,
                req.SpatialMode,
                req.Muted);
            if (req.SpatialMode == SpatialMode.Spatial3D)
            {
                route.SpatialPanner = new AudioSpatialPanner();
            }

            _routes[key] = route;
            RebuildTopologyCacheLocked();

            var info = new RouteInfo(route.RouteId, route.Generation);
            return EdgeIoResponse.OkScalar(route.RouteId, info.Encode());
        }
    }

    private EdgeIoResponse HandleRemoveRoute(ReadOnlySpan<byte> payload)
    {
        if (!RemoveRouteRequest.TryDecode(payload, out var req))
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.ContractViolation);
        }

        if (req.RampFrames > AudioDspConstants.MaxRampFrames)
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
        }

        lock (_sync)
        {
            var key = (req.SrcNodeId, req.DstNodeId);
            if (!_routes.TryGetValue(key, out var route))
            {
                return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
            }

            if (req.RampFrames == 0)
            {
                _routes.Remove(key);
                RebuildTopologyCacheLocked();
            }
            else
            {
                route.TargetGain = 0.0f;
                route.Removing = true;
                route.RampRemainingFrames = req.RampFrames;
            }

            return EdgeIoResponse.OkScalar(0);
        }
    }

    private EdgeIoResponse HandleSetSpatialSource(ReadOnlySpan<byte> payload)
    {
        if (!Features.HasFlag(AudioDspFeatureFlags.SupportsSpatial3D))
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.ContractViolation);
        }

        if (!SetSpatialSourceRequest.TryDecode(payload, out var req))
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.ContractViolation);
        }

        if (!SpatialSourceParams.TryCreate(req, out var spatial))
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
        }

        lock (_sync)
        {
            if (!_routes.TryGetValue((req.SrcNodeId, req.DstNodeId), out var route))
            {
                return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
            }

            route.SpatialSource = spatial;
            route.SpatialPanner ??= new AudioSpatialPanner();
            return EdgeIoResponse.OkScalar(0);
        }
    }

    private EdgeIoResponse HandleSetListenerPose(ReadOnlySpan<byte> payload)
    {
        if (!Features.HasFlag(AudioDspFeatureFlags.SupportsSpatial3D))
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.ContractViolation);
        }

        if (!SetListenerPoseRequest.TryDecode(payload, out var req))
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.ContractViolation);
        }

        if (!ListenerPose.TryCreate(req, out var pose))
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
        }

        lock (_sync)
        {
            _listenerPose = pose;
            return EdgeIoResponse.OkScalar(0);
        }
    }

    private EdgeIoResponse HandleSetBusFx(ReadOnlySpan<byte> payload)
    {
        if (!Features.HasFlag(AudioDspFeatureFlags.SupportsBusFx))
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.ContractViolation);
        }

        if (!SetBusFxRequest.TryDecode(payload, out var req) || req is null)
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.ContractViolation);
        }

        lock (_sync)
        {
            if (!_nodes.TryGetValue(req.NodeId, out var node)
                || node.FxStrip is null
                || node.Kind is not (AudioNodeKind.MixBus or AudioNodeKind.OutputBus))
            {
                return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
            }

            if (!node.FxStrip.TryConfigure(req.Biquads, req.CompressorEnabled, req.Compressor))
            {
                return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
            }

            return EdgeIoResponse.OkScalar(0);
        }
    }

    private EdgeIoResponse HandleEnqueueBuffer(ReadOnlySpan<byte> payload, AudioNodeKind expectedKind)
    {
        if (!AudioBufferSubmission.TryDecode(payload, out var sub))
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.ContractViolation);
        }

        // Strict 64-byte alignment check on the submitted BufferCap header
        if (sub.Buffer.Alignment == 0 || (sub.Buffer.Alignment % BufferCap.RequiredAlignment) != 0)
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.BufferFault);
        }

        if (!IsSampleFormatSupported(sub.SampleFormat))
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
        }

        lock (_sync)
        {
            if (!_nodes.TryGetValue(sub.NodeId, out var node) || node.Kind != expectedKind)
            {
                return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
            }

            if (sub.ChannelCount != node.ChannelCount || sub.SampleFormat != node.SampleFormat)
            {
                return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
            }

            // Frame count must be exact quantum multiple k * _quantumFrames with 1 <= k <= 8
            if (sub.FrameCount == 0
                || (sub.FrameCount % _quantumFrames) != 0
                || (sub.FrameCount / _quantumFrames) > AudioDspConstants.MaxMultiQuantumMultiplier)
            {
                return EdgeIoResponse.Fail(HardwareErrorCodes.BufferFault);
            }

            if (!AudioSampleConverter.TryComputeBufferLayout(
                sub.FrameCount,
                sub.ChannelCount,
                sub.SampleFormat,
                out _,
                out var requiredBytes))
            {
                return EdgeIoResponse.Fail(HardwareErrorCodes.BufferFault);
            }

            if (sub.Buffer.ByteLength < requiredBytes)
            {
                return EdgeIoResponse.Fail(HardwareErrorCodes.BufferFault);
            }

            if (node.BufferQueue.Count >= node.QueueDepth)
            {
                return EdgeIoResponse.Fail(HardwareErrorCodes.QueueFull);
            }

            if (!_buffers.TryTransferToDevice(sub.Buffer, ActorId, out var backingBytes, out var transferErr))
            {
                return EdgeIoResponse.Fail(transferErr);
            }

            if ((ulong)backingBytes.Length < requiredBytes)
            {
                _buffers.TryReturnToCompute(sub.Buffer, out _);
                return EdgeIoResponse.Fail(HardwareErrorCodes.BufferFault);
            }

            var ticketId = _nextTicketId++;
            var promise = new HardwarePromise<AudioBufferResult>();
            var queued = new QueuedAudioBuffer(ticketId, sub, backingBytes, promise);
            node.BufferQueue.Enqueue(queued);
            _promisesByTicket[ticketId] = promise;

            var ticketBytes = new byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(ticketBytes, ticketId);
            return EdgeIoResponse.OkScalar(ticketId, ticketBytes);
        }
    }

    private EdgeIoResponse HandleConfigureMetering(ReadOnlySpan<byte> payload)
    {
        if (!ConfigureMeteringRequest.TryDecode(payload, out var req))
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.ContractViolation);
        }

        if (req.IntervalQuanta > 256)
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
        }

        lock (_sync)
        {
            if (!_nodes.TryGetValue(req.NodeId, out var node))
            {
                return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
            }

            if (req.IntervalQuanta == 0)
            {
                node.MeteringEnabled = false;
                node.MeteringIntervalQuanta = 0;
                node.MeteringCountdown = 0;
                node.HasPendingMeter = false;
            }
            else
            {
                node.MeteringEnabled = true;
                node.MeteringIntervalQuanta = req.IntervalQuanta;
                node.MeteringIncludeSpectrum = req.IncludeSpectrum && Features.HasFlag(AudioDspFeatureFlags.SupportsInlineSpectrum);
                node.MeteringCountdown = req.IntervalQuanta;
            }

            RebuildMeteredNodesCacheLocked();
            return EdgeIoResponse.OkScalar(0);
        }
    }

    private EdgeIoResponse HandleGrantCredits(ulong argument)
    {
        List<StreamPush>? pushes = null;
        uint credits;

        lock (_sync)
        {
            if (!_subscription.TryGrantCredits(argument, out _, out var err))
            {
                return EdgeIoResponse.Fail(err);
            }

            FlushPendingEventsLocked(ref pushes);
            credits = _subscription.Credits;
        }

        DeliverReservedPushes(pushes);

        lock (_sync)
        {
            credits = _subscription.Credits;
        }

        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, credits);
        return EdgeIoResponse.OkScalar(credits, bytes);
    }

    private EdgeIoResponse HandleUnsubscribe(ulong argument)
    {
        lock (_sync)
        {
            if (!_subscription.TryUnsubscribe(argument, out var err))
            {
                return EdgeIoResponse.Fail(err);
            }

            if (!_subscription.IsStreamActive(AudioStreamMask.QuantumTick))
            {
                _hasPendingQuantumTick = false;
            }

            if (!_subscription.IsStreamActive(AudioStreamMask.Metering))
            {
                foreach (var node in _nodes.Values)
                {
                    node.HasPendingMeter = false;
                }
            }

            if (!_subscription.IsStreamActive(AudioStreamMask.EndpointEvents))
            {
                _pendingEndpointEvents.Clear();
            }

            if (!_subscription.IsStreamActive(AudioStreamMask.XRunTelemetry))
            {
                _pendingXRuns.Clear();
            }

            return EdgeIoResponse.OkScalar(0);
        }
    }

    private void ProcessInputNodeLocked(
        AudioNodeState node,
        int frames,
        ulong seq,
        ulong clockTicks,
        ref List<StreamPush>? pushes)
    {
        var planar = node.PlanarBuffer!;
        var last = node.LastSamples!;
        var chCount = (int)node.ChannelCount;

        if (node.BufferQueue.Count > 0)
        {
            var queued = node.BufferQueue.Peek();
            var remaining = queued.Submission.FrameCount > queued.CurrentFrameOffset
                ? (int)(queued.Submission.FrameCount - queued.CurrentFrameOffset)
                : 0;
            var copyFrames = Math.Min(frames, remaining);

            if (copyFrames > 0)
            {
                AudioSampleConverter.ReadPlanarFromBuffer(
                    queued.BackingBytes,
                    queued.Submission.SampleFormat,
                    chCount,
                    copyFrames,
                    (int)queued.CurrentFrameOffset,
                    (int)queued.Submission.FrameCount,
                    planar,
                    sanitize: true,
                    out var sanitized);

                if (sanitized > 0)
                {
                    _sanitizedSamples += sanitized;
                    queued.AccumulatedFlags |= AudioBufferStatusFlags.Sanitized;
                    EmitOrCoalesceXRunLocked(node.NodeId, XRunKind.SanitizedNaN, sanitized, seq, clockTicks, ref pushes);
                }
            }

            if (copyFrames < frames)
            {
                for (var ch = 0; ch < chCount; ch++)
                {
                    Array.Clear(planar[ch], copyFrames, frames - copyFrames);
                }
            }

            for (var ch = 0; ch < chCount; ch++)
            {
                last[ch] = planar[ch][frames - 1];
            }

            node.WasActive = true;
            queued.CurrentFrameOffset += (uint)copyFrames;

            if (queued.CurrentFrameOffset >= queued.Submission.FrameCount)
            {
                node.BufferQueue.Dequeue();
                var dropped = node.DroppedQuantaSinceLast;
                node.DroppedQuantaSinceLast = 0;
                var resultFlags = dropped > 0
                    ? queued.AccumulatedFlags | AudioBufferStatusFlags.Underrun
                    : queued.AccumulatedFlags;

                _buffers.TryReturnToCompute(queued.Submission.Buffer, out _);
                _promisesByTicket.Remove(queued.TicketId);
                queued.Promise.TryResolve(new AudioBufferResult(
                    queued.Submission.Buffer,
                    node.NodeId,
                    seq,
                    clockTicks,
                    queued.Submission.FrameCount,
                    dropped,
                    resultFlags));
            }
        }
        else
        {
            // Playback underrun: smooth ramp-to-zero over up to 16 samples without stalling other streams
            var fadeFrames = Math.Min(AudioDspConstants.UnderrunFadeFrames, frames);
            for (var ch = 0; ch < chCount; ch++)
            {
                var buf = planar[ch];
                var startVal = last[ch];
                if (startVal != 0.0f)
                {
                    var invFade = 1.0f / fadeFrames;
                    for (var f = 0; f < fadeFrames; f++)
                    {
                        var t = 1.0f - ((f + 1) * invFade);
                        buf[f] = AudioSampleConverter.FlushSubnormal(startVal * t);
                    }

                    if (fadeFrames < frames)
                    {
                        Array.Clear(buf, fadeFrames, frames - fadeFrames);
                    }

                    last[ch] = 0.0f;
                }
                else
                {
                    Array.Clear(buf, 0, frames);
                }
            }

            if (node.HasActiveOutgoingRoutes || node.WasActive)
            {
                _underrunCount++;
                node.DroppedQuantaSinceLast++;
                EmitOrCoalesceXRunLocked(node.NodeId, XRunKind.Underrun, 1, seq, clockTicks, ref pushes);
            }
        }

        CaptureTapsLocked(node.PreFaderTaps, planar, chCount, frames, _sampleRateHz, seq, clockTicks, limiterEngaged: false, busMuted: false, ref pushes);
        CaptureTapsLocked(node.PostFaderTaps, planar, chCount, frames, _sampleRateHz, seq, clockTicks, limiterEngaged: false, busMuted: false, ref pushes);
        CaptureTapsLocked(node.PostLimiterTaps, planar, chCount, frames, _sampleRateHz, seq, clockTicks, limiterEngaged: false, busMuted: false, ref pushes);
    }

    private void ProcessCaptureNodeLocked(
        AudioNodeState node,
        int frames,
        uint sampleRateHz,
        ulong seq,
        ulong clockTicks,
        ref List<StreamPush>? pushes)
    {
        var planar = node.PlanarBuffer!;
        var chCount = (int)node.ChannelCount;

        _backend.FillCaptureQuantum(node.EndpointOrTargetId, planar, chCount, frames, sampleRateHz, seq);

        // Ingress sanitization / subnormal flush on captured audio
        ulong sanitized = 0;
        for (var ch = 0; ch < chCount; ch++)
        {
            var buf = planar[ch];
            for (var f = 0; f < frames; f++)
            {
                buf[f] = AudioSampleConverter.SanitizeSample(buf[f], ref sanitized);
            }
        }

        if (sanitized > 0)
        {
            _sanitizedSamples += sanitized;
            EmitOrCoalesceXRunLocked(node.NodeId, XRunKind.SanitizedNaN, sanitized, seq, clockTicks, ref pushes);
        }

        if (node.BufferQueue.Count > 0)
        {
            var queued = node.BufferQueue.Peek();
            var remaining = queued.Submission.FrameCount > queued.CurrentFrameOffset
                ? (int)(queued.Submission.FrameCount - queued.CurrentFrameOffset)
                : 0;
            var copyFrames = Math.Min(frames, remaining);

            if (copyFrames > 0)
            {
                AudioSampleConverter.WritePlanarToBuffer(
                    planar,
                    chCount,
                    copyFrames,
                    queued.BackingBytes,
                    queued.Submission.SampleFormat,
                    (int)queued.CurrentFrameOffset,
                    (int)queued.Submission.FrameCount);
            }

            queued.CurrentFrameOffset += (uint)copyFrames;
            if (queued.CurrentFrameOffset >= queued.Submission.FrameCount)
            {
                node.BufferQueue.Dequeue();
                var dropped = node.DroppedQuantaSinceLast;
                node.DroppedQuantaSinceLast = 0;
                var flags = dropped > 0 ? queued.AccumulatedFlags | AudioBufferStatusFlags.Overrun : queued.AccumulatedFlags;

                _buffers.TryReturnToCompute(queued.Submission.Buffer, out _);
                _promisesByTicket.Remove(queued.TicketId);
                queued.Promise.TryResolve(new AudioBufferResult(
                    queued.Submission.Buffer,
                    node.NodeId,
                    seq,
                    clockTicks,
                    queued.Submission.FrameCount,
                    dropped,
                    flags));
            }
        }
        else if (!node.Flags.HasFlag(AudioNodeFlags.MeteringOnly))
        {
            _overrunCount++;
            node.DroppedQuantaSinceLast++;
            EmitOrCoalesceXRunLocked(node.NodeId, XRunKind.Overrun, 1, seq, clockTicks, ref pushes);
        }

        CaptureTapsLocked(node.PreFaderTaps, planar, chCount, frames, _sampleRateHz, seq, clockTicks, limiterEngaged: false, busMuted: false, ref pushes);
        CaptureTapsLocked(node.PostFaderTaps, planar, chCount, frames, _sampleRateHz, seq, clockTicks, limiterEngaged: false, busMuted: false, ref pushes);
        CaptureTapsLocked(node.PostLimiterTaps, planar, chCount, frames, _sampleRateHz, seq, clockTicks, limiterEngaged: false, busMuted: false, ref pushes);
    }

    private void ProcessBusNodeLocked(
        AudioNodeState bus,
        int frames,
        uint sampleRateHz,
        float limiterCeiling,
        ulong seq,
        ulong clockTicks,
        ref List<StreamPush>? pushes)
    {
        var dstPlanar = bus.PlanarBuffer!;
        var dstCh = (int)bus.ChannelCount;

        for (var ch = 0; ch < dstCh; ch++)
        {
            Array.Clear(dstPlanar[ch], 0, frames);
        }

        // Accumulate incoming routes in canonical ascending (SrcNodeId, RouteId) order
        var incoming = bus.IncomingRoutes;
        for (var r = 0; r < incoming.Length; r++)
        {
            var route = incoming[r];
            var srcPlanar = route.Src.PlanarBuffer!;
            var srcCh = (int)route.Src.ChannelCount;

            var effectiveTargetGain = (route.Muted || route.Removing) ? 0.0f : route.TargetGain;
            var startGain = route.CurrentGain;
            var startPan = route.CurrentPan;
            float endGain;
            float endPan;
            int rampFramesInQuantum;

            if (route.RampRemainingFrames <= 0)
            {
                rampFramesInQuantum = 0;
                endGain = effectiveTargetGain;
                endPan = route.TargetPan;
                route.CurrentGain = endGain;
                route.CurrentPan = endPan;
            }
            else if (route.RampRemainingFrames <= frames)
            {
                rampFramesInQuantum = route.RampRemainingFrames;
                endGain = effectiveTargetGain;
                endPan = route.TargetPan;
                route.CurrentGain = endGain;
                route.CurrentPan = endPan;
                route.RampRemainingFrames = 0;
            }
            else
            {
                rampFramesInQuantum = frames;
                var frac = (float)frames / route.RampRemainingFrames;
                endGain = startGain + ((effectiveTargetGain - startGain) * frac);
                endPan = startPan + ((route.TargetPan - startPan) * frac);
                route.CurrentGain = endGain;
                route.CurrentPan = endPan;
                route.RampRemainingFrames -= frames;
            }

            if (startGain > 0.0f || endGain > 0.0f)
            {
                if (route.SpatialMode == SpatialMode.Spatial3D && route.SpatialPanner is not null)
                {
                    route.SpatialPanner.MixSpatialized(
                        srcPlanar,
                        srcCh,
                        dstPlanar,
                        dstCh,
                        frames,
                        sampleRateHz,
                        in _listenerPose,
                        route.SpatialSource,
                        startGain,
                        endGain,
                        rampFramesInQuantum);
                }
                else
                {
                    MixDirectRoute(srcPlanar, srcCh, dstPlanar, dstCh, frames, startGain, endGain, startPan, endPan, rampFramesInQuantum);
                }
            }

            if (route.Removing && route.RampRemainingFrames <= 0)
            {
                _routesToDetachScratch.Add(route);
            }
        }

        var busMuted = bus.IncomingRoutes.Length > 0 && AreAllRoutesMuted(bus.IncomingRoutes);

        // PreFader taps observe the summed bus before per-bus FX and safety limiter
        CaptureTapsLocked(bus.PreFaderTaps, dstPlanar, dstCh, frames, sampleRateHz, seq, clockTicks, limiterEngaged: false, busMuted, ref pushes);

        // Optional per-bus biquad EQ & compressor
        if (bus.FxStrip is not null && bus.FxStrip.HasActiveFx)
        {
            bus.FxStrip.ProcessInPlace(dstPlanar, dstCh, frames, sampleRateHz);
        }

        // PostFader taps observe bus after FX, before mandatory output safety limiter
        CaptureTapsLocked(bus.PostFaderTaps, dstPlanar, dstCh, frames, sampleRateHz, seq, clockTicks, limiterEngaged: false, busMuted, ref pushes);

        var limiterEngaged = false;
        if (bus.Kind == AudioNodeKind.OutputBus)
        {
            limiterEngaged = OutputSafetyLimiter.ProcessInPlace(
                dstPlanar,
                dstCh,
                frames,
                limiterCeiling,
                ref _limiterEngagements);

            // PostLimiter taps observe final safety-limited output
            CaptureTapsLocked(bus.PostLimiterTaps, dstPlanar, dstCh, frames, sampleRateHz, seq, clockTicks, limiterEngaged, busMuted, ref pushes);

            // Deliver to host/virtual output endpoint if connected; if disconnected, keep advancing silently
            if (bus.EndpointOrTargetId != 0
                && _backend.TryGetEndpoint(bus.EndpointOrTargetId, out var ep)
                && ep.Connected)
            {
                _backend.ConsumeOutputQuantum(bus.EndpointOrTargetId, dstPlanar, dstCh, frames, sampleRateHz, seq);
            }
        }
        else
        {
            CaptureTapsLocked(bus.PostLimiterTaps, dstPlanar, dstCh, frames, sampleRateHz, seq, clockTicks, limiterEngaged: false, busMuted, ref pushes);
        }

        bus.LimiterEngagedLastQuantum = limiterEngaged;
    }

    private static void MixDirectRoute(
        float[][] srcPlanar,
        int srcCh,
        float[][] dstPlanar,
        int dstCh,
        int frames,
        float startGain,
        float endGain,
        float startPan,
        float endPan,
        int rampFramesInQuantum)
    {
        var effectiveRamp = Math.Clamp(rampFramesInQuantum, 0, frames);
        var gainStep = effectiveRamp > 0 ? (endGain - startGain) / effectiveRamp : 0.0f;
        var panStep = effectiveRamp > 0 ? (endPan - startPan) / effectiveRamp : 0.0f;
        var curGain = effectiveRamp > 0 ? startGain : endGain;
        var curPan = effectiveRamp > 0 ? startPan : endPan;

        if (srcCh == 1 && dstCh >= 2)
        {
            var src0 = srcPlanar[0];
            var dstL = dstPlanar[0];
            var dstR = dstPlanar[1];
            for (var f = 0; f < frames; f++)
            {
                var gain = f < effectiveRamp ? curGain : endGain;
                var pan = f < effectiveRamp ? curPan : endPan;
                var angle = (pan + 1.0f) * (MathF.PI * 0.25f);
                var s = src0[f] * gain;
                dstL[f] = AudioSampleConverter.FlushSubnormal(dstL[f] + (s * MathF.Cos(angle)));
                dstR[f] = AudioSampleConverter.FlushSubnormal(dstR[f] + (s * MathF.Sin(angle)));
                if (f < effectiveRamp)
                {
                    curGain += gainStep;
                    curPan += panStep;
                }
            }
        }
        else if (srcCh >= 2 && dstCh >= 2)
        {
            var srcL = srcPlanar[0];
            var srcR = srcPlanar[1];
            var dstL = dstPlanar[0];
            var dstR = dstPlanar[1];
            var extraCh = Math.Min(srcCh, dstCh);

            for (var f = 0; f < frames; f++)
            {
                var gain = f < effectiveRamp ? curGain : endGain;
                var pan = f < effectiveRamp ? curPan : endPan;

                float balL;
                float balR;
                if (pan == 0.0f)
                {
                    balL = 1.0f;
                    balR = 1.0f;
                }
                else
                {
                    var angle = (pan + 1.0f) * (MathF.PI * 0.25f);
                    balL = MathF.Min(1.0f, MathF.Cos(angle) * Sqrt2);
                    balR = MathF.Min(1.0f, MathF.Sin(angle) * Sqrt2);
                }

                dstL[f] = AudioSampleConverter.FlushSubnormal(dstL[f] + (srcL[f] * gain * balL));
                dstR[f] = AudioSampleConverter.FlushSubnormal(dstR[f] + (srcR[f] * gain * balR));

                for (var ch = 2; ch < extraCh; ch++)
                {
                    dstPlanar[ch][f] = AudioSampleConverter.FlushSubnormal(dstPlanar[ch][f] + (srcPlanar[ch][f] * gain));
                }

                if (f < effectiveRamp)
                {
                    curGain += gainStep;
                    curPan += panStep;
                }
            }
        }
        else
        {
            // Mono destination (downmix source channels equally)
            var dst0 = dstPlanar[0];
            var invSrcCh = 1.0f / Math.Max(1, srcCh);
            for (var f = 0; f < frames; f++)
            {
                var gain = f < effectiveRamp ? curGain : endGain;
                var sum = 0.0f;
                for (var ch = 0; ch < srcCh; ch++)
                {
                    sum += srcPlanar[ch][f];
                }

                dst0[f] = AudioSampleConverter.FlushSubnormal(dst0[f] + (sum * invSrcCh * gain));
                if (f < effectiveRamp)
                {
                    curGain += gainStep;
                }
            }
        }
    }

    private void CaptureTapsLocked(
        AudioNodeState[] taps,
        float[][] observedPlanar,
        int observedChannels,
        int frames,
        uint sampleRateHz,
        ulong seq,
        ulong clockTicks,
        bool limiterEngaged,
        bool busMuted,
        ref List<StreamPush>? pushes)
    {
        for (var i = 0; i < taps.Length; i++)
        {
            var tap = taps[i];
            if (tap.BufferQueue.Count > 0)
            {
                var queued = tap.BufferQueue.Peek();
                var tapCh = Math.Min((int)tap.ChannelCount, observedChannels);
                var remaining = queued.Submission.FrameCount > queued.CurrentFrameOffset
                    ? (int)(queued.Submission.FrameCount - queued.CurrentFrameOffset)
                    : 0;
                var copyFrames = Math.Min(frames, remaining);

                if (copyFrames > 0)
                {
                    AudioSampleConverter.WritePlanarToBuffer(
                        observedPlanar,
                        tapCh,
                        copyFrames,
                        queued.BackingBytes,
                        queued.Submission.SampleFormat,
                        (int)queued.CurrentFrameOffset,
                        (int)queued.Submission.FrameCount);
                }

                if (limiterEngaged)
                {
                    queued.AccumulatedFlags |= AudioBufferStatusFlags.LimiterEngaged;
                }

                queued.CurrentFrameOffset += (uint)copyFrames;
                if (queued.CurrentFrameOffset >= queued.Submission.FrameCount)
                {
                    tap.BufferQueue.Dequeue();
                    var dropped = tap.DroppedQuantaSinceLast;
                    tap.DroppedQuantaSinceLast = 0;
                    var flags = dropped > 0
                        ? queued.AccumulatedFlags | AudioBufferStatusFlags.Overrun
                        : queued.AccumulatedFlags;

                    _buffers.TryReturnToCompute(queued.Submission.Buffer, out _);
                    _promisesByTicket.Remove(queued.TicketId);
                    queued.Promise.TryResolve(new AudioBufferResult(
                        queued.Submission.Buffer,
                        tap.NodeId,
                        seq,
                        clockTicks,
                        queued.Submission.FrameCount,
                        dropped,
                        flags));
                }
            }
            else if (!tap.Flags.HasFlag(AudioNodeFlags.MeteringOnly))
            {
                _overrunCount++;
                tap.DroppedQuantaSinceLast++;
                EmitOrCoalesceXRunLocked(tap.NodeId, XRunKind.Overrun, 1, seq, clockTicks, ref pushes);
            }

            if (tap.MeteringEnabled)
            {
                EvaluateNodeMeteringLocked(
                    tap,
                    observedPlanar,
                    Math.Min((int)tap.ChannelCount, observedChannels),
                    frames,
                    sampleRateHz,
                    seq,
                    clockTicks,
                    limiterEngaged,
                    busMuted,
                    ref pushes);
            }
        }
    }

    private void ProcessNodeMeteringLocked(
        AudioNodeState node,
        int frames,
        uint sampleRateHz,
        ulong seq,
        ulong clockTicks,
        ref List<StreamPush>? pushes)
    {
        if (!node.MeteringEnabled || node.PlanarBuffer is null)
        {
            return;
        }

        var busMuted = node.Kind is AudioNodeKind.MixBus or AudioNodeKind.OutputBus
            && node.IncomingRoutes.Length > 0
            && AreAllRoutesMuted(node.IncomingRoutes);

        EvaluateNodeMeteringLocked(
            node,
            node.PlanarBuffer,
            node.ChannelCount,
            frames,
            sampleRateHz,
            seq,
            clockTicks,
            node.LimiterEngagedLastQuantum,
            busMuted,
            ref pushes);
    }

    private void EvaluateNodeMeteringLocked(
        AudioNodeState node,
        float[][] planar,
        int channelCount,
        int frames,
        uint sampleRateHz,
        ulong seq,
        ulong clockTicks,
        bool limiterEngaged,
        bool busMuted,
        ref List<StreamPush>? pushes)
    {
        if (!node.MeteringEnabled || node.MeteringIntervalQuanta == 0)
        {
            return;
        }

        if (node.MeteringCountdown > 1)
        {
            node.MeteringCountdown--;
            return;
        }

        node.MeteringCountdown = node.MeteringIntervalQuanta;

        var rootActive = _subscription.IsStreamActive(AudioStreamMask.Metering);
        var scopedStream = node.ScopedMeterSubscription;
        var scopedActive = scopedStream is not null && scopedStream.IsStreamActive(AudioStreamMask.Metering);

        if (!rootActive && !scopedActive)
        {
            return;
        }

        var meter = _meterAnalyzer.Analyze(
            node.NodeId,
            seq,
            clockTicks,
            planar,
            channelCount,
            frames,
            sampleRateHz,
            node.MeteringIncludeSpectrum,
            limiterEngaged,
            busMuted);

        if (rootActive)
        {
            if (node.HasPendingMeter || _subscription.Credits == 0)
            {
                if (node.HasPendingMeter)
                {
                    var existing = node.PendingMeter;
                    node.PendingMeter = AudioMeterAnalyzer.CoalesceToPeak(in existing, in meter);
                }
                else
                {
                    node.PendingMeter = meter;
                }

                node.HasPendingMeter = true;
            }
            else if (_subscription.TryReservePush(
                AudioStreamMask.Metering,
                AudioEventTag.AudioMeterEvent,
                meter.Encode(),
                ActorId,
                EdgeTileId,
                _deliverCallback,
                out var reserved))
            {
                pushes ??= [];
                pushes.Add(new StreamPush(_subscription, reserved));
            }
            else
            {
                node.PendingMeter = meter;
                node.HasPendingMeter = true;
            }
        }

        if (scopedActive && scopedStream is not null)
        {
            if (node.HasPendingScopedMeter || scopedStream.Credits == 0)
            {
                if (node.HasPendingScopedMeter)
                {
                    var existing = node.PendingScopedMeter;
                    node.PendingScopedMeter = AudioMeterAnalyzer.CoalesceToPeak(in existing, in meter);
                }
                else
                {
                    node.PendingScopedMeter = meter;
                }

                node.HasPendingScopedMeter = true;
            }
            else if (scopedStream.TryReservePush(
                AudioStreamMask.Metering,
                AudioEventTag.AudioMeterEvent,
                meter.Encode(),
                ActorId,
                EdgeTileId,
                _deliverCallback,
                out var scopedReserved))
            {
                pushes ??= [];
                pushes.Add(new StreamPush(scopedStream, scopedReserved));
            }
            else
            {
                node.PendingScopedMeter = meter;
                node.HasPendingScopedMeter = true;
            }
        }
    }

    private void EmitOrCoalesceQuantumTickLocked(
        ulong seq,
        ulong sampleFrameIndex,
        ulong clockTicks,
        uint activeRoutes,
        ref List<StreamPush>? pushes)
    {
        if (!_subscription.IsStreamActive(AudioStreamMask.QuantumTick))
        {
            return;
        }

        if (_hasPendingQuantumTick || _subscription.Credits == 0)
        {
            var coalesced = _hasPendingQuantumTick ? _pendingQuantumTick.CoalescedQuanta + 1 : 0U;
            _pendingQuantumTick = new QuantumTickEvent(seq, sampleFrameIndex, clockTicks, coalesced, activeRoutes);
            _hasPendingQuantumTick = true;
            return;
        }

        var evt = new QuantumTickEvent(seq, sampleFrameIndex, clockTicks, CoalescedQuanta: 0, activeRoutes);
        if (_subscription.TryReservePush(
            AudioStreamMask.QuantumTick,
            AudioEventTag.QuantumTick,
            evt.Encode(),
            ActorId,
            EdgeTileId,
            _deliverCallback,
            out var reserved))
        {
            pushes ??= [];
            pushes.Add(new StreamPush(_subscription, reserved));
        }
        else
        {
            _pendingQuantumTick = evt;
            _hasPendingQuantumTick = true;
        }
    }

    private void EmitOrCoalesceXRunLocked(
        uint nodeId,
        XRunKind kind,
        ulong deltaCount,
        ulong seq,
        ulong clockTicks,
        ref List<StreamPush>? pushes)
    {
        if (!_subscription.IsStreamActive(AudioStreamMask.XRunTelemetry))
        {
            return;
        }

        var key = new XRunKey(nodeId, kind);
        if (!_pendingXRuns.TryGetValue(key, out var pending))
        {
            pending = new PendingXRunState();
            _pendingXRuns[key] = pending;
        }

        if (pending.HasPending || _subscription.Credits == 0)
        {
            pending.HasPending = true;
            pending.QuantumSeq = seq;
            pending.ClockTicks = clockTicks;
            pending.AccumulatedCount += deltaCount;
            return;
        }

        var evt = new XRunTelemetryEvent(seq, clockTicks, nodeId, kind, deltaCount);
        if (_subscription.TryReservePush(
            AudioStreamMask.XRunTelemetry,
            AudioEventTag.XRunTelemetry,
            evt.Encode(),
            ActorId,
            EdgeTileId,
            _deliverCallback,
            out var reserved))
        {
            pushes ??= [];
            pushes.Add(new StreamPush(_subscription, reserved));
        }
        else
        {
            pending.HasPending = true;
            pending.QuantumSeq = seq;
            pending.ClockTicks = clockTicks;
            pending.AccumulatedCount += deltaCount;
        }
    }

    private void FlushPendingEventsLocked(ref List<StreamPush>? pushes)
    {
        // 1. Endpoint hot-plug/unplug events (never dropped)
        if (_subscription.IsStreamActive(AudioStreamMask.EndpointEvents))
        {
            foreach (var kvp in _pendingEndpointEvents)
            {
                var pending = kvp.Value;
                if (!pending.HasPending || pending.Payload is null || _subscription.Credits == 0)
                {
                    continue;
                }

                if (_subscription.TryReservePush(
                    AudioStreamMask.EndpointEvents,
                    pending.EventTag,
                    pending.Payload,
                    ActorId,
                    EdgeTileId,
                    _deliverCallback,
                    out var reserved))
                {
                    pending.HasPending = false;
                    pending.Payload = null;
                    pushes ??= [];
                    pushes.Add(new StreamPush(_subscription, reserved));
                }
            }
        }

        // 2. Coalesced-to-peak inline AudioMeterEvent records (ascending NodeId)
        if (_subscription.IsStreamActive(AudioStreamMask.Metering))
        {
            for (var i = 0; i < _meteredNodes.Length; i++)
            {
                var node = _meteredNodes[i];
                if (!node.HasPendingMeter || _subscription.Credits == 0)
                {
                    continue;
                }

                if (_subscription.TryReservePush(
                    AudioStreamMask.Metering,
                    AudioEventTag.AudioMeterEvent,
                    node.PendingMeter.Encode(),
                    ActorId,
                    EdgeTileId,
                    _deliverCallback,
                    out var reserved))
                {
                    node.HasPendingMeter = false;
                    pushes ??= [];
                    pushes.Add(new StreamPush(_subscription, reserved));
                }
            }
        }

        // 3. Coalesced XRunTelemetry records
        if (_subscription.IsStreamActive(AudioStreamMask.XRunTelemetry))
        {
            foreach (var kvp in _pendingXRuns)
            {
                var pending = kvp.Value;
                if (!pending.HasPending || _subscription.Credits == 0)
                {
                    continue;
                }

                var evt = new XRunTelemetryEvent(
                    pending.QuantumSeq,
                    pending.ClockTicks,
                    kvp.Key.NodeId,
                    kvp.Key.Kind,
                    pending.AccumulatedCount);

                if (_subscription.TryReservePush(
                    AudioStreamMask.XRunTelemetry,
                    AudioEventTag.XRunTelemetry,
                    evt.Encode(),
                    ActorId,
                    EdgeTileId,
                    _deliverCallback,
                    out var reserved))
                {
                    pending.HasPending = false;
                    pending.AccumulatedCount = 0;
                    pushes ??= [];
                    pushes.Add(new StreamPush(_subscription, reserved));
                }
            }
        }

        // 4. Coalesced QuantumTick
        if (_hasPendingQuantumTick
            && _subscription.IsStreamActive(AudioStreamMask.QuantumTick)
            && _subscription.Credits > 0)
        {
            if (_subscription.TryReservePush(
                AudioStreamMask.QuantumTick,
                AudioEventTag.QuantumTick,
                _pendingQuantumTick.Encode(),
                ActorId,
                EdgeTileId,
                _deliverCallback,
                out var reserved))
            {
                _hasPendingQuantumTick = false;
                pushes ??= [];
                pushes.Add(new StreamPush(_subscription, reserved));
            }
        }
    }

    private void DeliverReservedPushes(List<StreamPush>? pushes)
    {
        if (pushes is null || pushes.Count == 0)
        {
            return;
        }

        for (var i = 0; i < pushes.Count; i++)
        {
            var entry = pushes[i];
            var result = entry.Push.Deliver();
            lock (_sync)
            {
                entry.Stream.CompletePush(entry.Push, result, out _);
            }
        }
    }

    /// <summary>
    /// Validates acyclicity and max directed path depth (&lt;= 4) of the routing graph with tentative edge
    /// <c>(srcNodeId -&gt; dstNodeId)</c> without mutating <see cref="_routes"/>.
    /// </summary>
    private bool ValidateAcyclicAndDepthLocked(uint tentativeSrc, uint tentativeDst)
    {
        var inDegree = new Dictionary<uint, int>(_nodes.Count);
        var outgoing = new Dictionary<uint, List<uint>>(_nodes.Count);
        var depth = new Dictionary<uint, int>(_nodes.Count);

        foreach (var node in _nodes.Values)
        {
            if (node.Kind == AudioNodeKind.TapNode)
            {
                continue;
            }

            inDegree[node.NodeId] = 0;
            outgoing[node.NodeId] = [];
            depth[node.NodeId] = 0;
        }

        foreach (var route in _routes.Values)
        {
            outgoing[route.Src.NodeId].Add(route.Dst.NodeId);
            inDegree[route.Dst.NodeId]++;
        }

        outgoing[tentativeSrc].Add(tentativeDst);
        inDegree[tentativeDst]++;

        var queue = new Queue<uint>(inDegree.Count);
        foreach (var kvp in inDegree)
        {
            if (kvp.Value == 0)
            {
                queue.Enqueue(kvp.Key);
            }
        }

        var visited = 0;
        var maxPathDepth = 0;

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            visited++;
            var curDepth = depth[current];

            var neighbors = outgoing[current];
            for (var i = 0; i < neighbors.Count; i++)
            {
                var next = neighbors[i];
                var nextDepth = curDepth + 1;
                if (nextDepth > maxPathDepth)
                {
                    maxPathDepth = nextDepth;
                }

                if (nextDepth > depth[next])
                {
                    depth[next] = nextDepth;
                }

                inDegree[next]--;
                if (inDegree[next] == 0)
                {
                    queue.Enqueue(next);
                }
            }
        }

        return visited == inDegree.Count && maxPathDepth <= AudioDspConstants.MaxGraphDepth;
    }

    private void RebuildTopologyCacheLocked()
    {
        var inputs = new List<AudioNodeState>();
        var captures = new List<AudioNodeState>();
        var buses = new List<AudioNodeState>();

        foreach (var node in _nodes.Values)
        {
            node.HasActiveOutgoingRoutes = false;
            node.IncomingRoutes = [];
            node.PreFaderTaps = [];
            node.PostFaderTaps = [];
            node.PostLimiterTaps = [];

            switch (node.Kind)
            {
                case AudioNodeKind.InputStream:
                    inputs.Add(node);
                    break;
                case AudioNodeKind.CaptureStream:
                    captures.Add(node);
                    break;
                case AudioNodeKind.MixBus:
                case AudioNodeKind.OutputBus:
                    buses.Add(node);
                    break;
            }
        }

        inputs.Sort(static (a, b) => a.NodeId.CompareTo(b.NodeId));
        captures.Sort(static (a, b) => a.NodeId.CompareTo(b.NodeId));

        // Build per-bus incoming routes sorted by canonical ascending (SrcNodeId, RouteId)
        var incomingMap = new Dictionary<uint, List<AudioRouteState>>(buses.Count);
        var busInDegree = new Dictionary<uint, int>(buses.Count);
        var busOutgoing = new Dictionary<uint, List<uint>>(buses.Count);

        for (var i = 0; i < buses.Count; i++)
        {
            var id = buses[i].NodeId;
            incomingMap[id] = [];
            busInDegree[id] = 0;
            busOutgoing[id] = [];
        }

        foreach (var route in _routes.Values)
        {
            route.Src.HasActiveOutgoingRoutes = true;
            incomingMap[route.Dst.NodeId].Add(route);
            if (route.Src.Kind is AudioNodeKind.MixBus or AudioNodeKind.OutputBus)
            {
                busOutgoing[route.Src.NodeId].Add(route.Dst.NodeId);
                busInDegree[route.Dst.NodeId]++;
            }
        }

        for (var i = 0; i < buses.Count; i++)
        {
            var list = incomingMap[buses[i].NodeId];
            list.Sort(static (a, b) =>
            {
                var srcCmp = a.Src.NodeId.CompareTo(b.Src.NodeId);
                return srcCmp != 0 ? srcCmp : a.RouteId.CompareTo(b.RouteId);
            });
            buses[i].IncomingRoutes = list.ToArray();
        }

        // Deterministic Kahn's topological sort over buses (breaking ties by ascending NodeId)
        var ready = new List<uint>();
        foreach (var kvp in busInDegree)
        {
            if (kvp.Value == 0)
            {
                ready.Add(kvp.Key);
            }
        }

        ready.Sort();
        var topo = new List<AudioNodeState>(buses.Count);
        while (ready.Count > 0)
        {
            var currentId = ready[0];
            ready.RemoveAt(0);
            topo.Add(_nodes[currentId]);

            var nextList = busOutgoing[currentId];
            for (var i = 0; i < nextList.Count; i++)
            {
                var nextId = nextList[i];
                busInDegree[nextId]--;
                if (busInDegree[nextId] == 0)
                {
                    ready.Add(nextId);
                    ready.Sort();
                }
            }
        }

        // Attach TapNodes to their target nodes in ascending NodeId order
        var tapGroups = new Dictionary<(uint TargetId, TapPoint Point), List<AudioNodeState>>();
        foreach (var node in _nodes.Values)
        {
            if (node.Kind != AudioNodeKind.TapNode)
            {
                continue;
            }

            var tapKey = (node.EndpointOrTargetId, node.TapPoint);
            if (!tapGroups.TryGetValue(tapKey, out var list))
            {
                list = [];
                tapGroups[tapKey] = list;
            }

            list.Add(node);
        }

        foreach (var kvp in tapGroups)
        {
            if (!_nodes.TryGetValue(kvp.Key.TargetId, out var target))
            {
                continue;
            }

            kvp.Value.Sort(static (a, b) => a.NodeId.CompareTo(b.NodeId));
            var arr = kvp.Value.ToArray();
            switch (kvp.Key.Point)
            {
                case TapPoint.PreFader:
                    target.PreFaderTaps = arr;
                    break;
                case TapPoint.PostFader:
                    target.PostFaderTaps = arr;
                    break;
                case TapPoint.PostLimiter:
                    target.PostLimiterTaps = arr;
                    break;
            }
        }

        _inputNodes = inputs.ToArray();
        _captureNodes = captures.ToArray();
        _topoBusNodes = topo.ToArray();
        RebuildMeteredNodesCacheLocked();
    }

    private void RebuildMeteredNodesCacheLocked()
    {
        var metered = new List<AudioNodeState>();
        foreach (var node in _nodes.Values)
        {
            if (node.MeteringEnabled)
            {
                metered.Add(node);
            }
        }

        metered.Sort(static (a, b) => a.NodeId.CompareTo(b.NodeId));
        _meteredNodes = metered.ToArray();
    }

    private void AbortNodeBuffersLocked(AudioNodeState node, ref List<HardwarePromise<AudioBufferResult>>? aborted)
    {
        while (node.BufferQueue.Count > 0)
        {
            var item = node.BufferQueue.Dequeue();
            _buffers.TryReturnToCompute(item.Submission.Buffer, out _);
            _promisesByTicket.Remove(item.TicketId);
            aborted ??= [];
            aborted.Add(item.Promise);
        }
    }

    private void ClearPendingXRunsForNodeLocked(uint nodeId)
    {
        List<XRunKey>? toRemove = null;
        foreach (var key in _pendingXRuns.Keys)
        {
            if (key.NodeId == nodeId)
            {
                toRemove ??= [];
                toRemove.Add(key);
            }
        }

        if (toRemove is not null)
        {
            for (var i = 0; i < toRemove.Count; i++)
            {
                _pendingXRuns.Remove(toRemove[i]);
            }
        }
    }

    private int CountNodesOfKindLocked(AudioNodeKind kind)
    {
        var count = 0;
        foreach (var node in _nodes.Values)
        {
            if (node.Kind == kind)
            {
                count++;
            }
        }

        return count;
    }

    private uint FindDefaultEndpointId(AudioEndpointDirection direction)
    {
        var endpoints = _backend.GetEndpoints();
        for (var i = 0; i < endpoints.Count; i++)
        {
            if (endpoints[i].Direction == direction)
            {
                return endpoints[i].EndpointId;
            }
        }

        return 0;
    }

    private bool IsSampleFormatSupported(SampleFormat format) => format switch
    {
        SampleFormat.Float32Planar => true,
        SampleFormat.Pcm16Interleaved or SampleFormat.Pcm24In32Interleaved => Features.HasFlag(AudioDspFeatureFlags.SupportsPcmConversion),
        _ => false,
    };

    private static bool AreAllRoutesMuted(AudioRouteState[] routes)
    {
        for (var i = 0; i < routes.Length; i++)
        {
            if (!routes[i].Muted && !routes[i].Removing)
            {
                return false;
            }
        }

        return true;
    }

    private static float[][] CreatePlanar(int channels, int frames)
    {
        var arr = new float[channels][];
        for (var c = 0; c < channels; c++)
        {
            arr[c] = new float[frames];
        }

        return arr;
    }
}
