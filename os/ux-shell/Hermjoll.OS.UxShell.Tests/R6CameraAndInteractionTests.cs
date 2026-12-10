using System.Buffers.Binary;
using Hermjoll.Network.CacheEngine.Store;
using Hermjoll.Network.CacheEngine.Transport;
using Hermjoll.OS.IdentityPayments.Identity;
using Hermjoll.OS.UxShell.Input;
using Hermjoll.OS.UxShell.Renderer;
using Hermjoll.OS.UxShell.Scene;
using Hermjoll.OS.UxShell.Shell;
using Laeradr.Peripherals.Audio.Core;
using Laeradr.Peripherals.Audio.Mixer;
using Laeradr.Peripherals.Bus;
using Laeradr.Peripherals.Display;
using Laeradr.Simulator.Observability;
using Xunit;

namespace Hermjoll.OS.UxShell.Tests;

public sealed class R6CameraAndInteractionTests
{
    private static PrincipalId MakePrincipal(PrincipalKind kind, byte seed)
    {
        Span<byte> buf = stackalloc byte[PrincipalId.ByteLength];
        buf[0] = (byte)kind;
        buf[1] = seed;
        buf[2] = (byte)(seed * 13);
        return PrincipalId.FromBytes(buf);
    }

    private static (float ScreenX, float ScreenY) ProjectPoint(Vec3 point3D, int viewportW, int viewportH, float horizontalFovDeg)
    {
        var halfFovRad = Math.Clamp(horizontalFovDeg * 0.5f, 15f, 89f) * (MathF.PI / 180f);
        var focalLen = (viewportW * 0.5f) / MathF.Tan(halfFovRad);
        var invZ = 1f / MathF.Max(0.2f, -point3D.Z);
        var sx = (viewportW * 0.5f) + (point3D.X * focalLen * invZ);
        var sy = (viewportH * 0.5f) - (point3D.Y * focalLen * invZ);
        return (sx, sy);
    }

    /// <summary>
    /// Converts a serialized HGAL v2 payload into an authentic HGAL v1 payload by patching
    /// version to 1 and removing the 4-byte CameraFovDeg field at offset 28.
    /// </summary>
    private static byte[] DowngradeHgalV2ToV1(byte[] v2Bytes)
    {
        var v1 = new byte[v2Bytes.Length - 4];
        v2Bytes.AsSpan(0, 28).CopyTo(v1.AsSpan(0, 28));
        v2Bytes.AsSpan(32).CopyTo(v1.AsSpan(28));
        BinaryPrimitives.WriteUInt16LittleEndian(v1.AsSpan(4, 2), 1);
        return v1;
    }

    [Fact]
    public void CameraZoom_ClampingNonFiniteGuards_DeepClone_AndHgalV1V2RoundTrip()
    {
        var persona = MakePrincipal(PrincipalKind.Persona, 1);
        var domain = MakePrincipal(PrincipalKind.Domain, 1);

        var state = new GalleryState(42, "AtelierFraming", rowCount: 3);
        Assert.Equal(GalleryState.DefaultCameraFovDeg, state.CameraFovDeg);
        Assert.Equal(48f, GalleryState.DefaultCameraFovDeg);

        var graph = new GallerySceneGraph(state);
        var comp = new CompartmentNode(10, "Verdandi Lab", persona, domain, new GallerySlot(1, 0, 1, 1))
        {
            InteractiveControls =
            [
                new CompartmentControlRegion("run-verdandi", CompartmentControlKind.Button, new RectF(8f, 218f, 400f, 28f), "Run Verdandi"),
            ],
        };
        Assert.True(graph.TryPlaceCompartment(comp, comp.Slot, allowDisplace: false).Succeeded);

        // ZoomBy & SetCameraFov clamp cleanly to [MinCameraFovDeg=24, MaxCameraFovDeg=118] and bump Revision.
        var rev0 = state.Revision;
        graph.ZoomBy(-20f);
        Assert.Equal(GalleryState.DefaultCameraFovDeg - 20f, state.CameraFovDeg, precision: 4);
        Assert.Equal(rev0 + 1, state.Revision);

        graph.ZoomBy(-500f);
        Assert.Equal(GalleryState.MinCameraFovDeg, state.CameraFovDeg, precision: 4);
        Assert.Equal(rev0 + 2, state.Revision);

        graph.SetCameraFov(999f);
        Assert.Equal(GalleryState.MaxCameraFovDeg, state.CameraFovDeg, precision: 4);
        Assert.Equal(rev0 + 3, state.Revision);

        graph.SetCameraFov(62.5f);
        Assert.Equal(62.5f, state.CameraFovDeg, precision: 4);
        var revAfterValid = state.Revision;

        // Negative control: NaN / Infinity inputs MUST be ignored with zero Revision bump!
        graph.ZoomBy(float.NaN);
        graph.ZoomBy(float.PositiveInfinity);
        graph.ZoomBy(float.NegativeInfinity);
        graph.SetCameraFov(float.NaN);
        graph.SetCameraFov(float.PositiveInfinity);
        graph.SetCameraFov(float.NegativeInfinity);
        Assert.Equal(62.5f, state.CameraFovDeg, precision: 4);
        Assert.Equal(revAfterValid, state.Revision);

        // DeepClone preserves CameraFovDeg and InteractiveControls cleanly without aliasing mutable collections.
        var cloned = state.DeepClone();
        Assert.Equal(62.5f, cloned.CameraFovDeg, precision: 4);
        Assert.Equal(state.Revision, cloned.Revision);
        Assert.Single(cloned.Compartments[10].InteractiveControls);
        Assert.Equal("run-verdandi", cloned.Compartments[10].InteractiveControls[0].ControlId);
        cloned.CameraFovDeg = 90f;
        cloned.SetPersonaEnabled(persona, false);
        cloned.Compartments[10].AddPrivateNote("mutated");
        cloned.Compartments[10].SurfaceCommandBytes = new byte[] { 1, 2, 3 };
        Assert.Equal(62.5f, state.CameraFovDeg, precision: 4);
        Assert.True(state.IsPersonaEnabled(persona));
        Assert.Empty(state.Compartments[10].PrivateNotes);
        Assert.True(state.Compartments[10].SurfaceCommandBytes.IsEmpty);

        // Add disabled persona and Layer 0 world anchor so HGAL v1 & v2 trailing-field decode is richly verified.
        var disabledPersona = MakePrincipal(PrincipalKind.Persona, 9);
        state.SetPersonaEnabled(disabledPersona, false);
        var anchorRes = graph.AddWorldAnchor("DeskAnchor", new Vec3(0.5f, 0.2f, -2.5f), persona, "AR anchor");
        Assert.True(anchorRes.Succeeded);
        var anchorId = anchorRes.Value!.AnchorId;
        graph.SetYaw(18.5f);

        // HGAL v2 binary snapshot preserves exact CameraFovDeg and all trailing fields.
        var v2Bytes = graph.SerializeState();
        Assert.Equal((ushort)2, BinaryPrimitives.ReadUInt16LittleEndian(v2Bytes.AsSpan(4, 2)));
        var decodedV2 = GallerySceneGraph.DeserializeState(v2Bytes);
        Assert.True(decodedV2.Succeeded);
        Assert.Equal(62.5f, decodedV2.Value!.CameraFovDeg, precision: 4);
        Assert.Equal(18.5f, decodedV2.Value.YawOffsetDeg, precision: 4);
        Assert.Equal(state.Name, decodedV2.Value.Name);
        Assert.Single(decodedV2.Value.Compartments);
        Assert.False(decodedV2.Value.IsPersonaEnabled(disabledPersona));
        Assert.True(decodedV2.Value.WorldAnchors.ContainsKey(anchorId));

        // HGAL v2 rejects out-of-range (<42, >118), NaN, +Inf, and -Inf CameraFovDeg payloads fail-closed.
        foreach (var badVal in new[] { 10f, 150f, float.NaN, float.PositiveInfinity, float.NegativeInfinity })
        {
            var badBuf = v2Bytes.ToArray();
            BinaryPrimitives.WriteSingleLittleEndian(badBuf.AsSpan(28, 4), badVal);
            Assert.False(GallerySceneGraph.DeserializeState(badBuf).Succeeded);
        }

        // HGAL v1 backwards-compatibility: authentic v1 snapshot decodes cleanly with DefaultCameraFovDeg & intact trailing fields!
        var v1Bytes = DowngradeHgalV2ToV1(v2Bytes);
        var decodedV1 = GallerySceneGraph.DeserializeState(v1Bytes);
        Assert.True(decodedV1.Succeeded);
        Assert.Equal(GalleryState.DefaultCameraFovDeg, decodedV1.Value!.CameraFovDeg, precision: 4);
        Assert.Equal(18.5f, decodedV1.Value.YawOffsetDeg, precision: 4);
        Assert.Equal(state.Name, decodedV1.Value.Name);
        Assert.Single(decodedV1.Value.Compartments);
        Assert.False(decodedV1.Value.IsPersonaEnabled(disabledPersona));
        Assert.True(decodedV1.Value.WorldAnchors.ContainsKey(anchorId));
    }

