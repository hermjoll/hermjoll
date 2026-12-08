using System.Buffers.Binary;
using Laeradr.Peripherals.Bus;
using Laeradr.Simulator.Observability;
using Laeradr.Simulator.Tile;

namespace Laeradr.Peripherals.Input;

/// <summary>
/// Hot-pluggable Keyboard edge-tile actor (<c>DeviceKind = 0x0003</c>, <c>InputSubKind = 0x01</c>,
/// SPEC-HARDWARE-INPUT-SENSORS Section 3). Uses USB HID Usage IDs, lossless non-coalesced queuing
/// (dropping <c>Repeat</c> events first under zero-credit overflow), and synthetic focus-loss release.
/// </summary>
public sealed class KeyboardEdgeActor : IPeripheralEdgeActor
{
    private readonly record struct BufferedKey(
        ulong ClockTicks,
        ushort HidUsage,
        KeyAction Action,
        KeyModifiers Modifiers,
        uint Utf8Codepoint);

    private readonly ClockEdgeActor _clock;
    private readonly CreditSubscriptionStream _subscription;
    private readonly List<BufferedKey> _pendingKeys;
    private readonly HashSet<ushort> _pressedKeys = [];
    private Func<CapabilityToken, PushedHardwareEvent, ushort>? _deliverCallback;

    private ulong _nextEventSeq = 1;
    private ulong _lastClockTicks;
    private uint _droppedSinceLast;
    private byte _ledState;
    private bool _hostFocusPaused;

    public KeyboardEdgeActor(
        uint actorId,
        ClockEdgeActor clock,
        ushort edgeTileId = 0,
        string name = "VirtualKeyboard",
        KeyboardFeatures features = KeyboardFeatures.ProvidesUtf8 | KeyboardFeatures.HasLeds,
        ushort keyQueueCapacity = 64,
        bool isHotPluggable = true,
        uint maxCredits = 256)
    {
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentOutOfRangeException.ThrowIfLessThan(keyQueueCapacity, (ushort)64);

        ActorId = actorId;
        EdgeTileId = edgeTileId;
        Name = name;
        _clock = clock;
        Features = features;
        KeyQueueCapacity = keyQueueCapacity;
        IsHotPluggable = isHotPluggable;
        _pendingKeys = new List<BufferedKey>(keyQueueCapacity);
        _subscription = new CreditSubscriptionStream(
            KeyboardStreamMask.KeyEvents,
            maxCredits,
            isExclusive: false,
            ZeroCreditPolicy.DropWithCounter);
    }

    public uint ActorId { get; }

    public ushort EdgeTileId { get; }

    public string Name { get; }

    public DeviceKind DeviceKind => DeviceKind.InputAndSensors;

    public KeyboardFeatures Features { get; }

    public uint DescriptorFlags => (uint)InputSubKind.Keyboard | (uint)Features;

    public bool IsHotPluggable { get; }

    public uint Revision => 1;

    public ulong MaxBufferBytes => 0;

    public uint DeviceId { get; set; }

    public uint Generation { get; set; } = 1;

    public DeviceState State { get; set; } = DeviceState.Unclaimed;

    public ushort KeyQueueCapacity { get; }

    public byte LedState => _ledState;

    public int PendingKeyCount => _pendingKeys.Count;

    public int PressedKeyCount => _pressedKeys.Count;

    public bool IsHostFocusPaused => _hostFocusPaused;

    public CreditSubscriptionStream Subscription => _subscription;

    public void AttachEventDelivery(Func<CapabilityToken, PushedHardwareEvent, ushort>? deliverCallback) =>
        _deliverCallback = deliverCallback;

    public CapPermissions? GetRequiredPermissions(ulong commandOrTag) => commandOrTag switch
    {
        InputCommandIds.GetKeyboardInfo => CapPermissions.Send | CapPermissions.Read,
        InputCommandIds.SetLeds => CapPermissions.Send | CapPermissions.Write,
        PeripheralCommandIds.Subscribe => CapPermissions.Send | CapPermissions.Receive,
        PeripheralCommandIds.GrantCredits => CapPermissions.Send | CapPermissions.Receive,
        PeripheralCommandIds.Unsubscribe => CapPermissions.Send | CapPermissions.Receive,
        _ => null,
    };

    public EdgeIoResponse HandleMessage(EdgeIoRequest request)
    {
        switch (request.CommandOrTag)
        {
            case InputCommandIds.GetKeyboardInfo:
                {
                    var info = new KeyboardInfo(DescriptorFlags, KeyQueueCapacity, _ledState);
                    return EdgeIoResponse.OkScalar(KeyQueueCapacity, info.Encode());
                }

            case InputCommandIds.SetLeds:
                {
                    if (Features.HasFlag(KeyboardFeatures.HasLeds))
                    {
                        _ledState = (byte)(request.Argument & 0x07UL);
                    }

                    return EdgeIoResponse.OkScalar(_ledState);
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

                    FlushPendingKeys();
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

                    if (!_subscription.IsStreamActive(KeyboardStreamMask.KeyEvents))
                    {
                        _pendingKeys.Clear();
                        _droppedSinceLast = 0;
                    }

                    return EdgeIoResponse.OkScalar(0);
                }

            default:
                return EdgeIoResponse.Fail(HardwareErrorCodes.ContractViolation);
        }
    }

