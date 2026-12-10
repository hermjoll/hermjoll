using Hermjoll.OS.IdentityPayments.Identity;
using Hermjoll.OS.UxShell.Scene;
using Laeradr.Peripherals.Input;

namespace Hermjoll.OS.UxShell.Input;

/// <summary>
/// Kind of HUD element intersected on Layer 3 (ViewportHudLayer).
/// </summary>
public enum HudControlKind
{
    None = 0,
    RotateLeftArrow = 1,
    RotateRightArrow = 2,
    GallerySwitcher = 3,
    StructureOverlayButton = 4,
    VirtualKeyboard = 5,
    VaultUnlockCard = 6,
    UtcClockPill = 7,
}

/// <summary>
/// Result of unified front-to-back raycast hit-testing across all 4 Z-layers.
/// </summary>
public readonly record struct RaycastHit(
    bool Hit,
    ZLayer Layer,
    ulong TargetId,
    float LocalU,
    float LocalV,
    float RayDistance,
    HudControlKind HudControl = HudControlKind.None,
    bool IsAttenuationCard = false)
{
    public static RaycastHit Miss => new(false, ZLayer.RealWorldAnchorLayer, 0, 0f, 0f, float.MaxValue);
}

/// <summary>
/// Result of hit-testing local 2D compartment coordinates (<c>LocalU</c>, <c>LocalV</c>)
/// against the unspoofable Compositor Chrome header and Content Well declarative controls.
/// </summary>
public readonly record struct CompartmentControlHit(bool Hit, CompartmentControlRegion Control);

/// <summary>
/// Outcome of dispatching a pointer click/tap through the trusted InputRouter.
/// </summary>
public readonly record struct PointerDispatchResult(
    bool Dispatched,
    ushort ErrorCode,
    RaycastHit Hit,
    FocusTarget NewFocusTarget);

/// <summary>
/// Unified multi-modal 3D InputRouter handling Desktop/Touch unprojection and AR finger/eye ray + IMU pose.
/// Intersects layers strictly front-to-back:
/// ViewportHudLayer (3) -> TransientSheetLayer (2) -> GalleryCylinderLayer (1, enabled Personas only) -> RealWorldAnchorLayer (0).
/// Strictly enforces InputLockGuard click suppression, filtered-Persona non-interactivity, and VaultLocked isolation.
/// </summary>
public sealed class InputRouter
{
    private readonly FocusManager _focus;
    private readonly InputLockGuard _lockGuard;
    private readonly List<SlotCylinderGeometry> _visibleScratch = new(64);
    private GalleryState? _cachedVisibleState;
    private ulong _cachedVisibleRevision;
    private float _cachedVisibleFovDeg;

    public InputRouter(FocusManager focus, InputLockGuard lockGuard)
    {
        ArgumentNullException.ThrowIfNull(focus);
        ArgumentNullException.ThrowIfNull(lockGuard);
        _focus = focus;
        _lockGuard = lockGuard;
    }

    public FocusManager Focus => _focus;

    public InputLockGuard LockGuard => _lockGuard;

    /// <summary>
    /// Unprojects Desktop/Touch screen coordinates (x, y) through the active perspective camera into a 3D world ray.
    /// </summary>
    public static Ray3 UnprojectScreenPoint(float screenX, float screenY, int viewportWidth, int viewportHeight, float horizontalFovDeg = 100f)
    {
        var halfW = MathF.Max(1f, viewportWidth * 0.5f);
        var halfH = MathF.Max(1f, viewportHeight * 0.5f);
        var halfFovRad = Math.Clamp(horizontalFovDeg * 0.5f, 15f, 89f) * (MathF.PI / 180f);
        var focalLen = halfW / MathF.Tan(halfFovRad);

        var dx = screenX - halfW;
        var dy = halfH - screenY;
        var dir = new Vec3(dx, dy, -focalLen).Normalized();
        return new Ray3(Vec3.Zero, dir);
    }

