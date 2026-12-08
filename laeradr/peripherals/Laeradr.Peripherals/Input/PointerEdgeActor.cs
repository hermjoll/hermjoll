using System.Buffers.Binary;
using Laeradr.Peripherals.Bus;
using Laeradr.Simulator.Observability;
using Laeradr.Simulator.Tile;

namespace Laeradr.Peripherals.Input;

/// <summary>
/// Hot-pluggable Pointer / Mouse edge-tile actor (<c>DeviceKind = 0x0003</c>, <c>InputSubKind = 0x02</c>,
/// SPEC-HARDWARE-INPUT-SENSORS Section 4). Supports switchable Absolute/Relative modes, coalesced
/// motion and scroll under zero credits, lossless non-coalesced buttons, and strict motion-before-button
/// ordering barriers.
/// </summary>
public sealed class PointerEdgeActor : IPeripheralEdgeActor
{
    private enum PendingKind
    {
        MotionAbs,
        MotionRel,
        Button,
        Scroll,
    }

    private sealed class PendingItem
    {
        public PendingKind Kind { get; init; }

        public ulong ClockTicks { get; set; }

        public uint X { get; set; }

        public uint Y { get; set; }

        public int Dx { get; set; }

        public int Dy { get; set; }

        public uint ButtonsMask { get; set; }

        public ushort ButtonId { get; init; }

        public bool IsDown { get; init; }

        public uint CoalescedCount { get; set; }

        public bool Sealed { get; set; }
    }

    private readonly ClockEdgeActor _clock;
    private readonly CreditSubscriptionStream _subscription;
    private readonly List<PendingItem> _pending = [];
    private Func<CapabilityToken, PushedHardwareEvent, ushort>? _deliverCallback;

    private PointerMode _activeMode;
    private ulong _nextEventSeq = 1;
    private ulong _lastClockTicks;
    private uint _buttonsMask;
    private uint _lastAbsX;
    private uint _lastAbsY;
    private uint _droppedButtons;
    private int _queuedButtonCount;
    private bool _hostFocusPaused;

    public PointerEdgeActor(
        uint actorId,
        ClockEdgeActor clock,
        ushort edgeTileId = 0,
        string name = "VirtualPointer",
        PointerFeatures features = PointerFeatures.SupportsAbsolute
            | PointerFeatures.SupportsRelative
            | PointerFeatures.HasHScroll,
        PointerMode initialMode = PointerMode.Absolute,
        byte buttonCount = 5,
        ushort queueCapacity = 64,
        uint absMaxX = 65535,
        uint absMaxY = 65535,
        bool isHotPluggable = true,
        uint maxCredits = 256)
    {
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentOutOfRangeException.ThrowIfLessThan(queueCapacity, (ushort)64);

        ActorId = actorId;
        EdgeTileId = edgeTileId;
        Name = name;
        _clock = clock;
        Features = features;
        _activeMode = initialMode;
        ButtonCount = Math.Clamp(buttonCount, (byte)1, (byte)16);
        QueueCapacity = queueCapacity;
        AbsMaxX = absMaxX;
        AbsMaxY = absMaxY;
        IsHotPluggable = isHotPluggable;
        _subscription = new CreditSubscriptionStream(
            PointerStreamMask.All,
            maxCredits,
            isExclusive: false,
            ZeroCreditPolicy.Coalesce);
    }

    public uint ActorId { get; }

    public ushort EdgeTileId { get; }

    public string Name { get; }

    public DeviceKind DeviceKind => DeviceKind.InputAndSensors;

    public PointerFeatures Features { get; }

    public uint DescriptorFlags => (uint)InputSubKind.Pointer | (uint)Features;

    public bool IsHotPluggable { get; }

    public uint Revision => 1;

    public ulong MaxBufferBytes => 0;

    public uint DeviceId { get; set; }

    public uint Generation { get; set; } = 1;

    public DeviceState State { get; set; } = DeviceState.Unclaimed;

    public PointerMode ActiveMode => _activeMode;

    public byte ButtonCount { get; }

    public ushort QueueCapacity { get; }

    public uint AbsMaxX { get; }

    public uint AbsMaxY { get; }

    public uint ButtonsMask => _buttonsMask;

    public int PendingEventCount => _pending.Count;

    public CreditSubscriptionStream Subscription => _subscription;

    public void AttachEventDelivery(Func<CapabilityToken, PushedHardwareEvent, ushort>? deliverCallback) =>
        _deliverCallback = deliverCallback;

