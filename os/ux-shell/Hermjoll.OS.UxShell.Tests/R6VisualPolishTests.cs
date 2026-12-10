using System.Text;
using Hermjoll.OS.IdentityPayments.Identity;
using Hermjoll.OS.UxShell.Input;
using Hermjoll.OS.UxShell.Renderer;
using Hermjoll.OS.UxShell.Scene;
using Xunit;

namespace Hermjoll.OS.UxShell.Tests;

/// <summary>
/// Milestone R6-01 visual polish regression tests covering analytical SDF rounded corners,
/// soft elevation drop shadows, seamless curved cylinder strips, mipmapped texture sampling,
/// UAX #9 Bidi LTR numeric/IP resolution, and Atelier chrome / Layer 3 HUD rendering.
/// </summary>
public sealed class R6VisualPolishTests
{
    private static PrincipalId MakePersona(byte seed)
    {
        Span<byte> buf = stackalloc byte[PrincipalId.ByteLength];
        buf[0] = (byte)PrincipalKind.Persona;
        buf[1] = seed;
        buf[2] = (byte)(seed ^ 0x3C);
        return PrincipalId.FromBytes(buf);
    }

    private static string VisualOrderToString(IEnumerable<(int LogicalCharIndex, uint Codepoint, byte Level)> visual)
    {
        var sb = new StringBuilder();
        foreach (var (_, cp, _) in visual)
        {
            sb.Append((char)cp);
        }

        return sb.ToString();
    }

    [Fact]
    public void SdfRoundedRectangles_CornersTransparent_InteriorSolid_AndBoundaryAntiAliased()
    {
        const int w = 100;
        const int h = 80;
        var pixels = new byte[w * h * 4];
        var builder = new SurfaceCommandBuilder();
        builder.FillRect(10f, 10f, 80f, 60f, radius: 12f, rgba: 0xFF3366AA);

        var res = Surface2DRasterizer.Rasterize(builder.ToArray(), pixels, w, h, ThemeTokenSet.LightAtelier);
        Assert.True(res.Succeeded);

        // Extreme rounded-rect bounding corners must remain strictly transparent (alpha == 0).
        int[] cornerCoords = [10, 10, 89, 10, 10, 69, 89, 69];
        for (var i = 0; i < cornerCoords.Length; i += 2)
        {
            var off = ((cornerCoords[i + 1] * w) + cornerCoords[i]) * 4;
            Assert.Equal(0, pixels[off + 3]);
        }

        // Center interior pixel must be completely opaque with exact fill RGBA.
        var centerOff = ((40 * w) + 50) * 4;
        Assert.Equal(0xAA, pixels[centerOff]);
        Assert.Equal(0x66, pixels[centerOff + 1]);
        Assert.Equal(0x33, pixels[centerOff + 2]);
        Assert.Equal(0xFF, pixels[centerOff + 3]);

        // Straight edge pixels just outside [10..90, 10..70] must have zero bleed.
        Assert.Equal(0, pixels[(((9 * w) + 50) * 4) + 3]);
        Assert.Equal(0, pixels[(((70 * w) + 50) * 4) + 3]);

        // Top-left corner arc region [10..22, 10..22] must contain smooth AA boundary pixels (0 < alpha < 255).
        var intermediateAlphaCount = 0;
        for (var y = 10; y < 22; y++)
        {
            for (var x = 10; x < 22; x++)
            {
                var a = pixels[(((y * w) + x) * 4) + 3];
                if (a is > 0 and < 255)
                {
                    intermediateAlphaCount++;
                }
            }
        }

        Assert.True(intermediateAlphaCount >= 6, $"Expected smooth AA arc pixels in corner, found {intermediateAlphaCount}.");

        // NineSliceTactile must also produce rounded corners with zero outside bleed.
        Array.Clear(pixels);
        builder.Clear();
        builder.NineSliceTactile(12f, 12f, 76f, 36f, TactileStyleToken.Button, TactileState.Focused);
        Assert.True(Surface2DRasterizer.Rasterize(builder.ToArray(), pixels, w, h, ThemeTokenSet.LightAtelier).Succeeded);
        Assert.Equal(0, pixels[(((12 * w) + 12) * 4) + 3]);
        Assert.Equal(0, pixels[(((12 * w) + 87) * 4) + 3]);
        Assert.Equal(0xFF, pixels[(((30 * w) + 50) * 4) + 3]);
        Assert.Equal(0, pixels[(((48 * w) + 50) * 4) + 3]);
    }

