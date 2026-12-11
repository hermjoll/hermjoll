using System.Buffers.Binary;
using Laeradr.Isa.Model;
using Laeradr.Simulator;
using Laeradr.Simulator.Interconnect;
using Laeradr.Simulator.Observability;
using Laeradr.Simulator.Tile;

namespace Laeradr.Peripherals.Bus;

/// <summary>
/// Delayed command submission queued when <see cref="IFaultInjector.GetIoDelaySteps"/> returns a positive delay.
/// </summary>
public sealed class DelayedPeripheralCommand
{
    public DelayedPeripheralCommand(
        CapabilityToken capability,
        ulong commandOrTag,
        ulong argument,
        ReadOnlyMemory<byte> payload,
        uint senderActorId,
        int remainingDelaySteps,
        HardwarePromise<EdgeIoResponse> promise)
    {
        Capability = capability;
        CommandOrTag = commandOrTag;
        Argument = argument;
        Payload = payload;
        SenderActorId = senderActorId;
        RemainingDelaySteps = remainingDelaySteps;
        Promise = promise;
    }

    public CapabilityToken Capability { get; }

    public ulong CommandOrTag { get; }

    public ulong Argument { get; }

    public ReadOnlyMemory<byte> Payload { get; }

    public uint SenderActorId { get; }

    public int RemainingDelaySteps { get; set; }

    public HardwarePromise<EdgeIoResponse> Promise { get; }
}

/// <summary>
/// Coordinates <see cref="DeviceDirectoryEdgeActor"/>, <see cref="BufferCapTable"/>,
/// <see cref="ChipSimulator"/> edge-actor registration, hardware <c>CAP</c> permission/generation enforcement,
/// deterministic <c>(MergeChoice, IoReply)</c> replay logging, and <see cref="IFaultInjector"/> hooks.
/// </summary>
public sealed class PeripheralBus
{
    private sealed class SinkMailbox
    {
        public SinkMailbox(uint actorId, Action<PushedHardwareEvent>? callback)
        {
            ActorId = actorId;
            Callback = callback;
        }

        public uint ActorId { get; }

        public Action<PushedHardwareEvent>? Callback { get; }

        public Queue<PushedHardwareEvent> Events { get; } = new();

        public ulong NextMergeSequence { get; set; }
    }

    private readonly Lock _busLock = new();
    private readonly ActorDirectory _actors;
    private readonly ReplayRecorder _replayRecorder = new();
    private readonly ReplayPlayer? _replayPlayer;
    private readonly bool _enableReplayRecording;
    private readonly Dictionary<uint, SinkMailbox> _sinks = [];
    private readonly List<DelayedPeripheralCommand> _delayedCommands = [];
    private readonly Dictionary<ushort, ulong> _edgeIoSequences = [];

    public PeripheralBus(
        ChipSimulator simulator,
        ReplayLog? replayInput = null,
        ushort directoryEdgeTileId = 0,
        bool enableReplayRecording = true)
        : this(
            simulator?.Actors ?? throw new ArgumentNullException(nameof(simulator)),
            simulator.ClockActor,
            simulator.Router.FaultInjector,
            replayInput,
            directoryEdgeTileId,
            enableReplayRecording)
    {
        Simulator = simulator;
        Simulator.AttachBufferCapBackend(Buffers);
    }

    public PeripheralBus(
        ActorDirectory actorDirectory,
        ClockEdgeActor clockActor,
        IFaultInjector? faultInjector = null,
        ReplayLog? replayInput = null,
        ushort directoryEdgeTileId = 0,
        bool enableReplayRecording = true)
    {
        ArgumentNullException.ThrowIfNull(actorDirectory);
        ArgumentNullException.ThrowIfNull(clockActor);

        _actors = actorDirectory;
        Clock = clockActor;
        FaultInjector = faultInjector ?? NullFaultInjector.Instance;
        _replayPlayer = replayInput is not null ? new ReplayPlayer(replayInput) : null;
        _enableReplayRecording = enableReplayRecording;
        Buffers = new BufferCapTable();
        Directory = new DeviceDirectoryEdgeActor(_actors, clockActor, directoryEdgeTileId, actorDirectoryLock: _busLock);
        Directory.AttachEventDelivery(DeliverPushedEvent);
        Directory.SetActorDetachedHook(actorId => AbortDelayedCommandsForActor(actorId, HardwareErrorCodes.DeviceDisconnected));
        RootDirectoryCap = Directory.CreateBootRootCapability();
    }