    [Fact]
    public void CenterOnCompartment_CentersSingleAndMultiSpanSlots_WithoutMutatingRememberedSlots()
    {
        var persona = MakePrincipal(PrincipalKind.Persona, 2);
        var domain = MakePrincipal(PrincipalKind.Domain, 2);

        var state = new GalleryState(1, "CenterTest", rowCount: 3);
        var graph = new GallerySceneGraph(state);

        var leftComp = new CompartmentNode(1, "Left Note", persona, domain, new GallerySlot(1, -2, 1, 1));
        var centerComp = new CompartmentNode(2, "Center", persona, domain, new GallerySlot(1, 0, 1, 1));
        var wideComp = new CompartmentNode(3, "Wide Blueprint", persona, domain, new GallerySlot(0, 2, 2, 1));

        Assert.True(graph.TryPlaceCompartment(leftComp, leftComp.Slot, allowDisplace: false).Succeeded);
        Assert.True(graph.TryPlaceCompartment(centerComp, centerComp.Slot, allowDisplace: false).Succeeded);
        Assert.True(graph.TryPlaceCompartment(wideComp, wideComp.Slot, allowDisplace: false).Succeeded);

        var rememberedBefore = new Dictionary<ulong, GallerySlot>
        {
            [1] = leftComp.RememberedSlot,
            [2] = centerComp.RememberedSlot,
            [3] = wideComp.RememberedSlot,
        };

        // Center on off-center left slot (col -2 -> -72 deg).
        Assert.True(graph.CenterOnCompartment(leftComp.CompartmentId));
        var leftGeom = graph.ComputeSlotGeometry(leftComp);
        Assert.InRange(leftGeom.RelativeThetaDeg, -0.001f, 0.001f);
        Assert.InRange(leftGeom.CenterPosition3D.X, -0.001f, 0.001f);

        // Center on multi-column wide slot (col 2, span 2 -> centerCol 2.5 -> +90 deg).
        Assert.True(graph.CenterOnCompartment(wideComp.CompartmentId));
        var wideGeom = graph.ComputeSlotGeometry(wideComp);
        Assert.InRange(wideGeom.RelativeThetaDeg, -0.001f, 0.001f);
        Assert.InRange(wideGeom.CenterPosition3D.X, -0.001f, 0.001f);

        // Unknown compartment returns false without mutating yaw.
        var yawBeforeUnknown = state.YawOffsetDeg;
        Assert.False(graph.CenterOnCompartment(9999UL));
        Assert.Equal(yawBeforeUnknown, state.YawOffsetDeg);

        // Normative invariant: RememberedSlot and Slot MUST remain 100% untouched for every compartment!
        foreach (var (id, expectedSlot) in rememberedBefore)
        {
            Assert.Equal(expectedSlot, state.Compartments[id].RememberedSlot);
            Assert.Equal(expectedSlot, state.Compartments[id].Slot);
        }
    }