    [Fact]
    public void DropShadows_RenderStrictlyOutsideAndBelowCardBounds_AndFadeSmoothly()
    {
        const int w = 160;
        const int h = 140;
        var fb = new byte[w * h * 4];
        var depth = new float[w * h];
        const uint bgRgba = 0xFFECE9E2;
        var bgR = (byte)(bgRgba & 0xFF);
        var bgG = (byte)((bgRgba >> 8) & 0xFF);
        var bgB = (byte)((bgRgba >> 16) & 0xFF);

        var card = new RectF(40f, 30f, 80f, 60f);
        var cmd = new H3dcCommandList();
        cmd.Reset(w, h, bgRgba, 0, 0, w, h);
        cmd.AddSetViewportScissor(0, 0, w, h);
        cmd.AddClearColorDepth(bgRgba, 1.0f);
        cmd.AddDrawDropShadowQuad(card, cornerRadius: 8f, shadowRadius: 14f, offsetX: 0f, offsetY: 6f, shadowRgba: 0x60181410);

        H3dcSoftwareRasterizer.Execute(cmd, fb, w, h, w * 4, depth, []);

        // Strictly inside card bounds: untouched background (shadow skips opaque caster interior).
        var insideOff = ((60 * w) + 80) * 4;
        Assert.Equal(bgR, fb[insideOff]);
        Assert.Equal(bgG, fb[insideOff + 1]);
        Assert.Equal(bgB, fb[insideOff + 2]);

        // Directly below card bottom (y=93, x=80): visibly darkened by elevation drop shadow.
        var nearBelowOff = ((93 * w) + 80) * 4;
        Assert.True(fb[nearBelowOff] < bgR - 10, $"Expected darkened shadow pixel below card, got R={fb[nearBelowOff]} vs bg={bgR}.");

        // Monotonic fade further below card (y=102 lighter than y=93, still darker than bg).
        var midBelowOff = ((102 * w) + 80) * 4;
        Assert.True(fb[midBelowOff] > fb[nearBelowOff] && fb[midBelowOff] < bgR);

        // Far below shadow extent (y=120): completely untouched background.
        var farOff = ((120 * w) + 80) * 4;
        Assert.Equal(bgR, fb[farOff]);
        Assert.Equal(bgG, fb[farOff + 1]);
        Assert.Equal(bgB, fb[farOff + 2]);

        // Also verify Pre-3D Vault Unlock card emits rounded corners and elevation drop shadow.
        var font = HvgfBuiltinFontBuilder.CreateDefaultFont();
        var atlas = new HvgfGlyphAtlas(font);
        var comp = new GalleryCompositor(atlas);
        comp.PrepareViewport(640, 360);
        var graph = new GallerySceneGraph(new GalleryState(1, "VaultCheck"));
        var lockedCtx = new CompositorFrameContext(VaultLockState.Locked, ThemeTokenSet.LightAtelier, new AccessibilitySettings());
        var rep = comp.RenderFrame(graph, lockedCtx);
        Assert.True(rep.RenderedVaultUnlockOnly);

        // Card is [140..500, 90..270] at 640x360; pixel directly below card (x=320, y=273) must be darker than backdrop (4, 4).
        var stride = comp.StrideBytes;
        var back = comp.BackBufferSpan;
        var backdropR = back[(4 * stride) + (4 * 4)];
        var shadowBelowCardR = back[(273 * stride) + (320 * 4)];
        Assert.True(shadowBelowCardR < backdropR - 5, $"Expected Vault Unlock card drop shadow below y=270 (got {shadowBelowCardR} vs {backdropR}).");
    }

