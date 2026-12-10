using Hermjoll.OS.IdentityPayments.Identity;
using Hermjoll.OS.UxShell.Scene;
using Laeradr.Peripherals.Input;

namespace Hermjoll.OS.UxShell.Input;

/// <summary>
/// Kind of target currently holding keyboard focus.
/// </summary>
public enum FocusTargetKind
{
    None = 0,
    Compartment = 1,
    TransientSheet = 2,
    VaultUnlock = 3,
    AttenuationCard = 4,
}

/// <summary>
/// Explicit keyboard focus target (Invariant U2: ZERO background focus stealing).
/// </summary>
public readonly record struct FocusTarget(FocusTargetKind Kind, ulong TargetId)
{
    public static FocusTarget None => new(FocusTargetKind.None, 0);
}

/// <summary>
/// Input-Lock Guard state machine eliminating accidental clicks during Gallery reflow (Invariant U3).
/// </summary>
public enum InputLockState
{
    Idle = 0,
    Moving = 1,
    SettleGuard = 2,
}

/// <summary>
/// Global pointer click suppression guard active during animated Gallery reflow/rotation
/// and for a mandatory >= 40 ms settle window afterward (preserved even under Reduced Motion!).
/// Keyboard typing into the already-focused target continues undisturbed.
/// </summary>
public sealed class InputLockGuard
{
    public const ulong DefaultReflowDurationMs = 180;
    public const ulong MinSettleGuardMs = 40;

    private ulong _moveEndMs;
    private ulong _settleEndMs;

    public InputLockState CurrentState { get; private set; } = InputLockState.Idle;

    public ulong SettleGuardMs { get; private set; } = MinSettleGuardMs;

    /// <summary>
    /// Enters Moving state for a layout/reflow transition (or instant snap + 40 ms SettleGuard under Reduced Motion).
    /// </summary>
    public void BeginLayoutTransition(ulong nowMs, bool reducedMotion, ulong reflowDurationMs = DefaultReflowDurationMs, ulong settleGuardMs = MinSettleGuardMs)
    {
        var effectiveSettle = Math.Max(MinSettleGuardMs, settleGuardMs);
        SettleGuardMs = effectiveSettle;

        if (reducedMotion || reflowDurationMs == 0)
        {
            // Reduced Motion snaps instantly, while strictly preserving the >= 40 ms SettleGuard!
            _moveEndMs = nowMs;
            _settleEndMs = nowMs + effectiveSettle;
            CurrentState = InputLockState.SettleGuard;
        }
        else
        {
            _moveEndMs = nowMs + reflowDurationMs;
            _settleEndMs = _moveEndMs + effectiveSettle;
            CurrentState = InputLockState.Moving;
        }
    }

    /// <summary>
    /// Marks geometry as having reached its final coordinates, transitioning Moving -> SettleGuard (>= 40 ms).
    /// </summary>
    public void EndGeometryMotion(ulong nowMs)
    {
        if (CurrentState == InputLockState.Moving)
        {
            _moveEndMs = nowMs;
            _settleEndMs = nowMs + Math.Max(MinSettleGuardMs, SettleGuardMs);
            CurrentState = InputLockState.SettleGuard;
        }
    }

    public InputLockState RefreshState(ulong nowMs)
    {
        if (CurrentState == InputLockState.Moving && nowMs >= _moveEndMs)
        {
            CurrentState = InputLockState.SettleGuard;
        }

        if (CurrentState == InputLockState.SettleGuard && nowMs >= _settleEndMs)
        {
            CurrentState = InputLockState.Idle;
        }

        return CurrentState;
    }

    /// <summary>
    /// Returns true ONLY when the guard is Idle. Pointer clicks/taps are strictly suppressed in Moving and SettleGuard.
    /// </summary>
    public bool CanDispatchPointerClick(ulong nowMs) => RefreshState(nowMs) == InputLockState.Idle;
}

/// <summary>
/// Manages explicit keyboard focus strictly enforcing Invariant U2 (Zero Focus Stealing).
/// </summary>
public sealed class FocusManager
{
    private readonly List<(FocusTarget Target, uint Codepoint, ushort HidUsage)> _deliveredKeystrokes = [];

    public FocusTarget FocusedTarget { get; private set; } = FocusTarget.None;

    public IReadOnlyList<(FocusTarget Target, uint Codepoint, ushort HidUsage)> DeliveredKeystrokes => _deliveredKeystrokes;

    /// <summary>
    /// Transfers focus ONLY in response to an explicit user action (pointer click/tap or keyboard spatial command).
    /// </summary>
    public bool FocusExplicitly(FocusTarget target, GalleryState? gallery = null)
    {
        if (target.Kind == FocusTargetKind.Compartment && gallery is not null)
        {
            if (!gallery.Compartments.TryGetValue(target.TargetId, out var comp) ||
                !gallery.IsPersonaEnabled(comp.OwningPersonaId))
            {
                return false;
            }
        }

        FocusedTarget = target;
        return true;
    }