    public ChipSimulator? Simulator { get; }

    public ClockEdgeActor Clock { get; }

    public IFaultInjector FaultInjector { get; }

    public BufferCapTable Buffers { get; }

    public DeviceDirectoryEdgeActor Directory { get; }

    public CapabilityToken RootDirectoryCap { get; }

    public bool IsReplaying => _replayPlayer is not null;

    public int PendingDelayedCommandCount
    {
        get
        {
            lock (_busLock)
            {
                return _delayedCommands.Count;
            }
        }
    }

    public ReplayLog ExportReplayLog()
    {
        lock (_busLock)
        {
            return _replayRecorder.ToReplayLog();
        }
    }

    public DeviceDescriptor AttachPeripheral(IPeripheralEdgeActor peripheral) =>
        Directory.AttachDevice(peripheral);

    public bool DetachPeripheral(uint deviceId, ushort reason = 0) =>
        Directory.DetachDevice(deviceId, reason);

    /// <summary>
    /// Checks <see cref="IFaultInjector.IsTilePoweredOff"/> for all attached peripherals and triggers
    /// fail-closed hot-unplug for any edge tile that has lost power at <paramref name="globalStep"/>.
    /// </summary>
    public int CheckTilePowerFaults(ulong globalStep)
    {
        var attached = Directory.GetAttachedPeripherals();
        var detachedCount = 0;
        for (var i = 0; i < attached.Count; i++)
        {
            var peripheral = attached[i];
            if (FaultInjector.IsTilePoweredOff(peripheral.EdgeTileId, globalStep))
            {
                if (Directory.DetachDevice(peripheral.DeviceId, reason: HardwareErrorCodes.DeviceReset))
                {
                    detachedCount++;
                }
            }
        }

        return detachedCount;
    }

    /// <summary>
    /// Registers an actor mailbox sink that can receive credit-gated pushed hardware events.
    /// </summary>
    public CapabilityToken RegisterSink(
        uint sinkActorId,
        ushort hostTileId = 0,
        Action<PushedHardwareEvent>? onEvent = null)
    {
        lock (_busLock)
        {
            var entry = _actors.RegisterActor(sinkActorId, hostTileId, initialGeneration: 1);
            _sinks[sinkActorId] = new SinkMailbox(sinkActorId, onEvent);
            return new CapabilityToken(sinkActorId, entry.Generation, CapPermissions.Send | CapPermissions.Receive, IsCapabilityTagged: true);
        }
    }

    public bool RevokeSink(uint sinkActorId)
    {
        lock (_busLock)
        {
            return _actors.RevokeActorCapabilities(sinkActorId);
        }
    }

    public bool TerminateSink(uint sinkActorId)
    {
        lock (_busLock)
        {
            return _actors.TerminateActor(sinkActorId);
        }
    }

    public bool TryDequeueSinkEvent(uint sinkActorId, out PushedHardwareEvent evt)
    {
        lock (_busLock)
        {
            if (_sinks.TryGetValue(sinkActorId, out var mailbox) && mailbox.Events.Count > 0)
            {
                evt = mailbox.Events.Dequeue();
                return true;
            }

            evt = default;
            return false;
        }
    }

    public IReadOnlyList<PushedHardwareEvent> DrainSinkEvents(uint sinkActorId)
    {
        lock (_busLock)
        {
            if (!_sinks.TryGetValue(sinkActorId, out var mailbox) || mailbox.Events.Count == 0)
            {
                return [];
            }

            var list = new List<PushedHardwareEvent>(mailbox.Events.Count);
            while (mailbox.Events.Count > 0)
            {
                list.Add(mailbox.Events.Dequeue());
            }

            return list;
        }
    }

    public int GetSinkEventCount(uint sinkActorId)
    {
        lock (_busLock)
        {
            return _sinks.TryGetValue(sinkActorId, out var mailbox) ? mailbox.Events.Count : 0;
        }
    }