    [Theory]
    [InlineData(48f)]
    [InlineData(76f)]
    [InlineData(112f)]
    public void HitTestScreenPoint_ZoomMatchedRaycasting_HitsExactProjectedCentersAcrossFovs(float fovDeg)
    {
        const int viewportW = 1280;
        const int viewportH = 720;

        var persona = MakePrincipal(PrincipalKind.Persona, 3);
        var domain = MakePrincipal(PrincipalKind.Domain, 3);
        var state = new GalleryState(1, "ZoomHitTest", rowCount: 3);
        var graph = new GallerySceneGraph(state);

        var centerComp = new CompartmentNode(100, "Focused Center", persona, domain, new GallerySlot(1, 0, 1, 1));
        var topComp = new CompartmentNode(101, "Top Row", persona, domain, new GallerySlot(0, 0, 1, 1));
        var rightComp = new CompartmentNode(102, "Flanking Right", persona, domain, new GallerySlot(1, 1, 1, 1));

        Assert.True(graph.TryPlaceCompartment(centerComp, centerComp.Slot, allowDisplace: false).Succeeded);
        Assert.True(graph.TryPlaceCompartment(topComp, topComp.Slot, allowDisplace: false).Succeeded);
        Assert.True(graph.TryPlaceCompartment(rightComp, rightComp.Slot, allowDisplace: false).Succeeded);

        graph.SetCameraFov(fovDeg);
        var router = new InputRouter(new FocusManager(), new InputLockGuard());

        // 1. Focused center compartment: projected center MUST hit exact LocalU/LocalV midpoint!
        var centerGeom = graph.ComputeSlotGeometry(centerComp, fovDeg * 0.5f);
        var (cx, cy) = ProjectPoint(centerGeom.CenterPosition3D, viewportW, viewportH, fovDeg);
        var centerHit = router.HitTestScreenPoint(graph, cx, cy, viewportW, viewportH);
        Assert.True(centerHit.Hit);
        Assert.Equal(ZLayer.GalleryCylinderLayer, centerHit.Layer);
        Assert.Equal(centerComp.CompartmentId, centerHit.TargetId);
        Assert.InRange(centerHit.LocalU, (centerComp.SurfaceWidthPx * 0.5f) - 1.5f, (centerComp.SurfaceWidthPx * 0.5f) + 1.5f);
        Assert.InRange(centerHit.LocalV, (centerComp.SurfaceHeightPx * 0.5f) - 1.5f, (centerComp.SurfaceHeightPx * 0.5f) + 1.5f);

        // 2. Top-row compartment projected at the active zoom FOV also hits its exact center!
        var topGeom = graph.ComputeSlotGeometry(topComp, fovDeg * 0.5f);
        var (tx, ty) = ProjectPoint(topGeom.CenterPosition3D, viewportW, viewportH, fovDeg);
        if (ty > 40f && ty < viewportH - 40f)
        {
            var topHit = router.HitTestScreenPoint(graph, tx, ty, viewportW, viewportH);
            Assert.True(topHit.Hit);
            Assert.Equal(topComp.CompartmentId, topHit.TargetId);
            Assert.InRange(topHit.LocalU, (topComp.SurfaceWidthPx * 0.5f) - 2f, (topComp.SurfaceWidthPx * 0.5f) + 2f);
            Assert.InRange(topHit.LocalV, (topComp.SurfaceHeightPx * 0.5f) - 2f, (topComp.SurfaceHeightPx * 0.5f) + 2f);
        }

        // 3. Off-center flanking compartment (when visible within FOV, e.g. 76° and 112°) hits its exact center!
        var rightGeom = graph.ComputeSlotGeometry(rightComp, fovDeg * 0.5f);
        var (rx, ry) = ProjectPoint(rightGeom.CenterPosition3D, viewportW, viewportH, fovDeg);
        if (rx > 48f && rx < viewportW - 48f)
        {
            var rightHit = router.HitTestScreenPoint(graph, rx, ry, viewportW, viewportH);
            Assert.True(rightHit.Hit);
            Assert.Equal(rightComp.CompartmentId, rightHit.TargetId);
            Assert.InRange(rightHit.LocalU, (rightComp.SurfaceWidthPx * 0.5f) - 2f, (rightComp.SurfaceWidthPx * 0.5f) + 2f);
            Assert.InRange(rightHit.LocalV, (rightComp.SurfaceHeightPx * 0.5f) - 2f, (rightComp.SurfaceHeightPx * 0.5f) + 2f);
        }
    }