    [Fact]
    public void CurvedCylinderStrips_ZeroVerticalSeamGaps_AndZeroDoubleBlendArtifacts()
    {
        const int w = 320;
        const int h = 200;
        var fb = new byte[w * h * 4];
        var depth = new float[w * h];

        // Solid white 16x16 texture over bright magenta sentinel background so ANY missed seam pixel pops out!
        var texPixels = new byte[16 * 16 * 4];
        Array.Fill(texPixels, (byte)255);
        H3dcTextureView[] textures = [new H3dcTextureView(16, 16, 16 * 4, texPixels)];

        // 9-segment strip spanning x = 20.13 .. 299.87 so multiple shared vertical edges have fractional coords in (0, 0.5).
        const uint magentaBg = 0xFFFF00FF;
        var cmd = new H3dcCommandList();
        cmd.Reset(w, h, magentaBg, 0, 0, w, h);
        cmd.AddSetViewportScissor(0, 0, w, h);
        cmd.AddClearColorDepth(magentaBg, 1.0f);

        const int segments = 9;
        var vStart = cmd.VertexCount;
        var iStart = cmd.IndexCount;
        for (var s = 0; s <= segments; s++)
        {
            var u = s / (float)segments;
            var sx = 20.13f + (u * 279.74f);
            cmd.AppendVertex(new H3dcVertex(sx, 30.25f, 0.5f, 1f, u, 0f, 0xFF204080));
            cmd.AppendVertex(new H3dcVertex(sx, 169.75f, 0.5f, 1f, u, 1f, 0xFF204080));
            if (s > 0)
            {
                var p0 = vStart + ((s - 1) * 2);
                var p1 = p0 + 1;
                var c0 = vStart + (s * 2);
                var c1 = c0 + 1;
                cmd.AppendTriangleIndices(p0, c0, p1);
                cmd.AppendTriangleIndices(c0, c1, p1);
            }
        }

        cmd.AddDrawTexturedTriangles(vStart, (segments + 1) * 2, iStart, segments * 6, textureId: 0, alphaMul: 1f);
        H3dcSoftwareRasterizer.Execute(cmd, fb, w, h, w * 4, depth, textures);

        // Scan EVERY interior pixel across all 9 strips: zero magenta background gap pixels!
        var gapPixels = 0;
        for (var y = 32; y < 168; y++)
        {
            for (var x = 22; x < 298; x++)
            {
                var off = ((y * w) + x) * 4;
                if (fb[off] == 0xFF && fb[off + 1] == 0x00 && fb[off + 2] == 0xFF)
                {
                    gapPixels++;
                }
            }
        }

        Assert.Equal(0, gapPixels);

        // Also test semi-transparent alphaMul=0.5f: every interior pixel must be blended ONCE (identical color, zero double-blend seams!).
        cmd.Reset(w, h, 0xFF000000, 0, 0, w, h);
        cmd.AddSetViewportScissor(0, 0, w, h);
        cmd.AddClearColorDepth(0xFF000000, 1.0f);
        vStart = cmd.VertexCount;
        iStart = cmd.IndexCount;
        for (var s = 0; s <= segments; s++)
        {
            var u = s / (float)segments;
            var sx = 20.13f + (u * 279.74f);
            cmd.AppendVertex(new H3dcVertex(sx, 30.25f, 0.5f, 1f, u, 0f, 0xFFFFFFFF));
            cmd.AppendVertex(new H3dcVertex(sx, 169.75f, 0.5f, 1f, u, 1f, 0xFFFFFFFF));
            if (s > 0)
            {
                var p0 = vStart + ((s - 1) * 2);
                var p1 = p0 + 1;
                var c0 = vStart + (s * 2);
                var c1 = c0 + 1;
                cmd.AppendTriangleIndices(p0, c0, p1);
                cmd.AppendTriangleIndices(c0, c1, p1);
            }
        }

        cmd.AddDrawTexturedTriangles(vStart, (segments + 1) * 2, iStart, segments * 6, textureId: 0, alphaMul: 0.5f);
        H3dcSoftwareRasterizer.Execute(cmd, fb, w, h, w * 4, depth, textures);

        var expected = fb[((100 * w) + 160) * 4];
        Assert.InRange(expected, (byte)120, (byte)135);
        for (var y = 32; y < 168; y++)
        {
            for (var x = 22; x < 298; x++)
            {
                Assert.Equal(expected, fb[((y * w) + x) * 4]);
            }
        }
    }