    public CapPermissions? GetRequiredPermissions(ulong commandOrTag) => commandOrTag switch
    {
        InputCommandIds.GetPointerInfo => CapPermissions.Send | CapPermissions.Read,
        InputCommandIds.SetPointerMode => CapPermissions.Send | CapPermissions.Write,
        PeripheralCommandIds.Subscribe => CapPermissions.Send | CapPermissions.Receive,
        PeripheralCommandIds.GrantCredits => CapPermissions.Send | CapPermissions.Receive,
        PeripheralCommandIds.Unsubscribe => CapPermissions.Send | CapPermissions.Receive,
        _ => null,
    };

    public EdgeIoResponse HandleMessage(EdgeIoRequest request)
    {
        switch (request.CommandOrTag)
        {
            case InputCommandIds.GetPointerInfo:
                {
                    var info = new PointerInfo(
                        DescriptorFlags,
                        _activeMode,
                        ButtonCount,
                        QueueCapacity,
                        AbsMaxX,
                        AbsMaxY);
                    return EdgeIoResponse.OkScalar((ulong)_activeMode, info.Encode());
                }

            case InputCommandIds.SetPointerMode:
                {
                    if (request.Argument > 1)
                    {
                        return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
                    }

                    var requested = (PointerMode)request.Argument;
                    if (requested == PointerMode.Absolute && !Features.HasFlag(PointerFeatures.SupportsAbsolute))
                    {
                        return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
                    }

                    if (requested == PointerMode.Relative && !Features.HasFlag(PointerFeatures.SupportsRelative))
                    {
                        return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
                    }

                    _activeMode = requested;
                    return EdgeIoResponse.OkScalar((ulong)_activeMode, new byte[] { (byte)_activeMode });
                }

            case PeripheralCommandIds.Subscribe:
                {
                    if (!_subscription.TrySubscribe(request.Argument, request.Payload.Span, out var subId, out var err))
                    {
                        return EdgeIoResponse.Fail(err);
                    }

                    var bytes = new byte[8];
                    BinaryPrimitives.WriteUInt64LittleEndian(bytes, subId);
                    return EdgeIoResponse.OkScalar(subId, bytes);
                }

            case PeripheralCommandIds.GrantCredits:
                {
                    if (!_subscription.TryGrantCredits(request.Argument, out _, out var err))
                    {
                        return EdgeIoResponse.Fail(err);
                    }

                    FlushPending();
                    var bytes = new byte[4];
                    BinaryPrimitives.WriteUInt32LittleEndian(bytes, _subscription.Credits);
                    return EdgeIoResponse.OkScalar(_subscription.Credits, bytes);
                }

            case PeripheralCommandIds.Unsubscribe:
                {
                    if (!_subscription.TryUnsubscribe(request.Argument, out var err))
                    {
                        return EdgeIoResponse.Fail(err);
                    }

                    PurgeUnsubscribedPendingItems();
                    FlushPending();
                    return EdgeIoResponse.OkScalar(0);
                }

            default:
                return EdgeIoResponse.Fail(HardwareErrorCodes.ContractViolation);
        }
    }

    public void InjectMotionAbs(uint x, uint y)
    {
        if (State == DeviceState.Detached || _hostFocusPaused)
        {
            return;
        }

        _lastAbsX = Math.Min(x, AbsMaxX);
        _lastAbsY = Math.Min(y, AbsMaxY);
        var ticks = CaptureMonotonicClock();

        if (!_subscription.IsStreamActive(PointerStreamMask.Motion))
        {
            return;
        }

        if (_pending.Count == 0 && _subscription.Credits > 0)
        {
            var immediate = new PendingItem
            {
                Kind = PendingKind.MotionAbs,
                ClockTicks = ticks,
                X = _lastAbsX,
                Y = _lastAbsY,
                ButtonsMask = _buttonsMask,
            };
            if (PushItem(immediate))
            {
                return;
            }
        }

        if (_pending.Count > 0)
        {
            var tail = _pending[^1];
            if (tail.Kind == PendingKind.MotionAbs && !tail.Sealed)
            {
                tail.X = _lastAbsX;
                tail.Y = _lastAbsY;
                tail.ButtonsMask = _buttonsMask;
                tail.ClockTicks = ticks;
                tail.CoalescedCount++;
                FlushPending();
                return;
            }
        }

        _pending.Add(new PendingItem
        {
            Kind = PendingKind.MotionAbs,
            ClockTicks = ticks,
            X = _lastAbsX,
            Y = _lastAbsY,
            ButtonsMask = _buttonsMask,
        });
        FlushPending();
    }

