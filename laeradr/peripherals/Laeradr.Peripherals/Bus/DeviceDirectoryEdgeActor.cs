using System.Buffers.Binary;
using Laeradr.Simulator.Interconnect;
using Laeradr.Simulator.Observability;
using Laeradr.Simulator.Tile;

namespace Laeradr.Peripherals.Bus;

public static class DeviceDirectoryStreamMask
{
    public const uint Attached = 1U << 0;
    public const uint Detached = 1U << 1;
    public const uint All = Attached | Detached;
}

public static class DeviceDirectoryEventTag
{
    public const ushort DeviceAttached = 0x0001;
    public const ushort DeviceDetached = 0x0002;
    public const ushort ManifestResyncRequired = 0x0003;
}

public readonly record struct DeviceAttachedEvent(ulong ManifestEpoch, DeviceDescriptor Descriptor)
{
    public const int ByteSize = 8 + DeviceDescriptor.ByteSize;

    public byte[] Encode()
    {
        var bytes = new byte[ByteSize];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(0, 8), ManifestEpoch);
        Descriptor.WriteTo(bytes.AsSpan(8, DeviceDescriptor.ByteSize));
        return bytes;
    }

    public static DeviceAttachedEvent Decode(ReadOnlySpan<byte> source)
    {
        if (source.Length < ByteSize)
        {
            throw new ArgumentException($"DeviceAttachedEvent requires at least {ByteSize} bytes.", nameof(source));
        }

        var epoch = BinaryPrimitives.ReadUInt64LittleEndian(source[0..8]);
        var desc = DeviceDescriptor.ReadFrom(source.Slice(8, DeviceDescriptor.ByteSize));
        return new DeviceAttachedEvent(epoch, desc);
    }
}

public readonly record struct DeviceDetachedEvent(
    ulong ManifestEpoch,
    uint DeviceId,
    uint ActorId,
    ushort Reason)
{
    public const int ByteSize = 20;

    public byte[] Encode()
    {
        var bytes = new byte[ByteSize];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(0, 8), ManifestEpoch);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8, 4), DeviceId);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(12, 4), ActorId);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(16, 2), Reason);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(18, 2), 0);
        return bytes;
    }

    public static DeviceDetachedEvent Decode(ReadOnlySpan<byte> source)
    {
        if (source.Length < ByteSize)
        {
            throw new ArgumentException($"DeviceDetachedEvent requires at least {ByteSize} bytes.", nameof(source));
        }

        return new DeviceDetachedEvent(
            BinaryPrimitives.ReadUInt64LittleEndian(source[0..8]),
            BinaryPrimitives.ReadUInt32LittleEndian(source[8..12]),
            BinaryPrimitives.ReadUInt32LittleEndian(source[12..16]),
            BinaryPrimitives.ReadUInt16LittleEndian(source[16..18]));
    }
}

public readonly record struct ManifestResyncEvent(ulong LatestManifestEpoch, uint CoalescedEvents)
{
    public const int ByteSize = 16;

    public byte[] Encode()
    {
        var bytes = new byte[ByteSize];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(0, 8), LatestManifestEpoch);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8, 4), CoalescedEvents);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(12, 4), 0);
        return bytes;
    }

    public static ManifestResyncEvent Decode(ReadOnlySpan<byte> source)
    {
        if (source.Length < ByteSize)
        {
            throw new ArgumentException($"ManifestResyncEvent requires at least {ByteSize} bytes.", nameof(source));
        }

        return new ManifestResyncEvent(
            BinaryPrimitives.ReadUInt64LittleEndian(source[0..8]),
            BinaryPrimitives.ReadUInt32LittleEndian(source[8..12]));
    }
}

/// <summary>
/// Board-level <c>DeviceDirectory</c> edge-tile actor (<c>actorId = 0</c>) implementing
/// boot discovery, single-claim capability provisioning, <c>ReclaimAndReset</c>, monotonic non-reused
/// <c>device_id</c>s, fail-closed hot-unplug, and lossless credit-gated hot-plug notifications
/// (SPEC-HARDWARE-IO-CAP Section 3).
/// </summary>
public sealed class DeviceDirectoryEdgeActor : IPeripheralEdgeActor
{
    public const uint DirectoryActorId = 0;
    public const uint ClockActorId = 1;
    public const uint FirstPeripheralActorId = 2;
    public const uint MaxPeripheralActorId = 65535;

