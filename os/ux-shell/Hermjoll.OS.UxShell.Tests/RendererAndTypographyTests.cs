using Hermjoll.OS.IdentityPayments.Identity;
using Hermjoll.OS.UxShell.Renderer;
using Hermjoll.OS.UxShell.Scene;
using Laeradr.Isa.Model;
using Laeradr.Peripherals.Bus;
using Laeradr.Peripherals.Display;
using Laeradr.Simulator.Observability;
using Xunit;

namespace Hermjoll.OS.UxShell.Tests;

public sealed class RendererAndTypographyTests
{
    private static PrincipalId MakePersona(byte seed)
    {
        Span<byte> buf = stackalloc byte[PrincipalId.ByteLength];
        buf[0] = (byte)PrincipalKind.Persona;
        buf[1] = seed;
        return PrincipalId.FromBytes(buf);
    }

    [Fact]
    public void SurfaceCommandList_ValidatesAllOpcodes_AndRejectsMalformedPayloads()
    {
        var font = HvgfBuiltinFontBuilder.CreateDefaultFont();
        var atlas = new HvgfGlyphAtlas(font);

        var builder = new SurfaceCommandBuilder();
        builder.ClipPush(2f, 2f, 100f, 80f);
        builder.FillRect(0f, 0f, 120f, 100f, 2f, 0xFF336699);
        builder.NineSliceTactile(6f, 6f, 40f, 18f, TactileStyleToken.Button, TactileState.Hover | TactileState.Focused);
        builder.StrokeLine(4f, 30f, 90f, 30f, 1.5f, 0xFF111111);
        builder.DrawPolyline([(5f, 40f), (25f, 50f), (50f, 42f)], 1f, 0xFF00AA00);
        builder.BlitImage(60f, 40f, 20f, 20f, ContentHash.Zero, new RectF(0f, 0f, 4f, 4f), 0xFFFF0000);
        builder.DrawGlyphRun(font.FontHash, 10f, 68f, 16f, 0xFF000000, 0, [(font.LookupGlyph('H'), 0f, 0f), (font.LookupGlyph('i'), 10f, 0f)]);
        builder.StructureOverlayBox(8f, 52f, 40f, 20f, 1, 1, "Heading:H1");
        builder.SetAttentionHint(AttentionUrgency.ActionRequired, 0xFFD97706);
        builder.ClipPop();

        var validBytes = builder.ToArray();
        var summary = SurfaceCommandValidator.Validate(validBytes);
        Assert.True(summary.Succeeded);
        Assert.Equal(10, summary.Value.CommandCount);
        Assert.Equal(1, summary.Value.MaxClipDepthObserved);
        Assert.Equal(1, summary.Value.GlyphRunCount);
        Assert.Equal(1, summary.Value.StructureOverlayBoxCount);
        Assert.Equal(AttentionUrgency.ActionRequired, summary.Value.AttentionUrgency);

        // Rasterize strictly clipped to [0..64, 0..64] (out-of-bounds FillRect(0..120, 0..100) never crashes or overflows!).
        var pixels = new byte[64 * 64 * 4];
        var rast = Surface2DRasterizer.Rasterize(validBytes, pixels, 64, 64, ThemeTokenSet.LightAtelier, atlas, drawStructureOverlay: true);
        Assert.True(rast.Succeeded);
        Assert.Single(rast.Value);
        // Pixels outside ClipPush(2,2,100,80) at (0,0) remain completely untouched (alpha == 0)!
        Assert.Equal(0, pixels[3]);

        // Negative control 1: unclosed ClipPush -> ContractViolation!
        var unclosed = new SurfaceCommandBuilder();
        unclosed.ClipPush(0f, 0f, 10f, 10f);
        var unclosedRes = SurfaceCommandValidator.Validate(unclosed.ToArray());
        Assert.False(unclosedRes.Succeeded);
        Assert.Equal(UxErrorCodes.ContractViolation, unclosedRes.ErrorCode);

        // Negative control 2: ClipPop underflow -> ContractViolation!
        var underflow = new SurfaceCommandBuilder();
        underflow.ClipPop();
        Assert.Equal(UxErrorCodes.ContractViolation, SurfaceCommandValidator.Validate(underflow.ToArray()).ErrorCode);

        // Negative control 3: ClipPush depth > 16 -> ContractViolation!
        var deep = new SurfaceCommandBuilder();
        for (var i = 0; i < 17; i++)
        {
            deep.ClipPush(0f, 0f, 10f, 10f);
        }

        Assert.Equal(UxErrorCodes.ContractViolation, SurfaceCommandValidator.Validate(deep.ToArray()).ErrorCode);

        // Negative control 4: NaN coordinates -> InvalidArgument!
        var nanCmd = new SurfaceCommandBuilder();
        nanCmd.FillRect(float.NaN, 0f, 10f, 10f, 0f, 0xFFFFFFFF);
        Assert.Equal(UxErrorCodes.InvalidArgument, SurfaceCommandValidator.Validate(nanCmd.ToArray()).ErrorCode);

        // Negative control 5: Unknown opcode -> ContractViolation!
        byte[] badOpcode = [0xFF, 0x7F];
        Assert.Equal(UxErrorCodes.ContractViolation, SurfaceCommandValidator.Validate(badOpcode).ErrorCode);

        // Negative control 6: Oversized > 256 KiB buffer -> InvalidArgument!
        Assert.Equal(UxErrorCodes.InvalidArgument, SurfaceCommandValidator.Validate(new byte[SurfaceCommandLimits.MaxBufferBytes + 1]).ErrorCode);

        // FLIP networked revision diff tracker skips unchanged revisions.
        var tracker = new NetworkedSurfaceRevisionTracker();
        Assert.True(tracker.TryComputeRevisionDelta(1, 1, validBytes, out _));
        Assert.False(tracker.TryComputeRevisionDelta(1, 1, validBytes, out _));
        Assert.True(tracker.TryComputeRevisionDelta(1, 2, validBytes, out _));
    }

