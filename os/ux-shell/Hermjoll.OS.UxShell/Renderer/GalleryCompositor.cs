using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Hermjoll.OS.IdentityPayments.Identity;
using Hermjoll.OS.UxShell.Scene;
using Laeradr.Isa.Model;
using Laeradr.Peripherals.Bus;
using Laeradr.Peripherals.Display;
using Laeradr.Simulator.Observability;

namespace Hermjoll.OS.UxShell.Renderer;

/// <summary>
/// Per-frame compositor inputs covering vault lock state, overlays, theme, accessibility, and HUD toggles.
/// </summary>
public sealed record CompositorFrameContext(
    VaultLockState VaultLockState,
    ThemeTokenSet Theme,
    AccessibilitySettings Accessibility,
    bool StructureOverlayActive = false,
    bool VirtualKeyboardVisible = false,
    bool AttenuationCardActive = false,
    RectF? AttenuationCardBounds = null,
    IReadOnlyList<GuideOverlayItem>? GuideOverlays = null,
    RectF? ActiveDragGhostBounds = null,
    ulong? FocusedCompartmentId = null,
    float HorizontalFovDeg = 120f,
    ulong? FocusedTransientSheetId = null,
    JulianDate? CurrentUtcJulianDate = null);

/// <summary>
/// Deterministic frame rendering telemetry and verifiable layer Z-order trace returned by GalleryCompositor.
/// </summary>
public sealed record RenderedFrameReport(
    int Width,
    int Height,
    int VisibleCompartmentCount,
    int RenderedTriangles,
    DirtyRect DirtyRect,
    ContentHash FramebufferSha256,
    bool RenderedVaultUnlockOnly,
    bool RenderedGuideOverlay,
    bool RenderedAttenuationCard,
    bool LeftEdgeAttentionGlow,
    bool RightEdgeAttentionGlow,
    ImmutableArray<string> LayerDrawOrder);

/// <summary>
/// Pure-managed 4-layer 3D spatial Gallery Compositor outputting directly into DisplayEdgeActor's
/// 64-byte-aligned RGBA8888 BufferCap (with dirty_rect partial redraws and bit-identical SHA-256 hashes).
/// Enforces pre-3D Vault Unlock blank space, unspoofable Compositor Chrome, curved cylinder tessellation,
/// strict Z-layering (GuideOverlay strictly below AttenuationCard and suppressed during VaultUnlock),
/// and zero per-frame LOH allocations.
/// </summary>
public sealed class GalleryCompositor
{
    private sealed class CachedSurfaceTexture
    {
        public CachedSurfaceTexture(int width, int height)
        {
            Width = width;
            Height = height;
            Pixels = new byte[width * height * 4];

            if (width >= 4 && height >= 4)
            {
                Mip1Width = Math.Max(1, width >> 1);
                Mip1Height = Math.Max(1, height >> 1);
                Mip1Pixels = new byte[Mip1Width * Mip1Height * 4];

                if (Mip1Width >= 4 && Mip1Height >= 4)
                {
                    Mip2Width = Math.Max(1, Mip1Width >> 1);
                    Mip2Height = Math.Max(1, Mip1Height >> 1);
                    Mip2Pixels = new byte[Mip2Width * Mip2Height * 4];
                }
            }
        }

        public int Width { get; }

        public int Height { get; }

        public int Mip1Width { get; }

        public int Mip1Height { get; }

        public int Mip2Width { get; }

        public int Mip2Height { get; }

        public ulong CachedRevision { get; set; } = ulong.MaxValue;

        public float CachedTextScale { get; set; } = -1f;

        public uint CachedVisualFlags { get; set; }

        public ThemeKind CachedTheme { get; set; }

        public byte[] Pixels { get; }

        public byte[]? Mip1Pixels { get; }

        public byte[]? Mip2Pixels { get; }

        public ImmutableArray<StructureOverlayBoxRecord> StructureBoxes { get; set; } = [];

        public void RebuildMipmaps()
        {
            if (Mip1Pixels is null)
            {
                return;
            }

            H3dcTextureView.BuildMipLevel2x(Width, Height, Width * 4, Pixels, Mip1Pixels, out _, out _);
            if (Mip2Pixels is not null)
            {
                H3dcTextureView.BuildMipLevel2x(Mip1Width, Mip1Height, Mip1Width * 4, Mip1Pixels, Mip2Pixels, out _, out _);
            }
        }

        public H3dcTextureView ToTextureView()
        {
            var mip1 = Mip1Pixels is not null
                ? new H3dcMipLevel(Mip1Width, Mip1Height, Mip1Width * 4, Mip1Pixels)
                : default;
            var mip2 = Mip2Pixels is not null
                ? new H3dcMipLevel(Mip2Width, Mip2Height, Mip2Width * 4, Mip2Pixels)
                : default;
            return new H3dcTextureView(Width, Height, Width * 4, Pixels, mip1, mip2);
        }
    }

    private readonly HvgfGlyphAtlas _glyphAtlas;
    private readonly H3dcCommandList _h3dc = new(512, 4096, 8192, 512);
    private readonly List<SlotCylinderGeometry> _visibleScratch = new(64);
    private readonly List<H3dcTextureView> _texturesScratch = new(64);
    private readonly Dictionary<ulong, CachedSurfaceTexture> _surfaceCache = [];
    private readonly Dictionary<ulong, CachedSurfaceTexture> _sheetSurfaceCache = [];
    private readonly List<string> _drawOrderScratch = new(64);
    // Reusable scratch buffer for compartment Content Well rasterization (avoids per-rebuild LOH allocations!).
    private byte[] _wellScratchBuffer = new byte[CompartmentChromeLayout.MaxTextureWidthPx * CompartmentChromeLayout.MaxTextureHeightPx * 4];

    // Pre-allocated viewport buffers so hot RenderFrame calls incur ZERO LOH allocations!
    private byte[] _backBuffer = [];
    private float[] _depthBuffer = [];
    private int _viewportWidth;
    private int _viewportHeight;
    private int _strideBytes;
    private ulong _lastRenderedGalleryRevision;
    private int _lastContextHash;
    private int _lastSceneContentHash;
    private VaultLockState _lastLockState = VaultLockState.Locked;

    // Pre-baked soft rounded-rect shadow mask texture for 100% curved 3D compartment drop shadows (0 B per-frame allocs!).
    private const int CurvedShadowTexW = 96;
    private const int CurvedShadowTexH = 64;
    private const float CurvedShadowInsetX = 14f;
    private const float CurvedShadowInsetY = 12f;
    private readonly H3dcTextureView _curvedShadowTexture;

    // Reusable double-buffered DisplayEdgeActor BufferCap pair.
    private BufferCap? _displayBufferA;
    private BufferCap? _displayBufferB;
    private bool _useBufferA = true;

    public GalleryCompositor(HvgfGlyphAtlas glyphAtlas)
    {
        ArgumentNullException.ThrowIfNull(glyphAtlas);
        _glyphAtlas = glyphAtlas;
        _curvedShadowTexture = BuildCurvedShadowTexture();
    }

    public int ViewportWidth => _viewportWidth;

    public int ViewportHeight => _viewportHeight;

    public int StrideBytes => _strideBytes;

    public H3dcCommandList LastCommandList => _h3dc;

    public ReadOnlySpan<byte> BackBufferSpan => _backBuffer;

    public int CachedSurfaceCount => _surfaceCache.Count;

    /// <summary>
    /// Zeroizes all cached compartment surface RGBA buffers and backbuffer pixels on Vault Lock
    /// so no unlocked user content remains resident in compositor RAM.
    /// </summary>
    public void ZeroizeAndClearSurfaceCache()
    {
        foreach (var entry in _surfaceCache.Values)
        {
            CryptographicOperations.ZeroMemory(entry.Pixels);
            if (entry.Mip1Pixels is not null)
            {
                CryptographicOperations.ZeroMemory(entry.Mip1Pixels);
            }

            if (entry.Mip2Pixels is not null)
            {
                CryptographicOperations.ZeroMemory(entry.Mip2Pixels);
            }
        }

        _surfaceCache.Clear();
        foreach (var entry in _sheetSurfaceCache.Values)
        {
            CryptographicOperations.ZeroMemory(entry.Pixels);
        }

        _sheetSurfaceCache.Clear();
        if (_wellScratchBuffer.Length > 0)
        {
            CryptographicOperations.ZeroMemory(_wellScratchBuffer);
        }

        if (_backBuffer.Length > 0)
        {
            CryptographicOperations.ZeroMemory(_backBuffer);
        }

        _lastRenderedGalleryRevision = 0;
        _lastContextHash = 0;
        _lastSceneContentHash = 0;
    }

    /// <summary>
    /// Pre-allocates the aligned RGBA8888 backbuffer and z-buffer once for a given viewport resolution.
    /// </summary>
    public void PrepareViewport(int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);

        var alignedStride = (int)DisplayMode.ComputeAlignedStride((uint)width, PixelFormat.Rgba8888Srgb);
        if (_viewportWidth == width && _viewportHeight == height && _strideBytes == alignedStride)
        {
            return;
        }