    /// <summary>
    /// Constructs an AR world ray combining finger-pointing/eye-gaze direction with ImuEdgeActor head orientation.
    /// </summary>
    public static Ray3 ConstructArRay(Vec3 localRayDirection, ImuEdgeActor? imu = null)
    {
        var dir = localRayDirection.Normalized();
        if (dir.LengthSquared() <= 1e-6f)
        {
            dir = Vec3.ForwardNegZ;
        }

        if (imu is not null)
        {
            var sample = imu.CaptureCurrentSample();
            // Incorporate instantaneous angular velocity bias subtly for deterministic head-pose coupling.
            var yawBias = Math.Clamp(sample.Gy * 0.01f, -0.5f, 0.5f);
            var cos = MathF.Cos(yawBias);
            var sin = MathF.Sin(yawBias);
            dir = new Vec3(
                (dir.X * cos) - (dir.Z * sin),
                dir.Y,
                (dir.X * sin) + (dir.Z * cos)).Normalized();
        }

        return new Ray3(Vec3.Zero, dir);
    }

    /// <summary>
    /// Computes the canonical Layer 3 top-left UTC Clock HUD pill bounds, or an empty rect on narrow viewports
    /// (&lt; 600 px) where it is hidden to preserve space for the Gallery Switcher pill.
    /// </summary>
    public static RectF ComputeUtcClockPillRect(int viewportWidth)
    {
        if (viewportWidth < 600)
        {
            return default;
        }

        var width = MathF.Min(206f, (viewportWidth * 0.5f) - 106f);
        return width >= 100f ? new RectF(12f, 8f, width, 24f) : default;
    }