    [Fact]
    public void HvgfFont_RoundTrip_CorruptRejection_AndV1UnicodeBidiArabicShaping()
    {
        var font = HvgfBuiltinFontBuilder.CreateDefaultFont();
        var encoded = font.Encode();
        Assert.Equal("HVGF"u8.ToArray(), encoded[..4]);

        Assert.True(HvgfFont.TryDecode(encoded, out var decoded, out var err));
        Assert.Equal(UxErrorCodes.None, err);
        Assert.Equal(font.FontHash, decoded!.FontHash);

        // Negative controls: corrupted magic, truncated header, corrupted cmap order -> InvalidArgument!
        var badMagic = encoded.ToArray();
        badMagic[0] = (byte)'X';
        Assert.False(HvgfFont.TryDecode(badMagic, out _, out var magicErr));
        Assert.Equal(UxErrorCodes.InvalidArgument, magicErr);

        Assert.False(HvgfFont.TryDecode(encoded.AsSpan(0, 20), out _, out var truncErr));
        Assert.Equal(UxErrorCodes.InvalidArgument, truncErr);

        // UAX #29 Extended Grapheme Clusters: combining mark e + U+0301 stays 1 cluster; CRLF stays 1 cluster.
        var clusters = HvgfTextLayoutEngine.SegmentGraphemeClusters("e\u0301\r\na");
        Assert.Equal(3, clusters.Length);
        Assert.Equal(2, clusters[0].Length);
        Assert.Equal(2, clusters[1].Length);

        // Latin combining diacritic anchor attachment (e + U+0301).
        var latinShaped = HvgfTextLayoutEngine.ShapeRunLogical(font, "e\u0301");
        Assert.Equal(2, latinShaped.Length);
        Assert.False(latinShaped[0].IsMark);
        Assert.True(latinShaped[1].IsMark);
        Assert.True(latinShaped[1].AnchorDx != 0 || latinShaped[1].AnchorDy != 0);

        // Arabic contextual shaping (Iso/Ini/Med/Fin) + mandatory Lam-Alef ligature!
        var arabicWord = "\u0633\u0644\u0627\u0645"; // Seen + Lam + Alef + Meem -> Seen(Ini) + LamAlef(Fin) + Meem(Iso) = 3 glyphs!
        var arabicShaped = HvgfTextLayoutEngine.ShapeRunLogical(font, arabicWord);
        Assert.Equal(3, arabicShaped.Length); // Lam + Alef merged into 1 ligature glyph!

        // UAX #9 Bidi with explicit isolate RLI..PDI inside LTR paragraph.
        var bidi = HvgfTextLayoutEngine.ComputeBidiVisualOrder("Hi \u2067\u0633\u0644\u0627\u0645\u2069 42", BidiDirection.LeftToRight);
        Assert.True(bidi.Length > 0);
        // Arabic letters inside RLI have odd (RTL) level while ASCII has even level.
        Assert.Contains(bidi, static b => (b.Level & 1) == 1);
        Assert.Contains(bidi, static b => (b.Level & 1) == 0);

        // UAX #14 Line breaking respecting hard break & soft hyphen.
        var wrapped = HvgfTextLayoutEngine.BreakLines(font, "alpha\u00ADbeta\ngamma", 16f, 60f);
        Assert.True(wrapped.Length >= 3);

        // MSDF rasterizer produces non-empty ink for Latin & Arabic glyphs.
        var atlas = new HvgfGlyphAtlas(font, tileSizePx: 16);
        var tileH = atlas.GetOrRasterize(font.LookupGlyph('H'));
        var tileLamAlef = atlas.GetOrRasterize(arabicShaped[1].GlyphId);
        Assert.True(tileH.HasInk);
        Assert.True(tileLamAlef.HasInk);
        Assert.True(tileH.SampleCoverage(0.5f, 0.5f) > 0.5f);

        // Normative Zero-Reflow Structure Overlay guarantee: delta_x == 0 && delta_y == 0 for EVERY glyph!
        SemanticTextBlock[] blocks =
        [
            new("Hello Cafe\u0301 world", 1, 1, "Heading:H1"),
            new("Mixed \u2067\u0633\u0644\u0627\u0645\u2069 text 123", 2, 1, "Paragraph:Body"),
        ];
        var layoutOff = HvgfTextLayoutEngine.LayoutSemanticBlocks(font, blocks, 10f, 10f, 200f, 16f, structureOverlayActive: false);
        var layoutOn = HvgfTextLayoutEngine.LayoutSemanticBlocks(font, blocks, 10f, 10f, 200f, 16f, structureOverlayActive: true);

        Assert.Equal(layoutOff.Glyphs.Length, layoutOn.Glyphs.Length);
        for (var i = 0; i < layoutOff.Glyphs.Length; i++)
        {
            Assert.Equal(layoutOff.Glyphs[i].X, layoutOn.Glyphs[i].X);
            Assert.Equal(layoutOff.Glyphs[i].Y, layoutOn.Glyphs[i].Y);
            Assert.Equal(layoutOff.Glyphs[i].GlyphId, layoutOn.Glyphs[i].GlyphId);
        }
    }

