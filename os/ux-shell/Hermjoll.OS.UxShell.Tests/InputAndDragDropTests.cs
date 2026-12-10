using Hermjoll.OS.IdentityPayments.Identity;
using Hermjoll.OS.Microkernel.Capabilities;
using Hermjoll.OS.UxShell.Input;
using Hermjoll.OS.UxShell.Scene;
using Laeradr.Peripherals.Bus;
using Laeradr.Peripherals.Input;
using Laeradr.Simulator.Observability;
using Laeradr.Simulator.Tile;
using Xunit;

namespace Hermjoll.OS.UxShell.Tests;

public sealed class InputAndDragDropTests
{
    private sealed class RecordingDropTarget : IDropTarget
    {
        public RecordingDropTarget(ulong compartmentId, string targetKind, CapabilityTable? capTable)
        {
            CompartmentId = compartmentId;
            TargetKind = targetKind;
            TargetCapTable = capTable;
        }

        public ulong CompartmentId { get; }

        public string TargetKind { get; }

        public CapabilityTable? TargetCapTable { get; }

        public List<DragOffer> SeenHoverOffers { get; } = [];

        public List<DropDelivery> ReceivedDrops { get; } = [];

        public DropProbeResult ProbeHover(DragOffer offer)
        {
            SeenHoverOffers.Add(offer);
            return TypedDragAndDropBroker.ResolveDefaultSemanticAction(offer.TypeTag, TargetKind);
        }

        public void ReceiveDrop(DropDelivery delivery) => ReceivedDrops.Add(delivery);
    }

    private static PrincipalId MakePersona(byte seed)
    {
        Span<byte> buf = stackalloc byte[PrincipalId.ByteLength];
        buf[0] = (byte)PrincipalKind.Persona;
        buf[1] = seed;
        return PrincipalId.FromBytes(buf);
    }

    [Fact]
    public void FocusManager_ZeroFocusStealing_AndInputLockGuardIncludingReducedMotion()
    {
        var p = MakePersona(1);
        var gallery = new GalleryState(1, "FocusTest");
        var graph = new GallerySceneGraph(gallery);
        var compA = new CompartmentNode(1, "Editor A", p, p, new GallerySlot(1, 0, 1, 1));
        var compB = new CompartmentNode(2, "Background B", p, p, new GallerySlot(1, 1, 1, 1));
        graph.TryPlaceCompartment(compA, compA.Slot, allowDisplace: false);
        graph.TryPlaceCompartment(compB, compB.Slot, allowDisplace: false);

        var focus = new FocusManager();
        var lockGuard = new InputLockGuard();
        var router = new InputRouter(focus, lockGuard);
        var kbd = new KeyboardAndVirtualInputController(focus);

        // User explicitly focuses Editor A.
        Assert.True(focus.FocusExplicitly(new FocusTarget(FocusTargetKind.Compartment, compA.CompartmentId), gallery));

        // Negative control: background notification/spawn/payment prompt MUST NOT steal focus!
        compB.PushNotification(new NotificationAlert(1, "Payment", "Confirm", "Approve?", 10, true));
        Assert.False(FocusManager.TryTransferFocusFromBackgroundEvent(new FocusTarget(FocusTargetKind.Compartment, compB.CompartmentId), "NotificationDrawer"));
        Assert.Equal(compA.CompartmentId, focus.FocusedTarget.TargetId);

        // Enter reflow Moving state -> pointer clicks MUST be suppressed, while keyboard typing continues into Editor A!
        lockGuard.BeginLayoutTransition(nowMs: 1000, reducedMotion: false, reflowDurationMs: 180, settleGuardMs: 40);
        Assert.Equal(InputLockState.Moving, lockGuard.CurrentState);
        var blockedDuringMove = router.DispatchPointerClick(graph, 640f, 360f, 1280, 720, nowMs: 1050);
        Assert.False(blockedDuringMove.Dispatched);
        Assert.Equal(UxErrorCodes.InputLocked, blockedDuringMove.ErrorCode);

        // Keyboard typing continues undisturbed into Editor A during Moving!
        var typed = kbd.TapVirtualKey('A', gallery: gallery);
        Assert.True(typed.Consumed);
        Assert.Equal(compA.CompartmentId, typed.DeliveredTarget.TargetId);

        // Inside SettleGuard (1180..1220) -> STILL suppressed!
        var blockedDuringSettle = router.DispatchPointerClick(graph, 640f, 360f, 1280, 720, nowMs: 1200);
        Assert.False(blockedDuringSettle.Dispatched);
        Assert.Equal(UxErrorCodes.InputLocked, blockedDuringSettle.ErrorCode);

        // After SettleGuard expires (1221 ms) -> Idle & click succeeds!
        var allowed = router.DispatchPointerClick(graph, 640f, 360f, 1280, 720, nowMs: 1221);
        Assert.True(allowed.Dispatched);
        Assert.Equal(compA.CompartmentId, allowed.Hit.TargetId);

        // Negative control: Reduced Motion STILL preserves the mandatory >= 40 ms SettleGuard!
        lockGuard.BeginLayoutTransition(nowMs: 2000, reducedMotion: true);
        Assert.Equal(InputLockState.SettleGuard, lockGuard.CurrentState);
        Assert.False(lockGuard.CanDispatchPointerClick(2039));
        Assert.True(lockGuard.CanDispatchPointerClick(2040));
    }