    private sealed class DeviceRecord
    {
        public DeviceRecord(
            uint deviceId,
            uint actorId,
            ushort edgeTileId,
            DeviceKind kind,
            uint flags,
            bool hotPluggable,
            uint revision,
            ulong maxBufferBytes,
            string name,
            uint generation,
            IPeripheralEdgeActor? peripheral)
        {
            DeviceId = deviceId;
            ActorId = actorId;
            EdgeTileId = edgeTileId;
            Kind = kind;
            Flags = flags;
            HotPluggable = hotPluggable;
            Revision = revision;
            MaxBufferBytes = maxBufferBytes;
            Name = name;
            Generation = generation;
            State = DeviceState.Unclaimed;
            Peripheral = peripheral;
        }

        public uint DeviceId { get; }

        public uint ActorId { get; }

        public ushort EdgeTileId { get; }

        public DeviceKind Kind { get; }

        public uint Flags { get; }

        public bool HotPluggable { get; }

        public uint Revision { get; }

        public ulong MaxBufferBytes { get; }

        public string Name { get; }

        public uint Generation { get; set; }

        public DeviceState State { get; set; }

        public IPeripheralEdgeActor? Peripheral { get; }

        public DeviceDescriptor ToDescriptor() => new(
            DeviceId,
            ActorId,
            EdgeTileId,
            Kind,
            Flags,
            State,
            HotPluggable,
            Revision,
            MaxBufferBytes,
            Name);
    }

    private readonly Lock _dirLock = new();
    private readonly Lock? _actorDirectoryLock;
    private readonly ActorDirectory _actorDirectory;
    private readonly List<uint> _orderedDeviceIds = [];
    private readonly Dictionary<uint, DeviceRecord> _devicesById = [];
    private readonly Dictionary<uint, DeviceRecord> _devicesByActorId = [];
    private readonly Dictionary<uint, uint> _highestActorGeneration = [];
    private readonly CreditSubscriptionStream _subscription;
    private Func<CapabilityToken, PushedHardwareEvent, ushort>? _deliverCallback;
    private Action<uint>? _onActorDetached;

    private uint _nextDeviceId = 1;
    private uint _nextActorId = FirstPeripheralActorId;
    private ulong _manifestEpoch;
    private ulong _pendingResyncEpoch;
    private uint _coalescedResyncEvents;

    public DeviceDirectoryEdgeActor(
        ActorDirectory actorDirectory,
        ClockEdgeActor? clockActor = null,
        ushort edgeTileId = 0,
        uint maxCredits = 256,
        Lock? actorDirectoryLock = null)
    {
        ArgumentNullException.ThrowIfNull(actorDirectory);
        _actorDirectory = actorDirectory;
        _actorDirectoryLock = actorDirectoryLock;
        EdgeTileId = edgeTileId;
        _subscription = new CreditSubscriptionStream(
            DeviceDirectoryStreamMask.All,
            maxCredits,
            isExclusive: true,
            ZeroCreditPolicy.ManifestResync);

        WithActorDirectoryLock(() => _actorDirectory.RegisterEdgeActor(this, initialGeneration: 1));
        _highestActorGeneration[DirectoryActorId] = 1;

        if (clockActor is not null)
        {
            RegisterBuiltInClock(clockActor);
        }
    }

    public uint ActorId => DirectoryActorId;

    public ushort EdgeTileId { get; }

    public string Name => "DeviceDirectory";

    public DeviceKind DeviceKind => DeviceKind.DeviceDirectory;

    public uint DescriptorFlags => 0;

    public bool IsHotPluggable => false;

    public uint Revision => 1;

    public ulong MaxBufferBytes => 0;

    public uint DeviceId { get; set; }

    public uint Generation { get; set; } = 1;

    public DeviceState State { get; set; } = DeviceState.Claimed;

    public ulong ManifestEpoch
    {
        get
        {
            lock (_dirLock)
            {
                return _manifestEpoch;
            }
        }
    }

    public CreditSubscriptionStream Subscription => _subscription;