    [Fact]
    public void HitTestCompartmentControl_DistinguishesChromePills_ContentButtons_PaintOrder_AndDisabledPersonas()
    {
        var persona = MakePrincipal(PrincipalKind.Persona, 4);
        var domain = MakePrincipal(PrincipalKind.Domain, 4);
        var state = new GalleryState(1, "ControlsTest", rowCount: 3);
        var graph = new GallerySceneGraph(state);

        var comp = new CompartmentNode(50, "Verdandi Scratchpad", persona, domain, new GallerySlot(1, 0, 1, 1))
        {
            InteractiveControls =
            [
                // Malicious/spoof attempt at negative Y trying to overlap Compositor Chrome header MUST fail!
                new CompartmentControlRegion("spoof-header", CompartmentControlKind.Button, new RectF(0f, -22f, 416f, 22f), "Spoof"),
                // Background card button + overlapping topmost button (reverse paint order must pick topmost).
                new CompartmentControlRegion("bg-panel", CompartmentControlKind.Tab, new RectF(16f, 80f, 200f, 40f), "Back Tab"),
                new CompartmentControlRegion("front-toggle", CompartmentControlKind.Toggle, new RectF(120f, 84f, 80f, 30f), "Front Toggle", "live"),
                // Footer action button matching CompartmentSurfacePainter footer y=218..246 (Content Well coordinates).
                new CompartmentControlRegion("run-verdandi", CompartmentControlKind.Button, new RectF(8f, 218f, 400f, 28f), "Run Verdandi", "exec:main"),
            ],
        };
        Assert.True(graph.TryPlaceCompartment(comp, comp.Slot, allowDisplace: false).Succeeded);

        // 1. Unspoofable Compositor Chrome header triggers using shared CompartmentChromeLayout (texW = 420, headerH = 22).
        var chrome = CompartmentChromeLayout.ComputeHeaderMetrics(comp.SurfaceWidthPx, comp.SurfaceHeightPx);
        var personaBadge = InputRouter.HitTestCompartmentControl(comp, chrome.PersonaBadge.X + 4f, chrome.PersonaBadge.Y + 4f);
        Assert.True(personaBadge.Hit);
        Assert.Equal(CompartmentControlKind.ChromePersonaBadge, personaBadge.Control.Kind);
        Assert.Equal("chrome:persona", personaBadge.Control.ControlId);

        var notesHit = InputRouter.HitTestCompartmentControl(comp, chrome.NotesPill.X + 5f, chrome.NotesPill.Y + 5f);
        Assert.True(notesHit.Hit);
        Assert.Equal(CompartmentControlKind.ChromeNotesTrigger, notesHit.Control.Kind);
        Assert.Equal("chrome:notes", notesHit.Control.ControlId);

        var logHit = InputRouter.HitTestCompartmentControl(comp, chrome.LogPill.X + 5f, chrome.LogPill.Y + 5f);
        Assert.True(logHit.Hit);
        Assert.Equal(CompartmentControlKind.ChromeLogTrigger, logHit.Control.Kind);
        Assert.Equal("chrome:log", logHit.Control.ControlId);

        var codeHit = InputRouter.HitTestCompartmentControl(comp, chrome.CodePill.X + 5f, chrome.CodePill.Y + 5f);
        Assert.True(codeHit.Hit);
        Assert.Equal(CompartmentControlKind.ChromeCodeTrigger, codeHit.Control.Kind);
        Assert.Equal("chrome:code", codeHit.Control.ControlId);

        var historyHit = InputRouter.HitTestCompartmentControl(comp, chrome.HistoryPill.X + 5f, chrome.HistoryPill.Y + 5f);
        Assert.True(historyHit.Hit);
        Assert.Equal(CompartmentControlKind.ChromeHistoryTrigger, historyHit.Control.Kind);
        Assert.Equal("chrome:history", historyHit.Control.ControlId);

        // Header title dead-space MUST return miss and MUST NOT hit "spoof-header"!
        var headerEmpty = InputRouter.HitTestCompartmentControl(comp, 150f, 11f);
        Assert.False(headerEmpty.Hit);

        // Negative control: Untrusted Content Well controls attempting to spoof privileged Chrome* kinds,
        // "chrome:" IDs, None, empty bounds, or non-finite bounds MUST be strictly rejected!
        var spoofComp = new CompartmentNode(51, "Untrusted", persona, domain, new GallerySlot(1, 1, 1, 1))
        {
            InteractiveControls =
            [
                new CompartmentControlRegion("real-btn", CompartmentControlKind.Button, new RectF(10f, 10f, 100f, 40f), "Legit"),
                new CompartmentControlRegion("spoof-badge", CompartmentControlKind.ChromePersonaBadge, new RectF(10f, 10f, 100f, 40f), "FakeBadge", "forged"),
                new CompartmentControlRegion("chrome:fake", CompartmentControlKind.Button, new RectF(10f, 10f, 100f, 40f), "FakeId"),
                new CompartmentControlRegion("none-ctrl", CompartmentControlKind.None, new RectF(10f, 10f, 100f, 40f), "None"),
                new CompartmentControlRegion("nan-ctrl", CompartmentControlKind.Button, new RectF(float.NaN, 10f, 100f, 40f), "NaN"),
                new CompartmentControlRegion("empty-ctrl", CompartmentControlKind.Button, new RectF(10f, 10f, 0f, 40f), "Empty"),
            ],
        };
        var legitHit = InputRouter.HitTestCompartmentControl(spoofComp, 30f, 40f);
        Assert.True(legitHit.Hit);
        Assert.Equal("real-btn", legitHit.Control.ControlId);
        Assert.Equal(CompartmentControlKind.Button, legitHit.Control.Kind);

        // Border, negative headerHeightPx, and ±Infinity negative controls.
        Assert.False(InputRouter.HitTestCompartmentControl(comp, 1f, 50f).Hit);
        Assert.False(InputRouter.HitTestCompartmentControl(comp, 50f, 22f).Hit);
        Assert.False(InputRouter.HitTestCompartmentControl(comp, 50f, 279f).Hit);
        Assert.False(InputRouter.HitTestCompartmentControl(comp, 50f, 50f, headerHeightPx: -1).Hit);
        Assert.False(InputRouter.HitTestCompartmentControl(comp, float.PositiveInfinity, 50f).Hit);
        Assert.False(InputRouter.HitTestCompartmentControl(comp, 50f, float.NegativeInfinity).Hit);

        // 2. Content Well controls: localU = wellX + 2, localV = wellY + 22.
        // Footer "run-verdandi" spans wellX 8..408 -> localU 10..410, wellY 218..246 -> localV 240..268.
        var runHit = InputRouter.HitTestCompartmentControl(comp, 210f, 254f);
        Assert.True(runHit.Hit);
        Assert.Equal(CompartmentControlKind.Button, runHit.Control.Kind);
        Assert.Equal("run-verdandi", runHit.Control.ControlId);
        Assert.Equal("exec:main", runHit.Control.Payload);

        // Overlapping controls: reverse paint order picks "front-toggle" over "bg-panel" at well (150, 95) -> local (152, 117).
        var overlapHit = InputRouter.HitTestCompartmentControl(comp, 152f, 117f);
        Assert.True(overlapHit.Hit);
        Assert.Equal("front-toggle", overlapHit.Control.ControlId);
        Assert.Equal(CompartmentControlKind.Toggle, overlapHit.Control.Kind);

        // Non-overlapping region of "bg-panel" at well (40, 95) -> local (42, 117) hits "bg-panel".
        var backTabHit = InputRouter.HitTestCompartmentControl(comp, 42f, 117f);
        Assert.True(backTabHit.Hit);
        Assert.Equal("bg-panel", backTabHit.Control.ControlId);
        Assert.Equal(CompartmentControlKind.Tab, backTabHit.Control.Kind);

        // Empty Content Well space & non-finite/OOB coordinates return miss.
        Assert.False(InputRouter.HitTestCompartmentControl(comp, 200f, 180f).Hit);
        Assert.False(InputRouter.HitTestCompartmentControl(comp, -5f, 10f).Hit);
        Assert.False(InputRouter.HitTestCompartmentControl(comp, float.NaN, 254f).Hit);
        Assert.False(InputRouter.HitTestCompartmentControl(comp, 500f, 254f).Hit);

        // 3. Disabled Persona blocks BOTH control hit-test AND 3D screen raycast!
        state.SetPersonaEnabled(persona, false);
        Assert.False(InputRouter.HitTestCompartmentControl(comp, 210f, 254f, headerHeightPx: 22, galleryState: state).Hit);
        Assert.False(InputRouter.HitTestCompartmentControl(comp, 354f, 11f, headerHeightPx: 22, galleryState: state).Hit);

        var router = new InputRouter(new FocusManager(), new InputLockGuard());
        var blockedRay = router.HitTestScreenPoint(graph, 640f, 360f, 1280, 720);
        Assert.False(blockedRay.Hit);
    }