    /// <summary>
    /// Dispatches a hardware-checked capability message to any registered edge-tile actor
    /// (<see cref="DeviceDirectoryEdgeActor"/>, <see cref="ClockEdgeActor"/>, Display, Input, IMU, NIC).
    /// </summary>
    public EdgeIoResponse Send(
        CapabilityToken capability,
        ulong commandOrTag,
        ulong argument = 0,
        ReadOnlyMemory<byte> payload = default,
        uint senderActorId = 65536)
    {
        var validationError = ValidateDispatch(capability, commandOrTag, out var actorEntry, out var edgeActor);
        if (validationError != 0)
        {
            return EdgeIoResponse.Fail(validationError);
        }

        var edgeTileId = edgeActor!.EdgeTileId;
        var reqSeq = AllocateEdgeSequence(edgeTileId);

        if (FaultInjector.ShouldFailIo(edgeTileId, reqSeq, out var injectedError))
        {
            var failResponse = EdgeIoResponse.Fail(injectedError);
            if (_enableReplayRecording)
            {
                lock (_busLock)
                {
                    _replayRecorder.RecordIoReply(edgeTileId, reqSeq, ReadOnlySpan<byte>.Empty, succeeded: false, errorCode: injectedError);
                }
            }

            return failResponse;
        }

        var request = new EdgeIoRequest(
            actorEntry!.ActorId,
            edgeTileId,
            reqSeq,
            senderActorId,
            commandOrTag,
            argument,
            payload,
            capability.Permissions);

        EdgeIoResponse response;
        if (_replayPlayer is not null && _replayPlayer.TryGetIoReply(edgeTileId, reqSeq, out var recorded))
        {
            response = ToEdgeIoResponse(recorded);
            if (edgeActor is IReplayableEdgeTileActor replayable)
            {
                // Replayable DMA/non-deterministic edge actors apply recorded DMA bytes without invoking live hardware.
                replayable.ApplyRecordedReply(request, response);
            }
            else
            {
                // Legacy stateful edge actors (e.g., Directory/IMU subscriptions) still advance deterministic local state.
                _ = edgeActor.HandleMessage(request);
            }
        }
        else
        {
            response = edgeActor.HandleMessage(request);
        }

        if (_enableReplayRecording)
        {
            lock (_busLock)
            {
                _replayRecorder.RecordIoReply(
                    edgeTileId,
                    reqSeq,
                    response.PayloadBytes.Span,
                    response.Succeeded,
                    response.ErrorCode,
                    response.ScalarResult,
                    hasExplicitScalar: true);
            }
        }

        return response;
    }

    /// <summary>
    /// Dispatches a command honoring <see cref="IFaultInjector.GetIoDelaySteps"/> as an asynchronous
    /// <see cref="HardwarePromise{T}"/> resolved by <see cref="AdvanceDelayedCommands"/>.
    /// </summary>
    public HardwarePromise<EdgeIoResponse> SendDeferred(
        CapabilityToken capability,
        ulong commandOrTag,
        ulong argument = 0,
        ReadOnlyMemory<byte> payload = default,
        uint senderActorId = 65536)
    {
        var validationError = ValidateDispatch(capability, commandOrTag, out _, out var edgeActor);
        if (validationError != 0)
        {
            return HardwarePromise.FromError<EdgeIoResponse>(validationError);
        }

        var edgeTileId = edgeActor!.EdgeTileId;
        ulong previewSeq;
        lock (_busLock)
        {
            previewSeq = _edgeIoSequences.GetValueOrDefault(edgeTileId);
        }

        var delaySteps = FaultInjector.GetIoDelaySteps(edgeTileId, previewSeq);
        if (delaySteps <= 0)
        {
            var response = Send(capability, commandOrTag, argument, payload, senderActorId);
            return response.Succeeded
                ? HardwarePromise.FromResult(response)
                : HardwarePromise.FromError<EdgeIoResponse>(response.ErrorCode);
        }

        var promise = new HardwarePromise<EdgeIoResponse>();
        lock (_busLock)
        {
            _delayedCommands.Add(new DelayedPeripheralCommand(
                capability,
                commandOrTag,
                argument,
                payload.IsEmpty ? [] : payload.ToArray(),
                senderActorId,
                delaySteps,
                promise));
        }

        return promise;
    }