    public CapabilityToken CreateBootRootCapability() =>
        new(
            DirectoryActorId,
            Generation,
            CapPermissions.Send | CapPermissions.Receive | CapPermissions.Read | CapPermissions.Admin | CapPermissions.Attenuate,
            IsCapabilityTagged: true);

    public uint AllocatePeripheralActorId()
    {
        lock (_dirLock)
        {
            if (_nextActorId > MaxPeripheralActorId)
            {
                throw new InvalidOperationException("Exhausted board peripheral actor ID space (2..65535).");
            }

            return _nextActorId++;
        }
    }

    public void AttachEventDelivery(Func<CapabilityToken, PushedHardwareEvent, ushort>? deliverCallback)
    {
        lock (_dirLock)
        {
            _deliverCallback = deliverCallback;
        }
    }

    internal void SetActorDetachedHook(Action<uint>? onActorDetached)
    {
        lock (_dirLock)
        {
            _onActorDetached = onActorDetached;
        }
    }

    public CapPermissions? GetRequiredPermissions(ulong commandOrTag) => commandOrTag switch
    {
        PeripheralCommandIds.ListDevices => CapPermissions.Send | CapPermissions.Read,
        PeripheralCommandIds.ClaimDevice => CapPermissions.Send | CapPermissions.Admin,
        PeripheralCommandIds.ReclaimAndReset => CapPermissions.Send | CapPermissions.Admin,
        PeripheralCommandIds.Subscribe => CapPermissions.Send | CapPermissions.Receive,
        PeripheralCommandIds.GrantCredits => CapPermissions.Send | CapPermissions.Receive,
        PeripheralCommandIds.Unsubscribe => CapPermissions.Send | CapPermissions.Receive,
        _ => null,
    };

    public DeviceDescriptor AttachDevice(IPeripheralEdgeActor peripheral)
    {
        ArgumentNullException.ThrowIfNull(peripheral);
        if (peripheral.ActorId < FirstPeripheralActorId || peripheral.ActorId > MaxPeripheralActorId)
        {
            throw new ArgumentOutOfRangeException(
                nameof(peripheral),
                $"Peripheral ActorId must be in {FirstPeripheralActorId}..{MaxPeripheralActorId}.");
        }

        DeviceDescriptor descriptor;
        CreditSubscriptionStream.ReservedPush? reservedPush;
        ulong epochForEvent;

        lock (_dirLock)
        {
            if (_devicesByActorId.TryGetValue(peripheral.ActorId, out var existing) && existing.State != DeviceState.Detached)
            {
                throw new InvalidOperationException($"Peripheral ActorId {peripheral.ActorId} is already attached.");
            }

            var nextGen = _highestActorGeneration.TryGetValue(peripheral.ActorId, out var prevGen)
                ? prevGen + 1
                : 1U;
            _highestActorGeneration[peripheral.ActorId] = nextGen;

            var deviceId = _nextDeviceId++;
            peripheral.DeviceId = deviceId;
            peripheral.Generation = nextGen;
            peripheral.State = DeviceState.Unclaimed;
            peripheral.AttachEventDelivery(_deliverCallback);

            WithActorDirectoryLock(() => _actorDirectory.RegisterEdgeActor(peripheral, initialGeneration: nextGen));
            if (peripheral.ActorId >= _nextActorId)
            {
                _nextActorId = peripheral.ActorId + 1;
            }

            var record = new DeviceRecord(
                deviceId,
                peripheral.ActorId,
                peripheral.EdgeTileId,
                peripheral.DeviceKind,
                peripheral.DescriptorFlags,
                peripheral.IsHotPluggable,
                peripheral.Revision,
                peripheral.MaxBufferBytes,
                peripheral.Name,
                nextGen,
                peripheral);

            _orderedDeviceIds.Add(deviceId);
            _devicesById[deviceId] = record;
            _devicesByActorId[peripheral.ActorId] = record;
            _manifestEpoch++;
            epochForEvent = _manifestEpoch;

            descriptor = record.ToDescriptor();
            reservedPush = PrepareTopologyEventLocked(
                DeviceDirectoryStreamMask.Attached,
                DeviceDirectoryEventTag.DeviceAttached,
                new DeviceAttachedEvent(epochForEvent, descriptor).Encode());
        }

        CompleteTopologyPush(reservedPush, epochForEvent);
        return descriptor;
    }

