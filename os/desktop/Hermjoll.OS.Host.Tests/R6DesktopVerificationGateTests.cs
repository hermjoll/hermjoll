using System.Net;
using System.Text;
using Hermjoll.Desktop;
using Hermjoll.OS.IdentityPayments.Identity;
using Hermjoll.OS.UxShell.Input;
using Hermjoll.OS.UxShell.Renderer;
using Hermjoll.OS.UxShell.Scene;
using Laeradr.Peripherals.Audio.Core;
using Laeradr.Peripherals.Audio.Mixer;
using Laeradr.Peripherals.Bus;
using Laeradr.Peripherals.Input;
using Laeradr.Simulator.Observability;
using Xunit;

namespace Hermjoll.OS.Host.Tests;

/// <summary>
/// Milestone R6-04 desktop visual, interaction, identity, persistence, and negative-control
/// verification gate exercising the real <see cref="HermjollOsHostSession"/>, <see cref="DesktopViewModel"/>,
/// <see cref="Laeradr.Peripherals.Display.DisplayEdgeActor"/>, <see cref="GalleryCompositor"/>,
/// <see cref="InputRouter"/>, <see cref="IdentityService"/>, and <see cref="Laeradr.Simulator.ChipSimulator"/>
/// with zero mocks or fakes.
/// </summary>
public sealed class R6DesktopVerificationGateTests
{
    [Fact]
    public void DynamicViewportResize_AcrossAspectRatiosOddRoundingClampingAndNonFiniteGuards_ProducesAlignedNonEmptySnapshots()
    {
        var port = AllocateFreeLoopbackPort();
        using var vm = new DesktopViewModel(new HermjollOsHostOptions(
            MachineName: "ResizeGate",
            ListenAddress: IPAddress.Loopback,
            ListenPort: port,
            AutoDiscoverLocalhostPorts: false,
            StartLocked: false,
            DisplayWidth: 640,
            DisplayHeight: 360));

        // 1. Standard resolutions & aspect ratios via ResizeViewport and DesktopViewModel.OnViewportResized.
        (int ReqW, int ReqH, uint ExpW, uint ExpH)[] targets =
        [
            (800, 450, 800u, 450u),
            (1440, 900, 1440u, 900u),
            (1920, 1080, 1920u, 1080u),
            // Odd dimensions round down to even.
            (801, 451, 800u, 450u),
            (1441, 901, 1440u, 900u),
            // Lower and upper clamping bounds [320..3840] x [200..2160].
            (100, 50, 320u, 200u),
            (5000, 3000, 3840u, 2160u),
        ];

        for (var i = 0; i < targets.Length; i++)
        {
            var (reqW, reqH, expW, expH) = targets[i];
            if ((i & 1) == 0)
            {
                Assert.True(vm.Session.ResizeViewport(reqW, reqH));
            }
            else
            {
                vm.OnViewportResized(reqW, reqH);
            }

            vm.Display.CopyFrontBufferSnapshot(out var mode, out var snapshot);
            Assert.Equal(expW, mode.Width);
            Assert.Equal(expH, mode.Height);
            Assert.Equal(0u, mode.StrideBytes % 64u);
            Assert.True(mode.StrideBytes >= mode.Width * 4u);
            Assert.Equal((int)(mode.StrideBytes * mode.Height), snapshot.Length);
            Assert.NotEqual(Laeradr.Isa.Model.ContentHash.Zero, vm.Session.LastFrameReport.FramebufferSha256);

            // Verify non-empty rendered framebuffer (multiple distinct pixel colors, not blank).
            Assert.True(CountDistinctSampledRgb(snapshot, (int)mode.Width, (int)mode.Height, (int)mode.StrideBytes) >= 4);
        }

        // Same-size resize is an idempotent no-op returning false.
        Assert.False(vm.Session.ResizeViewport(3840, 2160));

        // Huge finite doubles clamp cleanly to upper bounds [3840 x 2160] without overflowing int!
        vm.OnViewportResized(800, 450);
        vm.OnViewportResized(1e12, 1e12);
        Assert.Equal(3840u, vm.Display.ActiveMode.Width);
        Assert.Equal(2160u, vm.Display.ActiveMode.Height);

        // 2. Non-finite and non-positive negative controls on DesktopViewModel.OnViewportResized.
        vm.OnViewportResized(1280, 720);
        var hashBeforeBadResize = vm.Session.LastFrameReport.FramebufferSha256;
        vm.OnViewportResized(double.NaN, 720);
        vm.OnViewportResized(1280, double.NaN);
        vm.OnViewportResized(double.PositiveInfinity, 720);
        vm.OnViewportResized(1280, double.NegativeInfinity);
        vm.OnViewportResized(0, 720);
        vm.OnViewportResized(1280, -400);

        Assert.Equal(1280u, vm.Display.ActiveMode.Width);
        Assert.Equal(720u, vm.Display.ActiveMode.Height);
        Assert.Equal(hashBeforeBadResize, vm.Session.LastFrameReport.FramebufferSha256);
    }

    [Fact]
    public void MiddleDragOrbitAndVerticalPan_AndMouseWheelFovZoom_StayInLockstepWithRaycastAndDistinctFrameHashes()
    {
        var port = AllocateFreeLoopbackPort();
        using var vm = new DesktopViewModel(new HermjollOsHostOptions(
            MachineName: "CameraGate",
            ListenAddress: IPAddress.Loopback,
            ListenPort: port,
            AutoDiscoverLocalhostPorts: false,
            StartLocked: false,
            DisplayWidth: 1280,
            DisplayHeight: 720));

        var state = vm.Session.Shell.SceneGraph.State;
        var hashInitial = vm.Session.LastFrameReport.FramebufferSha256;

        // 1. Horizontal middle-drag orbits yaw around +Y (-dx * 0.10 deg).
        vm.OnViewportMiddleDrag(deltaX: -60.0, deltaY: 0.0);
        Assert.Equal(6f, state.YawOffsetDeg, precision: 3);
        Assert.Equal(0f, state.CameraYOffsetMeters, precision: 4);
        var hashAfterYaw = vm.Session.LastFrameReport.FramebufferSha256;
        Assert.NotEqual(hashInitial, hashAfterYaw);

        // 2. Vertical middle-drag translates vertically in Y (zero pitch rotation!).
        vm.OnViewportMiddleDrag(deltaX: 0.0, deltaY: 125.0);
        Assert.Equal(0.425f, state.CameraYOffsetMeters, precision: 3);
        var hashAfterPanY = vm.Session.LastFrameReport.FramebufferSha256;
        Assert.NotEqual(hashAfterYaw, hashAfterPanY);

        // Verify portrait 3:4 aspect & gentle large-radius perspective (side windows within <= 1.08x of center height!).
        var statusForAspect = state.Compartments.Values.Single(static c => c.Title == "System Status");
        var journalForAspect = state.Compartments.Values.Single(static c => c.Title == "Journal & Mesh");
        Assert.True(statusForAspect.SurfaceHeightPx > statusForAspect.SurfaceWidthPx);
        var gCenter = vm.Session.Shell.SceneGraph.ComputeSlotGeometry(statusForAspect);
        var gSide = vm.Session.Shell.SceneGraph.ComputeSlotGeometry(journalForAspect);
        var arcWidthM = state.CylinderRadiusMeters * (gCenter.AngularWidthDeg * (MathF.PI / 180f));
        Assert.True(gCenter.HeightMeters > arcWidthM, $"Expected portrait 3D slot (height > arc width), got {arcWidthM:F2}m x {gCenter.HeightMeters:F2}m.");
        var sidePerspectiveRatio = MathF.Abs(gCenter.CenterPosition3D.Z) / MathF.Abs(gSide.CenterPosition3D.Z);
        Assert.InRange(sidePerspectiveRatio, 1.0f, 1.08f);

        // Verify zero pitch: screen center ray stays strictly horizontal (0, 0, -1).
        var centerRay = InputRouter.UnprojectScreenPoint(640f, 360f, 1280, 720, state.CameraFovDeg);
        Assert.InRange(centerRay.Direction.X, -1e-5f, 1e-5f);
        Assert.InRange(centerRay.Direction.Y, -1e-5f, 1e-5f);
        Assert.InRange(centerRay.Direction.Z, -1.0001f, -0.9999f);

        // Verify Y clamp bounds [MinCameraYOffsetMeters, MaxCameraYOffsetMeters].
        vm.OnViewportMiddleDrag(deltaX: 0.0, deltaY: 2000.0);
        Assert.Equal(GalleryState.MaxCameraYOffsetMeters, state.CameraYOffsetMeters, precision: 4);
        vm.OnViewportMiddleDrag(deltaX: 0.0, deltaY: -4000.0);
        Assert.Equal(GalleryState.MinCameraYOffsetMeters, state.CameraYOffsetMeters, precision: 4);

        // Return to moderate Y/yaw pose for FOV zoom checks.
        vm.Session.FocusAndCenterCompartment(state.Compartments.Values.Single(static c => c.Title == "System Status").CompartmentId);
        var hashCentered = vm.Session.LastFrameReport.FramebufferSha256;

        // 3. Mouse-wheel vertical zoom changes horizontal FOV within [24°, 118°].
        Assert.Equal(GalleryState.DefaultCameraFovDeg, state.CameraFovDeg, precision: 3);
        vm.OnViewportWheel(deltaX: 0.0, deltaY: 3.0); // Zoom in: -15 deg -> 33 deg
        Assert.Equal(GalleryState.DefaultCameraFovDeg - 15f, state.CameraFovDeg, precision: 3);
        var hashZoomedIn = vm.Session.LastFrameReport.FramebufferSha256;
        Assert.NotEqual(hashCentered, hashZoomedIn);

        vm.OnViewportWheel(deltaX: 0.0, deltaY: 50.0); // Clamp to min 24 deg
        Assert.Equal(GalleryState.MinCameraFovDeg, state.CameraFovDeg, precision: 3);

        vm.OnViewportWheel(deltaX: 0.0, deltaY: -50.0); // Clamp to max 118 deg
        Assert.Equal(GalleryState.MaxCameraFovDeg, state.CameraFovDeg, precision: 3);
        var hashZoomedOut = vm.Session.LastFrameReport.FramebufferSha256;
        Assert.NotEqual(hashZoomedIn, hashZoomedOut);

        // Horizontal wheel rotates yaw cleanly.
        var yawBeforeWheelX = state.YawOffsetDeg;
        vm.OnViewportWheel(deltaX: -2.0, deltaY: 0.0);
        Assert.Equal(GallerySceneGraph.NormalizeDegrees(yawBeforeWheelX + 12f), state.YawOffsetDeg, precision: 3);

        // 4. Raycast lockstep across combined yaw + Y pan + FOV zoom.
        vm.Session.Shell.SceneGraph.SetCameraY(0.35f);
        vm.Session.OrbitAndPanGallery(deltaYawDeg: -6f, deltaYMeters: 0.20f);
        vm.Session.ZoomGallery(-34f); // 118 -> 84 deg
        Assert.Equal(84f, state.CameraFovDeg, precision: 3);

        var statusComp = state.Compartments.Values.Single(static c => c.Title == "System Status");
        var liveCodeComp = state.Compartments.Values.Single(static c => c.Title == "Live Verdandi Code");
        foreach (var target in new[] { statusComp, liveCodeComp })
        {
            var (normX, normY) = ProjectCompartmentLocalToNormalized(
                vm.Session,
                target,
                target.SurfaceWidthPx * 0.5f,
                target.SurfaceHeightPx * 0.5f);
            var hit = vm.Session.Shell.InputRouter.HitTestScreenPoint(
                vm.Session.Shell.SceneGraph,
                (float)(normX * 1280.0),
                (float)(normY * 720.0),
                1280,
                720,
                vm.Session.Shell.VaultGate.LockState);
            Assert.True(hit.Hit, $"Expected raycast lockstep hit on {target.Title} at ({normX:F3}, {normY:F3}).");
            Assert.Equal(ZLayer.GalleryCylinderLayer, hit.Layer);
            Assert.Equal(target.CompartmentId, hit.TargetId);
            Assert.InRange(hit.LocalU, (target.SurfaceWidthPx * 0.5f) - 2f, (target.SurfaceWidthPx * 0.5f) + 2f);
            Assert.InRange(hit.LocalV, (target.SurfaceHeightPx * 0.5f) - 2f, (target.SurfaceHeightPx * 0.5f) + 2f);
        }

        // 5. Non-finite guards produce zero state/revision mutation.
        var revBeforeBad = state.Revision;
        var yawBeforeBad = state.YawOffsetDeg;
        var yBeforeBad = state.CameraYOffsetMeters;
        var fovBeforeBad = state.CameraFovDeg;

        vm.OnViewportMiddleDrag(double.NaN, double.PositiveInfinity);
        vm.OnViewportMiddleDrag(double.NegativeInfinity, 0.0);
        vm.OnViewportWheel(double.NaN, 1.0);
        vm.OnViewportWheel(0.0, double.PositiveInfinity);
        vm.Session.ZoomGallery(float.NaN);
        vm.Session.ZoomGallery(float.NegativeInfinity);
        vm.Session.OrbitAndPanGallery(float.NaN, float.PositiveInfinity);

        Assert.Equal(revBeforeBad, state.Revision);
        Assert.Equal(yawBeforeBad, state.YawOffsetDeg, precision: 4);
        Assert.Equal(yBeforeBad, state.CameraYOffsetMeters, precision: 4);
        Assert.Equal(fovBeforeBad, state.CameraFovDeg, precision: 4);
    }