    /// <summary>
    /// Explicitly rejects any background focus-steal attempt (compartment spawn, notification drawer,
    /// micropayment approval prompt, fork conflict, or hardware hot-plug). Always returns false.
    /// </summary>
    public static bool TryTransferFocusFromBackgroundEvent(FocusTarget requestedTarget, string eventReason)
    {
        _ = requestedTarget;
        _ = eventReason;
        // Normative Invariant U2: background events NEVER modify FocusedTarget.
        return false;
    }

    /// <summary>
    /// Restores focus cleanly to a modal sheet's parent compartment when the user closes the sheet.
    /// </summary>
    public void CloseSheetAndRestoreParent(ulong sheetId, ulong parentCompartmentId, GalleryState gallery)
    {
        ArgumentNullException.ThrowIfNull(gallery);
        if (FocusedTarget.Kind == FocusTargetKind.TransientSheet && FocusedTarget.TargetId == sheetId)
        {
            if (gallery.Compartments.TryGetValue(parentCompartmentId, out var parent) &&
                gallery.IsPersonaEnabled(parent.OwningPersonaId))
            {
                FocusedTarget = new FocusTarget(FocusTargetKind.Compartment, parentCompartmentId);
            }
            else
            {
                FocusedTarget = FocusTarget.None;
            }
        }
    }

    /// <summary>
    /// Clears focus safely if the currently focused compartment belongs to a Persona just toggled Off.
    /// </summary>
    public void OnPersonaFilteredOff(PrincipalId personaId, GalleryState gallery)
    {
        ArgumentNullException.ThrowIfNull(gallery);
        if (FocusedTarget.Kind == FocusTargetKind.Compartment &&
            gallery.Compartments.TryGetValue(FocusedTarget.TargetId, out var comp) &&
            comp.OwningPersonaId == personaId)
        {
            FocusedTarget = FocusTarget.None;
        }
    }

    public void ClearFocus() => FocusedTarget = FocusTarget.None;

    public bool RouteKeystrokeToFocusedTarget(ushort hidUsage, uint utf8Codepoint, GalleryState? gallery = null)
    {
        if (FocusedTarget.Kind == FocusTargetKind.None)
        {
            return false;
        }

        if (FocusedTarget.Kind == FocusTargetKind.Compartment && gallery is not null)
        {
            if (!gallery.Compartments.TryGetValue(FocusedTarget.TargetId, out var comp) ||
                !gallery.IsPersonaEnabled(comp.OwningPersonaId) ||
                comp.MigrationState == MigrationTransitState.MigratingInTransit)
            {
                return false;
            }
        }

        _deliveredKeystrokes.Add((FocusedTarget, utf8Codepoint, hidUsage));
        return true;
    }

    public void ClearDeliveredKeystrokeLog() => _deliveredKeystrokes.Clear();
}

/// <summary>
/// High-level semantic command decoded from physical KeyboardEdgeActor or virtual curved keyboard input.
/// </summary>
public enum KeyboardActionKind
{
    None = 0,
    TextInput = 1,
    FocusLeft = 2,
    FocusRight = 3,
    FocusUp = 4,
    FocusDown = 5,
    MoveSlotLeft = 6,
    MoveSlotRight = 7,
    MoveSlotUp = 8,
    MoveSlotDown = 9,
    OpenGallerySwitcher = 10,
    FocusPersonaPicker = 11,
    ToggleLog = 12,
    ToggleCode = 13,
    ToggleHistory = 14,
    ToggleNotes = 15,
    LockVault = 16,
    DismissOverlay = 17,
    StructureOverlayChanged = 18,
}

/// <summary>
/// Result of dispatching one physical or virtual keyboard event.
/// </summary>
public readonly record struct KeyboardDispatchResult(
    KeyboardActionKind Action,
    FocusTarget DeliveredTarget,
    bool StructureOverlayActive,
    bool Consumed);

/// <summary>
/// Unified physical keyboard (KeyboardEdgeActor USB HID Usage IDs) + virtual curved keyboard controller.
/// Handles full spatial keyboard navigation (Super+Arrows, Super+Shift+Arrows, Super+G/P/L/K/H/N, Super+Shift+L, Esc)
/// and Structure Overlay toggle (tactile button latch + desktop Alt momentary hold/release).
/// </summary>
public sealed class KeyboardAndVirtualInputController
{
    // Standard USB HID Usage Page 0x07 constants.
    public const ushort HidEscape = 0x29;
    public const ushort HidRightArrow = 0x4F;
    public const ushort HidLeftArrow = 0x50;
    public const ushort HidDownArrow = 0x51;
    public const ushort HidUpArrow = 0x52;
    public const ushort HidLeftAlt = 0xE2;
    public const ushort HidRightAlt = 0xE6;
    public const ushort HidKeyG = 0x0A;
    public const ushort HidKeyH = 0x0B;
    public const ushort HidKeyK = 0x0E;
    public const ushort HidKeyL = 0x0F;
    public const ushort HidKeyN = 0x11;
    public const ushort HidKeyP = 0x13;