    public bool DetachDevice(uint deviceId, ushort reason = 0)
    {
        IPeripheralEdgeActor? peripheralToReset;
        Action<uint>? detachedHook;
        uint detachedActorId;
        CreditSubscriptionStream.ReservedPush? reservedPush;
        ulong epochForEvent;

        lock (_dirLock)
        {
            if (!_devicesById.TryGetValue(deviceId, out var record) || record.State == DeviceState.Detached)
            {
                return false;
            }

            record.State = DeviceState.Detached;
            record.Generation++;
            _highestActorGeneration[record.ActorId] = Math.Max(
                _highestActorGeneration.GetValueOrDefault(record.ActorId),
                record.Generation);

            // Terminate / bump generation in ChipSimulator's ActorDirectory so stale CAPs fail closed.
            WithActorDirectoryLock(() => _actorDirectory.TerminateActor(record.ActorId));

            peripheralToReset = record.Peripheral;
            if (peripheralToReset is not null)
            {
                peripheralToReset.Generation = record.Generation;
                peripheralToReset.State = DeviceState.Detached;
            }

            detachedHook = _onActorDetached;
            detachedActorId = record.ActorId;

            _manifestEpoch++;
            epochForEvent = _manifestEpoch;
            reservedPush = PrepareTopologyEventLocked(
                DeviceDirectoryStreamMask.Detached,
                DeviceDirectoryEventTag.DeviceDetached,
                new DeviceDetachedEvent(epochForEvent, record.DeviceId, record.ActorId, reason).Encode());
        }

        // Release _dirLock strictly before invoking device reset, bus detach hook, or push callback.
        peripheralToReset?.ResetDevice(HardwareErrorCodes.DeviceDisconnected);
        detachedHook?.Invoke(detachedActorId);
        CompleteTopologyPush(reservedPush, epochForEvent);

        return true;
    }

    public bool TryGetPeripheral(uint actorId, out IPeripheralEdgeActor? peripheral, out DeviceState state, out uint generation)
    {
        lock (_dirLock)
        {
            if (_devicesByActorId.TryGetValue(actorId, out var record))
            {
                peripheral = record.Peripheral;
                state = record.State;
                generation = record.Generation;
                return true;
            }

            peripheral = null;
            state = DeviceState.Detached;
            generation = 0;
            return false;
        }
    }

    public bool TryGetDeviceRecord(uint deviceId, out DeviceDescriptor descriptor)
    {
        lock (_dirLock)
        {
            if (_devicesById.TryGetValue(deviceId, out var record))
            {
                descriptor = record.ToDescriptor();
                return true;
            }

            descriptor = default;
            return false;
        }
    }

    public IReadOnlyList<IPeripheralEdgeActor> GetAttachedPeripherals()
    {
        lock (_dirLock)
        {
            var list = new List<IPeripheralEdgeActor>(_orderedDeviceIds.Count);
            for (var i = 0; i < _orderedDeviceIds.Count; i++)
            {
                var record = _devicesById[_orderedDeviceIds[i]];
                if (record.State != DeviceState.Detached && record.Peripheral is not null)
                {
                    list.Add(record.Peripheral);
                }
            }

            return list;
        }
    }

    public DeviceManifest GetManifestSnapshot()
    {
        lock (_dirLock)
        {
            var descriptors = new DeviceDescriptor[_orderedDeviceIds.Count];
            for (var i = 0; i < _orderedDeviceIds.Count; i++)
            {
                descriptors[i] = _devicesById[_orderedDeviceIds[i]].ToDescriptor();
            }

            return new DeviceManifest(_manifestEpoch, descriptors);
        }
    }

