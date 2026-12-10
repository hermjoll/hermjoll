using System.Buffers.Binary;
using System.Text;
using Hermjoll.Network.CacheEngine.Transport;
using Hermjoll.OS.IdentityPayments.Identity;
using Laeradr.Peripherals.Audio.Core;
using Laeradr.Peripherals.Audio.Mixer;
using Laeradr.Peripherals.Bus;
using Laeradr.Peripherals.Input;
using Laeradr.Simulator.Observability;

namespace Hermjoll.OS.UxShell.Scene;

/// <summary>
/// Computed 3D cylindrical placement and visibility metrics for a compartment slot.
/// </summary>
public readonly record struct SlotCylinderGeometry(
    ulong CompartmentId,
    float CenterThetaDeg,
    float RelativeThetaDeg,
    float AngularWidthDeg,
    float CenterYMeters,
    float HeightMeters,
    Vec3 CenterPosition3D,
    float EdgeFadeAlpha,
    bool IsInFrustum,
    bool IsPersonaEnabled,
    int OffAxisDirection);

/// <summary>
/// Multi-row curved 180° Gallery scene graph enforcing sparse persistent non-clumping slots,
/// reversible drag preview with automatic snap-back, strict non-overlap reflow, non-bumping
/// Layer 2 companion panes, Layer 0 AR world anchors, binary orthogonal persistence ("HGAL"),
/// and automatic Gallery-to-Audio-DSP 3D spatial binding.
/// </summary>
public sealed class GallerySceneGraph
{
    public const float VisibleHalfArcDeg = 90f;
    public const float EdgeFadeStartDeg = 75f;
    public const float RowHeightMeters = 1.62f;
    public const float RowGapMeters = 0.18f;
    public const float ColumnGapDeg = 2.0f;

    private static ReadOnlySpan<byte> GalleryMagic => "HGAL"u8;
    private const ushort FormatVersionV1 = 1;
    private const ushort FormatVersion = 2;

    private readonly Dictionary<ulong, GallerySlot> _dragBaselineSlots = [];
    private ulong? _activeDragCompartmentId;
    private ulong _nextSheetId = 1;
    private ulong _nextAnchorId = 1;

    public GallerySceneGraph(GalleryState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        State = state;
    }

    public GalleryState State { get; private set; }

    public bool IsDraggingSlot => _activeDragCompartmentId.HasValue;

    public ulong? ActiveDragCompartmentId => _activeDragCompartmentId;

    public void BindState(GalleryState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        CancelSlotDrag();
        State = state;
    }

    /// <summary>
    /// Rotates the Gallery around +Y by <paramref name="deltaYawDeg"/>.
    /// </summary>
    public void RotateYaw(float deltaYawDeg)
    {
        if (!float.IsFinite(deltaYawDeg))
        {
            return;
        }

        State.YawOffsetDeg = NormalizeDegrees(State.YawOffsetDeg + deltaYawDeg);
        State.Revision++;
    }

    public void SetYaw(float yawOffsetDeg)
    {
        if (!float.IsFinite(yawOffsetDeg))
        {
            return;
        }

        State.YawOffsetDeg = NormalizeDegrees(yawOffsetDeg);
        State.Revision++;
    }

    /// <summary>
    /// Adjusts the active horizontal camera FOV by <paramref name="deltaFovDeg"/>, clamping cleanly to
    /// [<see cref="GalleryState.MinCameraFovDeg"/>, <see cref="GalleryState.MaxCameraFovDeg"/>].
    /// </summary>
    public void ZoomBy(float deltaFovDeg)
    {
        if (!float.IsFinite(deltaFovDeg))
        {
            return;
        }

        SetCameraFov(State.CameraFovDeg + deltaFovDeg);
    }

    /// <summary>
    /// Sets the active horizontal camera FOV in degrees, clamping cleanly to
    /// [<see cref="GalleryState.MinCameraFovDeg"/>, <see cref="GalleryState.MaxCameraFovDeg"/>].
    /// </summary>
    public void SetCameraFov(float fovDeg)
    {
        if (!float.IsFinite(fovDeg))
        {
            return;
        }

        State.CameraFovDeg = Math.Clamp(fovDeg, GalleryState.MinCameraFovDeg, GalleryState.MaxCameraFovDeg);
        State.Revision++;
    }

    /// <summary>
    /// Translates the Gallery camera vertically along the Y axis by <paramref name="deltaYMeters"/>,
    /// clamping cleanly to [<see cref="GalleryState.MinCameraYOffsetMeters"/>, <see cref="GalleryState.MaxCameraYOffsetMeters"/>].
    /// </summary>
    public void PanVertical(float deltaYMeters)
    {
        if (!float.IsFinite(deltaYMeters))
        {
            return;
        }

        SetCameraY(State.CameraYOffsetMeters + deltaYMeters);
    }

    /// <summary>
    /// Sets the vertical camera Y translation in meters, clamping cleanly to
    /// [<see cref="GalleryState.MinCameraYOffsetMeters"/>, <see cref="GalleryState.MaxCameraYOffsetMeters"/>].
    /// </summary>
    public void SetCameraY(float yOffsetMeters)
    {
        if (!float.IsFinite(yOffsetMeters))
        {
            return;
        }

        State.CameraYOffsetMeters = Math.Clamp(yOffsetMeters, GalleryState.MinCameraYOffsetMeters, GalleryState.MaxCameraYOffsetMeters);
        State.Revision++;
    }

    /// <summary>
    /// Rotates the Gallery camera yaw and translates camera Y so <paramref name="compartmentId"/> sits
    /// front-and-center (<c>RelativeThetaDeg == 0</c>, <c>CenterYMeters == 0</c>) without mutating any
    /// compartment's <see cref="CompartmentNode.RememberedSlot"/>.
    /// </summary>
    public bool CenterOnCompartment(ulong compartmentId)
    {
        if (!State.Compartments.TryGetValue(compartmentId, out var node))
        {
            return false;
        }

        var slot = node.Slot;
        var centerCol = slot.ColIndex + ((slot.ColSpan - 1) * 0.5f);
        var centerTheta = centerCol * State.SlotAngularWidthDeg;
        var centerRow = slot.Row + ((slot.RowSpan - 1) * 0.5f);
        var midRow = (State.RowCount - 1) * 0.5f;
        var rowPitch = RowHeightMeters + RowGapMeters;
        var worldY = (midRow - centerRow) * rowPitch;

        State.YawOffsetDeg = NormalizeDegrees(centerTheta);
        State.CameraYOffsetMeters = Math.Clamp(worldY, GalleryState.MinCameraYOffsetMeters, GalleryState.MaxCameraYOffsetMeters);
        State.Revision++;
        return true;
    }

