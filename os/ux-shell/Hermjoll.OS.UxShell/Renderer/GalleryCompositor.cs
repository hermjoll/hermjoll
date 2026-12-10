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
    float HorizontalFovDeg = 120f);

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
        }

        public int Width { get; }

        public int Height { get; }

        public ulong CachedRevision { get; set; } = ulong.MaxValue;

        public float CachedTextScale { get; set; } = -1f;

        public uint CachedVisualFlags { get; set; }

        public ThemeKind CachedTheme { get; set; }

        public byte[] Pixels { get; }

        public ImmutableArray<StructureOverlayBoxRecord> StructureBoxes { get; set; } = [];
    }

    private readonly HvgfGlyphAtlas _glyphAtlas;
    private readonly H3dcCommandList _h3dc = new(512, 4096, 8192, 512);
    private readonly List<SlotCylinderGeometry> _visibleScratch = new(64);
    private readonly List<H3dcTextureView> _texturesScratch = new(64);
    private readonly Dictionary<ulong, CachedSurfaceTexture> _surfaceCache = [];
    private readonly List<string> _drawOrderScratch = new(64);
    // Reusable scratch buffer for compartment Content Well rasterization (avoids per-rebuild LOH allocations!).
    private byte[] _wellScratchBuffer = new byte[420 * 280 * 4];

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

    // Reusable double-buffered DisplayEdgeActor BufferCap pair.
    private BufferCap? _displayBufferA;
    private BufferCap? _displayBufferB;
    private bool _useBufferA = true;

    public GalleryCompositor(HvgfGlyphAtlas glyphAtlas)
    {
        ArgumentNullException.ThrowIfNull(glyphAtlas);
        _glyphAtlas = glyphAtlas;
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
        }

        _surfaceCache.Clear();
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
            EmitSolidQuad(cardX, cardY, cardW, cardH, 0.2f, theme.ChromeSurfaceRgba);
            EmitSolidQuad(cardX + 20f, cardY + 70f, cardW - 40f, 32f, 0.15f, theme.ContentWellRgba);
            EmitSolidQuad(cardX + 20f, cardY + 124f, cardW - 40f, 34f, 0.15f, theme.AccentRgba);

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

        var halfFovDeg = Math.Clamp(context.HorizontalFovDeg * 0.5f, 25f, 89f);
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
            var texId = PrepareCompartmentTexture(
                node,
                theme,
                context.Accessibility,
                context.StructureOverlayActive,
                context.FocusedCompartmentId == node.CompartmentId,
                bufferTable);

            if (sceneGraph.State.DeviceProfile == DeviceProfile.Phone && !sceneGraph.State.PhoneOverviewMode)
            {
                // Full-frame single-compartment focus projection.
                EmitTexturedQuad(16f, 24f, targetW - 32f, targetH - 48f, 0.50f, texId, effectiveAlpha);
            }
            else
            {
                EmitCurvedCylinderStrip(sceneGraph.State, geom, targetW, targetH, focalLen, texId, effectiveAlpha);
            }

            // Attention bloom around visible compartment border.
            if (node.AttentionUrgency != AttentionUrgency.None && geom.IsPersonaEnabled)
            {
                var glowRgba = node.AttentionGlowOverrideRgba != 0
                    ? node.AttentionGlowOverrideRgba
                    : theme.AttentionGlowRgba;
                var approxRect = ProjectSlotBoundingRect(sceneGraph.State, geom, targetW, targetH, focalLen);
                _h3dc.AddDrawBloomGlowQuad(approxRect, 4f, 10f, glowRgba);
            }

            _drawOrderScratch.Add($"L1:Compartment:{node.CompartmentId}");
        }

        // LAYER 2: TransientSheetLayer (Notes, Log/Code/History, GuideOverlay < AttenuationCard, DragGhost).
        for (var i = 0; i < sceneGraph.State.TransientSheets.Count; i++)
        {
            var sheet = sceneGraph.State.TransientSheets[i];
            if (!sheet.IsVisible)
            {
                continue;
            }

            EmitSolidQuad(sheet.ScreenBounds.X, sheet.ScreenBounds.Y, sheet.ScreenBounds.Width, sheet.ScreenBounds.Height, 0.30f, theme.ChromeSurfaceRgba);
            EmitSolidQuad(sheet.ScreenBounds.X + 4f, sheet.ScreenBounds.Y + 26f, sheet.ScreenBounds.Width - 8f, sheet.ScreenBounds.Height - 30f, 0.29f, theme.ContentWellRgba);
            _drawOrderScratch.Add($"L2:Sheet:{sheet.Kind}:{sheet.SheetId}");
        }

        // Guide TransientOverlayCap coach-marks: strictly subordinate to CapabilityAttenuationCard!
        var renderedGuideOverlay = false;
        if (!context.AttenuationCardActive && context.GuideOverlays is { Count: > 0 })
        {
            for (var i = 0; i < context.GuideOverlays.Count; i++)
            {
                var ov = context.GuideOverlays[i];
                _h3dc.AddDrawBloomGlowQuad(ov.ScreenBounds, 4f, 6f, ov.HighlightRgba);
                EmitSolidQuad(ov.ScreenBounds.X, ov.ScreenBounds.Y, ov.ScreenBounds.Width, 20f, 0.22f, ov.HighlightRgba);
                _drawOrderScratch.Add($"L2:GuideOverlay:{ov.OverlayId}");
            }

            renderedGuideOverlay = true;
        }

        // Capability Attenuation Card: strictly TOP of Layer 2 (non-spoofable).
        var renderedAttenuation = false;
        if (context.AttenuationCardActive)
        {
            var r = context.AttenuationCardBounds ?? new RectF((targetW - 360f) * 0.5f, (targetH - 240f) * 0.5f, 360f, 240f);
            EmitSolidQuad(r.X, r.Y, r.Width, r.Height, 0.14f, theme.ChromeSurfaceRgba);
            EmitSolidQuad(r.X + 6f, r.Y + 28f, r.Width - 12f, r.Height - 34f, 0.13f, theme.ContentWellRgba);
            _drawOrderScratch.Add("L2:CapabilityAttenuationCard");
            renderedAttenuation = true;
        }

        if (context.ActiveDragGhostBounds is RectF ghost)
        {
            EmitSolidQuad(ghost.X, ghost.Y, ghost.Width, ghost.Height, 0.12f, (theme.AccentRgba & 0x00FFFFFF) | 0xAA000000);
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

        // Tactile left/right Gallery rotation arrows + top Gallery switcher pill.
        EmitSolidQuad(8f, (targetH * 0.5f) - 28f, 32f, 56f, 0.05f, theme.TactileButtonRgba);
        EmitSolidQuad(targetW - 40f, (targetH * 0.5f) - 28f, 32f, 56f, 0.05f, theme.TactileButtonRgba);
        EmitSolidQuad((targetW * 0.5f) - 90f, 8f, 180f, 24f, 0.05f, theme.TactileButtonRgba);
        _drawOrderScratch.Add("L3:ViewportHud");

        if (context.VirtualKeyboardVisible)
        {
            EmitSolidQuad(targetW * 0.15f, targetH - 120f, targetW * 0.70f, 112f, 0.02f, theme.ChromeSurfaceRgba);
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
        // Cap texture resolution cleanly for crisp Noto HVGF text while keeping deterministic software compositing fast.
        var texW = Math.Clamp(node.SurfaceWidthPx, 64, 420);
        var texH = Math.Clamp(node.SurfaceHeightPx, 48, 280);
        var headerH = 22;

        if (!_surfaceCache.TryGetValue(node.CompartmentId, out var cached) ||
            cached.Width != texW || cached.Height != texH)
        {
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
            var fullClip = new RectF(0f, 0f, texW, texH);

            // 1. Base Content Well background.
            Surface2DRasterizer.DrawFilledRect(span, texW, texH, fullClip, 0f, theme.ContentWellRgba, fullClip);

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

            // 3. Unspoofable Compositor Chrome (painted AFTER content so compartment can NEVER overwrite chrome!).
            Surface2DRasterizer.DrawFilledRect(span, texW, texH, new RectF(0f, 0f, texW, headerH), 0f, theme.ChromeSurfaceRgba, fullClip);
            // Owning Persona accent badge on left of header.
            var personaAccent = ComputePersonaAccentRgba(node.OwningPersonaId);
            Surface2DRasterizer.DrawFilledRect(span, texW, texH, new RectF(4f, 4f, 14f, headerH - 8), 0f, personaAccent, fullClip);
            // Companion triggers (Notes, Log, Code, History) tactile pills on right.
            for (var btn = 0; btn < 4; btn++)
            {
                var bx = texW - 8 - ((btn + 1) * 16);
                if (bx > 24)
                {
                    Surface2DRasterizer.DrawFilledRect(span, texW, texH, new RectF(bx, 5f, 12f, headerH - 10), 0f, theme.TactileButtonRgba, fullClip);
                }
            }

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
                Surface2DRasterizer.DrawFilledRect(span, texW, texH, fullClip, 0f, theme.IdleVeilRgba, fullClip);
            }
            else if (node.MigrationState == MigrationTransitState.MigratingInTransit)
            {
                Surface2DRasterizer.DrawFilledRect(span, texW, texH, fullClip, 0f, theme.TransitVeilRgba, fullClip);
            }

            // Crisp frame border (accented when focused).
            var borderColor = isFocused ? theme.AccentRgba : theme.BorderRgba;
            Surface2DRasterizer.DrawRectOutline(span, texW, texH, fullClip, theme.FrameBorderWidthPx, borderColor, fullClip);

            cached.CachedRevision = node.SurfaceRevision;
            cached.CachedVisualFlags = visualFlags;
            cached.CachedTextScale = accessibility.TextScale;
            cached.CachedTheme = theme.Kind;
        }

        var id = _texturesScratch.Count;
        _texturesScratch.Add(new H3dcTextureView(cached.Width, cached.Height, cached.Width * 4, cached.Pixels));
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
        hc.Add(context.HorizontalFovDeg);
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