    public void InjectMotionRel(int dx, int dy)
    {
        if (State == DeviceState.Detached || _hostFocusPaused)
        {
            return;
        }

        var ticks = CaptureMonotonicClock();
        if (!_subscription.IsStreamActive(PointerStreamMask.Motion))
        {
            return;
        }

        if (_pending.Count == 0 && _subscription.Credits > 0)
        {
            var immediate = new PendingItem
            {
                Kind = PendingKind.MotionRel,
                ClockTicks = ticks,
                Dx = dx,
                Dy = dy,
                ButtonsMask = _buttonsMask,
            };
            if (PushItem(immediate))
            {
                return;
            }
        }

        if (_pending.Count > 0)
        {
            var tail = _pending[^1];
            if (tail.Kind == PendingKind.MotionRel && !tail.Sealed)
            {
                tail.Dx = SaturatingAdd(tail.Dx, dx);
                tail.Dy = SaturatingAdd(tail.Dy, dy);
                tail.ButtonsMask = _buttonsMask;
                tail.ClockTicks = ticks;
                tail.CoalescedCount++;
                FlushPending();
                return;
            }
        }

        _pending.Add(new PendingItem
        {
            Kind = PendingKind.MotionRel,
            ClockTicks = ticks,
            Dx = dx,
            Dy = dy,
            ButtonsMask = _buttonsMask,
        });
        FlushPending();
    }

    public void InjectButton(ushort buttonId, bool isDown, int? xOrDx = null, int? yOrDy = null)
    {
        if (State == DeviceState.Detached || _hostFocusPaused || buttonId >= 16)
        {
            return;
        }

        if (isDown)
        {
            _buttonsMask |= 1U << buttonId;
        }
        else
        {
            _buttonsMask &= ~(1U << buttonId);
        }

        EnqueueOrPushButton(buttonId, isDown, xOrDx ?? (int)_lastAbsX, yOrDy ?? (int)_lastAbsY);
    }

    public void InjectScroll(int wheelXMilli, int wheelYMilli)
    {
        if (State == DeviceState.Detached || _hostFocusPaused)
        {
            return;
        }

        var effectiveX = Features.HasFlag(PointerFeatures.HasHScroll) ? wheelXMilli : 0;
        var ticks = CaptureMonotonicClock();
        if (!_subscription.IsStreamActive(PointerStreamMask.Scroll))
        {
            return;
        }

        if (_pending.Count == 0 && _subscription.Credits > 0)
        {
            var immediate = new PendingItem
            {
                Kind = PendingKind.Scroll,
                ClockTicks = ticks,
                Dx = effectiveX,
                Dy = wheelYMilli,
            };
            if (PushItem(immediate))
            {
                return;
            }
        }

        if (_pending.Count > 0)
        {
            var tail = _pending[^1];
            if (tail.Kind == PendingKind.Scroll && !tail.Sealed)
            {
                tail.Dx = SaturatingAdd(tail.Dx, effectiveX);
                tail.Dy = SaturatingAdd(tail.Dy, wheelYMilli);
                tail.ClockTicks = ticks;
                tail.CoalescedCount++;
                FlushPending();
                return;
            }
        }

        _pending.Add(new PendingItem
        {
            Kind = PendingKind.Scroll,
            ClockTicks = ticks,
            Dx = effectiveX,
            Dy = wheelYMilli,
        });
        FlushPending();
    }

    /// <summary>
    /// Releases all currently held pointer buttons synthetically and pauses host forwarding until focus returns.
    /// </summary>
    public int OnHostFocusLost()
    {
        var released = 0;
        for (ushort b = 0; b < 16; b++)
        {
            var mask = 1U << b;
            if ((_buttonsMask & mask) != 0)
            {
                _buttonsMask &= ~mask;
                EnqueueOrPushButton(b, isDown: false, (int)_lastAbsX, (int)_lastAbsY);
                released++;
            }
        }

        _hostFocusPaused = true;
        return released;
    }

    public void OnHostFocusGained() => _hostFocusPaused = false;

    public void ResetDevice(ushort abortErrorCode)
    {
        _subscription.Cancel();
        _pending.Clear();
        _buttonsMask = 0;
        _queuedButtonCount = 0;
        _droppedButtons = 0;
        _hostFocusPaused = false;
    }

    private void EnqueueOrPushButton(ushort buttonId, bool isDown, int xOrDx, int yOrDy)
    {
        var ticks = CaptureMonotonicClock();
        if (!_subscription.IsStreamActive(PointerStreamMask.Buttons))
        {
            return;
        }

        // Ordering barrier: seal any pending coalesced motion so it ALWAYS delivers before this button event.
        if (_pending.Count > 0)
        {
            var tail = _pending[^1];
            if (tail.Kind is PendingKind.MotionAbs or PendingKind.MotionRel)
            {
                tail.Sealed = true;
            }
        }

        var item = new PendingItem
        {
            Kind = PendingKind.Button,
            ClockTicks = ticks,
            ButtonId = buttonId,
            IsDown = isDown,
            ButtonsMask = _buttonsMask,
            Dx = xOrDx,
            Dy = yOrDy,
            Sealed = true,
        };

        if (_pending.Count == 0 && _subscription.Credits > 0)
        {
            if (PushItem(item))
            {
                return;
            }
        }

        if (_queuedButtonCount >= QueueCapacity)
        {
            _droppedButtons++;
            return;
        }

        _pending.Add(item);
        _queuedButtonCount++;
        FlushPending();
    }