    /// <summary>
    /// Shows or hides compartments owned by <paramref name="personaId"/> in the active Gallery,
    /// fading &amp; blocking input when hidden and optionally synchronizing spatial Audio DSP mute ramps.
    /// </summary>
    public bool SetPersonaVisibility(
        PrincipalId personaId,
        bool visible,
        AudioDspEdgeActor? audioDsp = null,
        ImuEdgeActor? imu = null,
        PeripheralBus? bus = null,
        CapabilityToken? dspAdminCap = null)
    {
        State.SetPersonaEnabled(personaId, visible);
        if (audioDsp is not null)
        {
            SyncAudioDsp(audioDsp, imu, bus, dspAdminCap);
        }

        return visible;
    }

    /// <summary>
    /// Computes the exact 3D cylinder point P = (R sin(theta - yaw), y, -R cos(theta - yaw)).
    /// </summary>
    public Vec3 ComputeCylinderPoint(float thetaDeg, float yMeters)
    {
        var relRad = (thetaDeg - State.YawOffsetDeg) * (MathF.PI / 180f);
        var r = State.CylinderRadiusMeters;
        return new Vec3(
            r * MathF.Sin(relRad),
            yMeters,
            -r * MathF.Cos(relRad));
    }

    /// <summary>
    /// Smooth cubic opacity fade in [75°, 90°], 1.0 within 75°, 0.0 beyond 90°.
    /// </summary>
    public static float ComputeEdgeFadeAlpha(float absRelativeThetaDeg)
    {
        if (absRelativeThetaDeg <= EdgeFadeStartDeg)
        {
            return 1f;
        }

        if (absRelativeThetaDeg >= VisibleHalfArcDeg)
        {
            return 0f;
        }

        var t = (absRelativeThetaDeg - EdgeFadeStartDeg) / (VisibleHalfArcDeg - EdgeFadeStartDeg);
        // Smoothstep descending 1 -> 0.
        var smooth = t * t * (3f - (2f * t));
        return Math.Clamp(1f - smooth, 0f, 1f);
    }

    public SlotCylinderGeometry ComputeSlotGeometry(CompartmentNode node, float visibleHalfFovDeg = VisibleHalfArcDeg)
    {
        ArgumentNullException.ThrowIfNull(node);
        var slot = node.Slot;
        var centerCol = slot.ColIndex + ((slot.ColSpan - 1) * 0.5f);
        var centerTheta = centerCol * State.SlotAngularWidthDeg;
        var angularWidth = MathF.Max(4f, (slot.ColSpan * State.SlotAngularWidthDeg) - ColumnGapDeg);

        var relTheta = NormalizeDegrees(centerTheta - State.YawOffsetDeg);
        var absRel = MathF.Abs(relTheta);

        // Top row = 0 (+Y), bottom row = RowCount - 1 (-Y), shifted by vertical camera Y translation.
        var centerRow = slot.Row + ((slot.RowSpan - 1) * 0.5f);
        var midRow = (State.RowCount - 1) * 0.5f;
        var rowPitch = RowHeightMeters + RowGapMeters;
        var centerY = ((midRow - centerRow) * rowPitch) - State.CameraYOffsetMeters;
        var heightMeters = (slot.RowSpan * RowHeightMeters) + ((slot.RowSpan - 1) * RowGapMeters);

        var pos = ComputeCylinderPoint(centerTheta, centerY);
        var halfSlot = angularWidth * 0.5f;
        var clampedFov = Math.Clamp(visibleHalfFovDeg, 10f, VisibleHalfArcDeg);

        var isInFrustum = State.DeviceProfile == DeviceProfile.Phone && !State.PhoneOverviewMode
            ? State.ActivePhoneCompartmentId == node.CompartmentId
            : (absRel - halfSlot) < clampedFov;

        var fade = State.DeviceProfile == DeviceProfile.Phone
            ? 1f
            : ComputeEdgeFadeAlpha(absRel);

        var offAxisDir = absRel > clampedFov ? (relTheta < 0f ? -1 : 1) : 0;

        return new SlotCylinderGeometry(
            node.CompartmentId,
            centerTheta,
            relTheta,
            angularWidth,
            centerY,
            heightMeters,
            pos,
            fade,
            isInFrustum && fade > 0.001f,
            State.IsPersonaEnabled(node.OwningPersonaId),
            offAxisDir);
    }

    /// <summary>
    /// Performs O(N) frustum culling into <paramref name="destination"/> with zero per-call list allocation
    /// when a reusable list is supplied.
    /// </summary>
    public void CollectVisibleNodes(IList<SlotCylinderGeometry> destination, float visibleHalfFovDeg = VisibleHalfArcDeg)
    {
        ArgumentNullException.ThrowIfNull(destination);
        destination.Clear();

        if (State.DeviceProfile == DeviceProfile.Phone && !State.PhoneOverviewMode && State.ActivePhoneCompartmentId is null)
        {
            // Default active phone compartment to the lowest ID compartment if none selected yet.
            ulong? firstId = null;
            foreach (var kv in State.Compartments)
            {
                if (firstId is null || kv.Key < firstId.Value)
                {
                    firstId = kv.Key;
                }
            }

            State.ActivePhoneCompartmentId = firstId;
        }

        var clampedFov = Math.Clamp(visibleHalfFovDeg, 10f, VisibleHalfArcDeg);
        var isPhoneSingle = State.DeviceProfile == DeviceProfile.Phone && !State.PhoneOverviewMode;
        var activePhoneId = State.ActivePhoneCompartmentId;

        foreach (var node in State.Compartments.Values)
        {
            // Fast pre-cull BEFORE computing Sin/Cos cylinder trigonometry!
            if (isPhoneSingle)
            {
                if (node.CompartmentId != activePhoneId)
                {
                    continue;
                }
            }
            else
            {
                var slot = node.Slot;
                var centerCol = slot.ColIndex + ((slot.ColSpan - 1) * 0.5f);
                var centerTheta = centerCol * State.SlotAngularWidthDeg;
                var halfSlot = MathF.Max(4f, (slot.ColSpan * State.SlotAngularWidthDeg) - ColumnGapDeg) * 0.5f;
                var absRel = MathF.Abs(NormalizeDegrees(centerTheta - State.YawOffsetDeg));
                if ((absRel - halfSlot) >= clampedFov || absRel >= VisibleHalfArcDeg)
                {
                    continue;
                }
            }

            var geom = ComputeSlotGeometry(node, clampedFov);
            if (geom.IsInFrustum)
            {
                destination.Add(geom);
            }
        }
    }

