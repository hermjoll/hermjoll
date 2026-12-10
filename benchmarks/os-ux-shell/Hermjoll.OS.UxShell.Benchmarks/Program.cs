using System.Collections.Immutable;
using Hermjoll.Benchmarks.Harness;
using Hermjoll.OS.IdentityPayments.Identity;
using Hermjoll.OS.UxShell.Input;
using Hermjoll.OS.UxShell.Renderer;
using Hermjoll.OS.UxShell.Scene;
using Hermjoll.OS.UxShell.Shell;

namespace Hermjoll.OS.UxShell.Benchmarks;

internal static class Program
{
    public static int Main()
    {
        IScalingBenchmark[] benchmarks =
        [
            new SceneCullAndReflowBenchmark(),
            new CompositorH3dcRasterBenchmark(),
            new HvgfBidiArabicLayoutBenchmark(),
            new InputRaycastAndMetadataBenchmark(),
        ];

        var results = ScalingBenchmarkRunner.RunAll(benchmarks);
        Console.WriteLine(ScalingBenchmarkRunner.FormatMarkdownTable(results));

        if (!results.All(static r => r.Passed))
        {
            Console.Error.WriteLine("One or more 1x -> 8x UX shell scaling benchmarks exceeded their ceiling.");
            return 1;
        }

        return 0;
    }

    private static PrincipalId MakePrincipal(byte seed)
    {
        Span<byte> buf = stackalloc byte[PrincipalId.ByteLength];
        buf[0] = (byte)PrincipalKind.Persona;
        buf[1] = seed;
        buf[2] = (byte)(seed ^ 0x5A);
        return PrincipalId.FromBytes(buf);
    }

    /// <summary>
    /// 1. Curved Gallery frustum culling, cylinder projection, camera Y pan / FOV zoom,
    ///    sparse reversible drag reflow, and HGAL v2 binary persistence.
    /// </summary>
    private sealed class SceneCullAndReflowBenchmark : IScalingBenchmark
    {
        private sealed record BenchState(
            GallerySceneGraph SceneGraph,
            List<SlotCylinderGeometry> VisibleScratch,
            ulong DragTargetId,
            GallerySlot DragCandidateA,
            GallerySlot DragCandidateB);

        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "os-ux-scene-cull-and-reflow",
            BaseSize: 32,
            WarmupIterations: 4,
            MeasuredIterations: 9);

        public object Prepare(int size)
        {
            var persona = MakePrincipal(1);
            var domain = MakePrincipal(2);
            var state = new GalleryState(1, "BenchGallery", rowCount: 4, slotAngularWidthDeg: 18f)
            {
                CameraFovDeg = GalleryState.DefaultCameraFovDeg,
            };
            var graph = new GallerySceneGraph(state);

            ulong firstId = 1;
            for (var i = 0; i < size; i++)
            {
                var row = i % 4;
                var col = (i / 4) * 2; // Sparse spacing with intentional gaps.
                var node = new CompartmentNode(
                    (ulong)(i + 1),
                    $"Comp-{i}",
                    persona,
                    domain,
                    new GallerySlot(row, col, 1, 1));
                graph.TryPlaceCompartment(node, node.Slot, allowDisplace: false);
            }

            return new BenchState(
                graph,
                new List<SlotCylinderGeometry>(size),
                firstId,
                new GallerySlot(0, 2, 1, 1),
                new GallerySlot(0, 1, 1, 1));
        }