    public EdgeIoResponse HandleMessage(EdgeIoRequest request)
    {
        switch (request.CommandOrTag)
        {
            case PeripheralCommandIds.ListDevices:
                {
                    var manifest = GetManifestSnapshot();
                    return EdgeIoResponse.OkScalar(manifest.ManifestEpoch, manifest.Encode());
                }

            case PeripheralCommandIds.ClaimDevice:
                return request.Argument > uint.MaxValue
                    ? EdgeIoResponse.Fail(HardwareErrorCodes.InvalidDevice)
                    : HandleClaimDevice((uint)request.Argument);

            case PeripheralCommandIds.ReclaimAndReset:
                return request.Argument > uint.MaxValue
                    ? EdgeIoResponse.Fail(HardwareErrorCodes.InvalidDevice)
                    : HandleReclaimAndReset((uint)request.Argument);

            case PeripheralCommandIds.Subscribe:
                {
                    lock (_dirLock)
                    {
                        if (!_subscription.TrySubscribe(request.Argument, request.Payload.Span, out var subId, out var err))
                        {
                            return EdgeIoResponse.Fail(err);
                        }

                        var bytes = new byte[8];
                        BinaryPrimitives.WriteUInt64LittleEndian(bytes, subId);
                        return EdgeIoResponse.OkScalar(subId, bytes);
                    }
                }

            case PeripheralCommandIds.GrantCredits:
                {
                    CreditSubscriptionStream.ReservedPush? reservedResync = null;
                    ulong resyncEpoch = 0;
                    uint resyncCount = 0;
                    uint credits;

                    lock (_dirLock)
                    {
                        if (!_subscription.TryGrantCredits(request.Argument, out _, out var err))
                        {
                            return EdgeIoResponse.Fail(err);
                        }

                        if (_coalescedResyncEvents > 0
                            && _subscription.IsSubscribed
                            && _subscription.Credits > 0)
                        {
                            resyncEpoch = _pendingResyncEpoch;
                            resyncCount = _coalescedResyncEvents;
                            var payload = new ManifestResyncEvent(resyncEpoch, resyncCount).Encode();
                            if (_subscription.TryReservePush(
                                _subscription.SubscribedMask,
                                DeviceDirectoryEventTag.ManifestResyncRequired,
                                payload,
                                ActorId,
                                EdgeTileId,
                                _deliverCallback,
                                out var reserved))
                            {
                                _coalescedResyncEvents = 0;
                                _pendingResyncEpoch = 0;
                                reservedResync = reserved;
                            }
                        }

                        credits = _subscription.Credits;
                    }

                    if (reservedResync is CreditSubscriptionStream.ReservedPush push)
                    {
                        var result = push.Deliver();
                        lock (_dirLock)
                        {
                            if (!_subscription.CompletePush(push, result, out var revoked) && !revoked)
                            {
                                _coalescedResyncEvents += resyncCount;
                                _pendingResyncEpoch = Math.Max(_pendingResyncEpoch, resyncEpoch);
                            }

                            credits = _subscription.Credits;
                        }
                    }

                    var bytes = new byte[4];
                    BinaryPrimitives.WriteUInt32LittleEndian(bytes, credits);
                    return EdgeIoResponse.OkScalar(credits, bytes);
                }

            case PeripheralCommandIds.Unsubscribe:
                {
                    lock (_dirLock)
                    {
                        if (!_subscription.TryUnsubscribe(request.Argument, out var err))
                        {
                            return EdgeIoResponse.Fail(err);
                        }

                        if (!_subscription.IsSubscribed)
                        {
                            _coalescedResyncEvents = 0;
                            _pendingResyncEpoch = 0;
                        }

                        return EdgeIoResponse.OkScalar(0);
                    }
                }

            default:
                return EdgeIoResponse.Fail(HardwareErrorCodes.ContractViolation);
        }
    }

    public void ResetDevice(ushort abortErrorCode)
    {
        lock (_dirLock)
        {
            _subscription.Cancel();
            _coalescedResyncEvents = 0;
            _pendingResyncEpoch = 0;
        }
    }

    private void RegisterBuiltInClock(ClockEdgeActor clockActor)
    {
        lock (_dirLock)
        {
            WithActorDirectoryLock(() =>
            {
                if (!_actorDirectory.TryGetActor(clockActor.ActorId, out _))
                {
                    _actorDirectory.RegisterEdgeActor(clockActor, initialGeneration: 1);
                }
            });

            var deviceId = _nextDeviceId++;
            var record = new DeviceRecord(
                deviceId,
                clockActor.ActorId,
                clockActor.EdgeTileId,
                DeviceKind.Clock,
                flags: 0,
                hotPluggable: false,
                revision: 1,
                maxBufferBytes: 0,
                clockActor.Name,
                generation: 1,
                peripheral: null);

            _orderedDeviceIds.Add(deviceId);
            _devicesById[deviceId] = record;
            _devicesByActorId[clockActor.ActorId] = record;
            _highestActorGeneration[clockActor.ActorId] = 1;
            _manifestEpoch++;
        }
    }