    /// <summary>
    /// Places a new or existing compartment into a sparse slot without auto-packing untouched neighbors.
    /// When <paramref name="allowDisplace"/> is false, forcing an overlapping slot fails closed with
    /// <see cref="UxErrorCodes.SlotOverlap"/>.
    /// </summary>
    public UxResult TryPlaceCompartment(CompartmentNode node, GallerySlot targetSlot, bool allowDisplace = true)
    {
        ArgumentNullException.ThrowIfNull(node);
        if (!targetSlot.IsValid(State.RowCount))
        {
            return UxResult.Fail(UxErrorCodes.InvalidArgument, "Target GallerySlot is out of bounds for row count.");
        }

        var hasOverlap = false;
        foreach (var existing in State.Compartments.Values)
        {
            if (existing.CompartmentId != node.CompartmentId && existing.Slot.Overlaps(targetSlot))
            {
                hasOverlap = true;
                break;
            }
        }

        if (hasOverlap && !allowDisplace)
        {
            return UxResult.Fail(UxErrorCodes.SlotOverlap, "Cannot force overlapping slot coordinates on GalleryCylinderLayer.");
        }

        node.Slot = targetSlot;
        node.RememberedSlot = targetSlot;
        if (!State.Compartments.ContainsKey(node.CompartmentId))
        {
            State.AddCompartmentInternal(node);
        }

        if (hasOverlap)
        {
            ReflowDisplacedNeighbors(node.CompartmentId, updateRememberedSlots: true);
        }

        State.Revision++;
        return UxResult.Ok();
    }

    /// <summary>
    /// Removes a compartment cleanly from Layer 1 without packing or shifting any remaining compartments.
    /// </summary>
    public bool RemoveCompartment(ulong compartmentId) => State.RemoveCompartmentInternal(compartmentId);

    /// <summary>
    /// Begins a reversible drag preview for <paramref name="compartmentId"/>, snapshotting every
    /// compartment's remembered sparse slot.
    /// </summary>
    public UxResult BeginSlotDrag(ulong compartmentId)
    {
        if (!State.Compartments.ContainsKey(compartmentId))
        {
            return UxResult.Fail(UxErrorCodes.NotFound, "Compartment not found.");
        }

        _dragBaselineSlots.Clear();
        foreach (var kv in State.Compartments)
        {
            _dragBaselineSlots[kv.Key] = kv.Value.RememberedSlot;
        }

        _activeDragCompartmentId = compartmentId;
        State.Revision++;
        return UxResult.Ok();
    }

    /// <summary>
    /// Updates a live drag preview. Any previously displaced neighbor whose remembered slot no longer
    /// impinges on <paramref name="candidateSlot"/> immediately snaps back to its exact remembered slot!
    /// </summary>
    public UxResult UpdateSlotDragPreview(ulong compartmentId, GallerySlot candidateSlot)
    {
        if (_activeDragCompartmentId != compartmentId || !State.Compartments.TryGetValue(compartmentId, out var dragged))
        {
            return UxResult.Fail(UxErrorCodes.ContractViolation, "No active slot drag for the specified compartment.");
        }

        if (!candidateSlot.IsValid(State.RowCount))
        {
            return UxResult.Fail(UxErrorCodes.InvalidArgument, "Candidate drag slot is outside valid row bounds.");
        }

        // First restore ALL other compartments to their exact remembered sparse slots (automatic snap-back!).
        foreach (var kv in _dragBaselineSlots)
        {
            if (kv.Key != compartmentId && State.Compartments.TryGetValue(kv.Key, out var other))
            {
                other.Slot = kv.Value;
            }
        }

        dragged.Slot = candidateSlot;

        // Displace ONLY neighbors genuinely impinged by candidateSlot (cascading minimally if needed).
        ReflowDisplacedNeighbors(compartmentId, updateRememberedSlots: false);
        State.Revision++;
        return UxResult.Ok();
    }

    /// <summary>
    /// Commits the current drag preview, updating remembered slots for moved compartments while keeping
    /// non-overlapping invariant Area(slot_i ∩ slot_j) == 0.
    /// </summary>
    public UxResult CommitSlotDrag(ulong compartmentId)
    {
        if (_activeDragCompartmentId != compartmentId)
        {
            return UxResult.Fail(UxErrorCodes.ContractViolation, "No active slot drag to commit.");
        }

        foreach (var node in State.Compartments.Values)
        {
            node.RememberedSlot = node.Slot;
        }

        _dragBaselineSlots.Clear();
        _activeDragCompartmentId = null;
        State.Revision++;
        return UxResult.Ok();
    }

    /// <summary>
    /// Cancels an active slot drag and snaps every compartment back to its exact baseline slot.
    /// </summary>
    public void CancelSlotDrag()
    {
        if (_activeDragCompartmentId is null)
        {
            return;
        }

        foreach (var kv in _dragBaselineSlots)
        {
            if (State.Compartments.TryGetValue(kv.Key, out var node))
            {
                node.Slot = kv.Value;
                node.RememberedSlot = kv.Value;
            }
        }

        _dragBaselineSlots.Clear();
        _activeDragCompartmentId = null;
        State.Revision++;
    }

    /// <summary>
    /// Intersects a 3D world ray from the viewer origin with the curved Gallery cylinder at
    /// <see cref="GalleryState.CylinderRadiusMeters"/>, returning absolute world azimuth angle
    /// and world Y height in meters.
    /// </summary>
    public bool TryIntersectCylinderRay(Ray3 ray, out float worldThetaDeg, out float worldYMeters)
    {
        var dx = ray.Direction.X;
        var dy = ray.Direction.Y;
        var dz = ray.Direction.Z;
        var horizSq = (dx * dx) + (dz * dz);
        if (!float.IsFinite(horizSq) || horizSq <= 1e-8f || dz >= -1e-4f)
        {
            worldThetaDeg = 0f;
            worldYMeters = 0f;
            return false;
        }

        var t = State.CylinderRadiusMeters / MathF.Sqrt(horizSq);
        var hitX = ray.Origin.X + (dx * t);
        var hitY = ray.Origin.Y + (dy * t);
        var hitZ = ray.Origin.Z + (dz * t);
        if (!float.IsFinite(hitX) || !float.IsFinite(hitY) || !float.IsFinite(hitZ))
        {
            worldThetaDeg = 0f;
            worldYMeters = 0f;
            return false;
        }

        var relThetaDeg = MathF.Atan2(hitX, -hitZ) * (180f / MathF.PI);
        worldThetaDeg = State.YawOffsetDeg + relThetaDeg;
        worldYMeters = hitY;
        return true;
    }

    /// <summary>
    /// Computes the target sparse <see cref="GallerySlot"/> for a dragged compartment given the current
    /// ray-cylinder intersection and initial grab offset, guaranteeing zero jump on drag start and
    /// smooth wrap-around across cylinder columns.
    /// </summary>
    public GallerySlot ComputeDragCandidateSlot(
        ulong compartmentId,
        float currentWorldThetaDeg,
        float currentWorldYMeters,
        float grabOffsetThetaDeg,
        float grabOffsetYMeters)
    {
        var baseSlot = _dragBaselineSlots.TryGetValue(compartmentId, out var baseline)
            ? baseline
            : (State.Compartments.TryGetValue(compartmentId, out var node) ? node.RememberedSlot : new GallerySlot(0, 0, 1, 1));

        var baseCenterCol = baseSlot.ColIndex + ((baseSlot.ColSpan - 1) * 0.5f);
        var baseCenterTheta = baseCenterCol * State.SlotAngularWidthDeg;
        var relDeltaTheta = NormalizeDegrees(currentWorldThetaDeg - grabOffsetThetaDeg - baseCenterTheta);
        var desiredCenterTheta = baseCenterTheta + relDeltaTheta;
        var targetCol = (int)MathF.Round((desiredCenterTheta / State.SlotAngularWidthDeg) - ((baseSlot.ColSpan - 1) * 0.5f));

        var midRow = (State.RowCount - 1) * 0.5f;
        var rowPitch = RowHeightMeters + RowGapMeters;
        var desiredCenterY = currentWorldYMeters - grabOffsetYMeters;
        var desiredCenterRow = midRow - ((desiredCenterY + State.CameraYOffsetMeters) / rowPitch);
        var maxRow = Math.Max(0, State.RowCount - baseSlot.RowSpan);
        var targetRow = Math.Clamp((int)MathF.Round(desiredCenterRow - ((baseSlot.RowSpan - 1) * 0.5f)), 0, maxRow);

        return new GallerySlot(targetRow, targetCol, baseSlot.ColSpan, baseSlot.RowSpan);
    }