    [Fact]
    public void In3DCompartmentControls_RunVerdandiApp_StepChip_AndPre3DVaultUnlockButton_ExecuteLiveHardware()
    {
        var port = AllocateFreeLoopbackPort();
        using var vm = new DesktopViewModel(new HermjollOsHostOptions(
            MachineName: "ControlGate",
            ListenAddress: IPAddress.Loopback,
            ListenPort: port,
            AutoDiscoverLocalhostPorts: false,
            VaultPassphrase: "gate-passphrase-123",
            StartLocked: true,
            DisplayWidth: 1280,
            DisplayHeight: 720));

        // 1. Pre-3D Vault Unlock card: clicking amber Unlock button directly in 3D viewport!
        Assert.True(vm.IsVaultLocked);
        Assert.True(vm.Session.LastFrameReport.RenderedVaultUnlockOnly);

        var mode = vm.Display.ActiveMode;
        var cardW = MathF.Min(360f, mode.Width * 0.6f);
        var cardH = MathF.Min(200f, mode.Height * 0.5f);
        var cardX = (mode.Width - cardW) * 0.5f;
        var cardY = (mode.Height - cardH) * 0.5f;
        var unlockBtnNormX = (cardX + (cardW * 0.5f)) / mode.Width;
        var unlockBtnNormY = (cardY + 141f) / mode.Height; // localV in [124..158]

        // Wrong passphrase fails closed even when clicking the amber Unlock button.
        vm.VaultPassphraseInput = "wrong-pass";
        vm.OnViewportClick(unlockBtnNormX, unlockBtnNormY);
        Assert.True(vm.IsVaultLocked);
        Assert.True(vm.Session.LastFrameReport.RenderedVaultUnlockOnly);

        // Correct passphrase unlocks directly via 3D viewport click!
        vm.VaultPassphraseInput = "gate-passphrase-123";
        vm.OnViewportClick(unlockBtnNormX, unlockBtnNormY);
        Assert.True(vm.IsVaultUnlocked);
        Assert.False(vm.Session.LastFrameReport.RenderedVaultUnlockOnly);
        Assert.True(vm.Session.LastFrameReport.VisibleCompartmentCount >= 3);

        var session = vm.Session;
        var state = session.Shell.SceneGraph.State;
        var liveCodeComp = state.Compartments.Values.Single(static c => c.Title == "Live Verdandi Code");
        var statusComp = state.Compartments.Values.Single(static c => c.Title == "System Status");

        // 2. Focus & center Live Verdandi Code, project real 3D coordinates of "Click Run Verdandi App", and click!
        Assert.True(session.FocusAndCenterCompartment(liveCodeComp.CompartmentId));
        var runBtn = liveCodeComp.InteractiveControls.Single(static c => c.ControlId == "run-verdandi");
        var (runNormX, runNormY) = ProjectContentWellControlCenterToNormalized(session, liveCodeComp, runBtn.LocalBounds);

        var chipOpsBefore = SumChipInteractions(session);
        var statusRevBefore = statusComp.SurfaceRevision;

        var runHit = session.HandlePointerClick(runNormX, runNormY);
        Assert.True(runHit.Hit);
        Assert.Equal(ZLayer.GalleryCylinderLayer, runHit.Layer);
        Assert.Equal(liveCodeComp.CompartmentId, runHit.TargetId);

        var chipOpsAfterVerdandi = SumChipInteractions(session);
        Assert.True(chipOpsAfterVerdandi > chipOpsBefore, $"Expected real ChipSimulator interactions to increase (before={chipOpsBefore}, after={chipOpsAfterVerdandi}).");
        // DefaultDemoAppVerdandiSource evaluates `let a = 6 * 7; ret a + 58` => 100.
        Assert.Contains("Result=100", session.LastVerdandiResultSummary, StringComparison.Ordinal);
        Assert.NotNull(session.LastControlActionSummary);
        Assert.Contains("Result=100", session.LastControlActionSummary, StringComparison.Ordinal);
        Assert.True(statusComp.SurfaceRevision > statusRevBefore);
        Assert.True(chipOpsAfterVerdandi > 0);

        // 3. Focus & center System Status, project "Boot: Hybrid PQ Verified (Step Chip)", and click!
        Assert.True(session.FocusAndCenterCompartment(statusComp.CompartmentId));
        var stepBtn = statusComp.InteractiveControls.Single(static c => c.ControlId == "step-chip");
        var (stepNormX, stepNormY) = ProjectContentWellControlCenterToNormalized(session, statusComp, stepBtn.LocalBounds);

        var globalStepBefore = session.Chip.GlobalStep;
        var stepHit = session.HandlePointerClick(stepNormX, stepNormY);
        Assert.True(stepHit.Hit);
        Assert.Equal(statusComp.CompartmentId, stepHit.TargetId);
        Assert.Equal(globalStepBefore + 16UL, session.Chip.GlobalStep);
        Assert.NotNull(session.LastControlActionSummary);
        Assert.Contains("Stepped 4x4 Chip 16 cycles", session.LastControlActionSummary, StringComparison.Ordinal);

        // 4. Click unspoofable Compositor Chrome Persona badge on System Status -> focuses & centers Persona Picker!
        var chrome = CompartmentChromeLayout.ComputeHeaderMetrics(statusComp.SurfaceWidthPx, statusComp.SurfaceHeightPx);
        var (badgeNormX, badgeNormY) = ProjectCompartmentLocalToNormalized(
            session,
            statusComp,
            chrome.PersonaBadge.X + (chrome.PersonaBadge.Width * 0.5f),
            chrome.PersonaBadge.Y + (chrome.PersonaBadge.Height * 0.5f));
        var badgeHit = session.HandlePointerClick(badgeNormX, badgeNormY);
        Assert.True(badgeHit.Hit);
        Assert.Equal(session.PersonaPickerCompartmentId, session.Shell.Focus.FocusedTarget.TargetId);
    }

