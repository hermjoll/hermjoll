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
    /// 1. Curved Gallery frustum culling, cylinder projection, sparse reversible drag reflow, and HGAL binary persistence.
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
            var state = new GalleryState(1, "BenchGallery", rowCount: 4, slotAngularWidthDeg: 18f);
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
                s.SceneGraph.CollectVisibleNodes(s.VisibleScratch);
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
    /// 2. Pure-managed H3DC v1 curved-strip 3D software rasterizer with pre-allocated viewport buffers (zero LOH churn).
    /// </summary>
    private sealed class CompositorH3dcRasterBenchmark : IScalingBenchmark
    {
        private const int ViewportW = 256;
        private const int ViewportH = 144;
        private const int StrideBytes = ViewportW * 4;

        private sealed record BenchState(
            H3dcCommandList CommandList,
            byte[] Framebuffer,
            float[] DepthBuffer,
            H3dcTextureView[] Textures,
            HvgfGlyphAtlas Atlas);

        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "os-ux-compositor-h3dc-raster",
            BaseSize: 16,
            WarmupIterations: 4,
            MeasuredIterations: 9);

        public object Prepare(int size)
        {
            var font = HvgfBuiltinFontBuilder.CreateDefaultFont();
            var atlas = new HvgfGlyphAtlas(font, tileSizePx: 16);
            // Warm glyph cache in Prepare so Run measures steady-state rasterization.
            for (uint cp = 'A'; cp <= 'Z'; cp++)
            {
                atlas.GetOrRasterize(font.LookupGlyph(cp));
            }

            var texW = 64;
            var texH = 64;
            var texPixels = new byte[texW * texH * 4];
            for (var y = 0; y < texH; y++)
            {
                for (var x = 0; x < texW; x++)
                {
                    var off = ((y * texW) + x) * 4;
                    texPixels[off] = (byte)(60 + (x * 2));
                    texPixels[off + 1] = (byte)(80 + (y * 2));
                    texPixels[off + 2] = 190;
                    texPixels[off + 3] = 255;
                }
            }

            var cmdList = new H3dcCommandList(
                initialCommandCapacity: (size * 4) + 16,
                initialVertexCapacity: size * 16,
                initialIndexCapacity: size * 24,
                initialQuadCapacity: size * 4);

            return new BenchState(
                cmdList,
                new byte[StrideBytes * ViewportH],
                new float[ViewportW * ViewportH],
                [new H3dcTextureView(texW, texH, texW * 4, texPixels)],
                atlas);
        }

        public long Run(int size, object? state)
        {
            var s = (BenchState)state!;
            s.CommandList.Reset(ViewportW, ViewportH, 0xFFECE9E2, 0, 0, ViewportW, ViewportH);
            s.CommandList.AddSetViewportScissor(0, 0, ViewportW, ViewportH);

            // Reset depth once per frame in-place (zero allocation, minimal constant overhead).
            Array.Fill(s.DepthBuffer, 1.0f);

            for (var i = 0; i < size; i++)
            {
                var col = i % 8;
                var row = (i / 8) % 4;
                var x0 = 6f + (col * 30f);
                var y0 = 6f + (row * 32f);
                var w = 26f;
                var h = 26f;
                var z = 0.85f - ((i % 16) * 0.01f);

                // 3-segment curved vertical strip (6 triangles per item).
                var vStart = s.CommandList.VertexCount;
                var iStart = s.CommandList.IndexCount;
                for (var seg = 0; seg <= 3; seg++)
                {
                    var u = seg / 3f;
                    var sx = x0 + (u * w);
                    s.CommandList.AppendVertex(new H3dcVertex(sx, y0, z, 1f, u, 0f, 0xFFFFFFFF));
                    s.CommandList.AppendVertex(new H3dcVertex(sx, y0 + h, z, 1f, u, 1f, 0xFFFFFFFF));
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

                s.CommandList.AddDrawTexturedTriangles(vStart, 8, iStart, 18, textureId: 0, alphaMul: 0.92f);

                var qIdx = s.CommandList.AppendMsdfQuad(new H3dcMsdfQuad(x0 + 4f, y0 + 6f, 12f, 12f, s.Atlas.Font.LookupGlyph('H'), 0xFF1E1D1B));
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
    /// 3. HVGF 5-stage Unicode pipeline: UAX #29 graphemes, UAX #9 Bidi, Latin diacritics, Arabic joining + Lam-Alef, UAX #14 line breaking.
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
                    ? "Cafe\u0301 re\u0301sume\u0301 \u2067سلام لا عالم\u2069 2026 spatial gallery"
                    : "مرحبا بالعالم لا سلام Hermjoll 42 e\u0301clair";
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
    /// 4. Unified 3D InputRouter raycast + BeOS-style IMetadataQueryView search/filter/multi-column sort scaling.
    /// </summary>
    private sealed class InputRaycastAndMetadataBenchmark : IScalingBenchmark
    {
        private sealed record BenchState(
            GallerySceneGraph SceneGraph,
            InputRouter Router,
            Ray3[] ProbeRays,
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

            var gallery = new GalleryState(1, "InputBench", rowCount: 4, slotAngularWidthDeg: 18f);
            var graph = new GallerySceneGraph(gallery);
            var items = new MetadataItem[size];

            for (var i = 0; i < size; i++)
            {
                var owner = (i & 3) == 0 ? personaB : personaA;
                var node = new CompartmentNode(
                    (ulong)(i + 1),
                    $"Workspace-{i}",
                    owner,
                    domain,
                    new GallerySlot(i % 4, (i / 4) - 4, 1, 1));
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

            var router = new InputRouter(new FocusManager(), new InputLockGuard());
            var rays = new Ray3[16];
            for (var r = 0; r < rays.Length; r++)
            {
                var sx = 80f + (r * 70f);
                var sy = 120f + ((r % 4) * 140f);
                rays[r] = InputRouter.UnprojectScreenPoint(sx, sy, 1280, 720);
            }

            var query = new MetadataQuery(
                SearchText: "spatial",
                KindPrefixFilter: "hermjoll/journal/",
                RequiredTags: ["spatial"],
                SortColumns: [new MetadataSortColumn("TITLE"), new MetadataSortColumn("TIMESTAMP", Descending: true)]);

            return new BenchState(graph, router, rays, items, query);
        }

        public long Run(int size, object? state)
        {
            var s = (BenchState)state!;
            long checksum = 0;

            // Advance yaw slightly each frame so InputRouter genuinely re-culls the scene graph once per frame,
            // while reusing the culled list across all 16 rays in the same frame!
            var nextYaw = s.SceneGraph.State.YawOffsetDeg == 0f ? 0.25f : 0f;
            s.SceneGraph.SetYaw(nextYaw);

            for (var r = 0; r < s.ProbeRays.Length; r++)
            {
                var hit = s.Router.HitTestGalleryCylinderRay(s.SceneGraph, s.ProbeRays[r]);
                if (hit.Hit)
                {
                    checksum += (long)hit.TargetId;
                }
            }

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