        _viewportWidth = width;
        _viewportHeight = height;
        _strideBytes = alignedStride;
        _backBuffer = new byte[alignedStride * height];
        _depthBuffer = new float[width * height];
        _lastRenderedGalleryRevision = 0;
    }

    /// <summary>
    /// Renders one complete deterministic 3D frame into the compositor backbuffer (and optionally presents
    /// directly to <see cref="DisplayEdgeActor"/> via 64-byte-aligned <see cref="BufferCap"/> + <c>PresentBuffer</c>).
    /// </summary>
    public RenderedFrameReport RenderFrame(
        GallerySceneGraph sceneGraph,
        CompositorFrameContext context,
        DisplayEdgeActor? display = null,
        BufferCapTable? bufferTable = null,
        bool triggerVBlank = true)
    {
        ArgumentNullException.ThrowIfNull(sceneGraph);
        ArgumentNullException.ThrowIfNull(context);

        var targetW = display is not null ? (int)display.ActiveMode.Width : (_viewportWidth > 0 ? _viewportWidth : 640);
        var targetH = display is not null ? (int)display.ActiveMode.Height : (_viewportHeight > 0 ? _viewportHeight : 360);
        PrepareViewport(targetW, targetH);

        var theme = context.Accessibility.HighContrast ? ThemeTokenSet.HighContrast : context.Theme;
        _drawOrderScratch.Clear();
        _texturesScratch.Clear();

        var fullDirty = new DirtyRect(0, 0, (uint)targetW, (uint)targetH);

        // ------------------------------------------------------------------
        // PRE-3D VAULT LOCK GATE: ZERO Gallery/Compartment pixels disclosed!
        // ------------------------------------------------------------------
        if (context.VaultLockState == VaultLockState.Locked)
        {
            if (_surfaceCache.Count > 0 || _lastLockState == VaultLockState.Unlocked)
            {
                ZeroizeAndClearSurfaceCache();
            }

            _h3dc.Reset((uint)targetW, (uint)targetH, theme.BackdropRgba, 0, 0, (ushort)targetW, (ushort)targetH);
            _h3dc.AddSetViewportScissor(0, 0, targetW, targetH);
            _h3dc.AddClearColorDepth(theme.BackdropRgba, 1.0f);

            // Centered calm minimal Vault Unlock card (strictly NO Gallery geometry, NO compartments, NO GuideOverlay!).
            var cardW = MathF.Min(360f, targetW * 0.6f);
            var cardH = MathF.Min(200f, targetH * 0.5f);
            var cardX = (targetW - cardW) * 0.5f;
            var cardY = (targetH - cardH) * 0.5f;
            var cardRect = new RectF(cardX, cardY, cardW, cardH);
            // Input well extends 4px around [cardX+20..cardX+cardW-20, cardY+70..cardY+102] so its rounded corners stay crisp
            // while row y=cardY+70 across [cardX+20..cardX+cardW-20] remains pure ContentWell interior.
            var inputRect = new RectF(cardX + 16f, cardY + 66f, cardW - 32f, 36f);
            var buttonRect = new RectF(cardX + 20f, cardY + 124f, cardW - 40f, 34f);

            var cardShadowRgba = ComputeShadowRgba(theme, baseAlpha: 56);
            _h3dc.AddDrawDropShadowQuad(cardRect, cornerRadius: 12f, shadowRadius: 18f, offsetX: 0f, offsetY: 6f, cardShadowRgba);
            _h3dc.AddDrawRoundedRectQuad(cardRect, cornerRadius: 12f, theme.ChromeSurfaceRgba);
            _h3dc.AddDrawRoundedRectOutline(cardRect, cornerRadius: 12f, thickness: theme.FrameBorderWidthPx, theme.BorderRgba);
            _h3dc.AddDrawRoundedRectQuad(inputRect, cornerRadius: 5f, theme.ContentWellRgba);
            _h3dc.AddDrawRoundedRectOutline(inputRect, cornerRadius: 5f, thickness: 1f, theme.BorderRgba);
            _h3dc.AddDrawRoundedRectQuad(buttonRect, cornerRadius: 7f, theme.AccentRgba);

            _drawOrderScratch.Add("VaultUnlockCard");

            H3dcSoftwareRasterizer.Execute(
                _h3dc, _backBuffer, targetW, targetH, _strideBytes, _depthBuffer,
                CollectionsMarshal.AsSpan(_texturesScratch), _glyphAtlas);

            // Overlay crisp Noto HVGF labels directly onto the Pre-3D Vault Unlock card (still zero Gallery/compartment disclosure).
            DrawVaultUnlockCardText(cardX, cardY, cardW, cardH, targetW, targetH, theme);

            var lockedHash = PresentIfConnected(display, bufferTable, fullDirty, triggerVBlank);
            _lastLockState = VaultLockState.Locked;
            _lastRenderedGalleryRevision = sceneGraph.State.Revision;

            return new RenderedFrameReport(
                targetW,
                targetH,
                VisibleCompartmentCount: 0,
                RenderedTriangles: _h3dc.IndexCount / 3,
                DirtyRect: fullDirty,
                FramebufferSha256: lockedHash,
                RenderedVaultUnlockOnly: true,
                RenderedGuideOverlay: false,
                RenderedAttenuationCard: false,
                LeftEdgeAttentionGlow: false,
                RightEdgeAttentionGlow: false,
                LayerDrawOrder: [.. _drawOrderScratch]);
        }

        // ------------------------------------------------------------------
        // UNLOCKED 4-LAYER 3D GALLERY COMPOSITING
        // ------------------------------------------------------------------
        var dirtyRect = ComputeDirtyRect(sceneGraph, context, targetW, targetH);
        _h3dc.Reset(
            (uint)targetW,
            (uint)targetH,
            theme.BackdropRgba,
            (ushort)dirtyRect.X,
            (ushort)dirtyRect.Y,
            (ushort)dirtyRect.Width,
            (ushort)dirtyRect.Height);
        _h3dc.AddSetViewportScissor((int)dirtyRect.X, (int)dirtyRect.Y, (int)dirtyRect.Width, (int)dirtyRect.Height);
        _h3dc.AddClearColorDepth(theme.BackdropRgba, 1.0f);

        var halfFovDeg = Math.Clamp(context.HorizontalFovDeg * 0.5f, 10f, 89f);
        var focalLen = (targetW * 0.5f) / MathF.Tan(halfFovDeg * (MathF.PI / 180f));

        // LAYER 0: RealWorldAnchorLayer (AR pass-through only, strictly behind Gallery cylinder: z >= 0.85).
        if (sceneGraph.State.DeviceProfile == DeviceProfile.ArPassThrough && sceneGraph.State.WorldAnchors.Count > 0)
        {
            foreach (var anchor in sceneGraph.State.WorldAnchors.Values)
            {
                if (anchor.WorldPosition.Z >= -0.2f)
                {
                    continue;
                }

                var invZ = 1f / MathF.Abs(anchor.WorldPosition.Z);
                var sx = (targetW * 0.5f) + (anchor.WorldPosition.X * focalLen * invZ);
                var sy = (targetH * 0.5f) - (anchor.WorldPosition.Y * focalLen * invZ);
                EmitSolidQuad(sx - 48f, sy - 20f, 96f, 40f, 0.90f, theme.ChromeSurfaceRgba);
                _drawOrderScratch.Add($"L0:WorldAnchor:{anchor.AnchorId}");
            }
        }

        // LAYER 1: GalleryCylinderLayer (curved vertical quad strips, frustum culled, edge-fade alpha, unspoofable chrome).
        sceneGraph.CollectVisibleNodes(_visibleScratch, halfFovDeg);
        var leftEdgeGlow = false;
        var rightEdgeGlow = false;

        // Detect off-axis compartments needing directional viewport-edge attention bloom.
        foreach (var comp in sceneGraph.State.Compartments.Values)
        {
            if (comp.AttentionUrgency != AttentionUrgency.None && sceneGraph.State.IsPersonaEnabled(comp.OwningPersonaId))
            {
                var g = sceneGraph.ComputeSlotGeometry(comp, halfFovDeg);
                if (g.OffAxisDirection < 0)
                {
                    leftEdgeGlow = true;
                }
                else if (g.OffAxisDirection > 0)
                {
                    rightEdgeGlow = true;
                }
            }
        }

        // Sort visible nodes deterministically by CompartmentId for bit-identical draw order.
        _visibleScratch.Sort(static (a, b) => a.CompartmentId.CompareTo(b.CompartmentId));

        // Bind the pre-baked curved soft-shadow mask texture once per frame (0 B allocs) if shadows are enabled.
        var curvedShadowTexId = -1;
        if (!theme.IsWcaGaaaHighContrast && _visibleScratch.Count > 0 &&
            !(sceneGraph.State.DeviceProfile == DeviceProfile.Phone && !sceneGraph.State.PhoneOverviewMode))
        {
            curvedShadowTexId = _texturesScratch.Count;
            _texturesScratch.Add(_curvedShadowTexture);
        }

        for (var i = 0; i < _visibleScratch.Count; i++)
        {
            var geom = _visibleScratch[i];
            if (!sceneGraph.State.Compartments.TryGetValue(geom.CompartmentId, out var node))
            {
                continue;
            }

            var effectiveAlpha = geom.EdgeFadeAlpha;
            if (!geom.IsPersonaEnabled)
            {
                effectiveAlpha *= 0.22f; // Faded translucent silhouette for filtered-off Personas.
            }
            else if (node.MigrationState == MigrationTransitState.MigratingInTransit)
            {
                effectiveAlpha *= 0.55f; // Subtly dimmed while migrating in transit.
            }

            // Build or fetch cached 2D surface + unspoofable compositor chrome texture.
            // Semantic / Structure Overlay is rendered strictly on the currently-focused window!
            var isFocusedCompartment = context.FocusedCompartmentId == node.CompartmentId;
            var texId = PrepareCompartmentTexture(
                node,
                theme,
                context.Accessibility,
                context.StructureOverlayActive && isFocusedCompartment,
                isFocusedCompartment,
                bufferTable);

            if (sceneGraph.State.DeviceProfile == DeviceProfile.Phone && !sceneGraph.State.PhoneOverviewMode)
            {
                // Full-frame single-compartment focus projection with subtle elevation shadow.
                var phoneRect = new RectF(16f, 24f, targetW - 32f, targetH - 48f);
                var phoneShadow = ComputeShadowRgba(theme, (byte)Math.Clamp((int)(46f * effectiveAlpha), 0, 255));
                _h3dc.AddDrawDropShadowQuad(phoneRect, cornerRadius: 10f, shadowRadius: 14f, offsetX: 0f, offsetY: 5f, phoneShadow);
                EmitTexturedQuad(phoneRect.X, phoneRect.Y, phoneRect.Width, phoneRect.Height, 0.50f, texId, effectiveAlpha);
            }
            else
            {
                // Curved 3D elevation drop shadow tessellated onto the exact same cylindrical surface as the compartment!
                if (curvedShadowTexId >= 0)
                {
                    var compShadow = ComputeShadowRgba(theme, (byte)Math.Clamp((int)(62f * effectiveAlpha), 0, 255));
                    if ((compShadow >> 24) > 0)
                    {
                        EmitCurvedCylinderShadowStrip(sceneGraph.State, geom, targetW, targetH, focalLen, curvedShadowTexId, compShadow);
                    }
                }

                EmitCurvedCylinderStrip(sceneGraph.State, geom, targetW, targetH, focalLen, texId, effectiveAlpha);
            }

            // Attention bloom (or lifted drag accent halo) around visible compartment border.
            if (sceneGraph.ActiveDragCompartmentId == node.CompartmentId)
            {
                var approxRect = ProjectSlotBoundingRect(sceneGraph.State, geom, targetW, targetH, focalLen);
                _h3dc.AddDrawBloomGlowQuad(approxRect, 10f, 8f, theme.AccentRgba);
            }
            else if (node.AttentionUrgency != AttentionUrgency.None && geom.IsPersonaEnabled)
            {
                var glowRgba = node.AttentionGlowOverrideRgba != 0
                    ? node.AttentionGlowOverrideRgba
                    : theme.AttentionGlowRgba;
                var approxRect = ProjectSlotBoundingRect(sceneGraph.State, geom, targetW, targetH, focalLen);
                _h3dc.AddDrawBloomGlowQuad(approxRect, 10f, 10f, glowRgba);
            }

            _drawOrderScratch.Add($"L1:Compartment:{node.CompartmentId}");
        }

        // LAYER 2: TransientSheetLayer (Notes, Log/Code/History, GuideOverlay < AttenuationCard, DragGhost).
        var sheetShadowRgba = ComputeShadowRgba(theme, baseAlpha: 56);
        for (var i = 0; i < sceneGraph.State.TransientSheets.Count; i++)
        {
            var sheet = sceneGraph.State.TransientSheets[i];
            if (!sheet.IsVisible)
            {
                continue;
            }

            var sb = sheet.ScreenBounds;
            var wellRect = TransientSheetChromeLayout.GetContentWellRect(sb);
            var closeLocal = TransientSheetChromeLayout.GetCloseButtonRect(sb);
            var closeScreen = new RectF(sb.X + closeLocal.X, sb.Y + closeLocal.Y, closeLocal.Width, closeLocal.Height);

            _h3dc.AddDrawDropShadowQuad(sb, cornerRadius: 8f, shadowRadius: 14f, offsetX: 0f, offsetY: 5f, sheetShadowRgba);
            _h3dc.AddDrawRoundedRectQuad(sb, cornerRadius: 8f, theme.ChromeSurfaceRgba);
            _h3dc.AddDrawRoundedRectQuad(wellRect, cornerRadius: 5f, theme.ContentWellRgba);

            // Rasterize live companion sheet Content Well directly inside Layer 2 painter's order
            // so overlapping sheets, Attenuation Cards, and Layer 3 HUD never bleed through one another.
            var sheetTexId = PrepareTransientSheetTexture(
                sheet,
                wellRect,
                theme,
                context.Accessibility.TextScale,
                context.StructureOverlayActive && context.FocusedTransientSheetId == sheet.SheetId);
            if (sheetTexId >= 0)
            {
                var sheetZ = MathF.Max(0.05f, 0.28f - (i * 0.002f));
                EmitTexturedQuad(wellRect.X, wellRect.Y, wellRect.Width, wellRect.Height, sheetZ, sheetTexId, alphaMul: 1f);
            }

            _h3dc.AddDrawRoundedRectOutline(sb, cornerRadius: 8f, thickness: theme.FrameBorderWidthPx, theme.BorderRgba);

            // Crisp sheet title in header bar + clickable rounded [X] close button in top-right!
            var titleRect = new RectF(sb.X + 12f, sb.Y + 4f, MathF.Max(20f, sb.Width - 46f), TransientSheetChromeLayout.HeaderHeightPx - 8f);
            EmitH3dcLeftAlignedTextRun(sheet.Title, titleRect, fontSizePx: 12f, theme.PrimaryTextRgba);
            _h3dc.AddDrawRoundedRectQuad(closeScreen, cornerRadius: 4f, theme.TactileButtonRgba);
            _h3dc.AddDrawRoundedRectOutline(closeScreen, cornerRadius: 4f, thickness: 1f, theme.BorderRgba);
            EmitHudCenteredLabel("X", closeScreen, fontSizePx: 10.5f, theme.PrimaryTextRgba);

            _drawOrderScratch.Add($"L2:Sheet:{sheet.Kind}:{sheet.SheetId}");
        }

        // Guide TransientOverlayCap coach-marks: strictly subordinate to CapabilityAttenuationCard!
        var renderedGuideOverlay = false;
        if (!context.AttenuationCardActive && context.GuideOverlays is { Count: > 0 })
        {
            for (var i = 0; i < context.GuideOverlays.Count; i++)
            {
                var ov = context.GuideOverlays[i];
                _h3dc.AddDrawBloomGlowQuad(ov.ScreenBounds, 6f, 6f, ov.HighlightRgba);
                _h3dc.AddDrawRoundedRectQuad(new RectF(ov.ScreenBounds.X, ov.ScreenBounds.Y, ov.ScreenBounds.Width, 20f), 6f, ov.HighlightRgba);
                _drawOrderScratch.Add($"L2:GuideOverlay:{ov.OverlayId}");
            }

            renderedGuideOverlay = true;
        }

        // Capability Attenuation Card: strictly TOP of Layer 2 (non-spoofable).
        var renderedAttenuation = false;
        if (context.AttenuationCardActive)
        {
            var r = context.AttenuationCardBounds ?? new RectF((targetW - 360f) * 0.5f, (targetH - 240f) * 0.5f, 360f, 240f);
            var wellRect = new RectF(r.X + 6f, r.Y + 28f, MathF.Max(0f, r.Width - 12f), MathF.Max(0f, r.Height - 34f));
            _h3dc.AddDrawDropShadowQuad(r, cornerRadius: 10f, shadowRadius: 18f, offsetX: 0f, offsetY: 6f, ComputeShadowRgba(theme, baseAlpha: 68));
            _h3dc.AddDrawRoundedRectQuad(r, cornerRadius: 10f, theme.ChromeSurfaceRgba);
            _h3dc.AddDrawRoundedRectQuad(wellRect, cornerRadius: 6f, theme.ContentWellRgba);
            _h3dc.AddDrawRoundedRectOutline(r, cornerRadius: 10f, thickness: MathF.Max(1.5f, theme.FrameBorderWidthPx), theme.AccentRgba);
            _drawOrderScratch.Add("L2:CapabilityAttenuationCard");
            renderedAttenuation = true;
        }

        if (context.ActiveDragGhostBounds is RectF ghost)
        {
            _h3dc.AddDrawRoundedRectQuad(ghost, cornerRadius: 6f, (theme.AccentRgba & 0x00FFFFFF) | 0xAA000000);
            _drawOrderScratch.Add("L2:DragGhost");
        }

        // LAYER 3: ViewportHudLayer (Edge attention bloom, left/right rotation arrows, Gallery switcher, virtual keyboard).
        if (leftEdgeGlow)
        {
            _h3dc.AddDrawBloomGlowQuad(new RectF(0f, 40f, 12f, targetH - 80f), 4f, 18f, theme.AttentionGlowRgba);
            _drawOrderScratch.Add("L3:LeftEdgeAttentionBloom");
        }

        if (rightEdgeGlow)
        {
            _h3dc.AddDrawBloomGlowQuad(new RectF(targetW - 12f, 40f, 12f, targetH - 80f), 4f, 18f, theme.AttentionGlowRgba);
            _drawOrderScratch.Add("L3:RightEdgeAttentionBloom");
        }

        // Polished Atelier rounded tactile left/right Gallery rotation pills with crisp '<' / '>' chevrons
        // and rounded top Gallery Switcher pill (zero per-frame heap allocations!).
        var hudShadow = ComputeShadowRgba(theme, baseAlpha: 40);
        var leftPill = new RectF(8f, (targetH * 0.5f) - 28f, 32f, 56f);
        var rightPill = new RectF(targetW - 40f, (targetH * 0.5f) - 28f, 32f, 56f);
        var switcherPill = new RectF((targetW * 0.5f) - 90f, 8f, 180f, 24f);

        EmitHudPill(leftPill, cornerRadius: 12f, theme, hudShadow);
        EmitHudPill(rightPill, cornerRadius: 12f, theme, hudShadow);
        EmitHudPill(switcherPill, cornerRadius: 12f, theme, hudShadow);

        EmitHudCenteredLabel("<", leftPill, fontSizePx: 18f, theme.PrimaryTextRgba);
        EmitHudCenteredLabel(">", rightPill, fontSizePx: 18f, theme.PrimaryTextRgba);
        EmitHudCenteredLabel(sceneGraph.State.Name, switcherPill, fontSizePx: 12f, theme.PrimaryTextRgba);

        if (context.CurrentUtcJulianDate is JulianDate utcJd)
        {
            var clockPill = Input.InputRouter.ComputeUtcClockPillRect(targetW);
            if (clockPill.Width > 0f)
            {
                Span<char> clockBuf = stackalloc char[48];
                if (CalendarFormatters.TryFormat(utcJd, sceneGraph.State.CalendarDisplay, clockBuf, out var clockChars))
                {
                    EmitHudPill(clockPill, cornerRadius: 12f, theme, hudShadow);
                    EmitHudCenteredLabel(clockBuf[..clockChars], clockPill, fontSizePx: 11f, theme.PrimaryTextRgba);
                }
            }
        }

        _drawOrderScratch.Add("L3:ViewportHud");

        if (context.VirtualKeyboardVisible)
        {
            var vkRect = new RectF(targetW * 0.15f, targetH - 120f, targetW * 0.70f, 112f);
            _h3dc.AddDrawDropShadowQuad(vkRect, cornerRadius: 10f, shadowRadius: 14f, offsetX: 0f, offsetY: -3f, hudShadow);
            _h3dc.AddDrawRoundedRectQuad(vkRect, cornerRadius: 10f, theme.ChromeSurfaceRgba);
            _h3dc.AddDrawRoundedRectOutline(vkRect, cornerRadius: 10f, thickness: theme.FrameBorderWidthPx, theme.BorderRgba);
            _drawOrderScratch.Add("L3:VirtualKeyboard");
        }

        // Execute deterministic software H3DC rasterizer with zero array copies.
        H3dcSoftwareRasterizer.Execute(
            _h3dc, _backBuffer, targetW, targetH, _strideBytes, _depthBuffer,
            CollectionsMarshal.AsSpan(_texturesScratch), _glyphAtlas);

        var hash = PresentIfConnected(display, bufferTable, dirtyRect, triggerVBlank);
        _lastLockState = VaultLockState.Unlocked;
        _lastRenderedGalleryRevision = sceneGraph.State.Revision;
        _lastContextHash = ComputeContextHash(context);
        _lastSceneContentHash = ComputeSceneContentHash(sceneGraph.State);

        return new RenderedFrameReport(
            targetW,
            targetH,
            VisibleCompartmentCount: _visibleScratch.Count,
            RenderedTriangles: _h3dc.IndexCount / 3,
            DirtyRect: dirtyRect,
            FramebufferSha256: hash,
            RenderedVaultUnlockOnly: false,
            RenderedGuideOverlay: renderedGuideOverlay,
            RenderedAttenuationCard: renderedAttenuation,
            LeftEdgeAttentionGlow: leftEdgeGlow,
            RightEdgeAttentionGlow: rightEdgeGlow,
            LayerDrawOrder: [.. _drawOrderScratch]);
    }

    /// <summary>
    /// Computes the curved cylindrical vertical quad strip tessellation:
    /// N_seg = clamp(ceil(angular_span_deg / 6°), 2, 12) -> <= 24 triangles per compartment.
    /// </summary>
    public static int ComputeCylinderStripSegments(float angularSpanDeg) =>
        Math.Clamp((int)MathF.Ceiling(angularSpanDeg / 6f), 2, 12);

    private void EmitCurvedCylinderStrip(
        GalleryState state,
        SlotCylinderGeometry geom,
        int targetW,
        int targetH,
        float focalLen,
        int texId,
        float alphaMul)
    {
        var segments = ComputeCylinderStripSegments(geom.AngularWidthDeg);
        var halfSpan = geom.AngularWidthDeg * 0.5f;
        var halfH = geom.HeightMeters * 0.5f;
        var topY = geom.CenterYMeters + halfH;
        var botY = geom.CenterYMeters - halfH;
        var radius = state.CylinderRadiusMeters;

        var vStart = _h3dc.VertexCount;
        var iStart = _h3dc.IndexCount;

        for (var s = 0; s <= segments; s++)
        {
            var u = s / (float)segments;
            var thetaDeg = geom.CenterThetaDeg - halfSpan + (u * geom.AngularWidthDeg);
            var relRad = (thetaDeg - state.YawOffsetDeg) * (MathF.PI / 180f);

            var wx = radius * MathF.Sin(relRad);
            var wz = -radius * MathF.Cos(relRad);
            var depth = MathF.Max(0.2f, -wz);
            var invW = 1f / depth;
            var ndcZ = Math.Clamp(0.45f + ((depth - 1.0f) * 0.08f), 0.35f, 0.80f);

            var sx = (targetW * 0.5f) + (wx * focalLen * invW);
            var syTop = (targetH * 0.5f) - (topY * focalLen * invW);
            var syBot = (targetH * 0.5f) - (botY * focalLen * invW);

            _h3dc.AppendVertex(new H3dcVertex(sx, syTop, ndcZ, invW, u, 0f, 0xFFFFFFFF));
            _h3dc.AppendVertex(new H3dcVertex(sx, syBot, ndcZ, invW, u, 1f, 0xFFFFFFFF));

            if (s > 0)
            {
                var p0 = vStart + ((s - 1) * 2);
                var p1 = p0 + 1;
                var c0 = vStart + (s * 2);
                var c1 = c0 + 1;
                _h3dc.AppendTriangleIndices(p0, c0, p1);
                _h3dc.AppendTriangleIndices(c0, c1, p1);
            }
        }

        _h3dc.AddDrawTexturedTriangles(
            vStart,
            _h3dc.VertexCount - vStart,
            iStart,
            _h3dc.IndexCount - iStart,
            texId,
            alphaMul);
    }

    /// <summary>
    /// Emits a curved 3D cylindrical drop-shadow strip behind a compartment, expanded proportionally to match
    /// the pre-baked rounded-rect shadow mask's inset margins so the shadow curves identically with its window.
    /// </summary>
    private void EmitCurvedCylinderShadowStrip(
        GalleryState state,
        SlotCylinderGeometry geom,
        int targetW,
        int targetH,
        float focalLen,
        int shadowTexId,
        uint shadowRgba)
    {
        var segments = ComputeCylinderStripSegments(geom.AngularWidthDeg);
        var padSpanRatio = CurvedShadowInsetX / (CurvedShadowTexW - (CurvedShadowInsetX * 2f));
        var padHeightRatio = CurvedShadowInsetY / (CurvedShadowTexH - (CurvedShadowInsetY * 2f));

        var shadowAngularW = geom.AngularWidthDeg * (1f + (padSpanRatio * 2f));
        var halfSpan = shadowAngularW * 0.5f;
        var shadowHeight = geom.HeightMeters * (1f + (padHeightRatio * 2f));
        var halfH = shadowHeight * 0.5f;
        var shadowDropY = -geom.HeightMeters * 0.024f;
        var topY = geom.CenterYMeters + shadowDropY + halfH;
        var botY = geom.CenterYMeters + shadowDropY - halfH;
        var radius = state.CylinderRadiusMeters;

        var vStart = _h3dc.VertexCount;
        var iStart = _h3dc.IndexCount;

        for (var s = 0; s <= segments; s++)
        {
            var u = s / (float)segments;
            var thetaDeg = geom.CenterThetaDeg - halfSpan + (u * shadowAngularW);
            var relRad = (thetaDeg - state.YawOffsetDeg) * (MathF.PI / 180f);

            var wx = radius * MathF.Sin(relRad);
            var wz = -radius * MathF.Cos(relRad);
            var depth = MathF.Max(0.2f, -wz);
            var invW = 1f / depth;
            // Slightly deeper Z than the compartment so the compartment paints cleanly over the shadow interior.
            var ndcZ = Math.Clamp(0.45f + ((depth - 1.0f) * 0.08f) + 0.004f, 0.354f, 0.808f);

            var sx = (targetW * 0.5f) + (wx * focalLen * invW);
            var syTop = (targetH * 0.5f) - (topY * focalLen * invW);
            var syBot = (targetH * 0.5f) - (botY * focalLen * invW);

            _h3dc.AppendVertex(new H3dcVertex(sx, syTop, ndcZ, invW, u, 0f, shadowRgba));
            _h3dc.AppendVertex(new H3dcVertex(sx, syBot, ndcZ, invW, u, 1f, shadowRgba));

            if (s > 0)
            {
                var p0 = vStart + ((s - 1) * 2);
                var p1 = p0 + 1;
                var c0 = vStart + (s * 2);
                var c1 = c0 + 1;
                _h3dc.AppendTriangleIndices(p0, c0, p1);
                _h3dc.AppendTriangleIndices(c0, c1, p1);
            }
        }

        _h3dc.AddDrawTexturedTriangles(
            vStart,
            _h3dc.VertexCount - vStart,
            iStart,
            _h3dc.IndexCount - iStart,
            shadowTexId,
            alphaMul: 1f);
    }

    private static H3dcTextureView BuildCurvedShadowTexture()
    {
        var pixels = new byte[CurvedShadowTexW * CurvedShadowTexH * 4];
        var cx = CurvedShadowTexW * 0.5f;
        var cy = CurvedShadowTexH * 0.5f;
        var cardW = CurvedShadowTexW - (CurvedShadowInsetX * 2f);
        var cardH = CurvedShadowTexH - (CurvedShadowInsetY * 2f);
        const float cornerR = 6f;
        var innerW = MathF.Max(0f, (cardW * 0.5f) - cornerR);
        var innerH = MathF.Max(0f, (cardH * 0.5f) - cornerR);
        var blur = MathF.Min(CurvedShadowInsetX, CurvedShadowInsetY);

        for (var y = 0; y < CurvedShadowTexH; y++)
        {
            var py = y + 0.5f;
            var row = y * CurvedShadowTexW * 4;
            for (var x = 0; x < CurvedShadowTexW; x++)
            {
                var px = x + 0.5f;
                var sd = Surface2DRasterizer.SdRoundedBox(px, py, cx, cy, innerW, innerH, cornerR);
                byte alpha;
                if (sd <= 0f)
                {
                    alpha = 255;
                }
                else if (sd >= blur)
                {
                    alpha = 0;
                }
                else
                {
                    var t = sd / blur;
                    var inv = 1f - t;
                    var falloff = inv * inv * (3f - (2f * inv));
                    alpha = (byte)Math.Clamp((int)MathF.Round(255f * falloff), 0, 255);
                }

                var off = row + (x * 4);
                pixels[off] = 255;
                pixels[off + 1] = 255;
                pixels[off + 2] = 255;
                pixels[off + 3] = alpha;
            }
        }

        return new H3dcTextureView(CurvedShadowTexW, CurvedShadowTexH, CurvedShadowTexW * 4, pixels);
    }

    private int PrepareTransientSheetTexture(
        TransientSheetNode sheet,
        RectF wellRect,
        ThemeTokenSet theme,
        float textScale,
        bool structureOverlayActive)
    {
        if (sheet.SurfaceCommandBytes.IsEmpty)
        {
            return -1;
        }

        var ww = Math.Clamp((int)MathF.Floor(wellRect.Width), 0, 1280);
        var wh = Math.Clamp((int)MathF.Floor(wellRect.Height), 0, 960);
        if (ww < 16 || wh < 16)
        {
            return -1;
        }

        var visualFlags = structureOverlayActive ? 1U : 0U;
        if (!_sheetSurfaceCache.TryGetValue(sheet.SheetId, out var cached) || cached.Width != ww || cached.Height != wh)
        {
            if (cached is not null)
            {
                CryptographicOperations.ZeroMemory(cached.Pixels);
            }

            cached = new CachedSurfaceTexture(ww, wh);
            _sheetSurfaceCache[sheet.SheetId] = cached;
        }

        var needsRebuild =
            cached.CachedRevision != sheet.SurfaceRevision ||
            cached.CachedTheme != theme.Kind ||
            MathF.Abs(cached.CachedTextScale - textScale) > 1e-4f ||
            cached.CachedVisualFlags != visualFlags;

        if (needsRebuild)
        {
            Array.Clear(cached.Pixels);
            var ras = Surface2DRasterizer.Rasterize(
                sheet.SurfaceCommandBytes.Span,
                cached.Pixels,
                ww,
                wh,
                theme,
                _glyphAtlas,
                textScale,
                structureOverlayActive);

            if (!ras.Succeeded)
            {
                Array.Clear(cached.Pixels);
                return -1;
            }

            cached.CachedRevision = sheet.SurfaceRevision;
            cached.CachedTheme = theme.Kind;
            cached.CachedTextScale = textScale;
            cached.CachedVisualFlags = visualFlags;
        }

        var texId = _texturesScratch.Count;
        _texturesScratch.Add(new H3dcTextureView(cached.Width, cached.Height, cached.Width * 4, cached.Pixels));
        return texId;
    }

    private void EmitH3dcLeftAlignedTextRun(string text, RectF box, float fontSizePx, uint rgba)
    {
        if (string.IsNullOrEmpty(text) || box.Width <= 4f)
        {
            return;
        }

        var font = _glyphAtlas.Font;
        var scale = fontSizePx / font.Header.UnitsPerEm;
        var capMetric = font.GetMetric(font.LookupGlyph('H'));
        var capHeightPx = capMetric.MaxY > 0 ? capMetric.MaxY * scale : font.Header.Ascender * scale * 0.7f;
        var baselineY = box.Y + (box.Height * 0.5f) + (capHeightPx * 0.5f);

        var penX = box.X;
        var maxX = box.Right;
        var qStart = _h3dc.MsdfQuadCount;
        var emitted = 0;

        for (var i = 0; i < text.Length; i++)
        {
            var gid = font.LookupGlyph(text[i]);
            var metric = font.GetMetric(gid);
            var adv = metric.AdvanceWidth * scale;
            if (penX + adv > maxX)
            {
                break;
            }

            var tile = _glyphAtlas.GetOrRasterize(gid);
            if (tile.HasInk)
            {
                var bboxW = metric.MaxX - metric.MinX;
                var bboxH = metric.MaxY - metric.MinY;
                var padDesign = MathF.Max(bboxW, bboxH) * HvgfGlyphAtlas.TilePadRatio;
                var gw = MathF.Max(1f, (bboxW + (padDesign * 2f)) * scale);
                var gh = MathF.Max(1f, (bboxH + (padDesign * 2f)) * scale);
                var gx = penX + ((metric.MinX - padDesign) * scale);
                var gy = baselineY - ((metric.MaxY + padDesign) * scale);
                _h3dc.AppendMsdfQuad(new H3dcMsdfQuad(gx, gy, gw, gh, gid, rgba));
                emitted++;
            }

            penX += adv;
        }

        if (emitted > 0)
        {
            var pxRange = Math.Clamp(fontSizePx * 0.35f, 2.5f, 8.0f);
            _h3dc.AddDrawMsdfGlyphQuads(qStart, emitted, pxRange, rgba);
        }
    }

    private static RectF ProjectSlotBoundingRect(GalleryState state, SlotCylinderGeometry geom, int w, int h, float focalLen)
    {
        var depth = MathF.Max(0.2f, -geom.CenterPosition3D.Z);
        var invW = 1f / depth;
        var halfArcM = state.CylinderRadiusMeters * (geom.AngularWidthDeg * 0.5f * (MathF.PI / 180f));
        var halfHM = geom.HeightMeters * 0.5f;
        var cx = (w * 0.5f) + (geom.CenterPosition3D.X * focalLen * invW);
        var cy = (h * 0.5f) - (geom.CenterPosition3D.Y * focalLen * invW);
        var rw = halfArcM * 2f * focalLen * invW;
        var rh = halfHM * 2f * focalLen * invW;
        return new RectF(cx - (rw * 0.5f), cy - (rh * 0.5f), rw, rh);
    }

    private int PrepareCompartmentTexture(
        CompartmentNode node,
        ThemeTokenSet theme,
        AccessibilitySettings accessibility,
        bool structureOverlayActive,
        bool isFocused,
        BufferCapTable? bufferTable)
    {
        // Cap texture resolution cleanly up to 560x374 for crisp Noto HVGF text & mipmapped minification.
        var (texW, texH) = CompartmentChromeLayout.ComputeClampedTextureSize(node.SurfaceWidthPx, node.SurfaceHeightPx);
        var headerH = CompartmentChromeLayout.DefaultHeaderHeightPx;

        if (!_surfaceCache.TryGetValue(node.CompartmentId, out var cached) ||
            cached.Width != texW || cached.Height != texH)
        {
            if (cached is not null)
            {
                CryptographicOperations.ZeroMemory(cached.Pixels);
                CryptographicOperations.ZeroMemory(cached.Mip1Pixels);
                CryptographicOperations.ZeroMemory(cached.Mip2Pixels);
            }

            cached = new CachedSurfaceTexture(texW, texH);
            _surfaceCache[node.CompartmentId] = cached;
        }

        var visualFlags = (structureOverlayActive ? 1u : 0u)
            | (isFocused ? 2u : 0u)
            | (node.IsIdleGrayedOut ? 4u : 0u)
            | (node.NotificationDrawerOpen ? 8u : 0u)
            | ((uint)node.MigrationState << 4)
            | ((uint)node.AttentionUrgency << 8);

        var needsRebuild = cached.CachedRevision != node.SurfaceRevision
            || cached.CachedVisualFlags != visualFlags
            || MathF.Abs(cached.CachedTextScale - accessibility.TextScale) > 1e-4f
            || cached.CachedTheme != theme.Kind
            || node.PixelSurfaceCap.HasValue;

        if (needsRebuild)
        {
            var span = cached.Pixels.AsSpan();
            span.Clear();
            var fullClip = new RectF(0f, 0f, texW, texH);
            // 1 px transparent outer gutter gives free bilinear silhouette AA along tilted 3D cylinder edges.
            var cardRect = new RectF(1f, 1f, texW - 2f, texH - 2f);
            var cornerRadius = MathF.Min(10f, MathF.Min(cardRect.Width, cardRect.Height) * 0.12f);

            // 1. Base Content Well background inside the rounded compartment silhouette.
            Surface2DRasterizer.DrawFilledRect(span, texW, texH, cardRect, cornerRadius, theme.ContentWellRgba, fullClip);

            // 2. Content surface strictly clipped to Content Well [2..texW-2, headerH..texH-2]!
            var wellW = texW - 4;
            var wellH = texH - headerH - 2;
            if (node.PixelSurfaceCap is BufferCap pixCap && bufferTable is not null &&
                bufferTable.TryGetComputeSpan(pixCap, requireWrite: false, out var pixSpan, out _))
            {
                CopyClippedPixelSurface(span, texW, texH, 2, headerH, wellW, wellH, pixSpan, (int)node.PixelSurfaceStrideBytes);
            }
            else if (!node.SurfaceCommandBytes.IsEmpty)
            {
                // Rasterize compartment commands into reusable scratch buffer (zero per-rebuild LOH allocations!).
                var neededWellBytes = wellW * wellH * 4;
                if (_wellScratchBuffer.Length < neededWellBytes)
                {
                    CryptographicOperations.ZeroMemory(_wellScratchBuffer);
                    _wellScratchBuffer = new byte[neededWellBytes];
                }

                var wellScratch = _wellScratchBuffer.AsSpan(0, neededWellBytes);
                wellScratch.Clear();
                var res = Surface2DRasterizer.Rasterize(
                    node.SurfaceCommandBytes.Span,
                    wellScratch,
                    wellW,
                    wellH,
                    theme,
                    _glyphAtlas,
                    accessibility.TextScale,
                    structureOverlayActive);

                if (res.Succeeded)
                {
                    cached.StructureBoxes = res.Value;
                    BlitSubBuffer(span, texW, 2, headerH, wellScratch, wellW, wellH);
                }
            }

            // 3. Unspoofable Atelier Compositor Chrome (painted AFTER content so compartment can NEVER overwrite chrome!).
            Surface2DRasterizer.DrawFilledRect(span, texW, texH, new RectF(1f, 1f, texW - 2f, headerH - 1f), 0f, theme.ChromeSurfaceRgba, fullClip);
            // Subtle 1 px top highlight & clean divider rule separating chrome header from Content Well.
            var topHighlightRgba = (theme.ChromeBevelLightRgba & 0x00FFFFFFu) | 0xA8000000u;
            var dividerRgba = (theme.BorderRgba & 0x00FFFFFFu) | 0x99000000u;
            Surface2DRasterizer.DrawFilledRect(span, texW, texH, new RectF(2f, 2f, texW - 4f, 1f), 0f, topHighlightRgba, fullClip);
            Surface2DRasterizer.DrawFilledRect(span, texW, texH, new RectF(2f, headerH - 1f, texW - 4f, 1f), 0f, dividerRgba, fullClip);

            // Crisp rounded Owning Persona accent pill on left of header (shared canonical geometry with InputRouter!).
            var chrome = CompartmentChromeLayout.ComputeHeaderMetrics(texW, texH, headerH);
            var personaAccent = ComputePersonaAccentRgba(node.OwningPersonaId);
            Surface2DRasterizer.DrawFilledRect(span, texW, texH, chrome.PersonaBadge, 4f, personaAccent, fullClip);
            Surface2DRasterizer.DrawRectOutline(span, texW, texH, chrome.PersonaBadge, 1f, (theme.ChromeBevelLightRgba & 0x00FFFFFFu) | 0x88000000u, fullClip, 4f);

            // Clean rounded companion trigger pills (Notes, Log, Code, History) on right of header.
            DrawHeaderCompanionTriggers(span, texW, texH, chrome, theme, fullClip);

            // Sliding Notification Drawer clipped inside bottom of frame.
            if (node.NotificationDrawerOpen)
            {
                var drawerH = Math.Min(36, texH / 3);
                Surface2DRasterizer.DrawFilledRect(span, texW, texH, new RectF(2f, texH - drawerH - 2, texW - 4, drawerH), 0f, theme.ChromeSurfaceRgba, fullClip);
                Surface2DRasterizer.DrawFilledRect(span, texW, texH, new RectF(2f, texH - drawerH - 2, texW - 4, 2f), 0f, theme.AttentionGlowRgba, fullClip);
            }

            // Idle unfocused gray-out veil or migrating-in-transit dimming veil.
            if (node.IsIdleGrayedOut)
            {
                Surface2DRasterizer.DrawFilledRect(span, texW, texH, cardRect, cornerRadius, theme.IdleVeilRgba, fullClip);
            }
            else if (node.MigrationState == MigrationTransitState.MigratingInTransit)
            {
                Surface2DRasterizer.DrawFilledRect(span, texW, texH, cardRect, cornerRadius, theme.TransitVeilRgba, fullClip);
            }

            // Analytical 1 px anti-aliased rounded outer silhouette mask (alpha=0 outside rounded corners & 1px gutter).
            Surface2DRasterizer.ApplyRoundedCornerMask(span, texW, texH, cardRect, cornerRadius);

            // Crisp rounded frame border (accented when focused).
            var borderColor = isFocused ? theme.AccentRgba : theme.BorderRgba;
            Surface2DRasterizer.DrawRectOutline(span, texW, texH, cardRect, theme.FrameBorderWidthPx, borderColor, fullClip, cornerRadius);

            // Precompute 2x and 4x box-filtered mipmap chain once per rebuild (0 B per-frame allocs!).
            cached.RebuildMipmaps();

            cached.CachedRevision = node.SurfaceRevision;
            cached.CachedVisualFlags = visualFlags;
            cached.CachedTextScale = accessibility.TextScale;
            cached.CachedTheme = theme.Kind;
        }

        var id = _texturesScratch.Count;
        _texturesScratch.Add(cached.ToTextureView());
        return id;
    }

    private void DrawVaultUnlockCardText(float cardX, float cardY, float cardW, float cardH, int targetW, int targetH, ThemeTokenSet theme)
    {
        if (cardW < 120f || cardH < 90f)
        {
            return;
        }

        var cw = Math.Min((int)cardW, targetW);
        var ch = Math.Min((int)cardH, targetH);
        var needed = cw * ch * 4;
        if (_wellScratchBuffer.Length < needed)
        {
            CryptographicOperations.ZeroMemory(_wellScratchBuffer);
            _wellScratchBuffer = new byte[needed];
        }

        var scratch = _wellScratchBuffer.AsSpan(0, needed);
        scratch.Clear();

        var font = _glyphAtlas.Font;
        var builder = new SurfaceCommandBuilder();

        // Title & prompt cleanly positioned in the top header area [0..70), well above the passphrase box at y=70.
        var titleOriginY = HvgfTextLayoutEngine.ComputeTopAlignedOriginY(font, capTopY: 18f, fontSizePx: 16f);
        var titleBlocks = new SemanticTextBlock[] { new("HermjollOS Vault Locked", 1, 0, "Title") };
        var titleLayout = HvgfTextLayoutEngine.LayoutSemanticBlocks(
            font, titleBlocks, originX: 20f, originY: titleOriginY, maxWidthPx: cardW - 40f, fontSizePx: 16f);
        AppendGlyphRun(builder, font.FontHash, 20f, titleOriginY, 16f, theme.PrimaryTextRgba, titleLayout);

        var promptOriginY = HvgfTextLayoutEngine.ComputeTopAlignedOriginY(font, capTopY: 42f, fontSizePx: 12.5f);
        var promptBlocks = new SemanticTextBlock[] { new("Enter passphrase in top bar or press Enter", 2, 1, "Prompt") };
        var promptLayout = HvgfTextLayoutEngine.LayoutSemanticBlocks(
            font, promptBlocks, originX: 20f, originY: promptOriginY, maxWidthPx: cardW - 40f, fontSizePx: 12.5f);
        AppendGlyphRun(builder, font.FontHash, 20f, promptOriginY, 12.5f, theme.SecondaryTextRgba, promptLayout);

        // Subtle placeholder hint vertically centered inside the passphrase input well [20..cardW-20, 70..102].
        var fieldOriginY = HvgfTextLayoutEngine.ComputeCenteredOriginY(font, boxY: 70f, boxHeight: 32f, fontSizePx: 12.5f);
        var fieldBlocks = new SemanticTextBlock[] { new("••••••••  (passphrase in top bar)", 3, 1, "InputHint") };
        var fieldLayout = HvgfTextLayoutEngine.LayoutSemanticBlocks(
            font, fieldBlocks, originX: 30f, originY: fieldOriginY, maxWidthPx: cardW - 60f, fontSizePx: 12.5f);
        AppendGlyphRun(builder, font.FontHash, 30f, fieldOriginY, 12.5f, theme.SecondaryTextRgba, fieldLayout);

        // Button label horizontally & vertically centered inside the Unlock button [20..cardW-20, 124..158].
        var btnOriginY = HvgfTextLayoutEngine.ComputeCenteredOriginY(font, boxY: 124f, boxHeight: 34f, fontSizePx: 13.5f);
        var btnBlocks = new SemanticTextBlock[] { new("Unlock Device Vault (Argon2id)", 4, 1, "Btn") };
        var btnMeasure = HvgfTextLayoutEngine.LayoutSemanticBlocks(
            font, btnBlocks, originX: 0f, originY: btnOriginY, maxWidthPx: cardW - 40f, fontSizePx: 13.5f);
        var btnTextX = MathF.Max(20f, 20f + ((cardW - 40f - btnMeasure.TotalWidth) * 0.5f));
        var btnLayout = HvgfTextLayoutEngine.LayoutSemanticBlocks(
            font, btnBlocks, originX: btnTextX, originY: btnOriginY, maxWidthPx: cardW - 40f, fontSizePx: 13.5f);
        AppendGlyphRun(builder, font.FontHash, btnTextX, btnOriginY, 13.5f, 0xFFFFFFFFu, btnLayout);

        var ras = Surface2DRasterizer.Rasterize(
            builder.ToArray(),
            scratch,
            cw,
            ch,
            theme,
            _glyphAtlas,
            1f,
            false);
        if (!ras.Succeeded)
        {
            return;
        }

        var dstX = Math.Clamp((int)cardX, 0, targetW - cw);
        var dstY = Math.Clamp((int)cardY, 0, targetH - ch);
        for (var y = 0; y < ch; y++)
        {
            var srcRow = y * cw * 4;
            var dstRow = ((dstY + y) * _strideBytes) + (dstX * 4);
            for (var x = 0; x < cw; x++)
            {
                var sa = scratch[srcRow + (x * 4) + 3];
                if (sa == 0)
                {
                    continue;
                }

                var sr = scratch[srcRow + (x * 4)];
                var sg = scratch[srcRow + (x * 4) + 1];
                var sb = scratch[srcRow + (x * 4) + 2];
                Surface2DRasterizer.BlendPixel(_backBuffer, dstRow + (x * 4), sr, sg, sb, sa);
            }
        }
    }

    private static void AppendGlyphRun(
        SurfaceCommandBuilder builder,
        ContentHash fontHash,
        float originX,
        float originY,
        float sizePx,
        uint rgba,
        TextLayoutResult layout)
    {
        if (layout.Glyphs.Length == 0)
        {
            return;
        }

        var spans = new (uint GlyphId, float Dx, float Dy)[layout.Glyphs.Length];
        for (var i = 0; i < layout.Glyphs.Length; i++)
        {
            var g = layout.Glyphs[i];
            spans[i] = (g.GlyphId, g.X - originX, g.Y - originY);
        }

        builder.DrawGlyphRun(fontHash, originX, originY, sizePx, rgba, 0, spans);
    }

    private void EmitSolidQuad(float x, float y, float w, float h, float z, uint rgba)
    {
        var v0 = _h3dc.AppendVertex(new H3dcVertex(x, y, z, 1f, 0f, 0f, rgba));
        var v1 = _h3dc.AppendVertex(new H3dcVertex(x + w, y, z, 1f, 1f, 0f, rgba));
        var v2 = _h3dc.AppendVertex(new H3dcVertex(x + w, y + h, z, 1f, 1f, 1f, rgba));
        var v3 = _h3dc.AppendVertex(new H3dcVertex(x, y + h, z, 1f, 0f, 1f, rgba));
        var iStart = _h3dc.AppendTriangleIndices(v0, v1, v2);
        _h3dc.AppendTriangleIndices(v0, v2, v3);
        _h3dc.AddDrawTexturedTriangles(v0, 4, iStart, 6, textureId: -1, alphaMul: 1f);
    }

    private void EmitTexturedQuad(float x, float y, float w, float h, float z, int texId, float alphaMul)
    {
        var v0 = _h3dc.AppendVertex(new H3dcVertex(x, y, z, 1f, 0f, 0f, 0xFFFFFFFF));
        var v1 = _h3dc.AppendVertex(new H3dcVertex(x + w, y, z, 1f, 1f, 0f, 0xFFFFFFFF));
        var v2 = _h3dc.AppendVertex(new H3dcVertex(x + w, y + h, z, 1f, 1f, 1f, 0xFFFFFFFF));
        var v3 = _h3dc.AppendVertex(new H3dcVertex(x, y + h, z, 1f, 0f, 1f, 0xFFFFFFFF));
        var iStart = _h3dc.AppendTriangleIndices(v0, v1, v2);
        _h3dc.AppendTriangleIndices(v0, v2, v3);
        _h3dc.AddDrawTexturedTriangles(v0, 4, iStart, 6, texId, alphaMul);
    }

    private DirtyRect ComputeDirtyRect(GallerySceneGraph sceneGraph, CompositorFrameContext context, int w, int h)
    {
        var ctxHash = ComputeContextHash(context);
        var contentHash = ComputeSceneContentHash(sceneGraph.State);
        if (_lastLockState != context.VaultLockState ||
            _lastRenderedGalleryRevision == 0 ||
            _lastRenderedGalleryRevision != sceneGraph.State.Revision ||
            _lastContextHash != ctxHash ||
            _lastSceneContentHash != contentHash)
        {
            return new DirtyRect(0, 0, (uint)w, (uint)h);
        }

        // Incremental dirty region when scene revision, compartment visual states, and context did not change.
        var partialW = (uint)Math.Max(1, w / 4);
        var partialH = (uint)Math.Max(1, h / 4);
        return new DirtyRect(0, 0, partialW, partialH);
    }

    private static int ComputeContextHash(CompositorFrameContext context)
    {
        var hc = new HashCode();
        hc.Add(context.Theme.Kind);
        hc.Add(context.Accessibility);
        hc.Add(context.StructureOverlayActive);
        hc.Add(context.VirtualKeyboardVisible);
        hc.Add(context.AttenuationCardActive);
        hc.Add(context.AttenuationCardBounds);
        hc.Add(context.ActiveDragGhostBounds);
        hc.Add(context.FocusedCompartmentId);
        hc.Add(context.FocusedTransientSheetId);
        hc.Add(context.HorizontalFovDeg);
        if (context.CurrentUtcJulianDate is JulianDate hashJd)
        {
            hc.Add(hashJd.JulianDayNumber);
            hc.Add(hashJd.DayFractionNs / JulianDate.NanosecondsPerSecond);
        }
        if (context.GuideOverlays is { Count: > 0 } overlays)
        {
            hc.Add(overlays.Count);
            for (var i = 0; i < overlays.Count; i++)
            {
                hc.Add(overlays[i].OverlayId);
                hc.Add(overlays[i].ScreenBounds);
                hc.Add(overlays[i].HighlightRgba);
            }
        }

        return hc.ToHashCode();
    }

    private static int ComputeSceneContentHash(GalleryState state)
    {
        var hc = new HashCode();
        hc.Add(state.CameraYOffsetMeters);
        hc.Add(state.CalendarDisplay);
        hc.Add(state.Compartments.Count);
        foreach (var node in state.Compartments.Values)
        {
            hc.Add(node.CompartmentId);
            hc.Add(node.SurfaceRevision);
            hc.Add(node.NotificationDrawerOpen);
            hc.Add(node.AttentionUrgency);
            hc.Add(node.AttentionGlowOverrideRgba);
            hc.Add(node.IsIdleGrayedOut);
            hc.Add(node.MigrationState);
            hc.Add(node.PixelSurfaceCap.HasValue);
        }

        hc.Add(state.TransientSheets.Count);
        for (var i = 0; i < state.TransientSheets.Count; i++)
        {
            var sheet = state.TransientSheets[i];
            hc.Add(sheet.SheetId);
            hc.Add(sheet.IsVisible);
            hc.Add(sheet.SurfaceRevision);
            hc.Add(sheet.ScreenBounds);
        }

        return hc.ToHashCode();
    }

    private ContentHash PresentIfConnected(
        DisplayEdgeActor? display,
        BufferCapTable? bufferTable,
        DirtyRect dirtyRect,
        bool triggerVBlank)
    {
        if (display is null || bufferTable is null)
        {
            return ContentHash.ComputeSha256(_backBuffer);
        }

        var mode = display.ActiveMode;
        var cap = AcquireReusableDisplayBuffer(display, bufferTable, mode);
        if (cap is BufferCap bufCap &&
            bufferTable.TryWriteComputeBytes(bufCap, 0, _backBuffer, out _))
        {
            var presentReq = new PresentBufferRequest(
                bufCap,
                mode.Width,
                mode.Height,
                mode.StrideBytes,
                mode.PixelFormat,
                PresentMode.Mailbox,
                HasDirtyRect: (display.Features & DisplayFeatures.DirtyRect) != 0,
                DirtyRect: dirtyRect);

            display.HandleMessage(new EdgeIoRequest(
                ActorId: display.ActorId,
                EdgeTileId: display.EdgeTileId,
                RequestSequence: 0,
                SenderId: 0,
                CommandOrTag: DisplayCommandIds.PresentBuffer,
                Argument: 0,
                Payload: presentReq.Encode()));

            if (triggerVBlank)
            {
                display.TriggerVBlank();
            }

            return display.ComputeFrontBufferSha256();
        }

        return ContentHash.ComputeSha256(_backBuffer);
    }

    private BufferCap? AcquireReusableDisplayBuffer(DisplayEdgeActor display, BufferCapTable bufferTable, DisplayMode mode)
    {
        ref var slot = ref (_useBufferA ? ref _displayBufferA : ref _displayBufferB);
        _useBufferA = !_useBufferA;

        var neededBytes = (ulong)mode.StrideBytes * mode.Height;
        if (slot is BufferCap existing &&
            existing.ByteLength >= neededBytes &&
            bufferTable.TryGetOwnership(existing, out var owner) &&
            owner == BufferOwnership.ComputeOwned)
        {
            return existing;
        }

        var allocReq = new AllocFramebufferRequest(mode.Width, mode.Height, mode.PixelFormat);
        var resp = display.HandleMessage(new EdgeIoRequest(
            ActorId: display.ActorId,
            EdgeTileId: display.EdgeTileId,
            RequestSequence: 0,
            SenderId: 0,
            CommandOrTag: DisplayCommandIds.AllocFramebuffer,
            Argument: 0,
            Payload: allocReq.Encode()));

        if (resp.Succeeded && BufferCap.TryReadFrom(resp.PayloadBytes.Span, out var newCap))
        {
            slot = newCap;
            return newCap;
        }

        return null;
    }

    private static void CopyClippedPixelSurface(
        Span<byte> dst, int dstW, int dstH, int dstX, int dstY, int copyW, int copyH,
        ReadOnlySpan<byte> src, int srcStride)
    {
        if (srcStride <= 0)
        {
            return;
        }

        var maxRows = Math.Min(copyH, Math.Min(dstH - dstY, src.Length / srcStride));
        var maxCols = Math.Min(copyW, Math.Min(dstW - dstX, srcStride / 4));
        for (var y = 0; y < maxRows; y++)
        {
            var sOff = y * srcStride;
            var dOff = ((dstY + y) * dstW + dstX) * 4;
            src.Slice(sOff, maxCols * 4).CopyTo(dst.Slice(dOff, maxCols * 4));
        }
    }

    private static void BlitSubBuffer(Span<byte> dst, int dstW, int dstX, int dstY, ReadOnlySpan<byte> src, int srcW, int srcH)
    {
        for (var y = 0; y < srcH; y++)
        {
            var sOff = y * srcW * 4;
            var dOff = ((dstY + y) * dstW + dstX) * 4;
            src.Slice(sOff, srcW * 4).CopyTo(dst.Slice(dOff, srcW * 4));
        }
    }

    private static uint ComputeShadowRgba(ThemeTokenSet theme, byte baseAlpha)
    {
        if (theme.IsWcaGaaaHighContrast)
        {
            return 0u;
        }

        // Warm charcoal shadow on LightAtelier; deep ink shadow on DarkDrafting.
        var (r, g, b) = theme.Kind == ThemeKind.LightAtelier
            ? ((byte)28, (byte)24, (byte)20)
            : ((byte)4, (byte)6, (byte)10);
        return ((uint)baseAlpha << 24) | ((uint)b << 16) | ((uint)g << 8) | r;
    }

    private void EmitHudPill(RectF rect, float cornerRadius, ThemeTokenSet theme, uint shadowRgba)
    {
        _h3dc.AddDrawDropShadowQuad(rect, cornerRadius, shadowRadius: 10f, offsetX: 0f, offsetY: 3f, shadowRgba);
        _h3dc.AddDrawRoundedRectQuad(rect, cornerRadius, theme.TactileButtonRgba);
        _h3dc.AddDrawRoundedRectOutline(rect, cornerRadius, thickness: 1f, theme.BorderRgba);
    }

    private void EmitHudCenteredLabel(string text, RectF box, float fontSizePx, uint rgba) =>
        EmitHudCenteredLabel(text.AsSpan(), box, fontSizePx, rgba);

    private void EmitHudCenteredLabel(ReadOnlySpan<char> text, RectF box, float fontSizePx, uint rgba)
    {
        if (text.IsEmpty || box.Width <= 4f || box.Height <= 4f)
        {
            return;
        }

        var font = _glyphAtlas.Font;
        var scale = fontSizePx / font.Header.UnitsPerEm;
        var capMetric = font.GetMetric(font.LookupGlyph('H'));
        var capHeightPx = capMetric.MaxY > 0 ? capMetric.MaxY * scale : font.Header.Ascender * scale * 0.7f;
        var baselineY = box.Y + (box.Height * 0.5f) + (capHeightPx * 0.5f);

        var maxChars = Math.Min(text.Length, 40);
        var totalAdv = 0f;
        for (var i = 0; i < maxChars; i++)
        {
            var gid = font.LookupGlyph(text[i]);
            totalAdv += font.GetMetric(gid).AdvanceWidth * scale;
        }

        var penX = box.X + MathF.Max(4f, (box.Width - totalAdv) * 0.5f);
        var maxRight = box.Right - 4f;
        var qStart = _h3dc.MsdfQuadCount;
        var emitted = 0;

        for (var i = 0; i < maxChars; i++)
        {
            var gid = font.LookupGlyph(text[i]);
            var metric = font.GetMetric(gid);
            var adv = metric.AdvanceWidth * scale;
            if (penX + adv > maxRight + 2f && emitted > 0)
            {
                break;
            }

            var bboxW = metric.MaxX - metric.MinX;
            var bboxH = metric.MaxY - metric.MinY;
            if (bboxW > 0 && bboxH > 0)
            {
                var padDesign = MathF.Max(bboxW, bboxH) * HvgfGlyphAtlas.TilePadRatio;
                var gw = MathF.Max(1f, (bboxW + (padDesign * 2f)) * scale);
                var gh = MathF.Max(1f, (bboxH + (padDesign * 2f)) * scale);
                var gx = penX + ((metric.MinX - padDesign) * scale);
                var gy = baselineY - ((metric.MaxY + padDesign) * scale);
                _h3dc.AppendMsdfQuad(new H3dcMsdfQuad(gx, gy, gw, gh, gid, rgba));
                emitted++;
            }

            penX += adv;
        }

        if (emitted > 0)
        {
            var pxRange = Math.Clamp(fontSizePx * 0.35f, 2.5f, 8.0f);
            _h3dc.AddDrawMsdfGlyphQuads(qStart, emitted, pxRange, rgba);
        }
    }

    private void DrawHeaderCompanionTriggers(
        Span<byte> span, int texW, int texH, ChromeHeaderMetrics chrome, ThemeTokenSet theme, RectF clip)
    {
        var borderCol = (theme.BorderRgba & 0x00FFFFFFu) | 0xAA000000u;
        PaintHeaderCompanionPill(span, texW, texH, chrome, theme, clip, borderCol, chrome.HasHistory, chrome.HistoryPill, "History", "H");
        PaintHeaderCompanionPill(span, texW, texH, chrome, theme, clip, borderCol, chrome.HasCode, chrome.CodePill, "Code", "C");
        PaintHeaderCompanionPill(span, texW, texH, chrome, theme, clip, borderCol, chrome.HasLog, chrome.LogPill, "Log", "L");
        PaintHeaderCompanionPill(span, texW, texH, chrome, theme, clip, borderCol, chrome.HasNotes, chrome.NotesPill, "Notes", "N");
    }

    private void PaintHeaderCompanionPill(
        Span<byte> span,
        int texW,
        int texH,
        ChromeHeaderMetrics chrome,
        ThemeTokenSet theme,
        RectF clip,
        uint borderCol,
        bool present,
        RectF rect,
        string fullLabel,
        string compactLabel)
    {
        if (!present)
        {
            return;
        }

        Surface2DRasterizer.DrawFilledRect(span, texW, texH, rect, 4f, theme.TactileButtonRgba, clip);
        Surface2DRasterizer.DrawRectOutline(span, texW, texH, rect, 1f, borderCol, clip, 4f);
        if (chrome.FullLabels || chrome.CompactLabels)
        {
            DrawCenteredSurfaceText(span, texW, texH, chrome.FullLabels ? fullLabel : compactLabel, rect, fontSizePx: 9.5f, theme.SecondaryTextRgba, clip);
        }
    }

    private void DrawCenteredSurfaceText(
        Span<byte> target, int texW, int texH, string text, RectF box, float fontSizePx, uint rgba, RectF clip)
    {
        var font = _glyphAtlas.Font;
        var scale = fontSizePx / font.Header.UnitsPerEm;
        var capMetric = font.GetMetric(font.LookupGlyph('H'));
        var capHeightPx = capMetric.MaxY > 0 ? capMetric.MaxY * scale : font.Header.Ascender * scale * 0.7f;
        var baselineY = box.Y + (box.Height * 0.5f) + (capHeightPx * 0.5f);

        var totalAdv = 0f;
        for (var i = 0; i < text.Length; i++)
        {
            totalAdv += font.GetMetric(font.LookupGlyph(text[i])).AdvanceWidth * scale;
        }

        var penX = box.X + ((box.Width - totalAdv) * 0.5f);
        var textClip = box.Intersect(clip);
        for (var i = 0; i < text.Length; i++)
        {
            var gid = font.LookupGlyph(text[i]);
            Surface2DRasterizer.DrawMsdfGlyph(target, texW, texH, _glyphAtlas, gid, penX, baselineY, fontSizePx, rgba, textClip);
            penX += font.GetMetric(gid).AdvanceWidth * scale;
        }
    }

    private static uint ComputePersonaAccentRgba(PrincipalId personaId)
    {
        Span<byte> bytes = stackalloc byte[PrincipalId.ByteLength];
        personaId.WriteTo(bytes);
        var r = (byte)(80 + (bytes[0] % 140));
        var g = (byte)(80 + (bytes[1] % 140));
        var b = (byte)(80 + (bytes[2] % 140));
        return 0xFF000000u | ((uint)b << 16) | ((uint)g << 8) | r;
    }
}