    [Fact]
    public void PersonaPickerApp_BuildRows_CreationTarget_ToggleVisibility_AudioMute_AndShellFraming()
    {
        var clock = new ClockEdgeActor(1);
        var buffers = new BufferCapTable();
        var dsp = new AudioDspEdgeActor(2, buffers, clock, new VirtualAudioClockBackend());
        var display = new DisplayEdgeActor(3, buffers, clock);

        // Create Audio DSP output bus & two input streams (one unpinned, one pinned).
        Assert.True(AudioNodeInfo.TryDecode(
            dsp.HandleMessage(new EdgeIoRequest(dsp.ActorId, dsp.EdgeTileId, 1, 0, AudioDspCommand.CreateNode, 0,
                new CreateNodeRequest(AudioNodeKind.OutputBus, 2, SampleFormat.Float32Planar, 0).Encode())).PayloadBytes.Span,
            out var outNode));
        Assert.True(AudioNodeInfo.TryDecode(
            dsp.HandleMessage(new EdgeIoRequest(dsp.ActorId, dsp.EdgeTileId, 2, 0, AudioDspCommand.CreateNode, 0,
                new CreateNodeRequest(AudioNodeKind.InputStream, 1, SampleFormat.Float32Planar, 0).Encode())).PayloadBytes.Span,
            out var inWork));
        Assert.True(AudioNodeInfo.TryDecode(
            dsp.HandleMessage(new EdgeIoRequest(dsp.ActorId, dsp.EdgeTileId, 3, 0, AudioDspCommand.CreateNode, 0,
                new CreateNodeRequest(AudioNodeKind.InputStream, 1, SampleFormat.Float32Planar, 0).Encode())).PayloadBytes.Span,
            out var inPinned));

        dsp.HandleMessage(new EdgeIoRequest(dsp.ActorId, dsp.EdgeTileId, 4, 0, AudioDspCommand.SetRoute, 0,
            new SetRouteRequest(inWork.NodeId, outNode.NodeId, 1f, 0f, 64, SpatialMode.Spatial3D, Muted: false).Encode()));
        dsp.HandleMessage(new EdgeIoRequest(dsp.ActorId, dsp.EdgeTileId, 5, 0, AudioDspCommand.SetRoute, 0,
            new SetRouteRequest(inPinned.NodeId, outNode.NodeId, 1f, 0f, 64, SpatialMode.Spatial3D, Muted: false).Encode()));

        var netClock = new VirtualNetworkClock(10_000);
        var rng = new DeterministicNetworkRng(99);
        using var identity = new IdentityService(netClock, rng);
        var passBytes = "r6-test-passphrase"u8;
        var (vaultOwner, _) = identity.InitializeLocalVault(passBytes, Argon2IdParameters.FastInteractive);
        Assert.True(identity.UnlockDeviceVault(AuthFactorKind.Passphrase, passBytes, vaultOwner).Succeeded);
        var domain = identity.CreateDomain(sigAlg: SigAlg.Ed25519).Value!.DomainId;
        var alice = identity.CreatePersona(domain, sigAlg: SigAlg.Ed25519, selfClaimName: "Alice").Value!.PersonaId;
        var bob = identity.CreatePersona(domain, sigAlg: SigAlg.Ed25519, selfClaimName: "Bob").Value!.PersonaId;

        var shell = new HermjollUxShell(
            identity,
            vaultOwner: vaultOwner,
            primaryPersonaId: alice,
            primaryDomainId: domain,
            primaryPersonaPetname: "Alice",
            primaryDomainLabel: "personal",
            display: display,
            bufferTable: buffers,
            audioDsp: dsp);

        shell.PersonaPicker.RegisterPersona(bob, domain, "Bob", "work");
        shell.RoyaltyEngine.SetInitialBalance(alice, 2_500_000L); // +2.5 J
        shell.RoyaltyEngine.SetInitialBalance(bob, 750L);         // +750 μJ

        var bobComp = new CompartmentNode(
            shell.GalleryRegistry.AllocateCompartmentId(),
            "Work Call",
            bob,
            domain,
            new GallerySlot(1, 0, 1, 1))
        {
            AudioInputNodeId = inWork.NodeId,
            AudioDestinationNodeId = outNode.NodeId,
            IsAudioPinned = false,
        };
        var bobPinned = new CompartmentNode(
            shell.GalleryRegistry.AllocateCompartmentId(),
            "Pinned Synth",
            bob,
            domain,
            new GallerySlot(2, 0, 1, 1))
        {
            AudioInputNodeId = inPinned.NodeId,
            AudioDestinationNodeId = outNode.NodeId,
            IsAudioPinned = true,
        };
        Assert.True(shell.SceneGraph.TryPlaceCompartment(bobComp, bobComp.Slot, allowDisplace: false).Succeeded);
        Assert.True(shell.SceneGraph.TryPlaceCompartment(bobPinned, bobPinned.Slot, allowDisplace: false).Succeeded);

        // 1. BuildRows returns deterministic ordered rows with live compartment counts & formatted μJ/J balances.
        var rows = shell.PersonaPickerApp.BuildRows(shell.SceneGraph.State);
        Assert.Equal(2, rows.Length);
        Assert.Equal("Alice", rows[0].Petname);
        Assert.Equal("personal", rows[0].DomainLabel);
        Assert.Equal(2_500_000L, rows[0].BalanceMicroJoules);
        Assert.Equal("+2.5 J", rows[0].FormattedBalance);
        Assert.True(rows[0].IsVisibleInGallery);
        Assert.True(rows[0].IsActiveCreationTarget);
        Assert.Equal(2, rows[0].CompartmentCount); // default System Status + Guide

        Assert.Equal("Bob", rows[1].Petname);
        Assert.Equal("work", rows[1].DomainLabel);
        Assert.Equal(750L, rows[1].BalanceMicroJoules);
        Assert.Equal("+750 μJ", rows[1].FormattedBalance);
        Assert.True(rows[1].IsVisibleInGallery);
        Assert.False(rows[1].IsActiveCreationTarget);
        Assert.Equal(2, rows[1].CompartmentCount);

        // Custom balanceLookup overrides balances cleanly (including mJ & negative μJ formatting).
        var customRows = shell.PersonaPickerApp.BuildRows(
            shell.SceneGraph.State,
            p => p == bob ? -42_500L : 1_250L);
        Assert.Equal("+1.25 mJ", customRows[0].FormattedBalance);
        Assert.Equal("-42.5 mJ", customRows[1].FormattedBalance);

        // 2. SetActiveCreationPersona updates target & rejects PrincipalId.Zero.
        Assert.Throws<ArgumentException>(() => shell.PersonaPickerApp.SetActiveCreationPersona(PrincipalId.Zero));
        shell.PersonaPickerApp.SetActiveCreationPersona(bob);
        Assert.Equal(bob, shell.PersonaPickerApp.ActiveCreationPersonaId);
        var rowsAfterTarget = shell.PersonaPickerApp.BuildRows(shell.SceneGraph.State);
        Assert.False(rowsAfterTarget[0].IsActiveCreationTarget);
        Assert.True(rowsAfterTarget[1].IsActiveCreationTarget);

        // 3. Focus Bob's compartment, then toggle Bob's visibility Off:
        //    - returns false
        //    - clears focus safely
        //    - mutes unpinned audio route while keeping pinned audio unmuted
        //    - blocks pointer raycast clicks on Bob's compartment!
        Assert.True(shell.Focus.FocusExplicitly(new FocusTarget(FocusTargetKind.Compartment, bobComp.CompartmentId), shell.SceneGraph.State));
        Assert.Equal(bobComp.CompartmentId, shell.Focus.FocusedTarget.TargetId);

        var visibleAfterOff = shell.PersonaPickerApp.TogglePersonaVisibility(bob, shell.SceneGraph, dsp);
        Assert.False(visibleAfterOff);
        Assert.False(shell.SceneGraph.State.IsPersonaEnabled(bob));
        Assert.Equal(FocusTargetKind.None, shell.Focus.FocusedTarget.Kind);
        Assert.True(bobComp.LastAudioMutedState);
        Assert.False(bobPinned.LastAudioMutedState);

        var blockedClick = shell.InputRouter.DispatchPointerClick(shell.SceneGraph, 320f, 180f, 640, 360, nowMs: 100);
        Assert.False(blockedClick.Dispatched);

        // Toggle Bob's visibility back On -> restores interactivity and unmutes audio!
        var visibleAfterOn = shell.PersonaPickerApp.TogglePersonaVisibility(bob, shell.SceneGraph, dsp);
        Assert.True(visibleAfterOn);
        Assert.True(shell.SceneGraph.State.IsPersonaEnabled(bob));
        Assert.False(bobComp.LastAudioMutedState);

        var restoredClick = shell.InputRouter.DispatchPointerClick(shell.SceneGraph, 320f, 180f, 640, 360, nowMs: 200);
        Assert.True(restoredClick.Dispatched);
        Assert.Equal(bobComp.CompartmentId, restoredClick.Hit.TargetId);

        // Removing a compartment dynamically updates CompartmentCount in BuildRows.
        Assert.True(shell.SceneGraph.RemoveCompartment(bobPinned.CompartmentId));
        var rowsAfterRemove = shell.PersonaPickerApp.BuildRows(shell.SceneGraph.State);
        Assert.Equal(1, rowsAfterRemove[1].CompartmentCount);

        // IMetadataQueryView works on PersonaPickerApp.
        var queryHit = shell.PersonaPickerApp.QueryItems(new MetadataQuery(SearchText: "Bob"));
        Assert.Single(queryHit);

        // 4. HermjollUxShell.RenderFrame honors full [42°, 118°] zoom range (including 42° vs 50° distinct projection!).
        Assert.True(shell.VaultGate.IsUnlocked);
        shell.SceneGraph.SetCameraFov(76f);
        var defaultFrame = shell.RenderFrame();
        Assert.False(defaultFrame.RenderedVaultUnlockOnly);
        Assert.True(defaultFrame.VisibleCompartmentCount >= 3);

        shell.SceneGraph.SetCameraFov(50f);
        var fov50Frame = shell.RenderFrame();
        shell.SceneGraph.SetCameraFov(42f);
        var fov42Frame = shell.RenderFrame();
        Assert.NotEqual(defaultFrame.FramebufferSha256, fov50Frame.FramebufferSha256);
        Assert.NotEqual(fov50Frame.FramebufferSha256, fov42Frame.FramebufferSha256);

        // 5. PersonaPickerApp negative controls: PrincipalId.Zero rejected, unregistered compartment owner surfaced,
        //    unrelated focus preserved when hiding a different Persona, and deterministic default active persona!
        Assert.Throws<ArgumentException>(() => shell.PersonaPickerApp.TogglePersonaVisibility(PrincipalId.Zero, shell.SceneGraph));

        var stranger = MakePrincipal(PrincipalKind.Persona, 77);
        var strangerComp = new CompartmentNode(shell.GalleryRegistry.AllocateCompartmentId(), "RemoteNote", stranger, domain, new GallerySlot(0, 2, 1, 1));
        Assert.True(shell.SceneGraph.TryPlaceCompartment(strangerComp, strangerComp.Slot, allowDisplace: false).Succeeded);
        var rowsWithStranger = shell.PersonaPickerApp.BuildRows(shell.SceneGraph.State);
        Assert.Contains(rowsWithStranger, r => r.PersonaId == stranger && r.CompartmentCount == 1);

        // Focus Alice's compartment, hide Bob -> Alice's focus MUST remain untouched!
        var aliceCompId = shell.SceneGraph.State.Compartments.Values.First(c => c.OwningPersonaId == alice).CompartmentId;
        Assert.True(shell.Focus.FocusExplicitly(new FocusTarget(FocusTargetKind.Compartment, aliceCompId), shell.SceneGraph.State));
        Assert.False(shell.PersonaPickerApp.TogglePersonaVisibility(bob, shell.SceneGraph, dsp));
        Assert.Equal(aliceCompId, shell.Focus.FocusedTarget.TargetId);

        // Deterministic default creation persona when omitted (picks lowest sorted petname, not Dictionary order).
        var pickerDefault = new PersonaPickerApp(shell.PersonaPicker);
        Assert.Equal(alice, pickerDefault.ActiveCreationPersonaId);

        // CenterOnCompartment wrap-around check (ColIndex = 6 -> +216° wraps cleanly to RelativeThetaDeg == 0).
        var wrapComp = new CompartmentNode(shell.GalleryRegistry.AllocateCompartmentId(), "WrapSlot", alice, domain, new GallerySlot(1, 6, 1, 1));
        Assert.True(shell.SceneGraph.TryPlaceCompartment(wrapComp, wrapComp.Slot, allowDisplace: false).Succeeded);
        Assert.True(shell.SceneGraph.CenterOnCompartment(wrapComp.CompartmentId));
        var wrapGeom = shell.SceneGraph.ComputeSlotGeometry(wrapComp, shell.SceneGraph.State.CameraFovDeg * 0.5f);
        Assert.Equal(0f, wrapGeom.RelativeThetaDeg, precision: 3);
        Assert.Equal(new GallerySlot(1, 6, 1, 1), wrapComp.RememberedSlot);
    }