    /// <summary>
    /// Strict front-to-back raycast hit test across all four Z-depth layers.
    /// Compartments owned by disabled Personas (filtered off in Persona Picker) are strictly skipped.
    /// When <paramref name="horizontalFovDeg"/> is <c>null</c>, uses <see cref="GalleryState.CameraFovDeg"/>
    /// so raycasting matches the active compositor zoom framing exactly.
    /// </summary>
    public RaycastHit HitTestScreenPoint(
        GallerySceneGraph sceneGraph,
        float screenX,
        float screenY,
        int viewportWidth,
        int viewportHeight,
        VaultLockState vaultLockState = VaultLockState.Unlocked,
        bool attenuationCardActive = false,
        RectF? attenuationCardBounds = null,
        bool virtualKeyboardVisible = false,
        float? horizontalFovDeg = null)
    {
        ArgumentNullException.ThrowIfNull(sceneGraph);
        if (viewportWidth <= 0 || viewportHeight <= 0 || !float.IsFinite(screenX) || !float.IsFinite(screenY))
        {
            return RaycastHit.Miss;
        }

        var effectiveFovDeg = horizontalFovDeg is float explicitFov && float.IsFinite(explicitFov)
            ? explicitFov
            : sceneGraph.State.CameraFovDeg;

        // Pre-3D Vault Lock isolation: ONLY the centered Vault Unlock card can be hit!
        if (vaultLockState == VaultLockState.Locked)
        {
            var cardW = MathF.Min(360f, viewportWidth * 0.6f);
            var cardH = MathF.Min(200f, viewportHeight * 0.5f);
            var cardRect = new RectF((viewportWidth - cardW) * 0.5f, (viewportHeight - cardH) * 0.5f, cardW, cardH);
            if (cardRect.Contains(screenX, screenY))
            {
                return new RaycastHit(
                    true,
                    ZLayer.ViewportHudLayer,
                    0,
                    screenX - cardRect.X,
                    screenY - cardRect.Y,
                    0.01f,
                    HudControlKind.VaultUnlockCard);
            }

            return RaycastHit.Miss;
        }

        // LAYER 3: ViewportHudLayer (virtual keyboard, left/right rotation arrows, Gallery switcher, Structure toggle).
        if (virtualKeyboardVisible)
        {
            var vkRect = new RectF(viewportWidth * 0.15f, viewportHeight - 120f, viewportWidth * 0.70f, 112f);
            if (vkRect.Contains(screenX, screenY))
            {
                return new RaycastHit(true, ZLayer.ViewportHudLayer, 0, screenX - vkRect.X, screenY - vkRect.Y, 0.02f, HudControlKind.VirtualKeyboard);
            }
        }

        var leftArrow = new RectF(8f, (viewportHeight * 0.5f) - 28f, 32f, 56f);
        if (leftArrow.Contains(screenX, screenY))
        {
            return new RaycastHit(true, ZLayer.ViewportHudLayer, 0, screenX - leftArrow.X, screenY - leftArrow.Y, 0.05f, HudControlKind.RotateLeftArrow);
        }

        var rightArrow = new RectF(viewportWidth - 40f, (viewportHeight * 0.5f) - 28f, 32f, 56f);
        if (rightArrow.Contains(screenX, screenY))
        {
            return new RaycastHit(true, ZLayer.ViewportHudLayer, 0, screenX - rightArrow.X, screenY - rightArrow.Y, 0.05f, HudControlKind.RotateRightArrow);
        }

        var switcher = new RectF((viewportWidth * 0.5f) - 90f, 8f, 180f, 24f);
        if (switcher.Contains(screenX, screenY))
        {
            return new RaycastHit(true, ZLayer.ViewportHudLayer, 0, screenX - switcher.X, screenY - switcher.Y, 0.05f, HudControlKind.GallerySwitcher);
        }

        var utcClockPill = ComputeUtcClockPillRect(viewportWidth);
        if (utcClockPill.Width > 0f && utcClockPill.Contains(screenX, screenY))
        {
            return new RaycastHit(true, ZLayer.ViewportHudLayer, 0, screenX - utcClockPill.X, screenY - utcClockPill.Y, 0.05f, HudControlKind.UtcClockPill);
        }

        var structureBtn = new RectF(viewportWidth - 130f, 8f, 110f, 24f);
        if (structureBtn.Contains(screenX, screenY))
        {
            return new RaycastHit(true, ZLayer.ViewportHudLayer, 0, screenX - structureBtn.X, screenY - structureBtn.Y, 0.05f, HudControlKind.StructureOverlayButton);
        }

        // LAYER 2: TransientSheetLayer (Attenuation Card strictly on top -> traps modal clicks so they NEVER fall through to Layer 1!).
        if (attenuationCardActive)
        {
            var card = attenuationCardBounds ?? new RectF((viewportWidth - 360f) * 0.5f, (viewportHeight - 240f) * 0.5f, 360f, 240f);
            if (card.Contains(screenX, screenY))
            {
                return new RaycastHit(true, ZLayer.TransientSheetLayer, 0, screenX - card.X, screenY - card.Y, 0.14f, IsAttenuationCard: true);
            }

            // Trap clicks outside the Attenuation Card on Layer 2 modal backdrop (zero click-through to compartments!).
            return new RaycastHit(true, ZLayer.TransientSheetLayer, 0, screenX, screenY, 0.15f, IsAttenuationCard: true);
        }

        for (var i = sceneGraph.State.TransientSheets.Count - 1; i >= 0; i--)
        {
            var sheet = sceneGraph.State.TransientSheets[i];
            if (sheet.IsVisible && sheet.ScreenBounds.Contains(screenX, screenY))
            {
                return new RaycastHit(
                    true,
                    ZLayer.TransientSheetLayer,
                    sheet.SheetId,
                    screenX - sheet.ScreenBounds.X,
                    screenY - sheet.ScreenBounds.Y,
                    0.30f);
            }
        }

        // LAYER 1: Phone single-compartment full-frame hit test OR curved 3D cylinder ray intersection (enabled Personas ONLY!).
        if (sceneGraph.State.DeviceProfile == DeviceProfile.Phone && !sceneGraph.State.PhoneOverviewMode)
        {
            var phoneRect = new RectF(16f, 24f, MathF.Max(1f, viewportWidth - 32f), MathF.Max(1f, viewportHeight - 48f));
            if (phoneRect.Contains(screenX, screenY) &&
                sceneGraph.State.ActivePhoneCompartmentId is ulong activePhoneId &&
                sceneGraph.State.Compartments.TryGetValue(activePhoneId, out var activePhoneComp) &&
                sceneGraph.State.IsPersonaEnabled(activePhoneComp.OwningPersonaId))
            {
                var u = ((screenX - phoneRect.X) / phoneRect.Width) * activePhoneComp.SurfaceWidthPx;
                var v = ((screenY - phoneRect.Y) / phoneRect.Height) * activePhoneComp.SurfaceHeightPx;
                return new RaycastHit(true, ZLayer.GalleryCylinderLayer, activePhoneId, u, v, 0.50f);
            }
        }
        else
        {
            var ray = UnprojectScreenPoint(screenX, screenY, viewportWidth, viewportHeight, effectiveFovDeg);
            var cylHit = HitTestGalleryCylinderRay(sceneGraph, ray, effectiveFovDeg * 0.5f);
            if (cylHit.Hit)
            {
                return cylHit;
            }
        }

        // LAYER 0: RealWorldAnchorLayer (AR pass-through only, unobstructed behind Gallery cylinder).
        if (sceneGraph.State.DeviceProfile == DeviceProfile.ArPassThrough)
        {
            var halfFovRad = Math.Clamp(effectiveFovDeg * 0.5f, 15f, 89f) * (MathF.PI / 180f);
            var focalLen = (viewportWidth * 0.5f) / MathF.Tan(halfFovRad);
            foreach (var anchor in sceneGraph.State.WorldAnchors.Values)
            {
                if (!sceneGraph.State.IsPersonaEnabled(anchor.OwningPersonaId) || anchor.WorldPosition.Z >= -0.2f)
                {
                    continue;
                }

                var invZ = 1f / MathF.Abs(anchor.WorldPosition.Z);
                var sx = (viewportWidth * 0.5f) + (anchor.WorldPosition.X * focalLen * invZ);
                var sy = (viewportHeight * 0.5f) - (anchor.WorldPosition.Y * focalLen * invZ);
                var rect = new RectF(sx - 48f, sy - 20f, 96f, 40f);
                if (rect.Contains(screenX, screenY))
                {
                    return new RaycastHit(
                        true,
                        ZLayer.RealWorldAnchorLayer,
                        anchor.AnchorId,
                        screenX - rect.X,
                        screenY - rect.Y,
                        MathF.Abs(anchor.WorldPosition.Z));
                }
            }
        }

        return RaycastHit.Miss;
    }