    private readonly FocusManager _focus;
    private bool _structureOverlayLatched;
    private bool _altHeld;

    public KeyboardAndVirtualInputController(FocusManager focus)
    {
        ArgumentNullException.ThrowIfNull(focus);
        _focus = focus;
    }

    public bool IsVirtualKeyboardVisible { get; set; }

    public bool IsStructureOverlayActive => _structureOverlayLatched || _altHeld;

    public bool IsStructureOverlayLatched => _structureOverlayLatched;

    /// <summary>
    /// Toggles the tactile "Structure" toolbar button (latches overlay on/off across Desktop, AR, Phone).
    /// </summary>
    public bool ToggleStructureOverlayLatch()
    {
        _structureOverlayLatched = !_structureOverlayLatched;
        return IsStructureOverlayActive;
    }

    /// <summary>
    /// Dispatches a raw USB HID KeyEvent from KeyboardEdgeActor (or synthesized from the virtual curved keyboard).
    /// </summary>
    public KeyboardDispatchResult HandleKeyEvent(KeyEvent keyEvent, GalleryState? gallery = null)
    {
        // Momentary desktop Alt hold/release for Zero-Reflow Structure Overlay.
        if (keyEvent.HidUsage is HidLeftAlt or HidRightAlt)
        {
            _altHeld = keyEvent.Action is KeyAction.Down or KeyAction.Repeat;
            return new KeyboardDispatchResult(
                KeyboardActionKind.StructureOverlayChanged,
                _focus.FocusedTarget,
                IsStructureOverlayActive,
                Consumed: true);
        }

        if (keyEvent.Action == KeyAction.Up)
        {
            return new KeyboardDispatchResult(KeyboardActionKind.None, _focus.FocusedTarget, IsStructureOverlayActive, Consumed: false);
        }

        var hasSuper = (keyEvent.Modifiers & (KeyModifiers.LMeta | KeyModifiers.RMeta)) != 0;
        var hasShift = (keyEvent.Modifiers & (KeyModifiers.LShift | KeyModifiers.RShift)) != 0;

        if (keyEvent.HidUsage == HidEscape)
        {
            return new KeyboardDispatchResult(KeyboardActionKind.DismissOverlay, _focus.FocusedTarget, IsStructureOverlayActive, Consumed: true);
        }

        if (hasSuper)
        {
            var shortcut = (keyEvent.HidUsage, hasShift) switch
            {
                (HidLeftArrow, false) => KeyboardActionKind.FocusLeft,
                (HidRightArrow, false) => KeyboardActionKind.FocusRight,
                (HidUpArrow, false) => KeyboardActionKind.FocusUp,
                (HidDownArrow, false) => KeyboardActionKind.FocusDown,
                (HidLeftArrow, true) => KeyboardActionKind.MoveSlotLeft,
                (HidRightArrow, true) => KeyboardActionKind.MoveSlotRight,
                (HidUpArrow, true) => KeyboardActionKind.MoveSlotUp,
                (HidDownArrow, true) => KeyboardActionKind.MoveSlotDown,
                (HidKeyG, false) => KeyboardActionKind.OpenGallerySwitcher,
                (HidKeyP, false) => KeyboardActionKind.FocusPersonaPicker,
                (HidKeyL, false) => KeyboardActionKind.ToggleLog,
                (HidKeyK, false) => KeyboardActionKind.ToggleCode,
                (HidKeyH, false) => KeyboardActionKind.ToggleHistory,
                (HidKeyN, false) => KeyboardActionKind.ToggleNotes,
                (HidKeyL, true) => KeyboardActionKind.LockVault,
                _ => KeyboardActionKind.None,
            };

            if (shortcut != KeyboardActionKind.None)
            {
                return new KeyboardDispatchResult(shortcut, _focus.FocusedTarget, IsStructureOverlayActive, Consumed: true);
            }
        }

        // Ordinary text / keystroke routed strictly to FocusedTarget (never stolen by background events!).
        var delivered = _focus.RouteKeystrokeToFocusedTarget(keyEvent.HidUsage, keyEvent.Utf8Codepoint, gallery);
        return new KeyboardDispatchResult(
            delivered ? KeyboardActionKind.TextInput : KeyboardActionKind.None,
            _focus.FocusedTarget,
            IsStructureOverlayActive,
            Consumed: delivered);
    }

    /// <summary>
    /// Virtual curved keyboard key tap emitting the exact same logical KeyEvent into FocusedTarget.
    /// </summary>
    public KeyboardDispatchResult TapVirtualKey(uint utf8Codepoint, ushort hidUsage = 0, GalleryState? gallery = null)
    {
        var evt = new KeyEvent(
            new InputEventHeader(0, 0, InputEventKinds.KeyEvent, InputEventAttributes.None, 0),
            hidUsage,
            KeyAction.Down,
            KeyModifiers.None,
            utf8Codepoint);
        return HandleKeyEvent(evt, gallery);
    }
}