    /// <summary>
    /// Advances delayed peripheral commands by one simulation step, executing any whose delay reaches zero
    /// in strict FIFO submission order.
    /// </summary>
    public int AdvanceDelayedCommands()
    {
        List<DelayedPeripheralCommand>? ready = null;
        lock (_busLock)
        {
            var writeIndex = 0;
            for (var i = 0; i < _delayedCommands.Count; i++)
            {
                var pending = _delayedCommands[i];
                pending.RemainingDelaySteps--;
                if (pending.RemainingDelaySteps <= 0)
                {
                    ready ??= [];
                    ready.Add(pending);
                }
                else
                {
                    _delayedCommands[writeIndex++] = pending;
                }
            }

            if (writeIndex < _delayedCommands.Count)
            {
                _delayedCommands.RemoveRange(writeIndex, _delayedCommands.Count - writeIndex);
            }
        }

        if (ready is null)
        {
            return 0;
        }

        for (var i = 0; i < ready.Count; i++)
        {
            var pending = ready[i];
            var response = Send(
                pending.Capability,
                pending.CommandOrTag,
                pending.Argument,
                pending.Payload,
                pending.SenderActorId);
            if (response.Succeeded)
            {
                pending.Promise.TryResolve(response);
            }
            else
            {
                pending.Promise.TryFail(response.ErrorCode);
            }
        }

        return ready.Count;
    }

    private void AbortDelayedCommandsForActor(uint actorId, ushort errorCode)
    {
        List<DelayedPeripheralCommand>? aborted = null;
        lock (_busLock)
        {
            var writeIndex = 0;
            for (var i = 0; i < _delayedCommands.Count; i++)
            {
                var pending = _delayedCommands[i];
                if (pending.Capability.TargetActorId == actorId)
                {
                    aborted ??= [];
                    aborted.Add(pending);
                }
                else
                {
                    _delayedCommands[writeIndex++] = pending;
                }
            }

            if (writeIndex < _delayedCommands.Count)
            {
                _delayedCommands.RemoveRange(writeIndex, _delayedCommands.Count - writeIndex);
            }
        }

        if (aborted is not null)
        {
            for (var i = 0; i < aborted.Count; i++)
            {
                aborted[i].Promise.TryFail(errorCode);
            }
        }
    }

    public static ulong PackSubscribeArg(uint streamMask, uint credits) =>
        ((ulong)streamMask << 32) | credits;

    private ushort ValidateDispatch(
        CapabilityToken capability,
        ulong commandOrTag,
        out ActorEntry? actorEntry,
        out IEdgeTileActor? edgeActor)
    {
        actorEntry = null;
        edgeActor = null;

        if (!capability.IsCapabilityTagged)
        {
            return HardwareErrorCodes.Revoked;
        }

        if ((capability.Permissions & CapPermissions.Send) == 0)
        {
            return HardwareErrorCodes.PermissionDenied;
        }

        if (Directory.TryGetPeripheral(capability.TargetActorId, out var peripheral, out var state, out var currentGen))
        {
            if (state == DeviceState.Detached)
            {
                return HardwareErrorCodes.DeviceDisconnected;
            }

            if (currentGen != capability.Generation)
            {
                return HardwareErrorCodes.Revoked;
            }

            lock (_busLock)
            {
                if (!_actors.TryGetActor(capability.TargetActorId, out actorEntry) || actorEntry?.EdgeActor is null)
                {
                    return HardwareErrorCodes.Revoked;
                }
            }

            edgeActor = actorEntry.EdgeActor;
            if (peripheral is not null)
            {
                var required = peripheral.GetRequiredPermissions(commandOrTag);
                if (required is null)
                {
                    return HardwareErrorCodes.ContractViolation;
                }

                if (!capability.HasPermissions(required.Value))
                {
                    return HardwareErrorCodes.PermissionDenied;
                }
            }

            return 0;
        }

        lock (_busLock)
        {
            if (!_actors.TryGetActor(capability.TargetActorId, out actorEntry) || actorEntry?.EdgeActor is null)
            {
                return HardwareErrorCodes.Revoked;
            }

            if (!actorEntry.IsAlive || actorEntry.Generation != capability.Generation)
            {
                return HardwareErrorCodes.Revoked;
            }
        }

        edgeActor = actorEntry.EdgeActor;
        if (edgeActor is IPeripheralEdgeActor dirOrPeripheral)
        {
            var required = dirOrPeripheral.GetRequiredPermissions(commandOrTag);
            if (required is null)
            {
                return HardwareErrorCodes.ContractViolation;
            }

            if (!capability.HasPermissions(required.Value))
            {
                return HardwareErrorCodes.PermissionDenied;
            }
        }

        return 0;
    }