    [Fact]
    public void Mipmaps_PreserveEnergyUnderMinification_AndZeroHotFrameAllocations()
    {
        // High-frequency 1 px dark vertical stripes on white background (simulates fine thin text stems!).
        const int texW = 128;
        const int texH = 128;
        var texPixels = new byte[texW * texH * 4];
        for (var y = 0; y < texH; y++)
        {
            for (var x = 0; x < texW; x++)
            {
                var off = ((y * texW) + x) * 4;
                var isDarkStem = (x % 4) == 0;
                var lum = isDarkStem ? (byte)20 : (byte)240;
                texPixels[off] = lum;
                texPixels[off + 1] = lum;
                texPixels[off + 2] = lum;
                texPixels[off + 3] = 255;
            }
        }

        var mipView = H3dcTextureView.CreateWithMipmaps(texW, texH, texW * 4, texPixels);
        Assert.Equal(64, mipView.Mip1.Width);
        Assert.Equal(64, mipView.Mip1.Height);
        Assert.Equal(32, mipView.Mip2.Width);
        Assert.Equal(32, mipView.Mip2.Height);

        // Average expected luminance across 3 white (240) + 1 dark (20) = 185.
        var mip2CenterLum = mipView.Mip2.Pixels.Span[((16 * 32) + 16) * 4];
        Assert.InRange(mip2CenterLum, (byte)175, (byte)195);

        // Rasterize minified 128x128 -> 32x32 quad (4x minification -> selects Mip2!) and verify zero allocs.
        const int fbW = 64;
        const int fbH = 64;
        var fb = new byte[fbW * fbH * 4];
        var depth = new float[fbW * fbH];
        var cmd = new H3dcCommandList(16, 32, 32, 8);
        H3dcTextureView[] views = [mipView];

        void RenderMinified()
        {
            cmd.Reset(fbW, fbH, 0xFF000000, 0, 0, fbW, fbH);
            cmd.AddSetViewportScissor(0, 0, fbW, fbH);
            cmd.AddClearColorDepth(0xFF000000, 1.0f);
            var v0 = cmd.AppendVertex(new H3dcVertex(16f, 16f, 0.5f, 1f, 0f, 0f, 0xFFFFFFFF));
            var v1 = cmd.AppendVertex(new H3dcVertex(48f, 16f, 0.5f, 1f, 1f, 0f, 0xFFFFFFFF));
            var v2 = cmd.AppendVertex(new H3dcVertex(48f, 48f, 0.5f, 1f, 1f, 1f, 0xFFFFFFFF));
            var v3 = cmd.AppendVertex(new H3dcVertex(16f, 48f, 0.5f, 1f, 0f, 1f, 0xFFFFFFFF));
            var iStart = cmd.AppendTriangleIndices(v0, v1, v2);
            cmd.AppendTriangleIndices(v0, v2, v3);
            cmd.AddDrawTexturedTriangles(v0, 4, iStart, 6, textureId: 0, alphaMul: 1f);
            H3dcSoftwareRasterizer.Execute(cmd, fb, fbW, fbH, fbW * 4, depth, views);
        }

        // Warmup once, then measure exact per-frame allocation = 0 B!
        RenderMinified();
        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        RenderMinified();
        var allocAfter = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(0L, allocAfter - allocBefore);

        // Minified quad interior should consistently reflect the ~185 average stem energy (never dropped to 240!).
        var sampledLum = fb[((32 * fbW) + 32) * 4];
        Assert.InRange(sampledLum, (byte)170, (byte)200);
    }