    [Fact]
    public void CurvedDropShadows_VerticalCameraPan_AndCenteredTransientSheets_WorkInLockstep()
    {
        var domain = MakePrincipal(PrincipalKind.Domain, 11);
        var persona = MakePrincipal(PrincipalKind.Persona, 12);
        var state = new GalleryState(1, "PolishGallery") { CameraFovDeg = 76f };
        var graph = new GallerySceneGraph(state);

        // Place one compartment on the top row (Row=0) and one on the middle row (Row=1), Col=0.
        var topComp = new CompartmentNode(101, "TopCode", persona, domain, new GallerySlot(0, 0, 1, 1));
        var midComp = new CompartmentNode(102, "MidStatus", persona, domain, new GallerySlot(1, 0, 1, 1));
        Assert.True(graph.TryPlaceCompartment(topComp, topComp.Slot, allowDisplace: false).Succeeded);
        Assert.True(graph.TryPlaceCompartment(midComp, midComp.Slot, allowDisplace: false).Succeeded);

        // 1. Vertical Y-axis translation (no pitch rotation): clamping, non-finite guards, and raycast lockstep.
        Assert.Equal(0f, state.CameraYOffsetMeters, precision: 4);
        graph.PanVertical(float.NaN);
        graph.PanVertical(float.PositiveInfinity);
        Assert.Equal(0f, state.CameraYOffsetMeters, precision: 4);

        var router = new InputRouter(new FocusManager(), new InputLockGuard());
        var centerBefore = router.HitTestScreenPoint(graph, 640f, 360f, 1280, 720);
        Assert.True(centerBefore.Hit);
        Assert.Equal(midComp.CompartmentId, centerBefore.TargetId);

        // Centering on topComp (Row=0) shifts CameraYOffsetMeters upward so topComp now lands dead-center at (640, 360)!
        Assert.True(graph.CenterOnCompartment(topComp.CompartmentId));
        Assert.True(state.CameraYOffsetMeters > 0.3f);
        var topGeomCentered = graph.ComputeSlotGeometry(topComp, state.CameraFovDeg * 0.5f);
        Assert.Equal(0f, topGeomCentered.CenterYMeters, precision: 3);

        var centerAfterTop = router.HitTestScreenPoint(graph, 640f, 360f, 1280, 720);
        Assert.True(centerAfterTop.Hit);
        Assert.Equal(topComp.CompartmentId, centerAfterTop.TargetId);

        // Clamp bounds check.
        graph.PanVertical(10f);
        Assert.Equal(GalleryState.MaxCameraYOffsetMeters, state.CameraYOffsetMeters, precision: 4);
        graph.SetCameraY(-10f);
        Assert.Equal(GalleryState.MinCameraYOffsetMeters, state.CameraYOffsetMeters, precision: 4);

        // Reset camera cleanly back to midComp.
        Assert.True(graph.CenterOnCompartment(midComp.CompartmentId));
        Assert.Equal(0f, state.CameraYOffsetMeters, precision: 3);

        // 2. Curved 3D drop shadows: curved compartments MUST emit curved shadow triangle strips (not flat DrawDropShadowQuad),
        //    and HighContrast MUST suppress curved shadows cleanly.
        var atlas = new HvgfGlyphAtlas(HvgfBuiltinFontBuilder.CreateDefaultFont());
        var compositor = new GalleryCompositor(atlas);
        compositor.PrepareViewport(640, 360);
        var lightCtx = new CompositorFrameContext(
            VaultLockState.Unlocked,
            ThemeTokenSet.LightAtelier,
            new AccessibilitySettings(),
            FocusedCompartmentId: midComp.CompartmentId,
            HorizontalFovDeg: state.CameraFovDeg);
        var lightReport = compositor.RenderFrame(graph, lightCtx);
        Assert.Equal(2, lightReport.VisibleCompartmentCount);

        var texturedDrawCountLight = 0;
        var flatShadowCountLight = 0;
        foreach (var cmd in compositor.LastCommandList.Commands)
        {
            if (cmd.Opcode == H3dcOpcode.DrawTexturedTriangles)
            {
                texturedDrawCountLight++;
            }
            else if (cmd.Opcode == H3dcOpcode.DrawDropShadowQuad)
            {
                flatShadowCountLight++;
            }
        }

        // 2 compartments x (1 curved shadow strip + 1 curved compartment strip) = 4 DrawTexturedTriangles calls!
        Assert.Equal(4, texturedDrawCountLight);
        // Only the 3 HUD pills (left, right, switcher) use flat shadows — zero flat shadows for curved compartments!
        Assert.Equal(3, flatShadowCountLight);

        // HighContrast suppresses curved compartment shadows -> exactly 2 DrawTexturedTriangles calls!
        var hcCtx = lightCtx with { Theme = ThemeTokenSet.HighContrast, Accessibility = new AccessibilitySettings(highContrast: true) };
        compositor.RenderFrame(graph, hcCtx);
        var texturedDrawCountHc = 0;
        foreach (var cmd in compositor.LastCommandList.Commands)
        {
            if (cmd.Opcode == H3dcOpcode.DrawTexturedTriangles)
            {
                texturedDrawCountHc++;
            }
        }

        Assert.Equal(2, texturedDrawCountHc);

        // 3. Companion sheet opened with viewport dimensions centers over its parent compartment (Row=1, Col=0 -> screen center).
        var sheetRes = graph.OpenCompanionSheet(midComp.CompartmentId, CompanionSheetKind.Notes, viewportWidth: 1280, viewportHeight: 720);
        Assert.True(sheetRes.Succeeded);
        var sheet = sheetRes.Value!;
        var sheetCenterX = sheet.ScreenBounds.X + (sheet.ScreenBounds.Width * 0.5f);
        var sheetCenterY = sheet.ScreenBounds.Y + (sheet.ScreenBounds.Height * 0.5f);
        Assert.InRange(sheetCenterX, 620f, 660f);
        Assert.InRange(sheetCenterY, 340f, 380f);

        // Close button rect lies inside top-right header bar and registers a positive hit.
        var closeRect = TransientSheetChromeLayout.GetCloseButtonRect(sheet.ScreenBounds);
        Assert.True(TransientSheetChromeLayout.IsCloseButtonHit(
            sheet,
            closeRect.X + (closeRect.Width * 0.5f),
            closeRect.Y + (closeRect.Height * 0.5f)));
        Assert.False(TransientSheetChromeLayout.IsCloseButtonHit(sheet, 20f, 100f));
    }