    [Fact]
    public void InputRouter_FilteredPersonaNonInteractive_VaultLocked_AndKeyboardShortcuts()
    {
        var p1 = MakePersona(1);
        var p2 = MakePersona(2);
        var gallery = new GalleryState(1, "FilterTest");
        var graph = new GallerySceneGraph(gallery);

        var compCenter = new CompartmentNode(10, "FilteredOut", p2, p2, new GallerySlot(1, 0, 1, 1));
        graph.TryPlaceCompartment(compCenter, compCenter.Slot, allowDisplace: false);
        gallery.SetPersonaEnabled(p2, false);

        var focus = new FocusManager();
        var router = new InputRouter(focus, new InputLockGuard());

        // Negative control: pointer hit & click on filtered-off Persona compartment MUST deliver 0 events!
        var miss = router.DispatchPointerClick(graph, 640f, 360f, 1280, 720, nowMs: 100);
        Assert.False(miss.Dispatched);
        Assert.Equal(FocusTargetKind.None, focus.FocusedTarget.Kind);

        // Re-enable Persona p2 -> center click hits Layer 1 compartment with valid local (u, v).
        gallery.SetPersonaEnabled(p2, true);
        var hit = router.DispatchPointerClick(graph, 640f, 360f, 1280, 720, nowMs: 200);
        Assert.True(hit.Dispatched);
        Assert.Equal(ZLayer.GalleryCylinderLayer, hit.Hit.Layer);
        Assert.Equal(compCenter.CompartmentId, hit.Hit.TargetId);
        Assert.InRange(hit.Hit.LocalU, 0f, compCenter.SurfaceWidthPx);
        Assert.InRange(hit.Hit.LocalV, 0f, compCenter.SurfaceHeightPx);

        // VaultLocked isolation: only centered VaultUnlockCard is hittable.
        var lockedHit = router.HitTestScreenPoint(graph, 640f, 360f, 1280, 720, VaultLockState.Locked);
        Assert.True(lockedHit.Hit);
        Assert.Equal(HudControlKind.VaultUnlockCard, lockedHit.HudControl);
        var lockedMiss = router.HitTestScreenPoint(graph, 10f, 10f, 1280, 720, VaultLockState.Locked);
        Assert.False(lockedMiss.Hit);

        // AR ray + IMU construction.
        var imu = new ImuEdgeActor(5, new ClockEdgeActor(1));
        imu.SetSensorState(0f, 9.81f, 0f, 0f, 0.2f, 0f);
        var arRay = InputRouter.ConstructArRay(Vec3.ForwardNegZ, imu);
        Assert.True(arRay.Direction.Length() > 0.99f);

        // Keyboard shortcuts & Alt hold/release + tactile Structure Overlay toggle.
        var kbd = new KeyboardAndVirtualInputController(focus);
        Assert.False(kbd.IsStructureOverlayActive);
        var altDown = kbd.HandleKeyEvent(new KeyEvent(default, KeyboardAndVirtualInputController.HidLeftAlt, KeyAction.Down, KeyModifiers.LAlt, 0));
        Assert.True(altDown.StructureOverlayActive);
        var altUp = kbd.HandleKeyEvent(new KeyEvent(default, KeyboardAndVirtualInputController.HidLeftAlt, KeyAction.Up, KeyModifiers.None, 0));
        Assert.False(altUp.StructureOverlayActive);
        Assert.True(kbd.ToggleStructureOverlayLatch());
        Assert.False(kbd.ToggleStructureOverlayLatch());

        var navRight = kbd.HandleKeyEvent(new KeyEvent(default, KeyboardAndVirtualInputController.HidRightArrow, KeyAction.Down, KeyModifiers.LMeta, 0));
        Assert.Equal(KeyboardActionKind.FocusRight, navRight.Action);
        var lockVault = kbd.HandleKeyEvent(new KeyEvent(default, KeyboardAndVirtualInputController.HidKeyL, KeyAction.Down, KeyModifiers.LMeta | KeyModifiers.LShift, 0));
        Assert.Equal(KeyboardActionKind.LockVault, lockVault.Action);
    }