    private ushort DeliverPushedEvent(CapabilityToken sinkCap, PushedHardwareEvent evt)
    {
        if (!sinkCap.IsCapabilityTagged)
        {
            return HardwareErrorCodes.Revoked;
        }

        if ((sinkCap.Permissions & CapPermissions.Send) == 0)
        {
            return HardwareErrorCodes.PermissionDenied;
        }

        Action<PushedHardwareEvent>? callback = null;
        PushedHardwareEvent effectiveEvent;
        var hasLegacySink = false;
        ulong ioSeq;
        lock (_busLock)
        {
            if (!_actors.IsCapabilityValid(sinkCap.TargetActorId, sinkCap.Generation))
            {
                return HardwareErrorCodes.Revoked;
            }

            hasLegacySink = _sinks.ContainsKey(sinkCap.TargetActorId);
            if (!hasLegacySink && Simulator is null)
            {
                return HardwareErrorCodes.Revoked;
            }

            ioSeq = AllocateEdgeSequenceLocked(evt.EdgeTileId);
            effectiveEvent = evt;
            if (_replayPlayer is not null && _replayPlayer.TryGetIoReply(evt.EdgeTileId, ioSeq, out var recorded))
            {
                effectiveEvent = evt with { Payload = recorded.PayloadBytes };
            }
        }

        // Live bridge into ChipSimulator: inject a real SEND_MSG frame into the target actor's tile MERGE mailbox.
        // Check the return value BEFORE committing sink delivery so failed/backpressured pushes do not consume credits.
        if (Simulator is not null)
        {
            var enqueued = Simulator.EnqueueExternalSendMessage(
                targetActorId: sinkCap.TargetActorId,
                senderActorId: effectiveEvent.SourceActorId,
                capabilityGeneration: sinkCap.Generation,
                permissions: sinkCap.Permissions,
                eventTag: effectiveEvent.EventTag,
                eventSequence: effectiveEvent.EventSequence,
                payload: effectiveEvent.Payload,
                sourceEdgeTileId: effectiveEvent.EdgeTileId);
            if (!enqueued)
            {
                return Simulator.Actors.IsCapabilityValid(sinkCap.TargetActorId, sinkCap.Generation)
                    ? HardwareErrorCodes.QueueFull
                    : HardwareErrorCodes.Revoked;
            }
        }

        lock (_busLock)
        {
            if (_sinks.TryGetValue(sinkCap.TargetActorId, out var mailbox))
            {
                var mergeSeq = mailbox.NextMergeSequence++;
                if (_enableReplayRecording)
                {
                    _replayRecorder.RecordIoReply(
                        effectiveEvent.EdgeTileId,
                        ioSeq,
                        effectiveEvent.Payload.Span,
                        succeeded: true,
                        errorCode: 0);

                    var msgHash = ContentHash.ComputeSha256(effectiveEvent.Payload.Span);
                    _replayRecorder.RecordMergeChoice(
                        mailbox.ActorId,
                        mergeSeq,
                        effectiveEvent.SourceActorId,
                        msgHash);
                }

                mailbox.Events.Enqueue(effectiveEvent);
                callback = mailbox.Callback;
            }
            else if (_enableReplayRecording)
            {
                _replayRecorder.RecordIoReply(
                    effectiveEvent.EdgeTileId,
                    ioSeq,
                    effectiveEvent.Payload.Span,
                    succeeded: true,
                    errorCode: 0);
            }
        }

        callback?.Invoke(effectiveEvent);
        return 0;
    }

    private ulong AllocateEdgeSequence(ushort edgeTileId)
    {
        lock (_busLock)
        {
            return AllocateEdgeSequenceLocked(edgeTileId);
        }
    }

    private ulong AllocateEdgeSequenceLocked(ushort edgeTileId)
    {
        var seq = _edgeIoSequences.GetValueOrDefault(edgeTileId);
        _edgeIoSequences[edgeTileId] = seq + 1;
        return seq;
    }

    private static EdgeIoResponse ToEdgeIoResponse(IoReply recorded)
    {
        if (!recorded.Succeeded)
        {
            return EdgeIoResponse.Fail(recorded.ErrorCode);
        }

        var scalar = recorded.HasExplicitScalar
            ? recorded.ScalarResult
            : recorded.PayloadBytes.Length >= 8
                ? BinaryPrimitives.ReadUInt64LittleEndian(recorded.PayloadBytes.Span)
                : recorded.PayloadBytes.Length >= 4
                    ? BinaryPrimitives.ReadUInt32LittleEndian(recorded.PayloadBytes.Span)
                    : 0UL;
        return EdgeIoResponse.OkScalar(scalar, recorded.PayloadBytes);
    }
}