    private EdgeIoResponse HandleClaimDevice(uint deviceId)
    {
        lock (_dirLock)
        {
            if (!_devicesById.TryGetValue(deviceId, out var record))
            {
                return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidDevice);
            }

            if (record.State == DeviceState.Detached)
            {
                return EdgeIoResponse.Fail(HardwareErrorCodes.DeviceDisconnected);
            }

            if (record.State == DeviceState.Claimed)
            {
                return EdgeIoResponse.Fail(HardwareErrorCodes.AlreadyClaimed);
            }

            record.State = DeviceState.Claimed;
            if (record.Peripheral is not null)
            {
                record.Peripheral.State = DeviceState.Claimed;
            }

            _manifestEpoch++;
            var token = new CapabilityToken(record.ActorId, record.Generation, CapPermissions.All, IsCapabilityTagged: true);
            return EdgeIoResponse.OkScalar(record.ActorId, token.ToBytes());
        }
    }

    private EdgeIoResponse HandleReclaimAndReset(uint deviceId)
    {
        IPeripheralEdgeActor? peripheralToReset;
        CapabilityToken freshToken;

        lock (_dirLock)
        {
            if (!_devicesById.TryGetValue(deviceId, out var record))
            {
                return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidDevice);
            }

            if (record.State == DeviceState.Detached)
            {
                return EdgeIoResponse.Fail(HardwareErrorCodes.DeviceDisconnected);
            }

            record.Generation++;
            _highestActorGeneration[record.ActorId] = Math.Max(
                _highestActorGeneration.GetValueOrDefault(record.ActorId),
                record.Generation);
            WithActorDirectoryLock(() => _actorDirectory.RevokeActorCapabilities(record.ActorId));

            peripheralToReset = record.Peripheral;
            if (peripheralToReset is not null)
            {
                peripheralToReset.Generation = record.Generation;
                peripheralToReset.State = DeviceState.Claimed;
            }

            record.State = DeviceState.Claimed;
            _manifestEpoch++;
            freshToken = new CapabilityToken(record.ActorId, record.Generation, CapPermissions.All, IsCapabilityTagged: true);
        }

        // Release _dirLock before resetting peripheral to keep lock ordering strictly acyclic.
        peripheralToReset?.ResetDevice(HardwareErrorCodes.DeviceReset);
        return EdgeIoResponse.OkScalar(freshToken.TargetActorId, freshToken.ToBytes());
    }

    private CreditSubscriptionStream.ReservedPush? PrepareTopologyEventLocked(uint streamBit, ushort eventTag, byte[] payload)
    {
        if (!_subscription.IsStreamActive(streamBit))
        {
            return null;
        }

        if (_coalescedResyncEvents > 0 || _subscription.Credits == 0)
        {
            _coalescedResyncEvents++;
            _pendingResyncEpoch = _manifestEpoch;
            return null;
        }

        if (_subscription.TryReservePush(
            streamBit,
            eventTag,
            payload,
            ActorId,
            EdgeTileId,
            _deliverCallback,
            out var reserved))
        {
            return reserved;
        }

        return null;
    }

    private void CompleteTopologyPush(CreditSubscriptionStream.ReservedPush? reservedPush, ulong epochForEvent)
    {
        if (reservedPush is not CreditSubscriptionStream.ReservedPush push)
        {
            return;
        }

        var result = push.Deliver();
        lock (_dirLock)
        {
            if (!_subscription.CompletePush(push, result, out var revoked) && !revoked)
            {
                _coalescedResyncEvents++;
                _pendingResyncEpoch = Math.Max(_pendingResyncEpoch, epochForEvent);
            }
        }
    }

    private void WithActorDirectoryLock(Action action)
    {
        if (_actorDirectoryLock is not null)
        {
            lock (_actorDirectoryLock)
            {
                action();
            }
        }
        else
        {
            action();
        }
    }
}