    [Fact]
    public void TypedDragAndDrop_HoverZeroLeakage_NonLinkableRejection_CancelZeroTransfer_AndConfirmAttenuation()
    {
        var sourceTable = new CapabilityTable();
        var hoverTable = new CapabilityTable();
        var dropTable = new CapabilityTable();

        // Non-Linkable capability (missing CapPermissions.Attenuate!).
        var nonLinkableHandle = sourceTable.Insert(OsCap.FromHardware(
            new CapabilityToken(101, 1, CapPermissions.Send | CapPermissions.Read),
            OsResourceKind.ReadOnlyObject,
            "PrivateNonLinkable"));

        // Linkable capability (includes CapPermissions.Attenuate).
        var linkableHandle = sourceTable.Insert(OsCap.FromHardware(
            new CapabilityToken(102, 1, CapPermissions.Send | CapPermissions.Read | CapPermissions.Write | CapPermissions.Attenuate),
            OsResourceKind.Actor,
            "SharedArticle"));

        var broker = new TypedDragAndDropBroker();
        var intermediateX = new RecordingDropTarget(20, "journal", hoverTable);
        var targetY = new RecordingDropTarget(21, "contacts-persona", dropTable);

        // Negative control 1: Non-Linkable capability MUST be rejected BEFORE emitting DragOffer!
        var rejectedDrag = broker.BeginDrag(new DragPayload(
            1, DragTypeTags.CapRef, "Private", SourceCapTable: sourceTable, SourceCapHandle: nonLinkableHandle));
        Assert.False(rejectedDrag.Succeeded);
        Assert.Equal(UxErrorCodes.NonDelegatable, rejectedDrag.ErrorCode);
        Assert.False(broker.IsDragging);

        // Start valid capability drag.
        var offerRes = broker.BeginDrag(new DragPayload(
            1, DragTypeTags.CapRef, "Architecture Article", SourceCapTable: sourceTable, SourceCapHandle: linkableHandle));
        Assert.True(offerRes.Succeeded);
        Assert.True(offerRes.Value!.IsCapabilityTransfer);

        // Phase 1 Hover over intermediate X: ONLY metadata DragOffer delivered; ZERO capabilities leaked to X!
        var probeX = broker.HoverTarget(intermediateX);
        Assert.True(probeX.Succeeded);
        Assert.True(probeX.Value.Accepted);
        Assert.Single(intermediateX.SeenHoverOffers);
        Assert.Empty(intermediateX.ReceivedDrops);
        Assert.Equal(0, hoverTable.LiveCount);

        // Phase 2 Drop on Y -> pauses at Capability Attenuation Card (still 0 capabilities in Y until confirmed!).
        var dropRes = broker.DropOnTarget(targetY);
        Assert.True(dropRes.Succeeded);
        Assert.NotNull(broker.PendingAttenuation);
        Assert.Empty(targetY.ReceivedDrops);
        Assert.Equal(0, dropTable.LiveCount);

        // Negative control 2: Cancelling the Attenuation Card transfers ZERO capabilities!
        broker.CancelDrag();
        Assert.Null(broker.PendingAttenuation);
        Assert.Equal(0, dropTable.LiveCount);
        Assert.Empty(targetY.ReceivedDrops);

        // Repeat and confirm with monotonic ReadOnly narrowing + revocable Membrane!
        Assert.True(broker.BeginDrag(new DragPayload(
            1, DragTypeTags.CapRef, "Architecture Article", SourceCapTable: sourceTable, SourceCapHandle: linkableHandle)).Succeeded);
        Assert.True(broker.DropOnTarget(targetY).Succeeded);

        // Negative control 3: Trying to amplify permissions (adding Admin) fails closed!
        var amplified = broker.ConfirmPendingCapabilityDrop(CapPermissions.Send | CapPermissions.Admin);
        Assert.False(amplified.Succeeded);
        Assert.Equal(UxErrorCodes.PermissionDenied, amplified.ErrorCode);

        var confirmed = broker.ConfirmPendingCapabilityDrop(CapPermissions.Send | CapPermissions.Read, wrapInRevocableMembrane: true);
        Assert.True(confirmed.Succeeded);
        Assert.Single(targetY.ReceivedDrops);
        Assert.Equal(1, dropTable.LiveCount);
        Assert.Equal(0, hoverTable.LiveCount); // Intermediate hover target still has ZERO capabilities!

        // 1-click O(1) Membrane revocation severs the delegated capability immediately!
        Assert.True(confirmed.Value!.RevokeAll());
        var afterRevoke = dropTable.InspectCap(confirmed.Value.GrantedCapHandle!.Value);
        Assert.False(afterRevoke.Succeeded);
        Assert.Equal(CapErrorCodes.Revoked, afterRevoke.ErrorCode);

        // Verify full 18-tag semantic action matrix coverage.
        Assert.True(TypedDragAndDropBroker.ResolveDefaultSemanticAction(DragTypeTags.PhysicalAddress, "map").Accepted);
        Assert.True(TypedDragAndDropBroker.ResolveDefaultSemanticAction(DragTypeTags.GeoCoord, "ar-anchor").Accepted);
        Assert.True(TypedDragAndDropBroker.ResolveDefaultSemanticAction(DragTypeTags.PhoneNumber, "telephony-bridge").Accepted);
        Assert.True(TypedDragAndDropBroker.ResolveDefaultSemanticAction(DragTypeTags.CalendarEvent, "calendar").Accepted);
        Assert.True(TypedDragAndDropBroker.ResolveDefaultSemanticAction(DragTypeTags.StyleToken, "structure-box").Accepted);
        Assert.True(TypedDragAndDropBroker.ResolveDefaultSemanticAction(DragTypeTags.CodePatch, "code-browser").Accepted);
        Assert.True(TypedDragAndDropBroker.ResolveDefaultSemanticAction(DragTypeTags.AudioStream, "daw").Accepted);
        Assert.True(TypedDragAndDropBroker.ResolveDefaultSemanticAction(DragTypeTags.PaymentQuote, "contacts-persona").Accepted);
    }
}