    private void PurgeUnsubscribedPendingItems()
    {
        for (var i = _pending.Count - 1; i >= 0; i--)
        {
            var item = _pending[i];
            if (!_subscription.IsStreamActive(GetStreamBit(item.Kind)))
            {
                _pending.RemoveAt(i);
                if (item.Kind == PendingKind.Button)
                {
                    _queuedButtonCount--;
                }
            }
        }

        if (!_subscription.IsStreamActive(PointerStreamMask.Buttons))
        {
            _droppedButtons = 0;
        }
    }

    private void FlushPending()
    {
        while (_pending.Count > 0 && _subscription.IsSubscribed && _subscription.Credits > 0)
        {
            var next = _pending[0];
            if (!_subscription.IsStreamActive(GetStreamBit(next.Kind)))
            {
                _pending.RemoveAt(0);
                if (next.Kind == PendingKind.Button)
                {
                    _queuedButtonCount--;
                }

                continue;
            }

            if (!PushItem(next))
            {
                break;
            }

            _pending.RemoveAt(0);
            if (next.Kind == PendingKind.Button)
            {
                _queuedButtonCount--;
            }
        }
    }

    private static uint GetStreamBit(PendingKind kind) => kind switch
    {
        PendingKind.MotionAbs or PendingKind.MotionRel => PointerStreamMask.Motion,
        PendingKind.Button => PointerStreamMask.Buttons,
        PendingKind.Scroll => PointerStreamMask.Scroll,
        _ => 0U,
    };

    private bool PushItem(PendingItem item)
    {
        var flags = InputEventAttributes.None;
        if (item.CoalescedCount > 0)
        {
            flags |= InputEventAttributes.Coalesced;
        }

        var dropped = item.Kind == PendingKind.Button ? _droppedButtons : 0U;
        if (dropped > 0)
        {
            flags |= InputEventAttributes.DroppedPreceding;
        }

        uint streamBit;
        ushort eventKind;
        byte[] payload;

        switch (item.Kind)
        {
            case PendingKind.MotionAbs:
                streamBit = PointerStreamMask.Motion;
                eventKind = InputEventKinds.PointerMotionAbs;
                payload = new PointerMotionAbsEvent(
                    new InputEventHeader(_nextEventSeq, item.ClockTicks, eventKind, flags, 0),
                    item.X,
                    item.Y,
                    item.ButtonsMask,
                    item.CoalescedCount).Encode();
                break;

            case PendingKind.MotionRel:
                streamBit = PointerStreamMask.Motion;
                eventKind = InputEventKinds.PointerMotionRel;
                payload = new PointerMotionRelEvent(
                    new InputEventHeader(_nextEventSeq, item.ClockTicks, eventKind, flags, 0),
                    item.Dx,
                    item.Dy,
                    item.ButtonsMask,
                    item.CoalescedCount).Encode();
                break;

            case PendingKind.Button:
                streamBit = PointerStreamMask.Buttons;
                eventKind = InputEventKinds.PointerButton;
                payload = new PointerButtonEvent(
                    new InputEventHeader(_nextEventSeq, item.ClockTicks, eventKind, flags, dropped),
                    item.ButtonId,
                    item.IsDown,
                    item.ButtonsMask,
                    item.Dx,
                    item.Dy).Encode();
                break;

            case PendingKind.Scroll:
                streamBit = PointerStreamMask.Scroll;
                eventKind = InputEventKinds.PointerScroll;
                payload = new PointerScrollEvent(
                    new InputEventHeader(_nextEventSeq, item.ClockTicks, eventKind, flags, 0),
                    item.Dx,
                    item.Dy,
                    item.CoalescedCount).Encode();
                break;

            default:
                return false;
        }

        var pushed = _subscription.TryPush(
            streamBit,
            eventKind,
            payload,
            ActorId,
            EdgeTileId,
            _deliverCallback,
            out _);

        if (pushed)
        {
            _nextEventSeq++;
            if (item.Kind == PendingKind.Button)
            {
                _droppedButtons = 0;
            }
        }

        return pushed;
    }

    private ulong CaptureMonotonicClock()
    {
        var now = _clock.CurrentTicks;
        if (now < _lastClockTicks)
        {
            now = _lastClockTicks;
        }

        _lastClockTicks = now;
        return now;
    }

    private static int SaturatingAdd(int a, int b)
    {
        var sum = (long)a + b;
        return sum > int.MaxValue ? int.MaxValue : sum < int.MinValue ? int.MinValue : (int)sum;
    }
}