    [Fact]
    public void BidiNumericFix_LtrIpAddressesAndMetricsStayStrictlyLtr_WhileArabicMixedBidiPassesUax9()
    {
        // 1. LTR IP addresses, ports, metrics, dates, and currency strings MUST stay strictly LTR (level 0).
        string[] ltrSamples =
        [
            "UDP: 127.0.0.1:4318",
            "127.0.0.1:4318",
            "Chip: 4x4 tiles (120 ops)",
            "6529 B",
            "2026-12-10 14:30:00",
            "$12.50 / 100%",
        ];

        foreach (var sample in ltrSamples)
        {
            var visual = HvgfTextLayoutEngine.ComputeBidiVisualOrder(sample, BidiDirection.LeftToRight);
            Assert.Equal(sample, VisualOrderToString(visual));
            Assert.All(visual, static entry => Assert.Equal((byte)0, entry.Level));
        }

        // 2. Verify full glyph layout X positions for "UDP: 127.0.0.1:4318" are strictly monotonically increasing!
        var font = HvgfBuiltinFontBuilder.CreateDefaultFont();
        var ipLayout = HvgfTextLayoutEngine.LayoutSemanticBlocks(
            font,
            [new SemanticTextBlock("UDP: 127.0.0.1:4318", 1, 0, "Ip")],
            originX: 10f,
            originY: 10f,
            maxWidthPx: 400f,
            fontSizePx: 14f);
        Assert.Equal("UDP: 127.0.0.1:4318".Length, ipLayout.Glyphs.Length);
        for (var i = 0; i < ipLayout.Glyphs.Length; i++)
        {
            Assert.Equal(i, ipLayout.Glyphs[i].LogicalClusterStart);
            Assert.False(ipLayout.Glyphs[i].IsRightToLeft);
            if (i > 0)
            {
                Assert.True(ipLayout.Glyphs[i].X > ipLayout.Glyphs[i - 1].X);
            }
        }

        // 3. Mixed Arabic + European digits + μJ in RTL paragraph ("السعر 100 μJ"):
        //    Exact visual order: "μJ 100 رعسلا" (Arabic reversed RTL, digits & μJ preserved LTR).
        const string arabicPrice = "\u0627\u0644\u0633\u0639\u0631 100 \u03BCJ";
        var rtlVisual = HvgfTextLayoutEngine.ComputeBidiVisualOrder(arabicPrice, BidiDirection.RightToLeft);
        var rtlRendered = VisualOrderToString(rtlVisual);
        Assert.Equal("\u03BCJ 100 \u0631\u0639\u0633\u0644\u0627", rtlRendered);
        Assert.Contains(rtlVisual, static e => e.Codepoint == 0x0633 && (e.Level & 1) == 1);
        Assert.Contains(rtlVisual, static e => e.Codepoint == '1' && (e.Level & 1) == 0);

        // 4. Arabic + IP address in RTL paragraph ("مرحبا 127.0.0.1"): exact visual order "127.0.0.1 ابحرم".
        const string arabicIp = "\u0645\u0631\u062D\u0628\u0627 127.0.0.1";
        var arabicIpVisual = VisualOrderToString(HvgfTextLayoutEngine.ComputeBidiVisualOrder(arabicIp, BidiDirection.RightToLeft));
        Assert.Equal("127.0.0.1 \u0627\u0628\u062D\u0631\u0645", arabicIpVisual);

        // 5. Explicit RLI..PDI, LRI..PDI, and FSI..PDI isolates + >256-char ArrayPool path + long neutral run (O(n))!
        const string isolated = "Peer \u2067\u0633\u0644\u0627\u0645\u2069 \u2066127.0.0.1:4318\u2069 \u2068OK\u2069";
        var isolatedVisual = HvgfTextLayoutEngine.ComputeBidiVisualOrder(isolated, BidiDirection.LeftToRight);
        var isolatedStr = VisualOrderToString(isolatedVisual);
        Assert.StartsWith("Peer ", isolatedStr, StringComparison.Ordinal);
        Assert.Contains("127.0.0.1:4318", isolatedStr, StringComparison.Ordinal);
        Assert.EndsWith(" OK", isolatedStr, StringComparison.Ordinal);

        var longNeutralText = "Host " + new string('-', 320) + " 127.0.0.1:4318";
        Assert.True(longNeutralText.Length > 256);
        var longVisual = VisualOrderToString(HvgfTextLayoutEngine.ComputeBidiVisualOrder(longNeutralText, BidiDirection.LeftToRight));
        Assert.Equal(longNeutralText, longVisual);
    }