        public long Run(int size, object? state)
        {
            var s = (BenchState)state!;
            long checksum = 0;

            for (var step = 0; step < 8; step++)
            {
                s.SceneGraph.SetYaw((step - 4) * 15f);
                s.SceneGraph.SetCameraY((step - 4) * 0.08f);
                s.SceneGraph.CollectVisibleNodes(s.VisibleScratch, s.SceneGraph.State.CameraFovDeg * 0.5f);
                checksum += s.VisibleScratch.Count;
                for (var i = 0; i < s.VisibleScratch.Count; i++)
                {
                    checksum += (long)(s.VisibleScratch[i].EdgeFadeAlpha * 100f);
                }
            }

            // Reversible drag preview + automatic snap-back.
            s.SceneGraph.BeginSlotDrag(s.DragTargetId);
            s.SceneGraph.UpdateSlotDragPreview(s.DragTargetId, s.DragCandidateA);
            s.SceneGraph.UpdateSlotDragPreview(s.DragTargetId, s.DragCandidateB);
            s.SceneGraph.CancelSlotDrag();

            var bytes = s.SceneGraph.SerializeState();
            checksum += bytes.Length;
            return checksum;
        }
    }

    /// <summary>
    /// 2. Pure-managed H3DC v1 curved-strip 3D software rasterizer exercising curved 3D drop shadows,
    ///    analytical SDF rounded corners, mipmapped compartment textures, and dynamic CameraFovDeg = 76 deg
    ///    with pre-allocated viewport buffers (0 B hot-frame allocations).
    /// </summary>
    private sealed class CompositorH3dcRasterBenchmark : IScalingBenchmark
    {
        private const int ViewportW = 256;
        private const int ViewportH = 144;
        private const int StrideBytes = ViewportW * 4;
        private const float CameraFovDeg = GalleryState.DefaultCameraFovDeg; // 76f

        private sealed record BenchState(
            H3dcCommandList CommandList,
            byte[] Framebuffer,
            float[] DepthBuffer,
            H3dcTextureView[] Textures,
            HvgfGlyphAtlas Atlas,
            float FocalLengthPx);

        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "os-ux-compositor-h3dc-raster",
            BaseSize: 16,
            WarmupIterations: 4,
            MeasuredIterations: 9);

        public object Prepare(int size)
        {
            var font = HvgfBuiltinFontBuilder.CreateDefaultFont();
            var atlas = new HvgfGlyphAtlas(font, tileSizePx: 16);
            // Warm glyph cache in Prepare so Run measures steady-state rasterization with 0 B allocs.
            for (uint cp = 'A'; cp <= 'Z'; cp++)
            {
                atlas.GetOrRasterize(font.LookupGlyph(cp));
            }

            // Texture 0: pre-baked soft rounded-rect curved shadow mask (matches GalleryCompositor).
            const int shadowW = 48;
            const int shadowH = 32;
            var shadowPixels = new byte[shadowW * shadowH * 4];
            const float insetX = 7f;
            const float insetY = 6f;
            const float halfInnerW = (shadowW * 0.5f) - insetX;
            const float halfInnerH = (shadowH * 0.5f) - insetY;
            for (var y = 0; y < shadowH; y++)
            {
                var dy = MathF.Abs((y + 0.5f) - (shadowH * 0.5f)) - halfInnerH;
                for (var x = 0; x < shadowW; x++)
                {
                    var dx = MathF.Abs((x + 0.5f) - (shadowW * 0.5f)) - halfInnerW;
                    var dist = MathF.Sqrt((MathF.Max(dx, 0f) * MathF.Max(dx, 0f)) + (MathF.Max(dy, 0f) * MathF.Max(dy, 0f)));
                    var t = Math.Clamp(1f - (dist / 7f), 0f, 1f);
                    var alpha = (byte)(t * t * 255f);
                    var off = ((y * shadowW) + x) * 4;
                    shadowPixels[off] = 255;
                    shadowPixels[off + 1] = 255;
                    shadowPixels[off + 2] = 255;
                    shadowPixels[off + 3] = alpha;
                }
            }

            var shadowView = new H3dcTextureView(shadowW, shadowH, shadowW * 4, shadowPixels);

            // Texture 1: mipmapped compartment surface texture with fine text-stem detail (exercises Mip1/Mip2!).
            const int texW = 64;
            const int texH = 64;
            var texPixels = new byte[texW * texH * 4];
            for (var y = 0; y < texH; y++)
            {
                for (var x = 0; x < texW; x++)
                {
                    var off = ((y * texW) + x) * 4;
                    var stem = (x % 4) == 0 && (y % 6) < 4;
                    texPixels[off] = stem ? (byte)32 : (byte)(220 - (x / 2));
                    texPixels[off + 1] = stem ? (byte)36 : (byte)(216 - (y / 2));
                    texPixels[off + 2] = stem ? (byte)42 : (byte)210;
                    texPixels[off + 3] = 255;
                }
            }

            var mipView = H3dcTextureView.CreateWithMipmaps(texW, texH, texW * 4, texPixels);

            var cmdList = new H3dcCommandList(
                initialCommandCapacity: (size * 5) + 16,
                initialVertexCapacity: (size * 16) + 16,
                initialIndexCapacity: (size * 36) + 32,
                initialQuadCapacity: (size * 2) + 8);

            var halfFovRad = (CameraFovDeg * 0.5f) * (MathF.PI / 180f);
            var focalLen = (ViewportW * 0.5f) / MathF.Tan(halfFovRad);

            return new BenchState(
                cmdList,
                new byte[StrideBytes * ViewportH],
                new float[ViewportW * ViewportH],
                [shadowView, mipView],
                atlas,
                focalLen);
        }

        public long Run(int size, object? state)
        {
            var s = (BenchState)state!;
            s.CommandList.Reset(ViewportW, ViewportH, 0xFFECE9E2, 0, 0, ViewportW, ViewportH);
            s.CommandList.AddSetViewportScissor(0, 0, ViewportW, ViewportH);

            // Reset depth once per frame in-place (zero allocation, minimal constant overhead).
            Array.Fill(s.DepthBuffer, 1.0f);

            const float halfW = ViewportW * 0.5f;
            const float halfH = ViewportH * 0.5f;
            const float radius = 2.4f;
            var glyphH = s.Atlas.Font.LookupGlyph('H');

            for (var i = 0; i < size; i++)
            {
                var col = i % 8;
                var row = (i / 8) % 4;
                var thetaCenterDeg = ((col - 3.5f) * 8.5f);
                var yCenter = (1.5f - row) * 0.52f;
                const float halfSpanDeg = 3.8f;
                const float halfHeightM = 0.21f;
                var baseZ = 0.85f - ((i % 16) * 0.01f);

                // 1. Curved 3D drop shadow strip (3 segments, 6 triangles, textureId = 0) behind compartment.
                var svStart = s.CommandList.VertexCount;
                var siStart = s.CommandList.IndexCount;
                for (var seg = 0; seg <= 3; seg++)
                {
                    var u = seg / 3f;
                    var thetaRad = (thetaCenterDeg - (halfSpanDeg * 1.15f) + (u * halfSpanDeg * 2.3f)) * (MathF.PI / 180f);
                    var wx = radius * MathF.Sin(thetaRad);
                    var wz = -radius * MathF.Cos(thetaRad);
                    var invZ = 1f / MathF.Max(0.2f, -wz);
                    var sx = halfW + (wx * s.FocalLengthPx * invZ);
                    var syTop = halfH - ((yCenter + (halfHeightM * 1.12f) - 0.04f) * s.FocalLengthPx * invZ);
                    var syBot = halfH - ((yCenter - (halfHeightM * 1.12f) - 0.04f) * s.FocalLengthPx * invZ);
                    s.CommandList.AppendVertex(new H3dcVertex(sx, syTop, baseZ + 0.005f, invZ, u, 0f, 0x3E181410));
                    s.CommandList.AppendVertex(new H3dcVertex(sx, syBot, baseZ + 0.005f, invZ, u, 1f, 0x3E181410));
                    if (seg > 0)
                    {
                        var p0 = svStart + ((seg - 1) * 2);
                        var p1 = p0 + 1;
                        var c0 = svStart + (seg * 2);
                        var c1 = c0 + 1;
                        s.CommandList.AppendTriangleIndices(p0, c0, p1);
                        s.CommandList.AppendTriangleIndices(c0, c1, p1);
                    }
                }

                s.CommandList.AddDrawTexturedTriangles(svStart, 8, siStart, 18, textureId: 0, alphaMul: 1f);

                // 2. Curved mipmapped compartment strip (3 segments, 6 triangles, textureId = 1) at dynamic 76° FOV.
                var vStart = s.CommandList.VertexCount;
                var iStart = s.CommandList.IndexCount;
                var firstSx = 0f;
                var firstSy = 0f;
                for (var seg = 0; seg <= 3; seg++)
                {
                    var u = seg / 3f;
                    var thetaRad = (thetaCenterDeg - halfSpanDeg + (u * halfSpanDeg * 2f)) * (MathF.PI / 180f);
                    var wx = radius * MathF.Sin(thetaRad);
                    var wz = -radius * MathF.Cos(thetaRad);
                    var invZ = 1f / MathF.Max(0.2f, -wz);
                    var sx = halfW + (wx * s.FocalLengthPx * invZ);
                    var syTop = halfH - ((yCenter + halfHeightM) * s.FocalLengthPx * invZ);
                    var syBot = halfH - ((yCenter - halfHeightM) * s.FocalLengthPx * invZ);
                    if (seg == 0)
                    {
                        firstSx = sx;
                        firstSy = syTop;
                    }

                    s.CommandList.AppendVertex(new H3dcVertex(sx, syTop, baseZ, invZ, u, 0f, 0xFFFFFFFF));
                    s.CommandList.AppendVertex(new H3dcVertex(sx, syBot, baseZ, invZ, u, 1f, 0xFFFFFFFF));
                    if (seg > 0)
                    {
                        var p0 = vStart + ((seg - 1) * 2);
                        var p1 = p0 + 1;
                        var c0 = vStart + (seg * 2);
                        var c1 = c0 + 1;
                        s.CommandList.AppendTriangleIndices(p0, c0, p1);
                        s.CommandList.AppendTriangleIndices(c0, c1, p1);
                    }
                }

                s.CommandList.AddDrawTexturedTriangles(vStart, 8, iStart, 18, textureId: 1, alphaMul: 0.96f);

                // 3. Analytical SDF rounded-corner pill + MSDF glyph quad.
                var pillX = Math.Clamp(firstSx + 2f, 2f, ViewportW - 20f);
                var pillY = Math.Clamp(firstSy + 2f, 2f, ViewportH - 14f);
                s.CommandList.AddDrawRoundedRectQuad(new RectF(pillX, pillY, 16f, 10f), cornerRadius: 4f, fillRgba: 0xFFE6E0D6);

                var qIdx = s.CommandList.AppendMsdfQuad(new H3dcMsdfQuad(pillX + 3f, pillY + 1f, 8f, 8f, glyphH, 0xFF1E1D1B));
                s.CommandList.AddDrawMsdfGlyphQuads(qIdx, 1, 3.0f, 0xFF1E1D1B);
            }

            H3dcSoftwareRasterizer.Execute(
                s.CommandList,
                s.Framebuffer,
                ViewportW,
                ViewportH,
                StrideBytes,
                s.DepthBuffer,
                s.Textures,
                s.Atlas);

            long checksum = s.CommandList.IndexCount;
            checksum += s.Framebuffer[0] + s.Framebuffer[(ViewportH / 2 * StrideBytes) + (ViewportW / 2 * 4)];
            return checksum;
        }
    }

    /// <summary>
    /// 3. HVGF 5-stage Unicode pipeline: UAX #29 graphemes, UAX #9 Bidi (including LTR IPv4 endpoints
    ///    like 127.0.0.1:4318 and mixed RTL Arabic + digits), Latin diacritics, Arabic joining + Lam-Alef,
    ///    and UAX #14 line breaking with 0 B hot-frame allocations.
    /// </summary>
    private sealed class HvgfBidiArabicLayoutBenchmark : IScalingBenchmark
    {
        private sealed record BenchState(
            HvgfFont Font,
            SemanticTextBlock[] Blocks,
            TextLayoutBuffer Buffer);

        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "os-ux-hvgf-bidi-arabic-layout",
            BaseSize: 32,
            WarmupIterations: 4,
            MeasuredIterations: 9);

        public object Prepare(int size)
        {
            var font = HvgfBuiltinFontBuilder.CreateDefaultFont();
            var blocks = new SemanticTextBlock[size];
            var totalChars = 0;
            for (var i = 0; i < size; i++)
            {
                var sample = (i & 1) == 0
                    ? "UDP: 127.0.0.1:4318 | Cafe\u0301 re\u0301sume\u0301 \u2067سلام لا عالم\u2069 2026"
                    : "مرحبا 127.0.0.1:4318 السعر 100 \u03BCJ لا سلام Hermjoll e\u0301clair";
                totalChars += sample.Length;
                blocks[i] = new SemanticTextBlock(
                    sample,
                    (ushort)DocumentNodeKind.Paragraph,
                    1,
                    $"P:{i}",
                    (i & 1) == 0 ? BidiDirection.LeftToRight : BidiDirection.RightToLeft);
            }

            return new BenchState(font, blocks, new TextLayoutBuffer(totalChars, size));
        }

        public long Run(int size, object? state)
        {
            var s = (BenchState)state!;
            HvgfTextLayoutEngine.LayoutSemanticBlocksInto(
                s.Font,
                s.Blocks,
                originX: 8f,
                originY: 8f,
                maxWidthPx: 260f,
                fontSizePx: 14f,
                s.Buffer,
                structureOverlayActive: true);

            return s.Buffer.Glyphs.Count + s.Buffer.StructureBoxes.Count + s.Buffer.LineCount;
        }
    }

    /// <summary>
    /// 4. Unified 3D InputRouter HitTestScreenPoint + HitTestCompartmentControl (chrome &amp; content well controls)
    ///    + PersonaPickerApp.BuildRows / IMetadataQueryView + BeOS-style metadata search/sort scaling.
    /// </summary>
    private sealed class InputRaycastAndMetadataBenchmark : IScalingBenchmark
    {
        private sealed record BenchState(
            GallerySceneGraph SceneGraph,
            InputRouter Router,
            (float X, float Y)[] ProbePoints,
            PersonaPickerApp PersonaPickerApp,
            MetadataQuery PersonaQuery,
            MetadataItem[] Items,
            MetadataQuery Query);

        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "os-ux-input-raycast-and-metadata",
            BaseSize: 128,
            WarmupIterations: 4,
            MeasuredIterations: 9);

        public object Prepare(int size)
        {
            var personaA = MakePrincipal(10);
            var personaB = MakePrincipal(11);
            var domain = MakePrincipal(12);

            var gallery = new GalleryState(1, "InputBench", rowCount: 4, slotAngularWidthDeg: 18f)
            {
                CameraFovDeg = GalleryState.DefaultCameraFovDeg,
            };
            var graph = new GallerySceneGraph(gallery);
            var items = new MetadataItem[size];

            ImmutableArray<CompartmentControlRegion> sharedControls =
            [
                new CompartmentControlRegion("run-verdandi", CompartmentControlKind.Button, new RectF(8f, 218f, 400f, 28f), "Run Verdandi"),
                new CompartmentControlRegion("persona:toggle", CompartmentControlKind.Toggle, new RectF(338f, 68f, 70f, 30f), "ON"),
            ];

            for (var i = 0; i < size; i++)
            {
                var owner = (i & 3) == 0 ? personaB : personaA;
                var node = new CompartmentNode(
                    (ulong)(i + 1),
                    $"Workspace-{i}",
                    owner,
                    domain,
                    new GallerySlot(i % 4, (i / 4) - 4, 1, 1))
                {
                    InteractiveControls = sharedControls,
                };
                graph.TryPlaceCompartment(node, node.Slot, allowDisplace: false);

                items[i] = new MetadataItem(
                    $"item-{i}",
                    $"Journal Thread {(i * 37) % size}",
                    (i & 1) == 0 ? "hermjoll/journal/thread" : "hermjoll/utility/tool",
                    owner,
                    domain,
                    (ulong)(100_000 - i),
                    ["spatial", (i & 1) == 0 ? "journal" : "tool"],
                    "Hermjoll spatial capability document with metadata search");
            }

            // Filter Persona B off to exercise Persona-skip fast path.
            gallery.SetPersonaEnabled(personaB, false);

            var royalty = new AttentionRoyaltyEngine();
            royalty.SetInitialBalance(personaA, 250_000L);
            royalty.SetInitialBalance(personaB, 100_000L);
            var pickerCtrl = new PersonaPickerController(royalty);
            pickerCtrl.RegisterPersona(personaA, domain, "Alice", "personal");
            pickerCtrl.RegisterPersona(personaB, domain, "Work", "personal");
            var focus = new FocusManager();
            var pickerApp = new PersonaPickerApp(pickerCtrl, personaA, focus);

            var router = new InputRouter(focus, new InputLockGuard());
            var points = new (float X, float Y)[16];
            for (var r = 0; r < points.Length; r++)
            {
                points[r] = (80f + (r * 70f), 120f + ((r % 4) * 140f));
            }

            var personaQuery = new MetadataQuery(SearchText: "Alice");
            var query = new MetadataQuery(
                SearchText: "spatial",
                KindPrefixFilter: "hermjoll/journal/",
                RequiredTags: ["spatial"],
                SortColumns: [new MetadataSortColumn("TITLE"), new MetadataSortColumn("TIMESTAMP", Descending: true)]);

            return new BenchState(graph, router, points, pickerApp, personaQuery, items, query);
        }

        public long Run(int size, object? state)
        {
            var s = (BenchState)state!;
            long checksum = 0;

            // Advance yaw slightly each frame so InputRouter genuinely re-culls the scene graph once per frame,
            // while reusing the culled list across all 16 screen-point raycasts in the same frame!
            var nextYaw = s.SceneGraph.State.YawOffsetDeg == 0f ? 0.25f : 0f;
            s.SceneGraph.SetYaw(nextYaw);

            for (var r = 0; r < s.ProbePoints.Length; r++)
            {
                var (sx, sy) = s.ProbePoints[r];
                var hit = s.Router.HitTestScreenPoint(s.SceneGraph, sx, sy, 1280, 720);
                if (hit.Hit)
                {
                    checksum += (long)hit.TargetId;
                    if (hit.Layer == ZLayer.GalleryCylinderLayer &&
                        s.SceneGraph.State.Compartments.TryGetValue(hit.TargetId, out var comp))
                    {
                        // Probe actual raycast (LocalU, LocalV) + chrome pill + Content Well footer button.
                        var actualCtrl = InputRouter.HitTestCompartmentControl(
                            comp, hit.LocalU, hit.LocalV, CompartmentChromeLayout.DefaultHeaderHeightPx, s.SceneGraph.State);
                        var chrome = CompartmentChromeLayout.ComputeHeaderMetrics(comp.SurfaceWidthPx, comp.SurfaceHeightPx);
                        var pillCtrl = InputRouter.HitTestCompartmentControl(
                            comp, chrome.NotesPill.X + 4f, chrome.NotesPill.Y + 4f, CompartmentChromeLayout.DefaultHeaderHeightPx, s.SceneGraph.State);
                        var footerCtrl = InputRouter.HitTestCompartmentControl(
                            comp, 210f, 254f, CompartmentChromeLayout.DefaultHeaderHeightPx, s.SceneGraph.State);
                        if (actualCtrl.Hit)
                        {
                            checksum += 1;
                        }

                        if (pillCtrl.Hit)
                        {
                            checksum += 2;
                        }

                        if (footerCtrl.Hit)
                        {
                            checksum += 4;
                        }
                    }
                }
            }

            var personaRows = s.PersonaPickerApp.BuildRows(s.SceneGraph.State);
            checksum += personaRows.Length;
            for (var i = 0; i < personaRows.Length; i++)
            {
                checksum += personaRows[i].CompartmentCount;
            }

            var personaMatched = s.PersonaPickerApp.QueryItems(s.PersonaQuery);
            checksum += personaMatched.Count;

            var matched = MetadataQueryEngine.Execute(s.Items, s.Query);
            checksum += matched.Count;
            if (matched.Count > 0)
            {
                checksum += matched[0].Title.Length;
            }

            return checksum;
        }
    }
}