    [Fact]
    public void StructureOverlay_RendersStrictlyOnFocusedCompartmentOnly()
    {
        var domain = MakePrincipal(PrincipalKind.Domain, 21);
        var persona = MakePrincipal(PrincipalKind.Persona, 22);
        var state = new GalleryState(1, "OverlayFocus") { CameraFovDeg = 84f };
        var graph = new GallerySceneGraph(state);

        static byte[] BuildSurfaceWithOverlayBox()
        {
            var sb = new SurfaceCommandBuilder();
            sb.FillRect(8f, 8f, 380f, 220f, radius: 4f, rgba: 0xFFFDFCF9u);
            sb.StructureOverlayBox(16f, 16f, 320f, 180f, 1, 1, "SemanticBlock");
            return sb.ToArray();
        }

        var leftComp = new CompartmentNode(201, "Left", persona, domain, new GallerySlot(1, -1, 1, 1))
        {
            SurfaceCommandBytes = BuildSurfaceWithOverlayBox(),
            SurfaceRevision = 1,
        };
        var centerComp = new CompartmentNode(202, "Center", persona, domain, new GallerySlot(1, 0, 1, 1))
        {
            SurfaceCommandBytes = BuildSurfaceWithOverlayBox(),
            SurfaceRevision = 1,
        };
        Assert.True(graph.TryPlaceCompartment(leftComp, leftComp.Slot, allowDisplace: false).Succeeded);
        Assert.True(graph.TryPlaceCompartment(centerComp, centerComp.Slot, allowDisplace: false).Succeeded);

        var atlas = new HvgfGlyphAtlas(HvgfBuiltinFontBuilder.CreateDefaultFont());
        var comp = new GalleryCompositor(atlas);
        comp.PrepareViewport(800, 400);

        // Baseline: Structure Overlay OFF, Center focused.
        var baseCtx = new CompositorFrameContext(
            VaultLockState.Unlocked,
            ThemeTokenSet.LightAtelier,
            new AccessibilitySettings(),
            StructureOverlayActive: false,
            FocusedCompartmentId: centerComp.CompartmentId,
            HorizontalFovDeg: state.CameraFovDeg);
        comp.RenderFrame(graph, baseCtx);
        var basePixels = comp.BackBufferSpan.ToArray();

        // Structure Overlay ON, Center focused -> Center pixels MUST change while Left compartment stays UNCHANGED!
        comp.RenderFrame(graph, baseCtx with { StructureOverlayActive = true });
        var centerOverlayPixels = comp.BackBufferSpan.ToArray();

        // Sample bands across Center (x: 240..560, y: 80..320) and Left (x: 20..180, y: 80..320).
        var stride = comp.StrideBytes;
        static int CountChangedPixels(byte[] a, byte[] b, int strideBytes, int x0, int x1, int y0, int y1)
        {
            var changed = 0;
            for (var y = y0; y < y1; y++)
            {
                var row = y * strideBytes;
                for (var x = x0; x < x1; x++)
                {
                    var off = row + (x * 4);
                    if (a[off] != b[off] || a[off + 1] != b[off + 1] || a[off + 2] != b[off + 2])
                    {
                        changed++;
                    }
                }
            }

            return changed;
        }

        var centerChanged = CountChangedPixels(basePixels, centerOverlayPixels, stride, 345, 455, 80, 320);
        var leftChanged = CountChangedPixels(basePixels, centerOverlayPixels, stride, 210, 330, 80, 320);
        Assert.True(centerChanged > 50, $"Expected focused Center compartment to draw Structure Overlay, changed={centerChanged} px.");
        Assert.Equal(0, leftChanged);

        // Switch focus to Left: now Left MUST draw its Structure Overlay while Center reverts to baseline!
        var leftBaseCtx = baseCtx with { FocusedCompartmentId = leftComp.CompartmentId, StructureOverlayActive = false };
        comp.RenderFrame(graph, leftBaseCtx);
        var leftBasePixels = comp.BackBufferSpan.ToArray();

        comp.RenderFrame(graph, leftBaseCtx with { StructureOverlayActive = true });
        var leftOverlayPixels = comp.BackBufferSpan.ToArray();

        var leftNowChanged = CountChangedPixels(leftBasePixels, leftOverlayPixels, stride, 210, 330, 80, 320);
        var centerNowChanged = CountChangedPixels(leftBasePixels, leftOverlayPixels, stride, 345, 455, 80, 320);
        Assert.True(leftNowChanged > 50, $"Expected newly-focused Left compartment to draw Structure Overlay, changed={leftNowChanged} px.");
        Assert.Equal(0, centerNowChanged);
    }
}