    /// <summary>
    /// Intersects a 3D world ray directly with the Gallery cylinder surface (R = cylinder radius)
    /// and maps the hit into local 2D surface pixel coordinates (u, v) for the hit compartment.
    /// Skips compartments whose owning Persona is filtered Off or currently MigratingInTransit.
    /// </summary>
    public RaycastHit HitTestGalleryCylinderRay(GallerySceneGraph sceneGraph, Ray3 ray, float visibleHalfFovDeg = GallerySceneGraph.VisibleHalfArcDeg)
    {
        ArgumentNullException.ThrowIfNull(sceneGraph);
        var state = sceneGraph.State;
        var r = state.CylinderRadiusMeters;

        // Solve (Ox + t*Dx)^2 + (Oz + t*Dz)^2 = R^2 for t > 0.
        var a = (ray.Direction.X * ray.Direction.X) + (ray.Direction.Z * ray.Direction.Z);
        if (a <= 1e-7f)
        {
            return RaycastHit.Miss;
        }

        var b = 2f * ((ray.Origin.X * ray.Direction.X) + (ray.Origin.Z * ray.Direction.Z));
        var c = (ray.Origin.X * ray.Origin.X) + (ray.Origin.Z * ray.Origin.Z) - (r * r);
        var disc = (b * b) - (4f * a * c);
        if (disc < 0f)
        {
            return RaycastHit.Miss;
        }

        var sqrtDisc = MathF.Sqrt(disc);
        var t = (-b + sqrtDisc) / (2f * a);
        if (t <= 0f)
        {
            t = (-b - sqrtDisc) / (2f * a);
            if (t <= 0f)
            {
                return RaycastHit.Miss;
            }
        }

        var hitPt = ray.PointAt(t);
        var relThetaDeg = MathF.Atan2(hitPt.X, -hitPt.Z) * (180f / MathF.PI);

        var safeHalfFov = float.IsFinite(visibleHalfFovDeg)
            ? Math.Clamp(visibleHalfFovDeg, 15f, 90f)
            : GalleryState.DefaultCameraFovDeg * 0.5f;

        if (!ReferenceEquals(_cachedVisibleState, state) ||
            _cachedVisibleRevision != state.Revision ||
            MathF.Abs(_cachedVisibleFovDeg - safeHalfFov) > 1e-4f)
        {
            sceneGraph.CollectVisibleNodes(_visibleScratch, safeHalfFov);
            _cachedVisibleState = state;
            _cachedVisibleRevision = state.Revision;
            _cachedVisibleFovDeg = safeHalfFov;
        }
        for (var i = 0; i < _visibleScratch.Count; i++)
        {
            var geom = _visibleScratch[i];
            // Strictly skip filtered-off Personas!
            if (!geom.IsPersonaEnabled)
            {
                continue;
            }

            var halfW = geom.AngularWidthDeg * 0.5f;
            var halfH = geom.HeightMeters * 0.5f;
            var dTheta = relThetaDeg - geom.RelativeThetaDeg;
            var dY = hitPt.Y - geom.CenterYMeters;

            if (MathF.Abs(dTheta) <= halfW && MathF.Abs(dY) <= halfH)
            {
                if (!state.Compartments.TryGetValue(geom.CompartmentId, out var node))
                {
                    continue;
                }

                var uNorm = (dTheta + halfW) / geom.AngularWidthDeg;
                var vNorm = 1f - ((dY + halfH) / geom.HeightMeters);
                return new RaycastHit(
                    true,
                    ZLayer.GalleryCylinderLayer,
                    node.CompartmentId,
                    uNorm * node.SurfaceWidthPx,
                    vNorm * node.SurfaceHeightPx,
                    t);
            }
        }

        return RaycastHit.Miss;
    }