    [Fact]
    public void AtelierChromeAndLayer3Hud_RenderRoundedPills_Chevrons_SwitcherLabel_AndCompanionTriggers()
    {
        var font = HvgfBuiltinFontBuilder.CreateDefaultFont();
        var atlas = new HvgfGlyphAtlas(font);
        var comp = new GalleryCompositor(atlas);
        comp.PrepareViewport(640, 360);

        var p1 = MakePersona(5);
        var gallery = new GalleryState(1, "Atelier", rowCount: 3);
        var graph = new GallerySceneGraph(gallery);
        var center = new CompartmentNode(1, "Status", p1, p1, new GallerySlot(1, 0, 1, 1));
        var sb = new SurfaceCommandBuilder();
        sb.FillRect(4f, 4f, 408f, 248f, 4f, 0xFFFDFCF9);
        center.SurfaceCommandBytes = sb.ToArray();
        center.SurfaceRevision = 1;
        graph.TryPlaceCompartment(center, center.Slot, allowDisplace: false);
        graph.OpenCompanionSheet(center.CompartmentId, CompanionSheetKind.Notes);

        var theme = ThemeTokenSet.LightAtelier;
        var ctx = new CompositorFrameContext(
            VaultLockState.Unlocked,
            theme,
            new AccessibilitySettings(),
            AttenuationCardActive: false,
            FocusedCompartmentId: center.CompartmentId);

        var report = comp.RenderFrame(graph, ctx);
        Assert.False(report.RenderedVaultUnlockOnly);
        Assert.Equal(1, report.VisibleCompartmentCount);

        // Verify H3DC stream contains DropShadow, RoundedRect, and MSDF chevron/label commands.
        var hasDropShadow = false;
        var hasRoundedRect = false;
        var hasMsdfQuads = false;
        foreach (var c in comp.LastCommandList.Commands)
        {
            if (c.Opcode == H3dcOpcode.DrawDropShadowQuad)
            {
                hasDropShadow = true;
            }
            else if (c.Opcode == H3dcOpcode.DrawRoundedRectQuad)
            {
                hasRoundedRect = true;
            }
            else if (c.Opcode == H3dcOpcode.DrawMsdfGlyphQuads)
            {
                hasMsdfQuads = true;
            }
        }

        Assert.True(hasDropShadow, "Expected DropShadow commands for compartments, transient sheet, and HUD pills.");
        Assert.True(hasRoundedRect, "Expected RoundedRect commands for HUD pills and transient sheet.");
        Assert.True(hasMsdfQuads, "Expected MSDF glyph commands for '<' / '>' chevrons and Gallery Switcher label.");

        var fb = comp.BackBufferSpan;
        var stride = comp.StrideBytes;
        var btnR = (byte)(theme.TactileButtonRgba & 0xFF);
        var btnG = (byte)((theme.TactileButtonRgba >> 8) & 0xFF);
        var btnB = (byte)((theme.TactileButtonRgba >> 16) & 0xFF);

        // Left rotation pill [8..40, 152..208]: top-left corner (8, 152) is rounded (NOT solid button fill),
        // while interior contains dark '<' chevron ink pixels!
        var leftCornerOff = (152 * stride) + (8 * 4);
        Assert.False(fb[leftCornerOff] == btnR && fb[leftCornerOff + 1] == btnG && fb[leftCornerOff + 2] == btnB);

        var leftChevronDarkPixels = CountDarkInkPixels(fb, stride, 14, 165, 34, 195);
        var rightChevronDarkPixels = CountDarkInkPixels(fb, stride, 606, 165, 626, 195);
        var switcherDarkPixels = CountDarkInkPixels(fb, stride, 250, 10, 390, 30);

        Assert.True(leftChevronDarkPixels >= 10, $"Expected crisp '<' chevron ink inside left HUD pill, found {leftChevronDarkPixels} px.");
        Assert.True(rightChevronDarkPixels >= 10, $"Expected crisp '>' chevron ink inside right HUD pill, found {rightChevronDarkPixels} px.");
        Assert.True(switcherDarkPixels >= 20, $"Expected crisp 'Atelier' label ink inside top Gallery Switcher pill, found {switcherDarkPixels} px.");

        // Verify Compositor Chrome header geometry matches InputRouter.HitTestCompartmentControl 1:1
        // across both full-label (420x280) and compact (200x160) compartment widths!
        var fullChrome = CompartmentChromeLayout.ComputeHeaderMetrics(420, 280);
        Assert.True(fullChrome.FullLabels);
        Assert.True(fullChrome.HasNotes && fullChrome.HasLog && fullChrome.HasCode && fullChrome.HasHistory);
        Assert.Equal(CompartmentControlKind.ChromePersonaBadge, InputRouter.HitTestCompartmentControl(center, fullChrome.PersonaBadge.X + 4f, fullChrome.PersonaBadge.Y + 4f).Control.Kind);
        Assert.Equal(CompartmentControlKind.ChromeNotesTrigger, InputRouter.HitTestCompartmentControl(center, fullChrome.NotesPill.X + 4f, fullChrome.NotesPill.Y + 4f).Control.Kind);
        Assert.Equal(CompartmentControlKind.ChromeLogTrigger, InputRouter.HitTestCompartmentControl(center, fullChrome.LogPill.X + 4f, fullChrome.LogPill.Y + 4f).Control.Kind);
        Assert.Equal(CompartmentControlKind.ChromeCodeTrigger, InputRouter.HitTestCompartmentControl(center, fullChrome.CodePill.X + 4f, fullChrome.CodePill.Y + 4f).Control.Kind);
        Assert.Equal(CompartmentControlKind.ChromeHistoryTrigger, InputRouter.HitTestCompartmentControl(center, fullChrome.HistoryPill.X + 4f, fullChrome.HistoryPill.Y + 4f).Control.Kind);

        var compactComp = new CompartmentNode(2, "Compact", p1, p1, new GallerySlot(1, 1, 1, 1), surfaceWidthPx: 200, surfaceHeightPx: 160);
        var compactChrome = CompartmentChromeLayout.ComputeHeaderMetrics(200, 160);
        Assert.False(compactChrome.FullLabels);
        Assert.True(compactChrome.CompactLabels);
        Assert.Equal(CompartmentControlKind.ChromeNotesTrigger, InputRouter.HitTestCompartmentControl(compactComp, compactChrome.NotesPill.X + 4f, compactChrome.NotesPill.Y + 4f).Control.Kind);
        Assert.Equal(CompartmentControlKind.ChromeHistoryTrigger, InputRouter.HitTestCompartmentControl(compactComp, compactChrome.HistoryPill.X + 4f, compactChrome.HistoryPill.Y + 4f).Control.Kind);

        // Verify HighContrast mode suppresses drop shadows cleanly.
        var hcCtx = new CompositorFrameContext(
            VaultLockState.Unlocked,
            ThemeTokenSet.HighContrast,
            new AccessibilitySettings(highContrast: true),
            FocusedCompartmentId: center.CompartmentId);
        comp.RenderFrame(graph, hcCtx);
        var hcDropShadowCount = 0;
        foreach (var c in comp.LastCommandList.Commands)
        {
            if (c.Opcode == H3dcOpcode.DrawDropShadowQuad)
            {
                hcDropShadowCount++;
            }
        }

        Assert.Equal(0, hcDropShadowCount);

        // Verify Vault Lock zeroizes all cached surfaces (including mipmaps) and discloses zero compartment pixels.
        var lockedReport = comp.RenderFrame(graph, ctx with { VaultLockState = VaultLockState.Locked });
        Assert.True(lockedReport.RenderedVaultUnlockOnly);
        Assert.Equal(0, lockedReport.VisibleCompartmentCount);
        Assert.Equal(0, comp.CachedSurfaceCount);
    }