    /// <summary>
    /// Injects a physical USB HID key event into the keyboard edge tile.
    /// </summary>
    public void InjectKeyEvent(
        ushort hidUsage,
        KeyAction action,
        KeyModifiers modifiers = KeyModifiers.None,
        uint utf8Codepoint = 0)
    {
        if (State == DeviceState.Detached || _hostFocusPaused)
        {
            return;
        }

        if (action == KeyAction.Down)
        {
            _pressedKeys.Add(hidUsage);
        }
        else if (action == KeyAction.Up)
        {
            _pressedKeys.Remove(hidUsage);
        }

        var effectiveCodepoint = action != KeyAction.Up && Features.HasFlag(KeyboardFeatures.ProvidesUtf8)
            ? utf8Codepoint
            : 0U;

        EnqueueOrPushKey(hidUsage, action, modifiers, effectiveCodepoint);
    }

    /// <summary>
    /// Emits synthetic <see cref="KeyAction.Up"/> events for all currently pressed keys and pauses
    /// host event forwarding until <see cref="OnHostFocusGained"/> is called.
    /// </summary>
    public int OnHostFocusLost()
    {
        var released = 0;
        if (_pressedKeys.Count > 0)
        {
            var keys = _pressedKeys.ToArray();
            Array.Sort(keys);
            _pressedKeys.Clear();

            for (var i = 0; i < keys.Length; i++)
            {
                EnqueueOrPushKey(keys[i], KeyAction.Up, KeyModifiers.None, utf8Codepoint: 0);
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
        _pendingKeys.Clear();
        _pressedKeys.Clear();
        _droppedSinceLast = 0;
        _ledState = 0;
        _hostFocusPaused = false;
    }

    private void EnqueueOrPushKey(ushort hidUsage, KeyAction action, KeyModifiers modifiers, uint utf8Codepoint)
    {
        var clockTicks = CaptureMonotonicClock();

        if (!_subscription.IsStreamActive(KeyboardStreamMask.KeyEvents))
        {
            return;
        }

        var item = new BufferedKey(clockTicks, hidUsage, action, modifiers, utf8Codepoint);
        if (_pendingKeys.Count == 0 && _subscription.Credits > 0)
        {
            if (PushKeyItem(item))
            {
                return;
            }
        }

        if (_pendingKeys.Count >= KeyQueueCapacity)
        {
            // Drop newest Repeat events first before dropping discrete Down/Up transitions.
            if (action == KeyAction.Repeat)
            {
                _droppedSinceLast++;
                return;
            }

            var evictIndex = -1;
            for (var i = _pendingKeys.Count - 1; i >= 0; i--)
            {
                if (_pendingKeys[i].Action == KeyAction.Repeat)
                {
                    evictIndex = i;
                    break;
                }
            }

            if (evictIndex >= 0)
            {
                _pendingKeys.RemoveAt(evictIndex);
                _droppedSinceLast++;
                _pendingKeys.Add(item);
                return;
            }

            _droppedSinceLast++;
            return;
        }

        _pendingKeys.Add(item);
        FlushPendingKeys();
    }

    private void FlushPendingKeys()
    {
        while (_pendingKeys.Count > 0 && _subscription.IsStreamActive(KeyboardStreamMask.KeyEvents) && _subscription.Credits > 0)
        {
            var next = _pendingKeys[0];
            if (!PushKeyItem(next))
            {
                break;
            }

            _pendingKeys.RemoveAt(0);
        }
    }

    private bool PushKeyItem(BufferedKey item)
    {
        var flags = _droppedSinceLast > 0 ? InputEventAttributes.DroppedPreceding : InputEventAttributes.None;
        var header = new InputEventHeader(
            _nextEventSeq,
            item.ClockTicks,
            InputEventKinds.KeyEvent,
            flags,
            _droppedSinceLast);
        var keyEvent = new KeyEvent(header, item.HidUsage, item.Action, item.Modifiers, item.Utf8Codepoint);

        var pushed = _subscription.TryPush(
            KeyboardStreamMask.KeyEvents,
            InputEventKinds.KeyEvent,
            keyEvent.Encode(),
            ActorId,
            EdgeTileId,
            _deliverCallback,
            out _);

        if (pushed)
        {
            _nextEventSeq++;
            _droppedSinceLast = 0;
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
}