    /// <summary>
    /// Hit-tests local 2D compartment pixel coordinates (<paramref name="localU"/>, <paramref name="localV"/>)
    /// against unspoofable Compositor Chrome header triggers first, then against <see cref="CompartmentNode.InteractiveControls"/>
    /// inside the clipped Content Well in reverse paint order (topmost control wins).
    /// Returns a miss if the compartment's owning Persona is filtered off in <paramref name="galleryState"/>.
    /// </summary>
    public static CompartmentControlHit HitTestCompartmentControl(
        CompartmentNode node,
        float localU,
        float localV,
        int headerHeightPx = 22,
        GalleryState? galleryState = null)
    {
        ArgumentNullException.ThrowIfNull(node);
        if (!float.IsFinite(localU) ||
            !float.IsFinite(localV) ||
            headerHeightPx < 0 ||
            localU < 0f ||
            localV < 0f ||
            localU > node.SurfaceWidthPx ||
            localV > node.SurfaceHeightPx)
        {
            return default;
        }

        if (galleryState is not null && !galleryState.IsPersonaEnabled(node.OwningPersonaId))
        {
            return default;
        }

        var (texW, texH) = CompartmentChromeLayout.ComputeClampedTextureSize(node.SurfaceWidthPx, node.SurfaceHeightPx);
        var scaleX = texW / MathF.Max(1f, node.SurfaceWidthPx);
        var scaleY = texH / MathF.Max(1f, node.SurfaceHeightPx);
        var texU = localU * scaleX;
        var texV = localV * scaleY;

        // 1. Unspoofable Compositor Chrome header strip [0..headerHeightPx]: NEVER falls through to Content Well!
        if (texV <= headerHeightPx)
        {
            var chrome = CompartmentChromeLayout.ComputeHeaderMetrics(texW, texH, headerHeightPx);
            if (chrome.PersonaBadge.Contains(texU, texV))
            {
                return new CompartmentControlHit(
                    true,
                    new CompartmentControlRegion(
                        "chrome:persona",
                        CompartmentControlKind.ChromePersonaBadge,
                        chrome.PersonaBadge,
                        "Persona",
                        node.OwningPersonaId.ToString()));
            }

            if (chrome.HasHistory && chrome.HistoryPill.Contains(texU, texV))
            {
                return new CompartmentControlHit(true, new CompartmentControlRegion("chrome:history", CompartmentControlKind.ChromeHistoryTrigger, chrome.HistoryPill, "History"));
            }

            if (chrome.HasCode && chrome.CodePill.Contains(texU, texV))
            {
                return new CompartmentControlHit(true, new CompartmentControlRegion("chrome:code", CompartmentControlKind.ChromeCodeTrigger, chrome.CodePill, "Code"));
            }

            if (chrome.HasLog && chrome.LogPill.Contains(texU, texV))
            {
                return new CompartmentControlHit(true, new CompartmentControlRegion("chrome:log", CompartmentControlKind.ChromeLogTrigger, chrome.LogPill, "Log"));
            }

            if (chrome.HasNotes && chrome.NotesPill.Contains(texU, texV))
            {
                return new CompartmentControlHit(true, new CompartmentControlRegion("chrome:notes", CompartmentControlKind.ChromeNotesTrigger, chrome.NotesPill, "Notes"));
            }

            return default;
        }

        // 2. Content Well local coordinates [2..texW-2, headerHeightPx..texH-2].
        var wellX = texU - 2f;
        var wellY = texV - headerHeightPx;
        var wellW = MathF.Max(0f, texW - 4f);
        var wellH = MathF.Max(0f, texH - headerHeightPx - 2f);
        if (wellX < 0f || wellY < 0f || wellX > wellW || wellY > wellH)
        {
            return default;
        }

        // Reverse paint order so topmost registered non-privileged Content Well control wins.
        // Strictly allowlist non-chrome kinds and reject "chrome:"-prefixed IDs or non-finite bounds to prevent spoofing!
        var controls = node.InteractiveControls;
        for (var i = controls.Length - 1; i >= 0; i--)
        {
            var ctrl = controls[i];
            if (!IsAllowedContentWellControlKind(ctrl.Kind))
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(ctrl.ControlId) ||
                ctrl.ControlId.StartsWith("chrome:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var b = ctrl.LocalBounds;
            if (!float.IsFinite(b.X) || !float.IsFinite(b.Y) || !float.IsFinite(b.Width) || !float.IsFinite(b.Height) ||
                b.IsEmpty)
            {
                continue;
            }

            if (b.Contains(wellX, wellY))
            {
                return new CompartmentControlHit(true, ctrl);
            }
        }

        return default;
    }

    private static bool IsAllowedContentWellControlKind(CompartmentControlKind kind) =>
        kind is CompartmentControlKind.Button
            or CompartmentControlKind.Tab
            or CompartmentControlKind.Toggle
            or CompartmentControlKind.TextField;

    /// <summary>
    /// Dispatches a pointer click/tap, enforcing InputLockGuard (Invariant U3), VaultLocked isolation,
    /// Persona filter non-interactivity, and explicit focus transfer (Invariant U2).
    /// </summary>
    public PointerDispatchResult DispatchPointerClick(
        GallerySceneGraph sceneGraph,
        float screenX,
        float screenY,
        int viewportWidth,
        int viewportHeight,
        ulong nowMs,
        VaultLockState vaultLockState = VaultLockState.Unlocked,
        bool attenuationCardActive = false,
        RectF? attenuationCardBounds = null,
        bool virtualKeyboardVisible = false,
        float? horizontalFovDeg = null)
    {
        ArgumentNullException.ThrowIfNull(sceneGraph);

        // Invariant U3: Suppress ALL pointer clicks while Moving or inside SettleGuard (>= 40 ms)!
        if (!_lockGuard.CanDispatchPointerClick(nowMs))
        {
            return new PointerDispatchResult(false, UxErrorCodes.InputLocked, RaycastHit.Miss, _focus.FocusedTarget);
        }

        var hit = HitTestScreenPoint(
            sceneGraph,
            screenX,
            screenY,
            viewportWidth,
            viewportHeight,
            vaultLockState,
            attenuationCardActive,
            attenuationCardBounds,
            virtualKeyboardVisible,
            horizontalFovDeg);

        if (!hit.Hit)
        {
            return new PointerDispatchResult(false, UxErrorCodes.NotFound, hit, _focus.FocusedTarget);
        }

        if (hit.Layer == ZLayer.ViewportHudLayer)
        {
            if (hit.HudControl == HudControlKind.VaultUnlockCard)
            {
                _focus.FocusExplicitly(new FocusTarget(FocusTargetKind.VaultUnlock, 0));
            }

            // Virtual keyboard & rotation arrows do NOT steal focus from active text entry!
            return new PointerDispatchResult(true, UxErrorCodes.None, hit, _focus.FocusedTarget);
        }

        if (hit.Layer == ZLayer.TransientSheetLayer)
        {
            if (hit.IsAttenuationCard)
            {
                _focus.FocusExplicitly(new FocusTarget(FocusTargetKind.AttenuationCard, 0));
            }
            else
            {
                _focus.FocusExplicitly(new FocusTarget(FocusTargetKind.TransientSheet, hit.TargetId));
            }

            return new PointerDispatchResult(true, UxErrorCodes.None, hit, _focus.FocusedTarget);
        }

        if (hit.Layer == ZLayer.GalleryCylinderLayer)
        {
            if (sceneGraph.State.Compartments.TryGetValue(hit.TargetId, out var comp) &&
                comp.MigrationState == MigrationTransitState.MigratingInTransit)
            {
                // Migrating compartment pauses its own input cleanly without locking unrelated compartments.
                return new PointerDispatchResult(false, UxErrorCodes.InputLocked, hit, _focus.FocusedTarget);
            }

            _focus.FocusExplicitly(new FocusTarget(FocusTargetKind.Compartment, hit.TargetId), sceneGraph.State);
            return new PointerDispatchResult(true, UxErrorCodes.None, hit, _focus.FocusedTarget);
        }

        return new PointerDispatchResult(true, UxErrorCodes.None, hit, _focus.FocusedTarget);
    }
}