    [Fact]
    public void VisualPolishOnLiveHostFramebuffer_CurvedDropShadows_SdfRoundedCorners_ZeroSeamDropouts_AndLtrBidiIpEndpoints()
    {
        var port = AllocateFreeLoopbackPort();
        using var session = new HermjollOsHostSession(new HermjollOsHostOptions(
            MachineName: "PolishGate",
            ListenAddress: IPAddress.Loopback,
            ListenPort: port,
            AutoDiscoverLocalhostPorts: false,
            StartLocked: false,
            DisplayWidth: 1280,
            DisplayHeight: 720));

        var theme = ThemeTokenSet.LightAtelier;
        var visibleCount = session.LastFrameReport.VisibleCompartmentCount;
        Assert.True(visibleCount >= 3);

        // 1. Curved 3D drop shadows on live host compositor:
        //    - Every visible curved compartment emits 1 curved shadow strip + 1 curved surface strip = 2x DrawTexturedTriangles.
        //    - Only the 4 Layer 3 HUD pills (left, right, switcher, UTC clock) use flat DrawDropShadowQuad!
        var texturedLight = 0;
        var flatShadowLight = 0;
        var roundedRectLight = 0;
        foreach (var cmd in session.Shell.Compositor.LastCommandList.Commands)
        {
            if (cmd.Opcode == H3dcOpcode.DrawTexturedTriangles)
            {
                texturedLight++;
            }
            else if (cmd.Opcode == H3dcOpcode.DrawDropShadowQuad)
            {
                flatShadowLight++;
            }
            else if (cmd.Opcode == H3dcOpcode.DrawRoundedRectQuad)
            {
                roundedRectLight++;
            }
        }

        Assert.Equal(visibleCount * 2, texturedLight);
        Assert.Equal(4, flatShadowLight);
        Assert.True(roundedRectLight >= 4);

        // HighContrast theme suppresses curved drop shadows cleanly (exactly 1x DrawTexturedTriangles per visible compartment!).
        session.SetTheme(ThemeTokenSet.HighContrast);
        var visibleHc = session.LastFrameReport.VisibleCompartmentCount;
        var texturedHc = 0;
        foreach (var cmd in session.Shell.Compositor.LastCommandList.Commands)
        {
            if (cmd.Opcode == H3dcOpcode.DrawTexturedTriangles)
            {
                texturedHc++;
            }
        }

        Assert.Equal(visibleHc, texturedHc);

        // Snapshot HighContrast framebuffer before restoring LightAtelier so we can verify curved shadow pixels!
        session.Display.CopyFrontBufferSnapshot(out var hcMode, out var hcFb);

        // Restore LightAtelier for pixel-level framebuffer assertions.
        session.SetTheme(theme);
        session.Display.CopyFrontBufferSnapshot(out var mode, out var fb);
        var w = (int)mode.Width;
        var h = (int)mode.Height;
        var stride = (int)mode.StrideBytes;
        var statusComp = session.Shell.SceneGraph.State.Compartments.Values.Single(static c => c.Title == "System Status");

        // Live framebuffer curved drop shadow pixel check just below System Status's projected bottom edge:
        // darkened relative to LightAtelier BackdropRgba in LightAtelier, and clean HighContrast BackdropRgba in HighContrast!
        var (_, compBottomNormY) = ProjectCompartmentLocalToNormalized(
            session,
            statusComp,
            localU: statusComp.SurfaceWidthPx * 0.5f,
            localV: statusComp.SurfaceHeightPx);
        var shadowSampleX = w / 2;
        var shadowSampleY = Math.Clamp((int)Math.Ceiling(compBottomNormY * h) + 4, 0, h - 1);
        var lightShadowOff = (shadowSampleY * stride) + (shadowSampleX * 4);
        var lightBgR = (byte)(theme.BackdropRgba & 0xFF);
        var lightBgG = (byte)((theme.BackdropRgba >> 8) & 0xFF);
        var lightBgB = (byte)((theme.BackdropRgba >> 16) & 0xFF);
        Assert.True(
            fb[lightShadowOff] < lightBgR - 2 && fb[lightShadowOff + 1] < lightBgG - 2 && fb[lightShadowOff + 2] < lightBgB - 2,
            $"Expected darkened curved shadow pixel below System Status at ({shadowSampleX}, {shadowSampleY}), got RGB=({fb[lightShadowOff]},{fb[lightShadowOff + 1]},{fb[lightShadowOff + 2]}) vs backdrop=({lightBgR},{lightBgG},{lightBgB}).");

        var hcOff = (shadowSampleY * (int)hcMode.StrideBytes) + (shadowSampleX * 4);
        var hcBgR = (byte)(ThemeTokenSet.HighContrast.BackdropRgba & 0xFF);
        var hcBgG = (byte)((ThemeTokenSet.HighContrast.BackdropRgba >> 8) & 0xFF);
        var hcBgB = (byte)((ThemeTokenSet.HighContrast.BackdropRgba >> 16) & 0xFF);
        Assert.Equal(hcBgR, hcFb[hcOff]);
        Assert.Equal(hcBgG, hcFb[hcOff + 1]);
        Assert.Equal(hcBgB, hcFb[hcOff + 2]);

        // 2. Analytical SDF rounded corners on live framebuffer HUD pill [8..40, 332..388]:
        //    extreme corner (8, 332) MUST NOT be solid button fill color, while interior (14, 340) MUST match btnRGB!
        var btnR = (byte)(theme.TactileButtonRgba & 0xFF);
        var btnG = (byte)((theme.TactileButtonRgba >> 8) & 0xFF);
        var btnB = (byte)((theme.TactileButtonRgba >> 16) & 0xFF);
        var leftPillCornerOff = (332 * stride) + (8 * 4);
        Assert.False(fb[leftPillCornerOff] == btnR && fb[leftPillCornerOff + 1] == btnG && fb[leftPillCornerOff + 2] == btnB);
        var leftPillInteriorOff = (340 * stride) + (14 * 4);
        Assert.Equal(btnR, fb[leftPillInteriorOff]);
        Assert.Equal(btnG, fb[leftPillInteriorOff + 1]);
        Assert.Equal(btnB, fb[leftPillInteriorOff + 2]);

        // Also verify SDF rounded corners on the live System Status Content Well tactile badge [8..408, 8..56].
        var wellPixels = new byte[416 * 256 * 4];
        var ras = Surface2DRasterizer.Rasterize(
            statusComp.SurfaceCommandBytes.Span,
            wellPixels,
            416,
            256,
            theme,
            session.Shell.GlyphAtlas);
        Assert.True(ras.Succeeded);
        // Extreme rounded corner (8, 8) of tactile header badge stays transparent (alpha == 0), while interior (200, 30) is opaque.
        Assert.Equal(0, wellPixels[(((8 * 416) + 8) * 4) + 3]);
        Assert.Equal(255, wellPixels[(((30 * 416) + 200) * 4) + 3]);

        // 3. Zero 1 px vertical strip seam dropouts across focused System Status center rows on live framebuffer!
        var (leftNormX, topNormY) = ProjectCompartmentLocalToNormalized(session, statusComp, localU: 20f, localV: 60f);
        var (rightNormX, bottomNormY) = ProjectCompartmentLocalToNormalized(session, statusComp, localU: 400f, localV: 220f);
        var xStart = Math.Clamp((int)Math.Ceiling(leftNormX * w), 0, w - 1);
        var xEnd = Math.Clamp((int)Math.Floor(rightNormX * w), 0, w - 1);
        var yStart = Math.Clamp((int)Math.Ceiling(topNormY * h), 0, h - 1);
        var yEnd = Math.Clamp((int)Math.Floor(bottomNormY * h), 0, h - 1);
        Assert.True(xEnd - xStart > 120 && yEnd - yStart > 80);

        var bgR = (byte)(theme.BackdropRgba & 0xFF);
        var bgG = (byte)((theme.BackdropRgba >> 8) & 0xFF);
        var bgB = (byte)((theme.BackdropRgba >> 16) & 0xFF);
        var seamDropoutPixels = 0;
        for (var y = yStart; y <= yEnd; y += 8)
        {
            var rowOff = y * stride;
            for (var x = xStart; x <= xEnd; x++)
            {
                var off = rowOff + (x * 4);
                if (fb[off] == bgR && fb[off + 1] == bgG && fb[off + 2] == bgB)
                {
                    seamDropoutPixels++;
                }
            }
        }

        Assert.Equal(0, seamDropoutPixels);

        // 4. LTR UAX #9 Bidi rendering of IPv4 endpoints (`127.0.0.1:<port>` rendered strictly LTR, NOT reversed!).
        var endpointLine = $"UDP: {session.LocalUdpEndPoint}";
        var visualOrder = HvgfTextLayoutEngine.ComputeBidiVisualOrder(endpointLine, BidiDirection.LeftToRight);
        var rendered = new StringBuilder(endpointLine.Length);
        foreach (var (_, cp, level) in visualOrder)
        {
            Assert.Equal((byte)0, level);
            rendered.Append((char)cp);
        }

        Assert.Equal(endpointLine, rendered.ToString());

        var layout = HvgfTextLayoutEngine.LayoutSemanticBlocks(
            session.Shell.Font,
            [new SemanticTextBlock(endpointLine, 3, 1, "Endpoint")],
            originX: 16f,
            originY: 40f,
            maxWidthPx: 384f,
            fontSizePx: 13.5f);
        Assert.Equal(endpointLine.Length, layout.Glyphs.Length);
        for (var i = 0; i < layout.Glyphs.Length; i++)
        {
            Assert.Equal(i, layout.Glyphs[i].LogicalClusterStart);
            Assert.False(layout.Glyphs[i].IsRightToLeft);
            if (i > 0)
            {
                Assert.True(layout.Glyphs[i].X > layout.Glyphs[i - 1].X);
            }
        }
    }