    [Fact]
    public void NegativeControls_MalformedTextures_NaNAndHugeRadii_CapsuleClamping_AndAlphaWeightedMips()
    {
        // 1. Undersized / invalid H3dcTextureView and H3dcMipLevel must NOT throw OOB in RasterizeTriangle or BuildMipLevel2x!
        var cmd = new H3dcCommandList();
        cmd.Reset(64, 64, 0xFF202020u, 0, 0, 64, 64);
        cmd.AddSetViewportScissor(0, 0, 64, 64);
        cmd.AddClearColorDepth(0xFF202020u, 1f);
        var v0 = cmd.AppendVertex(new H3dcVertex(4f, 4f, 0.5f, 1f, 0f, 0f, 0xFFFFFFFFu));
        var v1 = cmd.AppendVertex(new H3dcVertex(60f, 4f, 0.5f, 1f, 1f, 0f, 0xFFFFFFFFu));
        var v2 = cmd.AppendVertex(new H3dcVertex(60f, 60f, 0.5f, 1f, 1f, 1f, 0xFFFFFFFFu));
        var i0 = cmd.AppendTriangleIndices(v0, v1, v2);
        cmd.AddDrawTexturedTriangles(v0, 3, i0, 3, textureId: 0, alphaMul: 1f);

        // NaN, negative, subnormal, and huge finite shadow/corner/offset values must never overflow or throw!
        cmd.AddDrawDropShadowQuad(new RectF(10f, 10f, 40f, 30f), float.NaN, 2e9f, 1e8f, -1e8f, 0x44000000u);
        cmd.AddDrawDropShadowQuad(new RectF(10f, 10f, 40f, 30f), -5f, 1e-40f, float.NaN, float.PositiveInfinity, 0x44000000u);
        cmd.AddDrawRoundedRectQuad(new RectF(10f, 10f, 40f, 30f), float.NaN, 0xFF4488CCu);
        cmd.AddDrawRoundedRectOutline(new RectF(int.MaxValue - 5, 10, 40, 30), 8f, 1f, 0xFF4488CCu);

        var fb = new byte[64 * 64 * 4];
        var depth = new float[64 * 64];
        var badMip = new H3dcMipLevel(32, 32, 32 * 4, new byte[16]); // undersized mip buffer
        var badTex = new H3dcTextureView(64, 64, 64 * 4, new byte[16], badMip, badMip); // undersized base buffer
        H3dcSoftwareRasterizer.Execute(cmd, fb, 64, 64, 64 * 4, depth, [badTex]);

        Assert.Throws<ArgumentOutOfRangeException>(() => H3dcTextureView.CreateWithMipmaps(0, 16, 64, new byte[1024]));
        Assert.Throws<ArgumentException>(() => H3dcTextureView.CreateWithMipmaps(16, 16, 16 * 4, new byte[16]));

        // 2. Capsule clamping (radius > min(w,h)/2) & narrow sub-pixel rect must never double-blend or exceed alpha 0x80.
        var narrow = new byte[32 * 32 * 4];
        var narrowBuilder = new SurfaceCommandBuilder();
        narrowBuilder.FillRect(10.2f, 4f, 0.5f, 12f, 20f, 0x80FFFFFFu);
        Assert.True(Surface2DRasterizer.Rasterize(narrowBuilder.ToArray(), narrow, 32, 32, ThemeTokenSet.LightAtelier).Succeeded);
        Assert.True(narrow[((10 * 32) + 10) * 4 + 3] <= 0x80);

        // 3. Alpha-weighted mipmap downsampling prevents dark fringe bleed from transparent black (0,0,0,0) pixels!
        var mipSrc = new byte[4 * 4 * 4];
        mipSrc[0] = 255;
        mipSrc[1] = 255;
        mipSrc[2] = 255;
        mipSrc[3] = 255;
        var mipView = H3dcTextureView.CreateWithMipmaps(4, 4, 16, mipSrc);
        var m1 = mipView.Mip1.Pixels.Span;
        Assert.Equal(255, m1[0]);
        Assert.Equal(255, m1[1]);
        Assert.Equal(255, m1[2]);
        Assert.Equal(64, m1[3]);
    }

    private static int CountDarkInkPixels(ReadOnlySpan<byte> fb, int stride, int x0, int y0, int x1, int y1)
    {
        var count = 0;
        for (var y = y0; y < y1; y++)
        {
            var row = y * stride;
            for (var x = x0; x < x1; x++)
            {
                var off = row + (x * 4);
                if (fb[off] < 140 && fb[off + 1] < 140 && fb[off + 2] < 140)
                {
                    count++;
                }
            }
        }

        return count;
    }
}