    [Fact]
    public void GalleryCompositor_Pre3dVaultLock_ZLayerOrder_OffAxisBloom_AndBitIdenticalSha256()
    {
        var clock = new ClockEdgeActor(1);
        var buffers = new BufferCapTable();
        var display = new DisplayEdgeActor(2, buffers, clock);
        // Switch display to 320x180 for fast crisp unit test presentation.
        display.HandleMessage(new EdgeIoRequest(display.ActorId, display.EdgeTileId, 1, 0, DisplayCommandIds.SetMode, 0,
            new SetModeRequest(640, 480, 60_000, PixelFormat.Rgba8888Srgb).Encode()));

        var font = HvgfBuiltinFontBuilder.CreateDefaultFont();
        var atlas = new HvgfGlyphAtlas(font);
        var compA = new GalleryCompositor(atlas);
        var compB = new GalleryCompositor(atlas);

        var p1 = MakePersona(1);
        var p2 = MakePersona(2);
        var gallery = new GalleryState(1, "VisualTest", rowCount: 3)
        {
            DeviceProfile = DeviceProfile.ArPassThrough,
        };
        var graph = new GallerySceneGraph(gallery);
        graph.AddWorldAnchor("Anchor", new Vec3(0f, 0.2f, -2.5f), p1);

        var center = new CompartmentNode(10, "CenterDoc", p1, p1, new GallerySlot(1, 0, 1, 1))
        {
            AttentionUrgency = AttentionUrgency.Ambient,
        };
        var offRight = new CompartmentNode(11, "OffRightAlert", p1, p1, new GallerySlot(1, 4, 1, 1))
        {
            AttentionUrgency = AttentionUrgency.ActionRequired,
        };
        var filteredComp = new CompartmentNode(12, "Filtered", p2, p2, new GallerySlot(1, -1, 1, 1));
        var sb = new SurfaceCommandBuilder();
        sb.FillRect(4f, 4f, 80f, 40f, 2f, 0xFF225588);
        center.SurfaceCommandBytes = sb.ToArray();
        center.SurfaceRevision = 1;

        graph.TryPlaceCompartment(center, center.Slot, allowDisplace: false);
        graph.TryPlaceCompartment(offRight, offRight.Slot, allowDisplace: false);
        graph.TryPlaceCompartment(filteredComp, filteredComp.Slot, allowDisplace: false);
        gallery.SetPersonaEnabled(p2, false);
        graph.OpenCompanionSheet(center.CompartmentId, CompanionSheetKind.Notes);

        var guideOverlays = new[]
        {
            new GuideOverlayItem(1, center.CompartmentId, new RectF(100f, 100f, 120f, 40f), "Start here", 0xCC2B6CB0),
        };

        // 1. Pre-3D Locked Vault: ZERO Gallery/compartment pixels revealed, GuideOverlay suppressed!
        var lockedCtx = new CompositorFrameContext(
            VaultLockState.Locked,
            ThemeTokenSet.LightAtelier,
            new AccessibilitySettings(),
            GuideOverlays: guideOverlays);
        var lockedFrame = compA.RenderFrame(graph, lockedCtx, display, buffers);
        Assert.True(lockedFrame.RenderedVaultUnlockOnly);
        Assert.Equal(0, lockedFrame.VisibleCompartmentCount);
        Assert.False(lockedFrame.RenderedGuideOverlay);
        Assert.Equal<string>(["VaultUnlockCard"], lockedFrame.LayerDrawOrder);

        // 2. Unlocked with Attenuation Card active -> GuideOverlay MUST be suppressed (strictly subordinate!).
        var attenCtx = new CompositorFrameContext(
            VaultLockState.Unlocked,
            ThemeTokenSet.LightAtelier,
            new AccessibilitySettings(),
            AttenuationCardActive: true,
            GuideOverlays: guideOverlays,
            FocusedCompartmentId: center.CompartmentId);
        var attenFrame = compA.RenderFrame(graph, attenCtx, display, buffers);
        Assert.False(attenFrame.RenderedVaultUnlockOnly);
        Assert.True(attenFrame.RenderedAttenuationCard);
        Assert.False(attenFrame.RenderedGuideOverlay);
        Assert.True(attenFrame.RightEdgeAttentionGlow);

        // Verify strict Z-layer ordering: L0 < L1 < L2 < L3.
        var idxL0 = attenFrame.LayerDrawOrder.IndexOf("L0:WorldAnchor:1");
        var idxL1 = attenFrame.LayerDrawOrder.IndexOf("L1:Compartment:10");
        var idxL2 = attenFrame.LayerDrawOrder.IndexOf("L2:CapabilityAttenuationCard");
        var idxL3 = attenFrame.LayerDrawOrder.IndexOf("L3:ViewportHud");
        Assert.True(idxL0 >= 0 && idxL0 < idxL1 && idxL1 < idxL2 && idxL2 < idxL3);

        // 3. Bit-identical SHA-256 across independent compositor instances!
        compA.PrepareViewport(640, 480);
        compB.PrepareViewport(640, 480);
        var unlockedCtx = new CompositorFrameContext(
            VaultLockState.Unlocked,
            ThemeTokenSet.DarkDrafting,
            new AccessibilitySettings(textScale: 1.25f),
            GuideOverlays: guideOverlays,
            VirtualKeyboardVisible: true,
            FocusedCompartmentId: center.CompartmentId);
        var frameA = compA.RenderFrame(graph, unlockedCtx);
        var frameB = compB.RenderFrame(graph, unlockedCtx);
        Assert.Equal(frameA.FramebufferSha256, frameB.FramebufferSha256);
        Assert.True(frameA.RenderedGuideOverlay);

        // Verify H3DC v1 header binary container validity.
        Span<byte> h3dcHeader = stackalloc byte[H3dcCommandList.HeaderByteSize];
        compA.LastCommandList.WriteHeader(h3dcHeader);
        Assert.True(H3dcCommandList.TryValidateHeader(h3dcHeader, out var ver, out var hw, out var hh, out var cmds));
        Assert.Equal(1u, ver);
        Assert.True(hw > 0 && hh > 0 && cmds > 0);
    }
}