    [Fact]
    public void ThreeTierIdentity_LivePersonaPickerIn3D_AudioMute_AndDiskColdRebootPersistence()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"hermjoll-r6-identity-{Guid.NewGuid():N}");
        var port = AllocateFreeLoopbackPort();

        try
        {
            PrincipalId origMachineDomain;
            PrincipalId origPersonalDomain;
            PrincipalId origPrimaryPersona;
            PrincipalId origSecondaryPersona;
            PrincipalId createdThirdPersona;
            ulong movedStatusCompId;
            var movedTargetSlot = new GallerySlot(0, 1, 1, 1);

            using (var session = new HermjollOsHostSession(new HermjollOsHostOptions(
                MachineName: "Atelier-R6",
                DomainLabel: "personal",
                ListenAddress: IPAddress.Loopback,
                ListenPort: port,
                AutoDiscoverLocalhostPorts: false,
                DataDirectory: tempDir,
                VaultPassphrase: "three-tier-passphrase",
                StartLocked: false,
                DisplayWidth: 1280,
                DisplayHeight: 720)))
            {
                // 1. Three-Tier Identity Hierarchy: Machine Domain -> Personal Domain -> User Personas.
                Assert.False(session.MachineDomainId.IsZero);
                Assert.False(session.DefaultDomainId.IsZero);
                Assert.NotEqual(session.MachineDomainId, session.DefaultDomainId);
                Assert.Equal(session.DefaultDomainId, session.PersonalDomainId);
                Assert.Equal("Atelier-R6.machine", session.MachineDomainLabel);

                Assert.False(session.DefaultPersonaId.IsZero);
                Assert.False(session.SecondaryPersonaId.IsZero);
                Assert.NotEqual(session.DefaultPersonaId, session.SecondaryPersonaId);

                Assert.True(session.Identity.TryGetPersonaManifest(session.DefaultPersonaId, out var primaryRec));
                Assert.Equal(session.DefaultDomainId, primaryRec!.OwnerDomainId);
                Assert.True(session.Identity.TryGetPersonaManifest(session.SecondaryPersonaId, out var secondaryRec));
                Assert.Equal(session.DefaultDomainId, secondaryRec!.OwnerDomainId);

                origMachineDomain = session.MachineDomainId;
                origPersonalDomain = session.DefaultDomainId;
                origPrimaryPersona = session.DefaultPersonaId;
                origSecondaryPersona = session.SecondaryPersonaId;

                // Persona Picker compartment MUST have OwningPersonaId == PrincipalId.Zero (can NEVER be filtered out!).
                var state = session.Shell.SceneGraph.State;
                var pickerComp = state.Compartments[session.PersonaPickerCompartmentId];
                Assert.Equal(PrincipalId.Zero, pickerComp.OwningPersonaId);
                Assert.Equal(session.MachineDomainId, pickerComp.OwningDomainId);

                // Attach real Audio DSP routes (one unpinned on Live Verdandi Code, one pinned companion) to verify mute!
                var liveCodeComp = state.Compartments.Values.Single(static c => c.Title == "Live Verdandi Code");
                Assert.Equal(session.SecondaryPersonaId, liveCodeComp.OwningPersonaId);

                var (outBusId, unpinnedInId, pinnedInId) = CreateAndRouteTwoAudioStreams(session.AudioDsp);
                liveCodeComp.AudioInputNodeId = unpinnedInId;
                liveCodeComp.AudioDestinationNodeId = outBusId;
                liveCodeComp.IsAudioPinned = false;

                var pinnedWorkComp = new CompartmentNode(
                    session.Shell.GalleryRegistry.AllocateCompartmentId(),
                    "Pinned Work Synth",
                    session.SecondaryPersonaId,
                    session.DefaultDomainId,
                    new GallerySlot(2, 1, 1, 1),
                    "hermjoll/app/synth")
                {
                    AudioInputNodeId = pinnedInId,
                    AudioDestinationNodeId = outBusId,
                    IsAudioPinned = true,
                };
                Assert.True(session.Shell.SceneGraph.TryPlaceCompartment(pinnedWorkComp, pinnedWorkComp.Slot, allowDisplace: false).Succeeded);

                // 2. Focus Persona Picker & click [ON] toggle for SecondaryPersonaId ("Work") in 3D!
                Assert.True(session.FocusPersonaPicker());
                var secToggleId = $"persona:toggle:{session.SecondaryPersonaId}";
                var secToggleCtrl = pickerComp.InteractiveControls.Single(c => c.ControlId == secToggleId);
                var (toggleNormX, toggleNormY) = ProjectContentWellControlCenterToNormalized(session, pickerComp, secToggleCtrl.LocalBounds);

                var offHit = session.HandlePointerClick(toggleNormX, toggleNormY);
                Assert.True(offHit.Hit);
                Assert.Equal(pickerComp.CompartmentId, offHit.TargetId);
                Assert.False(state.IsPersonaEnabled(session.SecondaryPersonaId));
                Assert.True(liveCodeComp.LastAudioMutedState);
                Assert.False(pinnedWorkComp.LastAudioMutedState);

                // Also toggle DefaultPersonaId OFF -> even with ALL user Personas filtered OFF, Persona Picker stays interactive!
                var primToggleId = $"persona:toggle:{session.DefaultPersonaId}";
                var primToggleCtrl = pickerComp.InteractiveControls.Single(c => c.ControlId == primToggleId);
                var (primToggleX, primToggleY) = ProjectContentWellControlCenterToNormalized(session, pickerComp, primToggleCtrl.LocalBounds);
                var primOffHit = session.HandlePointerClick(primToggleX, primToggleY);
                Assert.True(primOffHit.Hit);
                Assert.False(state.IsPersonaEnabled(session.DefaultPersonaId));
                Assert.True(state.IsPersonaEnabled(pickerComp.OwningPersonaId));

                // Re-enable both Personas directly via live 3D clicks on Persona Picker!
                Assert.True(session.HandlePointerClick(primToggleX, primToggleY).Hit);
                Assert.True(state.IsPersonaEnabled(session.DefaultPersonaId));
                Assert.True(session.HandlePointerClick(toggleNormX, toggleNormY).Hit);
                Assert.True(state.IsPersonaEnabled(session.SecondaryPersonaId));
                Assert.False(liveCodeComp.LastAudioMutedState);

                // 3. Click SecondaryPersonaId row body in 3D -> selects it as ActiveCreationPersonaId.
                var secSelectId = $"persona:select:{session.SecondaryPersonaId}";
                var secSelectCtrl = pickerComp.InteractiveControls.Single(c => c.ControlId == secSelectId);
                var (selNormX, selNormY) = ProjectContentWellControlCenterToNormalized(session, pickerComp, secSelectCtrl.LocalBounds);
                Assert.True(session.HandlePointerClick(selNormX, selNormY).Hit);
                Assert.Equal(session.SecondaryPersonaId, session.Shell.PersonaPickerApp.ActiveCreationPersonaId);

                // 4. Click "+ New Persona" button in 3D -> creates real cryptographic Persona in Personal Domain!
                var rowsBeforeCreate = session.Shell.PersonaPickerApp.BuildRows(state);
                Assert.Equal(2, rowsBeforeCreate.Length);
                var createCtrl = pickerComp.InteractiveControls.Single(static c => c.ControlId == "persona:create");
                var (createNormX, createNormY) = ProjectContentWellControlCenterToNormalized(session, pickerComp, createCtrl.LocalBounds);
                Assert.True(session.HandlePointerClick(createNormX, createNormY).Hit);

                var rowsAfterCreate = session.Shell.PersonaPickerApp.BuildRows(state);
                Assert.Equal(3, rowsAfterCreate.Length);
                createdThirdPersona = session.Shell.PersonaPickerApp.ActiveCreationPersonaId;
                Assert.NotEqual(origPrimaryPersona, createdThirdPersona);
                Assert.NotEqual(origSecondaryPersona, createdThirdPersona);
                Assert.True(session.Identity.TryGetPersonaManifest(createdThirdPersona, out var thirdRec));
                Assert.Equal(origPersonalDomain, thirdRec!.OwnerDomainId);

                // 5. Move System Status compartment via live 3D drag + commit, then save persistent disk state!
                var statusComp = state.Compartments.Values.Single(static c => c.Title == "System Status");
                movedStatusCompId = statusComp.CompartmentId;
                Assert.True(session.FocusAndCenterCompartment(movedStatusCompId));
                Assert.True(session.TryBeginCompartmentDrag(0.50, 0.50));
                Assert.True(session.UpdateCompartmentDrag(0.78, 0.10));
                Assert.True(session.CommitCompartmentDrag());
                Assert.Equal(movedTargetSlot, statusComp.Slot);
                Assert.Equal(movedTargetSlot, statusComp.RememberedSlot);
                Assert.True(session.SaveDiskState());
            }

            // 6. Cold-reboot into a brand-new HermjollOsHostSession from the persisted DataDirectory!
            using var rebooted = new HermjollOsHostSession(new HermjollOsHostOptions(
                ListenAddress: IPAddress.Loopback,
                ListenPort: 0,
                AutoDiscoverLocalhostPorts: false,
                DataDirectory: tempDir,
                VaultPassphrase: "unused-while-locked",
                StartLocked: true,
                DisplayWidth: 1280,
                DisplayHeight: 720));

            Assert.True(rebooted.IsColdBootFromDisk);
            Assert.Equal(2UL, rebooted.BootCount);
            Assert.Equal(origMachineDomain, rebooted.MachineDomainId);
            Assert.Equal(origPersonalDomain, rebooted.DefaultDomainId);
            Assert.Equal(origPrimaryPersona, rebooted.DefaultPersonaId);
            Assert.Equal(origSecondaryPersona, rebooted.SecondaryPersonaId);

            Assert.True(rebooted.TryUnlockVault("three-tier-passphrase", out _));
            Assert.True(rebooted.IsVaultUnlocked);

            // All 3 Personas (primary + Work + newly created 3rd Persona) preserved!
            var rebootedRows = rebooted.Shell.PersonaPickerApp.BuildRows(rebooted.Shell.SceneGraph.State);
            Assert.Equal(3, rebootedRows.Length);
            Assert.Contains(rebootedRows, r => r.PersonaId == origPrimaryPersona);
            Assert.Contains(rebootedRows, r => r.PersonaId == origSecondaryPersona);
            Assert.Contains(rebootedRows, r => r.PersonaId == createdThirdPersona);

            // Moved "HGAL" Gallery slot preserved cleanly!
            var rebootedStatus = rebooted.Shell.SceneGraph.State.Compartments[movedStatusCompId];
            Assert.Equal(movedTargetSlot, rebootedStatus.Slot);
            Assert.Equal(movedTargetSlot, rebootedStatus.RememberedSlot);
            Assert.Equal(PrincipalId.Zero, rebooted.Shell.SceneGraph.State.Compartments[rebooted.PersonaPickerCompartmentId].OwningPersonaId);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void CompanionSheets_ChromePillClicks_Live3DDraggingRejectsControls_AndFocusedOnlySemanticOverlay()
    {
        var port = AllocateFreeLoopbackPort();
        using var vm = new DesktopViewModel(new HermjollOsHostOptions(
            MachineName: "SheetsAndDragGate",
            ListenAddress: IPAddress.Loopback,
            ListenPort: port,
            AutoDiscoverLocalhostPorts: false,
            StartLocked: false,
            DisplayWidth: 1280,
            DisplayHeight: 720));

        var session = vm.Session;
        var state = session.Shell.SceneGraph.State;
        var statusComp = state.Compartments.Values.Single(static c => c.Title == "System Status");
        var guideComp = state.Compartments.Values.Single(static c => c.AppKind == "hermjoll/utility/guide");
        var journalComp = state.Compartments.Values.Single(static c => c.Title == "Journal & Mesh");

        // 1. Click each in-3D Compositor Chrome pill (Notes / Log / Code / History) -> opens centered non-blank sheet & closes via [X] / Esc.
        Assert.True(session.FocusAndCenterCompartment(statusComp.CompartmentId));
        var chrome = CompartmentChromeLayout.ComputeHeaderMetrics(statusComp.SurfaceWidthPx, statusComp.SurfaceHeightPx);
        (CompanionSheetKind Kind, RectF PillRect, bool CloseWithX)[] pills =
        [
            (CompanionSheetKind.Notes, chrome.NotesPill, true),
            (CompanionSheetKind.Log, chrome.LogPill, false),
            (CompanionSheetKind.Code, chrome.CodePill, true),
            (CompanionSheetKind.History, chrome.HistoryPill, false),
        ];

        foreach (var (kind, pillRect, closeWithX) in pills)
        {
            var (pillNormX, pillNormY) = ProjectCompartmentLocalToNormalized(
                session,
                statusComp,
                pillRect.X + (pillRect.Width * 0.5f),
                pillRect.Y + (pillRect.Height * 0.5f));
            var openHit = session.HandlePointerClick(pillNormX, pillNormY);
            Assert.True(openHit.Hit);
            Assert.Equal(statusComp.CompartmentId, openHit.TargetId);

            var sheet = Assert.Single(state.TransientSheets);
            Assert.Equal(kind, sheet.Kind);
            Assert.False(sheet.SurfaceCommandBytes.IsEmpty);
            var cx = sheet.ScreenBounds.X + (sheet.ScreenBounds.Width * 0.5f);
            var cy = sheet.ScreenBounds.Y + (sheet.ScreenBounds.Height * 0.5f);
            Assert.InRange(cx, 600f, 680f);
            Assert.InRange(cy, 320f, 400f);

            // Non-blank ink inside rendered Content Well.
            session.Display.CopyFrontBufferSnapshot(out var mode, out var fb);
            var well = TransientSheetChromeLayout.GetContentWellRect(sheet.ScreenBounds);
            var inkPx = CountNonBackgroundPixels(fb, (int)mode.StrideBytes, well, ThemeTokenSet.LightAtelier.ContentWellRgba);
            Assert.True(inkPx > 250, $"Expected visible ink inside {kind} sheet well, got {inkPx} px.");

            if (closeWithX)
            {
                var closeLocal = TransientSheetChromeLayout.GetCloseButtonRect(sheet.ScreenBounds);
                var closeNormX = (sheet.ScreenBounds.X + closeLocal.X + (closeLocal.Width * 0.5f)) / mode.Width;
                var closeNormY = (sheet.ScreenBounds.Y + closeLocal.Y + (closeLocal.Height * 0.5f)) / mode.Height;
                Assert.True(session.HandlePointerClick(closeNormX, closeNormY).Hit);
            }
            else
            {
                vm.OnViewportKey(hidUsage: 0x29, KeyAction.Down, KeyModifiers.None);
            }

            Assert.Empty(state.TransientSheets);
            Assert.Equal(statusComp.CompartmentId, session.Shell.Focus.FocusedTarget.TargetId);
        }

        // 2. Live 3D dragging MUST reject interactive buttons & chrome pills, displace neighbors, snap back, cancel, and commit!
        var stepBtn = statusComp.InteractiveControls.Single(static c => c.ControlId == "step-chip");
        var (stepBtnNormX, stepBtnNormY) = ProjectContentWellControlCenterToNormalized(session, statusComp, stepBtn.LocalBounds);
        Assert.False(vm.TryBeginCompartmentDrag(stepBtnNormX, stepBtnNormY));
        Assert.False(session.Shell.SceneGraph.IsDraggingSlot);

        var (notesNormX, notesNormY) = ProjectCompartmentLocalToNormalized(
            session,
            statusComp,
            chrome.NotesPill.X + (chrome.NotesPill.Width * 0.5f),
            chrome.NotesPill.Y + (chrome.NotesPill.Height * 0.5f));
        Assert.False(vm.TryBeginCompartmentDrag(notesNormX, notesNormY));
        Assert.False(session.Shell.SceneGraph.IsDraggingSlot);

        // Grab compartment body -> displace Journal & Mesh -> move to empty slot so Journal & Mesh snaps back -> cancel via ViewModel!
        Assert.True(vm.TryBeginCompartmentDrag(0.50, 0.50));
        vm.UpdateCompartmentDrag(0.78, 0.50);
        Assert.Equal(new GallerySlot(1, 1, 1, 1), statusComp.Slot);
        Assert.NotEqual(new GallerySlot(1, 1, 1, 1), journalComp.Slot);
        Assert.True(session.Shell.SceneGraph.VerifyZeroSlotOverlap());

        vm.UpdateCompartmentDrag(0.78, 0.10);
        Assert.Equal(new GallerySlot(0, 1, 1, 1), statusComp.Slot);
        Assert.Equal(new GallerySlot(1, 1, 1, 1), journalComp.Slot);

        vm.CancelCompartmentDrag();
        Assert.False(session.Shell.SceneGraph.IsDraggingSlot);
        Assert.Equal(new GallerySlot(1, 0, 1, 1), statusComp.Slot);
        Assert.Equal(new GallerySlot(1, 1, 1, 1), journalComp.Slot);

        // Re-drag and commit via DesktopViewModel.
        Assert.True(vm.TryBeginCompartmentDrag(0.50, 0.50));
        vm.UpdateCompartmentDrag(0.78, 0.10);
        vm.CommitCompartmentDrag();
        Assert.Equal(new GallerySlot(0, 1, 1, 1), statusComp.Slot);
        Assert.Equal(new GallerySlot(0, 1, 1, 1), statusComp.RememberedSlot);

        // Move System Status back to (1, 0) for side-by-side Structure Overlay verification.
        Assert.True(session.Shell.SceneGraph.TryPlaceCompartment(statusComp, new GallerySlot(1, 0, 1, 1), allowDisplace: false).Succeeded);
        Assert.True(session.FocusAndCenterCompartment(statusComp.CompartmentId));

        // 3. Focused-Only Semantic Overlay on live host framebuffer:
        //    Widen FOV to 96° so System Status (Col 0) and HermjollOS Guide (Col -1) are both cleanly visible!
        session.ZoomGallery(20f); // 76 -> 96 deg
        Assert.False(session.Shell.KeyboardController.IsStructureOverlayActive);

        session.Display.CopyFrontBufferSnapshot(out var ovMode, out var baseFb);
        var ovW = (int)ovMode.Width;
        var ovH = (int)ovMode.Height;
        var ovStride = (int)ovMode.StrideBytes;

        // Compute projected screen interior bounds of System Status (focused) and Guide (unfocused).
        var statusRect = ProjectCompartmentInteriorPixelRect(session, statusComp, ovW, ovH);
        var guideRect = ProjectCompartmentInteriorPixelRect(session, guideComp, ovW, ovH);

        // Toggle Structure Overlay ON while System Status is focused!
        session.ToggleStructureOverlay();
        Assert.True(session.Shell.KeyboardController.IsStructureOverlayActive);
        session.Display.CopyFrontBufferSnapshot(out _, out var statusOverlayFb);

        var statusChanged = CountChangedPixelsInRect(baseFb, statusOverlayFb, ovStride, statusRect);
        var guideChanged = CountChangedPixelsInRect(baseFb, statusOverlayFb, ovStride, guideRect);
        Assert.True(statusChanged > 50, $"Expected focused System Status to render Structure Overlay, changed={statusChanged} px.");
        Assert.Equal(0, guideChanged);

        // Switch focus to Guide (keeping same camera pose!) and verify Guide draws overlay while System Status has 0 changes!
        session.ToggleStructureOverlay();
        session.Shell.Focus.FocusExplicitly(new FocusTarget(FocusTargetKind.Compartment, guideComp.CompartmentId));
        session.RenderNow();
        session.Display.CopyFrontBufferSnapshot(out _, out var guideBaseFb);

        session.ToggleStructureOverlay();
        session.Display.CopyFrontBufferSnapshot(out _, out var guideOverlayFb);

        var guideNowChanged = CountChangedPixelsInRect(guideBaseFb, guideOverlayFb, ovStride, guideRect);
        var statusNowChanged = CountChangedPixelsInRect(guideBaseFb, guideOverlayFb, ovStride, statusRect);
        Assert.True(guideNowChanged > 50, $"Expected newly-focused Guide to render Structure Overlay, changed={guideNowChanged} px.");
        Assert.Equal(0, statusNowChanged);
    }

    [Fact]
    public void NegativeControls_LockedVaultIsolation_NonFiniteInputs_AndDisposedSessionSafety()
    {
        var port = AllocateFreeLoopbackPort();
        var session = new HermjollOsHostSession(new HermjollOsHostOptions(
            MachineName: "NegGate",
            ListenAddress: IPAddress.Loopback,
            ListenPort: port,
            AutoDiscoverLocalhostPorts: false,
            VaultPassphrase: "ok",
            StartLocked: true,
            DisplayWidth: 640,
            DisplayHeight: 360));

        try
        {
            var state = session.Shell.SceneGraph.State;
            var yaw0 = state.YawOffsetDeg;
            var y0 = state.CameraYOffsetMeters;
            var fov0 = state.CameraFovDeg;
            var personas0 = session.Shell.PersonaPickerApp.BuildRows(state).Length;

            // 1. Locked-Vault isolation: zero Gallery/camera/sheet/persona mutation or leaked compartment state!
            Assert.False(session.IsVaultUnlocked);
            Assert.True(session.LastFrameReport.RenderedVaultUnlockOnly);
            Assert.Equal(0, session.LastFrameReport.VisibleCompartmentCount);
            Assert.Equal(0, session.Shell.Compositor.CachedSurfaceCount);

            // Click outside Vault Unlock card (left HUD arrow, right HUD arrow, top bar).
            Assert.False(session.HandlePointerClick(0.03, 0.50).Hit);
            Assert.False(session.HandlePointerClick(0.97, 0.50).Hit);
            Assert.False(session.HandlePointerClick(0.50, 0.04).Hit);

            // Drag, zoom, orbit, pan, sheets, overlay, Persona creation, focus all rejected while locked.
            Assert.False(session.TryBeginCompartmentDrag(0.50, 0.50));
            session.ZoomGallery(-15f);
            session.HandlePointerWheel(0.0, 3.0);
            session.HandlePointerWheel(3.0, 0.0);
            session.OrbitAndPanGallery(20f, 0.5f);
            session.RotateGallery(-20f);
            session.ToggleStructureOverlay();
            session.ToggleCompanionSheet(CompanionSheetKind.Notes);
            Assert.Null(session.CreateUserPersona("BlockedWhileLocked"));
            Assert.False(session.FocusPersonaPicker());

            // Keyboard shortcuts (Alt, Ctrl+N, arrow) while locked do not leak or mutate Gallery!
            session.HandleKeyEvent(hidUsage: 0xE2, KeyAction.Down, KeyModifiers.LAlt);
            session.HandleKeyEvent(hidUsage: 0x11, KeyAction.Down, KeyModifiers.LCtrl);
            session.HandleKeyEvent(hidUsage: 0x4F, KeyAction.Down, KeyModifiers.None);

            Assert.False(session.IsVaultUnlocked);
            Assert.True(session.LastFrameReport.RenderedVaultUnlockOnly);
            Assert.Equal(0, session.LastFrameReport.VisibleCompartmentCount);
            Assert.Equal(0, session.Shell.Compositor.CachedSurfaceCount);
            Assert.Equal(yaw0, state.YawOffsetDeg, precision: 4);
            Assert.Equal(y0, state.CameraYOffsetMeters, precision: 4);
            Assert.Equal(fov0, state.CameraFovDeg, precision: 4);
            Assert.Empty(state.TransientSheets);
            Assert.False(session.Shell.KeyboardController.IsStructureOverlayActive);
            Assert.Equal(personas0, session.Shell.PersonaPickerApp.BuildRows(state).Length);

            // Keyboard passphrase entry with Backspace + Enter unlocks cleanly (wrong fails closed first).
            session.HandleKeyEvent(hidUsage: 0x1B, KeyAction.Down, KeyModifiers.None, codepoint: 'x');
            session.HandleKeyEvent(hidUsage: 0x28, KeyAction.Down, KeyModifiers.None); // Enter -> wrong
            Assert.False(session.IsVaultUnlocked);

            session.HandleKeyEvent(hidUsage: 0x12, KeyAction.Down, KeyModifiers.None, codepoint: 'o');
            session.HandleKeyEvent(hidUsage: 0x1B, KeyAction.Down, KeyModifiers.None, codepoint: 'x');
            session.HandleKeyEvent(hidUsage: 0x2A, KeyAction.Down, KeyModifiers.None); // Backspace removes 'x'
            session.HandleKeyEvent(hidUsage: 0x0E, KeyAction.Down, KeyModifiers.None, codepoint: 'k');
            session.HandleKeyEvent(hidUsage: 0x28, KeyAction.Down, KeyModifiers.None); // Enter -> "ok" unlocks!
            Assert.True(session.IsVaultUnlocked);

            // 2. Non-finite pointer / drag / wheel coordinates on unlocked session produce zero corruption!
            var statusComp = state.Compartments.Values.Single(static c => c.Title == "System Status");
            var revBeforeNonFinite = state.Revision;
            Assert.False(session.HandlePointerClick(double.NaN, 0.5).Hit);
            Assert.False(session.HandlePointerClick(0.5, double.PositiveInfinity).Hit);
            Assert.False(session.HandlePointerClick(double.NegativeInfinity, 0.5).Hit);
            Assert.False(session.TryBeginCompartmentDrag(double.NaN, 0.5));
            Assert.False(session.TryBeginCompartmentDrag(double.PositiveInfinity, 0.5));
            session.HandlePointerWheel(double.NaN, 0.0);
            session.HandlePointerWheel(0.0, double.PositiveInfinity);
            session.HandlePointerWheel(double.NegativeInfinity, 1.0);
            Assert.Equal(revBeforeNonFinite, state.Revision);

            // During active drag, non-finite UpdateCompartmentDrag MUST NOT move the dragged compartment!
            Assert.True(session.TryBeginCompartmentDrag(0.50, 0.50));
            var slotBeforeBadDrag = statusComp.Slot;
            Assert.False(session.UpdateCompartmentDrag(double.NaN, 0.50));
            Assert.False(session.UpdateCompartmentDrag(double.PositiveInfinity, 0.50));
            Assert.False(session.UpdateCompartmentDrag(0.50, double.NegativeInfinity));
            Assert.Equal(slotBeforeBadDrag, statusComp.Slot);
            Assert.True(session.CancelCompartmentDrag());

            // Non-finite and float-overflow (1e300 / 1e308) UpdateImuPose negative controls under ArPassThrough!
            session.SetDeviceProfile(DeviceProfile.ArPassThrough);
            session.UpdateImuPose(0.0, 0.0, 12.5, 0.0, 0.0, 0.0);
            var arYawBefore = state.YawOffsetDeg;
            var arHashBefore = session.LastFrameReport.FramebufferSha256;

            session.UpdateImuPose(double.NaN, 0.0, 45.0, 0.0, 0.0, 0.0);
            session.UpdateImuPose(0.0, double.PositiveInfinity, 45.0, 0.0, 0.0, 0.0);
            session.UpdateImuPose(0.0, 0.0, double.NegativeInfinity, 0.0, 0.0, 0.0);
            session.UpdateImuPose(0.0, 0.0, 45.0, double.NaN, 0.0, 0.0);
            session.UpdateImuPose(0.0, 0.0, 45.0, 0.0, double.PositiveInfinity, 0.0);
            session.UpdateImuPose(0.0, 0.0, 45.0, 0.0, 0.0, double.NegativeInfinity);
            session.UpdateImuPose(0.0, 0.0, 1e300, 0.0, 0.0, 0.0);
            session.UpdateImuPose(0.0, 0.0, 45.0, 1e300, 0.0, 0.0);
            session.UpdateImuPose(1e308, 0.0, 45.0, 0.0, 0.0, 0.0);

            Assert.Equal(arYawBefore, state.YawOffsetDeg, precision: 4);
            Assert.Equal(arHashBefore, session.LastFrameReport.FramebufferSha256);
            session.SetDeviceProfile(DeviceProfile.Desktop);
        }
        finally
        {
            session.Dispose();
        }

        // 3. Disposed-session safety: EVERY interactive method fails cleanly with zero exceptions!
        session.Dispose(); // Idempotent double dispose.
        Assert.False(session.TryBeginCompartmentDrag(0.50, 0.50));
        Assert.False(session.UpdateCompartmentDrag(0.60, 0.50));
        Assert.False(session.CommitCompartmentDrag());
        Assert.False(session.CancelCompartmentDrag());
        Assert.False(session.ResizeViewport(800, 450));
        session.OrbitAndPanGallery(10f, 0.2f);
        session.RotateGallery(10f);
        session.ZoomGallery(-5f);
        Assert.False(session.HandlePointerClick(0.50, 0.50).Hit);
        session.HandlePointerWheel(0.0, 2.0);
        Assert.False(session.HandleKeyEvent(0x29, KeyAction.Down, KeyModifiers.None).Consumed);
        session.ToggleStructureOverlay();
        session.ToggleCompanionSheet(CompanionSheetKind.Notes);
        session.SetDeviceProfile(DeviceProfile.Phone);
        session.SetTheme(ThemeTokenSet.DarkDrafting);
        session.UpdateImuPose(0, 0, 15, 0, 0, 0);
        session.StepChipCycles(8);
        session.Tick(33);
        Assert.False(session.SaveDiskState());
        Assert.Null(session.CreateUserPersona("AfterDispose"));
        Assert.False(session.FocusPersonaPicker());
        _ = session.RenderNow();
        Assert.False(session.TryUnlockVault("ok", out _));
        session.LockVault();
        var (verdOk, _, _) = session.CompileAndRunVerdandiApp();
        Assert.False(verdOk);
    }

    [Fact]
    public async Task DesktopViewModel_CommandsAndReadouts_ExerciseFullDesktopSurface()
    {
        var port = AllocateFreeLoopbackPort();
        using var vm = new DesktopViewModel(new HermjollOsHostOptions(
            MachineName: "VmSurfaceGate",
            ListenAddress: IPAddress.Loopback,
            ListenPort: port,
            AutoDiscoverLocalhostPorts: false,
            StartLocked: true,
            DisplayWidth: 640,
            DisplayHeight: 360));

        // Verify readouts & property change notifications.
        var changedProps = new HashSet<string>(StringComparer.Ordinal);
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is not null)
            {
                changedProps.Add(e.PropertyName);
            }
        };

        Assert.Contains("VmSurfaceGate", vm.WindowTitle, StringComparison.Ordinal);
        Assert.Contains("VmSurfaceGate", vm.MachineHeader, StringComparison.Ordinal);
        Assert.Contains("UDP", vm.LocalEndPointLabel, StringComparison.Ordinal);
        Assert.False(vm.IsDiskBacked);
        Assert.Equal("Disk: Ephemeral RAM", vm.DiskStatusLabel);
        Assert.Equal("Vault: LOCKED (Pre-3D Gate)", vm.VaultStatusLabel);
        Assert.Equal(16, vm.FramebufferSha256.Length);
        Assert.NotEmpty(vm.TelemetrySummary);
        Assert.NotEmpty(vm.VerdandiSummary);

        vm.IsNetworkDrawerOpen = false;
        Assert.False(vm.IsNetworkDrawerOpen);
        vm.NoteTitleInput = "R6 Gate Note";
        vm.NoteBodyInput = "R6 Gate Body";
        Assert.Equal("R6 Gate Note", vm.NoteTitleInput);
        Assert.Equal("R6 Gate Body", vm.NoteBodyInput);

        // Unlock, exercise all spatial/profile/theme/Verdandi/save commands, then lock.
        vm.UnlockVault();
        Assert.True(vm.IsVaultUnlocked);
        Assert.Equal("Vault: UNLOCKED", vm.VaultStatusLabel);
        Assert.Contains(nameof(DesktopViewModel.IsVaultUnlocked), changedProps);

        vm.RotateLeft();
        vm.RotateRight();
        vm.SetProfile(DeviceProfile.ArPassThrough);
        vm.Session.UpdateImuPose(0, 0, 12.0, 0, 0, 0);
        vm.SetProfile(DeviceProfile.Desktop);
        vm.SetTheme(ThemeTokenSet.DarkDrafting);
        vm.ToggleStructureOverlay();
        vm.ToggleCompanionSheet(CompanionSheetKind.Notes);
        vm.FocusPersonaPicker();
        vm.RunVerdandiApp();
        Assert.Contains("Result=100", vm.VerdandiSummary, StringComparison.Ordinal);
        vm.SaveDiskState();
        Assert.Contains("ephemeral RAM", vm.StatusMessage, StringComparison.OrdinalIgnoreCase);
        vm.Tick(33);

        // No-peer & invalid-endpoint guards on async peer methods.
        vm.PeerEndPointInput = "not-valid-ep";
        await vm.ConnectPeerAsync();
        Assert.Contains("Invalid peer endpoint", vm.StatusMessage, StringComparison.Ordinal);

        await vm.PingSelectedPeerAsync();
        Assert.Contains("No connected peer", vm.StatusMessage, StringComparison.Ordinal);
        await vm.SendPeerMessageAsync();
        Assert.Contains("No connected peer", vm.StatusMessage, StringComparison.Ordinal);
        await vm.ShareSignedNoteAsync();
        Assert.Contains("No connected peer", vm.StatusMessage, StringComparison.Ordinal);

        vm.LockVault();
        Assert.True(vm.IsVaultLocked);
    }

    private static (double NormX, double NormY) ProjectContentWellControlCenterToNormalized(
        HermjollOsHostSession session,
        CompartmentNode comp,
        RectF controlWellBounds)
    {
        const float borderPx = 2f;
        var localU = borderPx + controlWellBounds.X + (controlWellBounds.Width * 0.5f);
        var localV = CompartmentChromeLayout.DefaultHeaderHeightPx + controlWellBounds.Y + (controlWellBounds.Height * 0.5f);
        return ProjectCompartmentLocalToNormalized(session, comp, localU, localV);
    }

    private static (double NormX, double NormY) ProjectCompartmentLocalToNormalized(
        HermjollOsHostSession session,
        CompartmentNode comp,
        float localU,
        float localV)
    {
        var graph = session.Shell.SceneGraph;
        var state = graph.State;
        var fovDeg = state.CameraFovDeg;
        var geom = graph.ComputeSlotGeometry(comp, fovDeg * 0.5f);

        var uNorm = localU / comp.SurfaceWidthPx;
        var vNorm = localV / comp.SurfaceHeightPx;
        var relThetaDeg = geom.RelativeThetaDeg + ((uNorm - 0.5f) * geom.AngularWidthDeg);
        var yMeters = geom.CenterYMeters + ((0.5f - vNorm) * geom.HeightMeters);

        var relRad = relThetaDeg * (MathF.PI / 180f);
        var r = state.CylinderRadiusMeters;
        var pt = new Vec3(r * MathF.Sin(relRad), yMeters, -r * MathF.Cos(relRad));

        var w = (float)session.Display.ActiveMode.Width;
        var h = (float)session.Display.ActiveMode.Height;
        var halfFovRad = Math.Clamp(fovDeg * 0.5f, 15f, 89f) * (MathF.PI / 180f);
        var focalLen = (w * 0.5f) / MathF.Tan(halfFovRad);
        var invZ = 1f / MathF.Max(0.2f, -pt.Z);
        var sx = (w * 0.5f) + (pt.X * focalLen * invZ);
        var sy = (h * 0.5f) - (pt.Y * focalLen * invZ);
        return (sx / w, sy / h);
    }

    private static (int X0, int Y0, int X1, int Y1) ProjectCompartmentInteriorPixelRect(
        HermjollOsHostSession session,
        CompartmentNode comp,
        int width,
        int height)
    {
        var (lx, ty) = ProjectCompartmentLocalToNormalized(session, comp, 24f, 40f);
        var (rx, by) = ProjectCompartmentLocalToNormalized(session, comp, comp.SurfaceWidthPx - 24f, comp.SurfaceHeightPx - 24f);
        var x0 = Math.Clamp((int)Math.Ceiling(Math.Min(lx, rx) * width), 0, width - 1);
        var x1 = Math.Clamp((int)Math.Floor(Math.Max(lx, rx) * width), 0, width - 1);
        var y0 = Math.Clamp((int)Math.Ceiling(Math.Min(ty, by) * height), 0, height - 1);
        var y1 = Math.Clamp((int)Math.Floor(Math.Max(ty, by) * height), 0, height - 1);
        return (x0, y0, x1, y1);
    }

    private static (uint OutBusId, uint UnpinnedInId, uint PinnedInId) CreateAndRouteTwoAudioStreams(AudioDspEdgeActor dsp)
    {
        Assert.True(AudioNodeInfo.TryDecode(
            dsp.HandleMessage(new EdgeIoRequest(
                dsp.ActorId,
                dsp.EdgeTileId,
                1001,
                0,
                AudioDspCommand.CreateNode,
                0,
                new CreateNodeRequest(AudioNodeKind.OutputBus, 2, SampleFormat.Float32Planar, 0).Encode())).PayloadBytes.Span,
            out var outBus));
        Assert.True(AudioNodeInfo.TryDecode(
            dsp.HandleMessage(new EdgeIoRequest(
                dsp.ActorId,
                dsp.EdgeTileId,
                1002,
                0,
                AudioDspCommand.CreateNode,
                0,
                new CreateNodeRequest(AudioNodeKind.InputStream, 1, SampleFormat.Float32Planar, 0).Encode())).PayloadBytes.Span,
            out var inUnpinned));
        Assert.True(AudioNodeInfo.TryDecode(
            dsp.HandleMessage(new EdgeIoRequest(
                dsp.ActorId,
                dsp.EdgeTileId,
                1003,
                0,
                AudioDspCommand.CreateNode,
                0,
                new CreateNodeRequest(AudioNodeKind.InputStream, 1, SampleFormat.Float32Planar, 0).Encode())).PayloadBytes.Span,
            out var inPinned));

        dsp.HandleMessage(new EdgeIoRequest(
            dsp.ActorId,
            dsp.EdgeTileId,
            1004,
            0,
            AudioDspCommand.SetRoute,
            0,
            new SetRouteRequest(inUnpinned.NodeId, outBus.NodeId, 1f, 0f, 64, SpatialMode.Spatial3D, Muted: false).Encode()));
        dsp.HandleMessage(new EdgeIoRequest(
            dsp.ActorId,
            dsp.EdgeTileId,
            1005,
            0,
            AudioDspCommand.SetRoute,
            0,
            new SetRouteRequest(inPinned.NodeId, outBus.NodeId, 1f, 0f, 64, SpatialMode.Spatial3D, Muted: false).Encode()));

        return (outBus.NodeId, inUnpinned.NodeId, inPinned.NodeId);
    }

    private static ulong SumChipInteractions(HermjollOsHostSession session)
    {
        ulong total = 0;
        for (ushort t = 0; t < session.Chip.TileCount; t++)
        {
            total += session.Chip.GetTile(t).GetCounters().TotalInteractions;
        }

        return total;
    }

    private static int CountDistinctSampledRgb(byte[] fb, int width, int height, int stride)
    {
        var colors = new HashSet<int>();
        var stepX = Math.Max(1, width / 32);
        var stepY = Math.Max(1, height / 18);
        for (var y = 0; y < height; y += stepY)
        {
            var rowOff = y * stride;
            for (var x = 0; x < width; x += stepX)
            {
                var off = rowOff + (x * 4);
                var rgb = fb[off] | (fb[off + 1] << 8) | (fb[off + 2] << 16);
                colors.Add(rgb);
            }
        }

        return colors.Count;
    }

    private static int CountNonBackgroundPixels(byte[] fb, int stride, RectF rect, uint bgRgba)
    {
        var bgR = (byte)(bgRgba & 0xFF);
        var bgG = (byte)((bgRgba >> 8) & 0xFF);
        var bgB = (byte)((bgRgba >> 16) & 0xFF);
        var count = 0;
        for (var y = (int)rect.Y + 4; y < (int)rect.Bottom - 4; y++)
        {
            var rowOff = y * stride;
            for (var x = (int)rect.X + 4; x < (int)rect.Right - 4; x++)
            {
                var off = rowOff + (x * 4);
                if (Math.Abs(fb[off] - bgR) + Math.Abs(fb[off + 1] - bgG) + Math.Abs(fb[off + 2] - bgB) > 25)
                {
                    count++;
                }
            }
        }

        return count;
    }

    private static int CountChangedPixelsInRect(byte[] a, byte[] b, int stride, (int X0, int Y0, int X1, int Y1) rect)
    {
        var changed = 0;
        for (var y = rect.Y0; y <= rect.Y1; y++)
        {
            var rowOff = y * stride;
            for (var x = rect.X0; x <= rect.X1; x++)
            {
                var off = rowOff + (x * 4);
                if (a[off] != b[off] || a[off + 1] != b[off + 1] || a[off + 2] != b[off + 2])
                {
                    changed++;
                }
            }
        }

        return changed;
    }

    [Fact]
    public void LiveJulianDateUtcClock_RendersTopLeftHudPill_AndCyclesCalendarDisplayModesOnClick()
    {
        var port = AllocateFreeLoopbackPort();
        using var session = new HermjollOsHostSession(new HermjollOsHostOptions(
            MachineName: "ClockCheck",
            ListenAddress: IPAddress.Loopback,
            ListenPort: port,
            AutoDiscoverLocalhostPorts: false,
            StartLocked: false,
            DisplayWidth: 1280,
            DisplayHeight: 720));

        // 1. Live board ClockEdgeActor serves calibrated host-backed UTC Julian Date.
        var fixedJd = Laeradr.Simulator.Observability.JulianDate.FromProlepticGregorianUtc(2026, 12, 10, 22, 33, 27);
        session.Bus.Clock.SetUtcSource(
            () => fixedJd,
            Laeradr.Simulator.Observability.ClockStatus.RtcValid | Laeradr.Simulator.Observability.ClockStatus.HostBacked);
        session.RenderNow();

        Assert.Equal(Laeradr.Simulator.Observability.CalendarDisplayKind.ProlepticGregorianUtc, session.Shell.SceneGraph.State.CalendarDisplay);
        var clockPill = InputRouter.ComputeUtcClockPillRect(1280);
        Assert.True(clockPill.Width >= 180f);

        // Verify top-left UTC Clock HUD pill contains visible rendered glyph ink on the live framebuffer!
        session.Display.CopyFrontBufferSnapshot(out var mode, out var fbGreg);
        var inkGreg = CountNonBackgroundPixels(fbGreg, (int)mode.StrideBytes, clockPill, ThemeTokenSet.LightAtelier.TactileButtonRgba);
        Assert.True(inkGreg > 50, $"Expected live UTC clock text inside top-left HUD pill, found only {inkGreg} ink px.");

        // 2. Clicking the top-left UTC Clock HUD pill cycles: ProlepticGregorianUtc -> JulianDateDecimal -> Combined -> ProlepticGregorianUtc!
        var clickX = (clockPill.X + (clockPill.Width * 0.5f)) / mode.Width;
        var clickY = (clockPill.Y + (clockPill.Height * 0.5f)) / mode.Height;

        var hit1 = session.HandlePointerClick(clickX, clickY);
        Assert.True(hit1.Hit);
        Assert.Equal(HudControlKind.UtcClockPill, hit1.HudControl);
        Assert.Equal(Laeradr.Simulator.Observability.CalendarDisplayKind.JulianDateDecimal, session.Shell.SceneGraph.State.CalendarDisplay);
        session.Display.CopyFrontBufferSnapshot(out _, out var fbJd);
        Assert.NotEqual(fbGreg, fbJd);

        var hit2 = session.HandlePointerClick(clickX, clickY);
        Assert.Equal(HudControlKind.UtcClockPill, hit2.HudControl);
        Assert.Equal(Laeradr.Simulator.Observability.CalendarDisplayKind.ProlepticGregorianWithJulianDate, session.Shell.SceneGraph.State.CalendarDisplay);

        var hit3 = session.HandlePointerClick(clickX, clickY);
        Assert.Equal(HudControlKind.UtcClockPill, hit3.HudControl);
        Assert.Equal(Laeradr.Simulator.Observability.CalendarDisplayKind.ProlepticGregorianUtc, session.Shell.SceneGraph.State.CalendarDisplay);
    }

    private static int AllocateFreeLoopbackPort()
    {
        using var sock = new System.Net.Sockets.UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)sock.Client.LocalEndPoint!).Port;
    }
}