    /// <summary>
    /// Resizes a compartment and smoothly slides only impinged neighbors aside.
    /// </summary>
    public UxResult ResizeCompartment(ulong compartmentId, int newColSpan, int newRowSpan)
    {
        if (!State.Compartments.TryGetValue(compartmentId, out var node))
        {
            return UxResult.Fail(UxErrorCodes.NotFound, "Compartment not found.");
        }

        var candidate = new GallerySlot(node.Slot.Row, node.Slot.ColIndex, newColSpan, newRowSpan);
        if (!candidate.IsValid(State.RowCount))
        {
            return UxResult.Fail(UxErrorCodes.InvalidArgument, "Resized slot exceeds row/column span bounds.");
        }

        node.Slot = candidate;
        node.RememberedSlot = candidate;
        ReflowDisplacedNeighbors(compartmentId, updateRememberedSlots: true);
        State.Revision++;
        return UxResult.Ok();
    }

    /// <summary>
    /// Verifies the normative Layer 1 invariant: pairwise non-overlap Area(slot_i ∩ slot_j) == 0 for all i != j.
    /// </summary>
    public bool VerifyZeroSlotOverlap()
    {
        var nodes = State.Compartments.Values.ToArray();
        for (var i = 0; i < nodes.Length; i++)
        {
            for (var j = i + 1; j < nodes.Length; j++)
            {
                if (nodes[i].Slot.IntersectionArea(nodes[j].Slot) > 0)
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>
    /// Opens a Layer 2 companion sheet without bumping or mutating ANY Layer 1 compartment slot.
    /// </summary>
    public UxResult<TransientSheetNode> OpenCompanionSheet(ulong parentCompartmentId, CompanionSheetKind kind) =>
        OpenCompanionSheet(parentCompartmentId, kind, viewportWidth: 1280, viewportHeight: 720);

    /// <summary>
    /// Opens a Layer 2 companion sheet centered over <paramref name="parentCompartmentId"/> in the active viewport
    /// (overlapping neighbors cleanly without bumping Layer 1 slots, clamped strictly within viewport bounds).
    /// </summary>
    public UxResult<TransientSheetNode> OpenCompanionSheet(
        ulong parentCompartmentId,
        CompanionSheetKind kind,
        int viewportWidth,
        int viewportHeight)
    {
        if (!State.Compartments.TryGetValue(parentCompartmentId, out var parent))
        {
            return UxResult.Fail<TransientSheetNode>(UxErrorCodes.NotFound, "Parent compartment not found.");
        }

        var placement = SheetDockPlacement.OverParent;
        if (kind == CompanionSheetKind.Notes)
        {
            var rightSlot = new GallerySlot(parent.Slot.Row, parent.Slot.ColEndExclusive, 1, 1);
            var leftSlot = new GallerySlot(parent.Slot.Row, parent.Slot.ColIndex - 1, 1, 1);
            var rightOccupied = IsSlotOccupied(rightSlot, excludeId: parentCompartmentId);
            var leftOccupied = IsSlotOccupied(leftSlot, excludeId: parentCompartmentId);
            placement = !rightOccupied
                ? SheetDockPlacement.BesideRight
                : (!leftOccupied ? SheetDockPlacement.BesideLeft : SheetDockPlacement.BesideRight);
        }

        var vpW = Math.Max(320, viewportWidth);
        var vpH = Math.Max(200, viewportHeight);
        var sheetW = Math.Clamp(vpW * 0.44f, 300f, 540f);
        var sheetH = Math.Clamp(vpH * 0.48f, 180f, 360f);

        // Project the parent compartment's 3D center into screen coordinates so the sheet centers directly over its parent!
        var halfFovDeg = Math.Clamp(State.CameraFovDeg * 0.5f, 10f, 89f);
        var focalLen = (vpW * 0.5f) / MathF.Tan(halfFovDeg * (MathF.PI / 180f));
        var geom = ComputeSlotGeometry(parent, halfFovDeg);
        var depth = MathF.Max(0.2f, -geom.CenterPosition3D.Z);
        var invW = 1f / depth;
        var parentScreenX = (vpW * 0.5f) + (geom.CenterPosition3D.X * focalLen * invW);
        var parentScreenY = (vpH * 0.5f) - (geom.CenterPosition3D.Y * focalLen * invW);

        // Slight cascade offset if multiple companion sheets are already open on the same parent.
        var openCount = 0;
        for (var i = 0; i < State.TransientSheets.Count; i++)
        {
            if (State.TransientSheets[i].IsVisible)
            {
                openCount++;
            }
        }

        var cascade = (openCount % 4) * 18f;
        var rawX = parentScreenX - (sheetW * 0.5f) + cascade;
        var rawY = parentScreenY - (sheetH * 0.5f) + cascade;
        var marginX = 20f;
        var topMargin = 38f;
        var bottomMargin = 20f;
        var clampedX = Math.Clamp(rawX, marginX, MathF.Max(marginX, vpW - sheetW - marginX));
        var clampedY = Math.Clamp(rawY, topMargin, MathF.Max(topMargin, vpH - sheetH - bottomMargin));

        var bounds = new RectF(clampedX, clampedY, sheetW, sheetH);

        var sheet = new TransientSheetNode(
            _nextSheetId++,
            kind,
            parentCompartmentId,
            $"{parent.Title} — {kind}",
            placement,
            bounds);
        State.AddTransientSheetInternal(sheet);
        return UxResult.Ok(sheet);
    }

    public bool CloseCompanionSheet(ulong sheetId) => State.RemoveTransientSheetInternal(sheetId);

    public bool BringCompanionSheetToFront(ulong sheetId) => State.BringTransientSheetToFrontInternal(sheetId);

    /// <summary>
    /// Converts a transient Notes sheet into a permanent Layer 1 compartment slot ("Pin to Slot").
    /// </summary>
    public UxResult<CompartmentNode> PinNotesSheetToSlot(ulong sheetId, ulong newCompartmentId)
    {
        TransientSheetNode? target = null;
        for (var i = 0; i < State.TransientSheets.Count; i++)
        {
            if (State.TransientSheets[i].SheetId == sheetId)
            {
                target = State.TransientSheets[i];
                break;
            }
        }

        if (target is null || target.Kind != CompanionSheetKind.Notes)
        {
            return UxResult.Fail<CompartmentNode>(UxErrorCodes.NotFound, "Notes sheet not found.");
        }

        if (!State.Compartments.TryGetValue(target.ParentCompartmentId, out var parent))
        {
            return UxResult.Fail<CompartmentNode>(UxErrorCodes.NotFound, "Parent compartment not found.");
        }

        var desiredCol = target.Placement == SheetDockPlacement.BesideLeft
            ? parent.Slot.ColIndex - 1
            : parent.Slot.ColEndExclusive;
        var slot = new GallerySlot(parent.Slot.Row, desiredCol, 1, 1);

        var notesComp = new CompartmentNode(
            newCompartmentId,
            target.Title,
            parent.OwningPersonaId,
            parent.OwningDomainId,
            slot,
            appKind: "hermjoll/utility/notes");

        var placeRes = TryPlaceCompartment(notesComp, slot, allowDisplace: true);
        if (!placeRes.Succeeded)
        {
            return UxResult.Fail<CompartmentNode>(placeRes.ErrorCode, placeRes.Message);
        }

        State.RemoveTransientSheetInternal(sheetId);
        return UxResult.Ok(notesComp);
    }

    /// <summary>
    /// Adds a Layer 0 AR world anchor node strictly behind the Gallery cylinder (distance > cylinder radius).
    /// </summary>
    public UxResult<WorldAnchorNode> AddWorldAnchor(
        string title,
        Vec3 worldPosition,
        PrincipalId owningPersonaId,
        string noteText = "")
    {
        // Enforce strict Layer 0 behind-cylinder placement in AR world space.
        var minDist = State.CylinderRadiusMeters + 0.25f;
        var radialDist = MathF.Sqrt((worldPosition.X * worldPosition.X) + (worldPosition.Z * worldPosition.Z));
        var adjustedPos = worldPosition;
        if (radialDist < minDist)
        {
            if (radialDist <= 1e-4f)
            {
                adjustedPos = new Vec3(0f, worldPosition.Y, -minDist);
            }
            else
            {
                var scale = minDist / radialDist;
                adjustedPos = new Vec3(worldPosition.X * scale, worldPosition.Y, worldPosition.Z * scale);
            }
        }

        var anchor = new WorldAnchorNode(_nextAnchorId++, title, adjustedPos, owningPersonaId, billboardMode: true, noteText: noteText);
        State.AddWorldAnchorInternal(anchor);
        return UxResult.Ok(anchor);
    }

    /// <summary>
    /// Steps to the next/previous compartment in Phone 1-compartment focus mode.
    /// </summary>
    public ulong? StepPhoneCompartment(int delta)
    {
        if (State.Compartments.Count == 0)
        {
            State.ActivePhoneCompartmentId = null;
            return null;
        }

        var ordered = State.Compartments.Values
            .OrderBy(static c => c.Slot.ColIndex)
            .ThenBy(static c => c.Slot.Row)
            .ThenBy(static c => c.CompartmentId)
            .ToArray();

        var currentIdx = 0;
        if (State.ActivePhoneCompartmentId is ulong activeId)
        {
            for (var i = 0; i < ordered.Length; i++)
            {
                if (ordered[i].CompartmentId == activeId)
                {
                    currentIdx = i;
                    break;
                }
            }
        }

        var nextIdx = ((currentIdx + delta) % ordered.Length + ordered.Length) % ordered.Length;
        State.ActivePhoneCompartmentId = ordered[nextIdx].CompartmentId;
        State.Revision++;
        return State.ActivePhoneCompartmentId;
    }

    /// <summary>
    /// Automatically synchronizes listener pose, 3D spatial source positions, and Persona-filter mute ramps
    /// directly to <see cref="AudioDspEdgeActor"/> (SPEC-UX-SPATIAL-WORKSPACES Section 6).
    /// </summary>
    public int SyncAudioDsp(
        AudioDspEdgeActor dsp,
        ImuEdgeActor? imu = null,
        PeripheralBus? bus = null,
        CapabilityToken? dspAdminCap = null)
    {
        ArgumentNullException.ThrowIfNull(dsp);
        var commandsSent = 0;

        // 1. Listener pose (incorporating IMU gravity alignment when AR profile & IMU present).
        var up = Vec3.UnitY;
        var forward = Vec3.ForwardNegZ;
        if (imu is not null && State.DeviceProfile == DeviceProfile.ArPassThrough)
        {
            var sample = imu.CaptureCurrentSample();
            var grav = new Vec3(sample.Ax, sample.Ay, sample.Az);
            var gravLen = grav.Length();
            if (gravLen > 0.5f && float.IsFinite(gravLen))
            {
                // Up points opposite to gravity if negative-Y gravity, or along normalized gravity reading.
                var upCandidate = grav.Y >= 0f ? grav.Normalized() : Vec3.Scale(grav.Normalized(), -1f);
                if (upCandidate.LengthSquared() > 0.5f)
                {
                    up = upCandidate;
                }
            }

            // Re-orthogonalize forward against gravity-aligned up.
            var right = Vec3.Cross(forward, up).Normalized();
            if (right.LengthSquared() > 0.25f)
            {
                forward = Vec3.Cross(up, right).Normalized();
            }
        }

        var poseReq = new SetListenerPoseRequest(
            0f, 0f, 0f,
            forward.X, forward.Y, forward.Z,
            up.X, up.Y, up.Z);
        SendAudioCommand(dsp, bus, dspAdminCap, AudioDspCommand.SetListenerPose, poseReq.Encode());
        commandsSent++;

        // 2. Per-compartment 3D source positioning + Persona-filter audio mute coupling.
        foreach (var node in State.Compartments.Values)
        {
            if (node.AudioInputNodeId is not uint srcNodeId || node.AudioDestinationNodeId is not uint dstNodeId)
            {
                continue;
            }

            var personaEnabled = State.IsPersonaEnabled(node.OwningPersonaId);
            var shouldMute = !personaEnabled && !node.IsAudioPinned;

            if (shouldMute != node.LastAudioMutedState)
            {
                var routeReq = new SetRouteRequest(
                    SrcNodeId: srcNodeId,
                    DstNodeId: dstNodeId,
                    GainLinear: 1.0f,
                    Pan: 0.0f,
                    RampFrames: AudioDspConstants.DefaultRampFrames,
                    SpatialMode: node.StereoBypassRequested ? SpatialMode.Direct : SpatialMode.Spatial3D,
                    Muted: shouldMute);
                SendAudioCommand(dsp, bus, dspAdminCap, AudioDspCommand.SetRoute, routeReq.Encode());
                node.LastAudioMutedState = shouldMute;
                commandsSent++;
            }

            if (!node.StereoBypassRequested)
            {
                var geom = ComputeSlotGeometry(node);
                var spatialReq = new SetSpatialSourceRequest(
                    SrcNodeId: srcNodeId,
                    DstNodeId: dstNodeId,
                    X: geom.CenterPosition3D.X,
                    Y: geom.CenterPosition3D.Y,
                    Z: geom.CenterPosition3D.Z);
                SendAudioCommand(dsp, bus, dspAdminCap, AudioDspCommand.SetSpatialSource, spatialReq.Encode());
                commandsSent++;
            }
        }

        return commandsSent;
    }

    /// <summary>
    /// Serializes the active <see cref="GalleryState"/> into deterministic orthogonal persistence
    /// binary format (<c>"HGAL"</c> magic).
    /// </summary>
    public byte[] SerializeState()
    {
        var buf = new List<byte>(512);
        buf.AddRange(GalleryMagic);
        WriteU16(buf, FormatVersion);
        WriteU16(buf, (ushort)State.RowCount);
        WriteU64(buf, State.GalleryId);
        WriteSingle(buf, State.CylinderRadiusMeters);
        WriteSingle(buf, State.SlotAngularWidthDeg);
        WriteSingle(buf, State.YawOffsetDeg);
        WriteSingle(buf, State.CameraFovDeg);
        buf.Add((byte)State.DeviceProfile);
        buf.Add(State.PhoneOverviewMode ? (byte)1 : (byte)0);
        buf.Add(State.IsRemoteAttached ? (byte)1 : (byte)0);
        buf.Add(0);
        WriteU64(buf, State.ActivePhoneCompartmentId ?? 0UL);
        WriteU64(buf, State.Revision);
        WriteString(buf, State.Name);

        // Disabled Persona mask (deterministic sorted order).
        var disabled = State.DisabledPersonas.OrderBy(static p => p.ToString(), StringComparer.Ordinal).ToArray();
        WriteU32(buf, (uint)disabled.Length);
        Span<byte> pidBuf = stackalloc byte[PrincipalId.ByteLength];
        for (var i = 0; i < disabled.Length; i++)
        {
            disabled[i].WriteTo(pidBuf);
            buf.AddRange(pidBuf);
        }

        // Compartments (sorted by CompartmentId for bit-exact determinism).
        var comps = State.Compartments.Values.OrderBy(static c => c.CompartmentId).ToArray();
        WriteU32(buf, (uint)comps.Length);
        for (var i = 0; i < comps.Length; i++)
        {
            var c = comps[i];
            WriteU64(buf, c.CompartmentId);
            WriteString(buf, c.Title);
            WriteString(buf, c.AppKind);
            c.OwningPersonaId.WriteTo(pidBuf);
            buf.AddRange(pidBuf);
            c.OwningDomainId.WriteTo(pidBuf);
            buf.AddRange(pidBuf);
            WriteI32(buf, c.Slot.Row);
            WriteI32(buf, c.Slot.ColIndex);
            WriteI32(buf, c.Slot.ColSpan);
            WriteI32(buf, c.Slot.RowSpan);
            WriteI32(buf, c.SurfaceWidthPx);
            WriteI32(buf, c.SurfaceHeightPx);
            buf.Add((byte)c.MigrationState);
            buf.Add(c.IsAudioPinned ? (byte)1 : (byte)0);
            buf.Add(c.IsIdleGrayedOut ? (byte)1 : (byte)0);
            buf.Add(c.NotificationDrawerOpen ? (byte)1 : (byte)0);
        }

        // World anchors (sorted by AnchorId).
        var anchors = State.WorldAnchors.Values.OrderBy(static a => a.AnchorId).ToArray();
        WriteU32(buf, (uint)anchors.Length);
        for (var i = 0; i < anchors.Length; i++)
        {
            var a = anchors[i];
            WriteU64(buf, a.AnchorId);
            WriteString(buf, a.Title);
            WriteString(buf, a.NoteText);
            a.OwningPersonaId.WriteTo(pidBuf);
            buf.AddRange(pidBuf);
            WriteSingle(buf, a.WorldPosition.X);
            WriteSingle(buf, a.WorldPosition.Y);
            WriteSingle(buf, a.WorldPosition.Z);
            buf.Add(a.BillboardMode ? (byte)1 : (byte)0);
        }

        return [.. buf];
    }

    /// <summary>
    /// Deserializes a binary <c>"HGAL"</c> payload back into a validated <see cref="GalleryState"/>.
    /// </summary>
    public static UxResult<GalleryState> DeserializeState(ReadOnlySpan<byte> source)
    {
        if (source.Length < 44 || !source[0..4].SequenceEqual(GalleryMagic))
        {
            return UxResult.Fail<GalleryState>(UxErrorCodes.InvalidArgument, "Invalid HGAL magic or truncated header.");
        }

        var cursor = 4;
        if (!TryReadU16(source, ref cursor, out var version) || version is not (FormatVersionV1 or FormatVersion) ||
            !TryReadU16(source, ref cursor, out var rowCount) || rowCount is < 3 or > 4 ||
            !TryReadU64(source, ref cursor, out var galleryId) ||
            !TryReadSingle(source, ref cursor, out var radius) || !float.IsFinite(radius) || radius <= 0.2f ||
            !TryReadSingle(source, ref cursor, out var slotWidth) || !float.IsFinite(slotWidth) || slotWidth is < 10f or > 90f ||
            !TryReadSingle(source, ref cursor, out var yaw) || !float.IsFinite(yaw))
        {
            return UxResult.Fail<GalleryState>(UxErrorCodes.InvalidArgument, "Corrupted HGAL header parameters.");
        }

        var cameraFov = GalleryState.DefaultCameraFovDeg;
        if (version == FormatVersion)
        {
            if (!TryReadSingle(source, ref cursor, out cameraFov) ||
                !float.IsFinite(cameraFov) ||
                cameraFov is < GalleryState.MinCameraFovDeg or > GalleryState.MaxCameraFovDeg)
            {
                return UxResult.Fail<GalleryState>(UxErrorCodes.InvalidArgument, "Corrupted HGAL camera FOV parameter.");
            }
        }

        if (cursor + 4 > source.Length)
        {
            return UxResult.Fail<GalleryState>(UxErrorCodes.InvalidArgument, "Corrupted HGAL header parameters.");
        }

        var profileRaw = source[cursor++];
        if (profileRaw > (byte)DeviceProfile.Phone)
        {
            return UxResult.Fail<GalleryState>(UxErrorCodes.InvalidArgument, "Invalid DeviceProfile enum value.");
        }

        var profile = (DeviceProfile)profileRaw;
        var phoneOverview = source[cursor++] != 0;
        var remoteAttached = source[cursor++] != 0;
        cursor++; // reserved

        if (!TryReadU64(source, ref cursor, out var activePhoneId) ||
            !TryReadU64(source, ref cursor, out var revision) ||
            !TryReadString(source, ref cursor, out var name) ||
            string.IsNullOrWhiteSpace(name))
        {
            return UxResult.Fail<GalleryState>(UxErrorCodes.InvalidArgument, "Corrupted HGAL metadata.");
        }

        var state = new GalleryState(galleryId, name, rowCount, radius, slotWidth)
        {
            YawOffsetDeg = yaw,
            CameraFovDeg = cameraFov,
            DeviceProfile = profile,
            PhoneOverviewMode = phoneOverview,
            IsRemoteAttached = remoteAttached,
            ActivePhoneCompartmentId = activePhoneId == 0 ? null : activePhoneId,
            Revision = revision,
        };

        if (!TryReadU32(source, ref cursor, out var disabledCount) || disabledCount > 4096)
        {
            return UxResult.Fail<GalleryState>(UxErrorCodes.InvalidArgument, "Invalid disabled persona count.");
        }

        for (var i = 0; i < disabledCount; i++)
        {
            if (cursor + PrincipalId.ByteLength > source.Length)
            {
                return UxResult.Fail<GalleryState>(UxErrorCodes.InvalidArgument, "Truncated disabled persona list.");
            }

            var pid = PrincipalId.FromBytes(source.Slice(cursor, PrincipalId.ByteLength));
            cursor += PrincipalId.ByteLength;
            state.SetPersonaEnabled(pid, false);
        }

        if (!TryReadU32(source, ref cursor, out var compCount) || compCount > 4096)
        {
            return UxResult.Fail<GalleryState>(UxErrorCodes.InvalidArgument, "Invalid compartment count.");
        }

        var seenCompIds = new HashSet<ulong>();
        var placedSlots = new List<GallerySlot>((int)Math.Min(compCount, 256));

        for (var i = 0; i < compCount; i++)
        {
            if (!TryReadU64(source, ref cursor, out var compId) ||
                !TryReadString(source, ref cursor, out var title) ||
                !TryReadString(source, ref cursor, out var appKind) ||
                cursor + (PrincipalId.ByteLength * 2) > source.Length)
            {
                return UxResult.Fail<GalleryState>(UxErrorCodes.InvalidArgument, "Truncated compartment entry.");
            }

            if (!seenCompIds.Add(compId))
            {
                return UxResult.Fail<GalleryState>(UxErrorCodes.InvalidArgument, "Duplicate compartment ID in HGAL.");
            }

            var persona = PrincipalId.FromBytes(source.Slice(cursor, PrincipalId.ByteLength));
            cursor += PrincipalId.ByteLength;
            var domain = PrincipalId.FromBytes(source.Slice(cursor, PrincipalId.ByteLength));
            cursor += PrincipalId.ByteLength;

            if (!TryReadI32(source, ref cursor, out var row) ||
                !TryReadI32(source, ref cursor, out var col) ||
                !TryReadI32(source, ref cursor, out var colSpan) ||
                !TryReadI32(source, ref cursor, out var rowSpan) ||
                !TryReadI32(source, ref cursor, out var surfW) ||
                !TryReadI32(source, ref cursor, out var surfH) ||
                cursor + 4 > source.Length)
            {
                return UxResult.Fail<GalleryState>(UxErrorCodes.InvalidArgument, "Truncated compartment geometry.");
            }

            var slot = new GallerySlot(row, col, colSpan, rowSpan);
            if (!slot.IsValid(rowCount) || surfW <= 0 || surfH <= 0 || string.IsNullOrWhiteSpace(title))
            {
                return UxResult.Fail<GalleryState>(UxErrorCodes.InvalidArgument, "Invalid compartment slot or dimensions.");
            }

            for (var j = 0; j < placedSlots.Count; j++)
            {
                if (placedSlots[j].Overlaps(slot))
                {
                    return UxResult.Fail<GalleryState>(UxErrorCodes.SlotOverlap, "Overlapping Layer 1 slots in HGAL payload.");
                }
            }

            placedSlots.Add(slot);

            var migrationRaw = source[cursor++];
            if (migrationRaw > (byte)MigrationTransitState.MigratingInTransit)
            {
                return UxResult.Fail<GalleryState>(UxErrorCodes.InvalidArgument, "Invalid MigrationTransitState enum value.");
            }

            var migration = (MigrationTransitState)migrationRaw;
            var audioPinned = source[cursor++] != 0;
            var idleGray = source[cursor++] != 0;
            var drawerOpen = source[cursor++] != 0;

            var node = new CompartmentNode(compId, title, persona, domain, slot, appKind, surfW, surfH)
            {
                MigrationState = migration,
                IsAudioPinned = audioPinned,
                IsIdleGrayedOut = idleGray,
                NotificationDrawerOpen = drawerOpen,
            };
            state.AddCompartmentInternal(node);
        }

        if (!TryReadU32(source, ref cursor, out var anchorCount) || anchorCount > 4096)
        {
            return UxResult.Fail<GalleryState>(UxErrorCodes.InvalidArgument, "Invalid world anchor count.");
        }

        for (var i = 0; i < anchorCount; i++)
        {
            if (!TryReadU64(source, ref cursor, out var anchorId) ||
                !TryReadString(source, ref cursor, out var title) ||
                !TryReadString(source, ref cursor, out var noteText) ||
                cursor + PrincipalId.ByteLength > source.Length)
            {
                return UxResult.Fail<GalleryState>(UxErrorCodes.InvalidArgument, "Truncated world anchor.");
            }

            var persona = PrincipalId.FromBytes(source.Slice(cursor, PrincipalId.ByteLength));
            cursor += PrincipalId.ByteLength;
            if (!TryReadSingle(source, ref cursor, out var wx) ||
                !TryReadSingle(source, ref cursor, out var wy) ||
                !TryReadSingle(source, ref cursor, out var wz) ||
                cursor + 1 > source.Length ||
                !float.IsFinite(wx) || !float.IsFinite(wy) || !float.IsFinite(wz) ||
                string.IsNullOrWhiteSpace(title))
            {
                return UxResult.Fail<GalleryState>(UxErrorCodes.InvalidArgument, "Corrupted world anchor coordinates.");
            }

            // Layer 0 RealWorldAnchorLayer must remain strictly behind the Gallery cylinder.
            var radialDist = MathF.Sqrt((wx * wx) + (wz * wz));
            if (radialDist < radius)
            {
                return UxResult.Fail<GalleryState>(UxErrorCodes.InvalidArgument, "WorldAnchor lies in front of Gallery cylinder.");
            }

            var billboard = source[cursor++] != 0;
            state.AddWorldAnchorInternal(new WorldAnchorNode(anchorId, title, new Vec3(wx, wy, wz), persona, billboard, noteText));
        }

        if (cursor != source.Length)
        {
            return UxResult.Fail<GalleryState>(UxErrorCodes.InvalidArgument, "Trailing unparsed bytes in HGAL payload.");
        }

        state.Revision = revision;
        return UxResult.Ok(state);
    }

    private bool IsSlotOccupied(GallerySlot slot, ulong excludeId)
    {
        foreach (var node in State.Compartments.Values)
        {
            if (node.CompartmentId != excludeId && node.Slot.Overlaps(slot))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Minimal non-clumping reflow: slides ONLY neighbors that genuinely overlap the anchor (or cascaded displaced slots)
    /// while leaving every untouched sparse compartment stationary.
    /// </summary>
    private void ReflowDisplacedNeighbors(ulong anchorCompartmentId, bool updateRememberedSlots)
    {
        // Deterministic breadth-first cascade pushing overlapping slots to the nearest free column.
        var queue = new Queue<ulong>();
        var lockedIds = new HashSet<ulong> { anchorCompartmentId };
        queue.Enqueue(anchorCompartmentId);

        while (queue.Count > 0)
        {
            var currentId = queue.Dequeue();
            if (!State.Compartments.TryGetValue(currentId, out var current))
            {
                continue;
            }

            var overlapping = new List<CompartmentNode>();
            foreach (var candidate in State.Compartments.Values)
            {
                if (!lockedIds.Contains(candidate.CompartmentId) && candidate.Slot.Overlaps(current.Slot))
                {
                    overlapping.Add(candidate);
                }
            }

            overlapping.Sort(static (a, b) => a.CompartmentId.CompareTo(b.CompartmentId));

            for (var i = 0; i < overlapping.Count; i++)
            {
                var neighbor = overlapping[i];
                var pushDir = neighbor.Slot.ColIndex < current.Slot.ColIndex ? -1 : 1;
                var newSlot = FindNearestFreeSlot(neighbor.Slot, pushDir, lockedIds);
                neighbor.Slot = newSlot;
                if (updateRememberedSlots)
                {
                    neighbor.RememberedSlot = newSlot;
                }

                lockedIds.Add(neighbor.CompartmentId);
                queue.Enqueue(neighbor.CompartmentId);
            }
        }
    }

    private GallerySlot FindNearestFreeSlot(GallerySlot original, int preferredDir, HashSet<ulong> lockedIds)
    {
        var maxSteps = Math.Max(64, (State.Compartments.Count * 4) + 64);
        for (var step = 1; step <= maxSteps; step++)
        {
            var primaryCol = original.ColIndex + (preferredDir * step);
            var primary = original with { ColIndex = primaryCol };
            if (!OverlapsAnyLocked(primary, lockedIds))
            {
                return primary;
            }

            var altCol = original.ColIndex - (preferredDir * step);
            var alt = original with { ColIndex = altCol };
            if (!OverlapsAnyLocked(alt, lockedIds))
            {
                return alt;
            }
        }

        return original with { ColIndex = original.ColIndex + maxSteps + 1 };
    }

    private bool OverlapsAnyLocked(GallerySlot candidate, HashSet<ulong> lockedIds)
    {
        foreach (var id in lockedIds)
        {
            if (State.Compartments.TryGetValue(id, out var node) && node.Slot.Overlaps(candidate))
            {
                return true;
            }
        }

        return false;
    }

    private static void SendAudioCommand(
        AudioDspEdgeActor dsp,
        PeripheralBus? bus,
        CapabilityToken? cap,
        ulong commandId,
        byte[] payload)
    {
        if (bus is not null && cap is CapabilityToken token)
        {
            bus.Send(token, commandId, payload: payload);
        }
        else
        {
            dsp.HandleMessage(new EdgeIoRequest(
                ActorId: dsp.ActorId,
                EdgeTileId: dsp.EdgeTileId,
                RequestSequence: 0,
                SenderId: 0,
                CommandOrTag: commandId,
                Argument: 0,
                Payload: payload));
        }
    }

    public static float NormalizeDegrees(float deg)
    {
        var r = deg % 360f;
        if (r > 180f)
        {
            r -= 360f;
        }
        else if (r < -180f)
        {
            r += 360f;
        }

        return r;
    }

    private static void WriteU16(List<byte> buf, ushort v)
    {
        Span<byte> tmp = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(tmp, v);
        buf.AddRange(tmp);
    }

    private static void WriteU32(List<byte> buf, uint v)
    {
        Span<byte> tmp = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(tmp, v);
        buf.AddRange(tmp);
    }

    private static void WriteI32(List<byte> buf, int v)
    {
        Span<byte> tmp = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(tmp, v);
        buf.AddRange(tmp);
    }

    private static void WriteU64(List<byte> buf, ulong v)
    {
        Span<byte> tmp = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(tmp, v);
        buf.AddRange(tmp);
    }

    private static void WriteSingle(List<byte> buf, float v)
    {
        Span<byte> tmp = stackalloc byte[4];
        BinaryPrimitives.WriteSingleLittleEndian(tmp, v);
        buf.AddRange(tmp);
    }

    private static void WriteString(List<byte> buf, string value)
    {
        var utf8 = Encoding.UTF8.GetBytes(value);
        WriteU16(buf, (ushort)Math.Min(utf8.Length, ushort.MaxValue));
        buf.AddRange(utf8.AsSpan(0, Math.Min(utf8.Length, ushort.MaxValue)));
    }

    private static bool TryReadU16(ReadOnlySpan<byte> src, ref int cursor, out ushort v)
    {
        if (src.Length - cursor < 2)
        {
            v = 0;
            return false;
        }

        v = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(cursor, 2));
        cursor += 2;
        return true;
    }

    private static bool TryReadU32(ReadOnlySpan<byte> src, ref int cursor, out uint v)
    {
        if (src.Length - cursor < 4)
        {
            v = 0;
            return false;
        }

        v = BinaryPrimitives.ReadUInt32LittleEndian(src.Slice(cursor, 4));
        cursor += 4;
        return true;
    }

    private static bool TryReadI32(ReadOnlySpan<byte> src, ref int cursor, out int v)
    {
        if (src.Length - cursor < 4)
        {
            v = 0;
            return false;
        }

        v = BinaryPrimitives.ReadInt32LittleEndian(src.Slice(cursor, 4));
        cursor += 4;
        return true;
    }

    private static bool TryReadU64(ReadOnlySpan<byte> src, ref int cursor, out ulong v)
    {
        if (src.Length - cursor < 8)
        {
            v = 0;
            return false;
        }

        v = BinaryPrimitives.ReadUInt64LittleEndian(src.Slice(cursor, 8));
        cursor += 8;
        return true;
    }

    private static bool TryReadSingle(ReadOnlySpan<byte> src, ref int cursor, out float v)
    {
        if (src.Length - cursor < 4)
        {
            v = 0f;
            return false;
        }

        v = BinaryPrimitives.ReadSingleLittleEndian(src.Slice(cursor, 4));
        cursor += 4;
        return true;
    }

    private static bool TryReadString(ReadOnlySpan<byte> src, ref int cursor, out string value)
    {
        if (!TryReadU16(src, ref cursor, out var len) || src.Length - cursor < len)
        {
            value = string.Empty;
            return false;
        }

        value = Encoding.UTF8.GetString(src.Slice(cursor, len));
        cursor += len;
        return true;
    }
}
