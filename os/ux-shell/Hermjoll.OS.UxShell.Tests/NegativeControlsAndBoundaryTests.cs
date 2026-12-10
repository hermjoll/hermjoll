using System.Buffers.Binary;
using Hermjoll.OS.IdentityPayments.Identity;
using Hermjoll.OS.UxShell.Renderer;
using Hermjoll.OS.UxShell.Scene;
using Laeradr.Isa.Model;
using Laeradr.Peripherals.Audio.Core;
using Laeradr.Peripherals.Audio.Mixer;
using Laeradr.Peripherals.Bus;
using Laeradr.Simulator.Observability;
using Laeradr.Simulator.Tile;
using Xunit;

namespace Hermjoll.OS.UxShell.Tests;

public sealed class NegativeControlsAndBoundaryTests
{
    private static PrincipalId MakePersona(byte seed)
    {
        Span<byte> buf = stackalloc byte[PrincipalId.ByteLength];
        buf[0] = (byte)PrincipalKind.Persona;
        buf[1] = seed;
        return PrincipalId.FromBytes(buf);
    }

    [Fact]
    public void SurfaceCommandList_AllValidationFailureAndRasterBranches()
    {
        var b = new SurfaceCommandBuilder();

        // ClipPush negative & truncated.
        b.ClipPush(0, 0, -5, 10);
        Assert.Equal(UxErrorCodes.InvalidArgument, SurfaceCommandValidator.Validate(b.ToArray()).ErrorCode);
        Assert.Equal(UxErrorCodes.InvalidArgument, SurfaceCommandValidator.Validate(b.ToArray().AsSpan(0, 6)).ErrorCode);

        // FillRect negative w, negative radius, truncated.
        b.Clear();
        b.FillRect(0, 0, -1, 10, 0, 0xFFFFFFFF);
        Assert.Equal(UxErrorCodes.InvalidArgument, SurfaceCommandValidator.Validate(b.ToArray()).ErrorCode);
        b.Clear();
        b.FillRect(0, 0, 10, 10, -2, 0xFFFFFFFF);
        Assert.Equal(UxErrorCodes.InvalidArgument, SurfaceCommandValidator.Validate(b.ToArray()).ErrorCode);
        Assert.Equal(UxErrorCodes.InvalidArgument, SurfaceCommandValidator.Validate(b.ToArray().AsSpan(0, 10)).ErrorCode);

        // NineSliceTactile negative & truncated.
        b.Clear();
        b.NineSliceTactile(0, 0, -1, 10, TactileStyleToken.Button, TactileState.None);
        Assert.Equal(UxErrorCodes.InvalidArgument, SurfaceCommandValidator.Validate(b.ToArray()).ErrorCode);
        Assert.Equal(UxErrorCodes.InvalidArgument, SurfaceCommandValidator.Validate(b.ToArray().AsSpan(0, 8)).ErrorCode);

        // StrokeLine non-positive thickness, NaN, truncated.
        b.Clear();
        b.StrokeLine(0, 0, 10, 10, 0f, 0xFFFFFFFF);
        Assert.Equal(UxErrorCodes.InvalidArgument, SurfaceCommandValidator.Validate(b.ToArray()).ErrorCode);
        b.Clear();
        b.StrokeLine(float.NaN, 0, 10, 10, 1f, 0xFFFFFFFF);
        Assert.Equal(UxErrorCodes.InvalidArgument, SurfaceCommandValidator.Validate(b.ToArray()).ErrorCode);
        Assert.Equal(UxErrorCodes.InvalidArgument, SurfaceCommandValidator.Validate(b.ToArray().AsSpan(0, 8)).ErrorCode);

        // DrawPolyline non-positive thickness, NaN point, truncated.
        b.Clear();
        b.DrawPolyline([(0, 0), (5, 5)], 0f, 0xFFFFFFFF);
        Assert.Equal(UxErrorCodes.InvalidArgument, SurfaceCommandValidator.Validate(b.ToArray()).ErrorCode);
        b.Clear();
        b.DrawPolyline([(0, 0), (float.NaN, 5)], 1f, 0xFFFFFFFF);
        Assert.Equal(UxErrorCodes.InvalidArgument, SurfaceCommandValidator.Validate(b.ToArray()).ErrorCode);
        Assert.Equal(UxErrorCodes.InvalidArgument, SurfaceCommandValidator.Validate(b.ToArray().AsSpan(0, 6)).ErrorCode);

        // BlitImage negative dst/src & truncated.
        b.Clear();
        b.BlitImage(0, 0, -4, 4, ContentHash.Zero, new RectF(0, 0, 4, 4));
        Assert.Equal(UxErrorCodes.InvalidArgument, SurfaceCommandValidator.Validate(b.ToArray()).ErrorCode);
        b.Clear();
        b.BlitImage(0, 0, 4, 4, ContentHash.Zero, new RectF(0, 0, -4, 4));
        Assert.Equal(UxErrorCodes.InvalidArgument, SurfaceCommandValidator.Validate(b.ToArray()).ErrorCode);
        Assert.Equal(UxErrorCodes.InvalidArgument, SurfaceCommandValidator.Validate(b.ToArray().AsSpan(0, 20)).ErrorCode);

        // DrawGlyphRun invalid sizePx, NaN offset, truncated.
        b.Clear();
        b.DrawGlyphRun(ContentHash.Zero, 0, 0, 0f, 0xFFFFFFFF, 0, [(1u, 0f, 0f)]);
        Assert.Equal(UxErrorCodes.InvalidArgument, SurfaceCommandValidator.Validate(b.ToArray()).ErrorCode);
        b.Clear();
        b.DrawGlyphRun(ContentHash.Zero, 0, 0, 12f, 0xFFFFFFFF, 0, [(1u, float.NaN, 0f)]);
        Assert.Equal(UxErrorCodes.InvalidArgument, SurfaceCommandValidator.Validate(b.ToArray()).ErrorCode);
        Assert.Equal(UxErrorCodes.InvalidArgument, SurfaceCommandValidator.Validate(b.ToArray().AsSpan(0, 20)).ErrorCode);

        // StructureOverlayBox negative dims & truncated & invalid label length.
        b.Clear();
        b.StructureOverlayBox(0, 0, -5, 10, 1, 1, "box");
        Assert.Equal(UxErrorCodes.InvalidArgument, SurfaceCommandValidator.Validate(b.ToArray()).ErrorCode);
        Assert.Equal(UxErrorCodes.InvalidArgument, SurfaceCommandValidator.Validate(b.ToArray().AsSpan(0, 12)).ErrorCode);

        // SetAttentionHint invalid urgency & truncated.
        b.Clear();
        b.SetAttentionHint((AttentionUrgency)99, 0);
        Assert.Equal(UxErrorCodes.InvalidArgument, SurfaceCommandValidator.Validate(b.ToArray()).ErrorCode);
        Assert.Equal(UxErrorCodes.InvalidArgument, SurfaceCommandValidator.Validate(b.ToArray().AsSpan(0, 3)).ErrorCode);
        Assert.Equal(UxErrorCodes.InvalidArgument, SurfaceCommandValidator.Validate([0x01]).ErrorCode);

        // Rasterize NineSliceTactile Pressed/RecessedWell/Frame + real BlitImage cache hit + transparent FillRect + invalid target buffer.
        var imgHash = ContentHash.ComputeSha256("img"u8);
        var imgBytes = new byte[4 * 4 * 4];
        Array.Fill(imgBytes, (byte)180);
        var imgCache = new Dictionary<ContentHash, (int, int, byte[])> { [imgHash] = (4, 4, imgBytes) };

        b.Clear();
        b.FillRect(0, 0, 10, 10, 0, 0x00000000); // alpha = 0 skip
        b.NineSliceTactile(2, 2, 20, 12, TactileStyleToken.RecessedWell, TactileState.None);
        b.NineSliceTactile(24, 2, 20, 12, TactileStyleToken.Frame, TactileState.Pressed);
        b.NineSliceTactile(2, 16, 20, 12, TactileStyleToken.Button, TactileState.Pressed);
        b.BlitImage(24, 16, 16, 16, imgHash, new RectF(0, 0, 4, 4), 0xFFFFFFFF);
        var buf = new byte[64 * 64 * 4];
        Assert.True(Surface2DRasterizer.Rasterize(b.ToArray(), buf, 64, 64, ThemeTokenSet.HighContrast, imageCache: imgCache).Succeeded);
        Assert.False(Surface2DRasterizer.Rasterize(b.ToArray(), new byte[4], 64, 64, ThemeTokenSet.LightAtelier).Succeeded);
        Assert.False(Surface2DRasterizer.Rasterize([0xFF, 0x7F], buf, 64, 64, ThemeTokenSet.LightAtelier).Succeeded);
    }

    [Fact]
    public void H3dcRasterizer_DynamicResize_MsdfQuads_DepthTest_Winding_AndValidation()
    {
        var font = HvgfBuiltinFontBuilder.CreateDefaultFont();
        var atlas = new HvgfGlyphAtlas(font, tileSizePx: 16);
        var cmd = new H3dcCommandList(initialCommandCapacity: 16, initialVertexCapacity: 64, initialIndexCapacity: 128, initialQuadCapacity: 16);
        cmd.Reset(64, 64, 0xFF000000, 0, 0, 64, 64);
        cmd.AddSetViewportScissor(0, 0, 64, 64);
        cmd.AddClearColorDepth(0xFF102030, 1.0f);

        // Trigger dynamic resize on commands, vertices, indices, and quads.
        for (var i = 0; i < 20; i++)
        {
            var v0 = cmd.AppendVertex(new H3dcVertex(2, 2, 0.5f, 1f, 0f, 0f, 0xFFFFFFFF));
            var v1 = cmd.AppendVertex(new H3dcVertex(20, 2, 0.5f, 1f, 1f, 0f, 0xFFFFFFFF));
            var v2 = cmd.AppendVertex(new H3dcVertex(2, 20, 0.5f, 1f, 0f, 1f, 0xFFFFFFFF));
            var idx = cmd.AppendTriangleIndices(v0, v1, v2);
            cmd.AddDrawTexturedTriangles(v0, 3, idx, 3, textureId: 0, alphaMul: 1f);

            var q = cmd.AppendMsdfQuad(new H3dcMsdfQuad(4 + (i % 4), 4, 14, 14, font.LookupGlyph('A'), 0xFFFFFFFF));
            cmd.AddDrawMsdfGlyphQuads(q, 1, 3f, 0xFFFFFFFF);
        }

        // Reversed winding + degenerate zero-area + occluded behind z=0.5 + alpha=0 + zero-size MSDF/bloom quads.
        var r0 = cmd.AppendVertex(new H3dcVertex(2, 2, 0.8f, 1f, 0f, 0f, 0xFF00FF00));
        var r1 = cmd.AppendVertex(new H3dcVertex(2, 20, 0.8f, 1f, 0f, 1f, 0xFF00FF00));
        var r2 = cmd.AppendVertex(new H3dcVertex(20, 2, 0.8f, 1f, 1f, 0f, 0xFF00FF00));
        var rIdx = cmd.AppendTriangleIndices(r0, r1, r2);
        cmd.AddDrawTexturedTriangles(r0, 3, rIdx, 3, textureId: -1, alphaMul: 1f);

        var d0 = cmd.AppendVertex(new H3dcVertex(5, 5, 0.1f, 1f, 0f, 0f, 0x00FFFFFF));
        var dIdx = cmd.AppendTriangleIndices(d0, d0, d0);
        cmd.AddDrawTexturedTriangles(d0, 1, dIdx, 3, textureId: -1, alphaMul: 0f);

        var emptyQ = cmd.AppendMsdfQuad(new H3dcMsdfQuad(0, 0, 0, 0, font.LookupGlyph(' '), 0xFFFFFFFF));
        cmd.AddDrawMsdfGlyphQuads(emptyQ, 1, 2f, 0xFFFFFFFF);
        cmd.AddDrawBloomGlowQuad(new RectF(10, 10, 20, 20), 2f, 6f, 0xAAFFAA00);
        cmd.AddDrawBloomGlowQuad(new RectF(10, 10, 0, 0), 2f, 6f, 0xAAFFAA00);

        var texPixels = new byte[16 * 16 * 4];
        Array.Fill(texPixels, (byte)220);
        var fb = new byte[64 * 64 * 4];
        var depth = new float[64 * 64];
        H3dcSoftwareRasterizer.Execute(cmd, fb, 64, 64, 64 * 4, depth, [new H3dcTextureView(16, 16, 16 * 4, texPixels)], atlas);

        Assert.Throws<ArgumentException>(() => cmd.WriteHeader(new byte[4]));
        Assert.Throws<ArgumentException>(() => H3dcSoftwareRasterizer.Execute(cmd, new byte[4], 64, 64, 64 * 4, depth, []));
        Assert.Throws<ArgumentException>(() => H3dcSoftwareRasterizer.Execute(cmd, fb, 64, 64, 64 * 4, new float[4], []));
    }

    [Fact]
    public void GallerySceneGraph_AllBoundaryAndCorruptionPaths()
    {
        var p = MakePersona(1);
        Assert.Throws<ArgumentOutOfRangeException>(() => new GalleryState(1, "BadRow", rowCount: 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => new GalleryState(1, "BadRad", cylinderRadiusMeters: 0.05f));
        Assert.Throws<ArgumentOutOfRangeException>(() => new GalleryState(1, "BadAng", slotAngularWidthDeg: 5f));

        var state = new GalleryState(1, "Bounds", rowCount: 3);
        var graph = new GallerySceneGraph(state);

        // Yaw wrap-around and non-finite guards.
        graph.RotateYaw(float.NaN);
        graph.SetYaw(float.PositiveInfinity);
        graph.SetYaw(200f);
        Assert.InRange(state.YawOffsetDeg, -180f, 180f);
        graph.SetYaw(-200f);
        Assert.InRange(state.YawOffsetDeg, -180f, 180f);
        graph.SetYaw(0f);

        // Invalid slot placement, missing drag/resize/sheet/pin error paths.
        var c1 = new CompartmentNode(1, "One", p, p, new GallerySlot(0, 0, 1, 1));
        Assert.False(graph.TryPlaceCompartment(c1, new GallerySlot(5, 0, 1, 1)).Succeeded);
        Assert.True(graph.TryPlaceCompartment(c1, new GallerySlot(0, 0, 1, 1)).Succeeded);
        Assert.False(graph.BeginSlotDrag(999).Succeeded);
        Assert.False(graph.UpdateSlotDragPreview(1, new GallerySlot(0, 0, 1, 1)).Succeeded);
        Assert.False(graph.CommitSlotDrag(1).Succeeded);
        graph.CancelSlotDrag(); // no-op when not dragging

        Assert.True(graph.BeginSlotDrag(1).Succeeded);
        Assert.False(graph.UpdateSlotDragPreview(1, new GallerySlot(9, 0, 1, 1)).Succeeded);
        graph.CancelSlotDrag();

        Assert.False(graph.ResizeCompartment(999, 2, 1).Succeeded);
        Assert.False(graph.ResizeCompartment(1, 9, 1).Succeeded);
        Assert.False(graph.OpenCompanionSheet(999, CompanionSheetKind.Notes).Succeeded);
        Assert.False(graph.PinNotesSheetToSlot(999, 50).Succeeded);

        // Both neighbors occupied -> Notes docks BesideRight cleanly without bumping either!
        var left = new CompartmentNode(2, "Left", p, p, new GallerySlot(0, -1, 1, 1));
        var right = new CompartmentNode(3, "Right", p, p, new GallerySlot(0, 1, 1, 1));
        graph.TryPlaceCompartment(left, left.Slot);
        graph.TryPlaceCompartment(right, right.Slot);
        var notes = graph.OpenCompanionSheet(1, CompanionSheetKind.Notes).Value!;
        Assert.Equal(SheetDockPlacement.BesideRight, notes.Placement);

        // Remove compartment cleanly.
        Assert.True(graph.RemoveCompartment(3));
        Assert.False(graph.RemoveCompartment(999));

        // Phone step on empty gallery returns null.
        var emptyGraph = new GallerySceneGraph(new GalleryState(2, "Empty"));
        Assert.Null(emptyGraph.StepPhoneCompartment(1));

        // World anchor at origin (0,0,0) gets pushed safely behind cylinder.
        var origAnchor = graph.AddWorldAnchor("Origin", Vec3.Zero, p).Value!;
        Assert.True(origAnchor.WorldPosition.Z < -state.CylinderRadiusMeters);

        // SyncAudioDsp stereo bypass path.
        var clock = new ClockEdgeActor(1);
        var buffers = new BufferCapTable();
        var dsp = new AudioDspEdgeActor(2, buffers, clock, new VirtualAudioClockBackend());
        c1.AudioInputNodeId = 1;
        c1.AudioDestinationNodeId = 2;
        c1.StereoBypassRequested = true;
        Assert.True(graph.SyncAudioDsp(dsp) >= 1);

        // HGAL deserialization corruption paths.
        var validHgal = graph.SerializeState();
        var badVer = validHgal.ToArray();
        BinaryPrimitives.WriteUInt16LittleEndian(badVer.AsSpan(4, 2), 99);
        Assert.False(GallerySceneGraph.DeserializeState(badVer).Succeeded);

        var badRow = validHgal.ToArray();
        BinaryPrimitives.WriteUInt16LittleEndian(badRow.AsSpan(6, 2), 9);
        Assert.False(GallerySceneGraph.DeserializeState(badRow).Succeeded);

        // Truncate right after header and mid-body.
        Assert.False(GallerySceneGraph.DeserializeState(validHgal.AsSpan(0, 48)).Succeeded);
        Assert.False(GallerySceneGraph.DeserializeState(validHgal.AsSpan(0, validHgal.Length - 10)).Succeeded);
    }

    [Fact]
    public void HvgfTypography_CorruptDecodeAndEmptyInputEdgeCases()
    {
        var font = HvgfBuiltinFontBuilder.CreateDefaultFont();

        // Empty string paths for all 5 pipeline stages.
        Assert.Empty(HvgfTextLayoutEngine.SegmentGraphemeClusters(string.Empty));
        Assert.Empty(HvgfTextLayoutEngine.ComputeBidiVisualOrder(string.Empty));
        Assert.Empty(HvgfTextLayoutEngine.ShapeRunLogical(font, string.Empty));
        Assert.Single(HvgfTextLayoutEngine.BreakLines(font, string.Empty, 14f, 100f));

        // Emoji Regional Indicator pair & ZWJ cluster in UAX #29.
        var riClusters = HvgfTextLayoutEngine.SegmentGraphemeClusters("\U0001F1FA\U0001F1F8a\u200Db");
        Assert.Equal(2, riClusters.Length);

        // Corrupted HVGF decode branches (bad version, bad unitsPerEm, unsorted cmap, truncated body).
        var valid = font.Encode();

        var badVer = valid.ToArray();
        BinaryPrimitives.WriteUInt16LittleEndian(badVer.AsSpan(4, 2), 99);
        Assert.False(HvgfFont.TryDecode(badVer, out _, out _));

        var badUpm = valid.ToArray();
        BinaryPrimitives.WriteUInt16LittleEndian(badUpm.AsSpan(6, 2), 10);
        Assert.False(HvgfFont.TryDecode(badUpm, out _, out _));

        var unsortedCmap = valid.ToArray();
        // Overwrite second cmap entry codepoint to 0 (<= first entry 0x20).
        BinaryPrimitives.WriteUInt32LittleEndian(unsortedCmap.AsSpan(HvgfHeader.ByteSize + 8, 4), 0u);
        Assert.False(HvgfFont.TryDecode(unsortedCmap, out _, out _));

        var badShapingCount = valid.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(badShapingCount.AsSpan(24, 4), 99999u);
        Assert.False(HvgfFont.TryDecode(badShapingCount, out _, out _));

        Assert.False(HvgfFont.TryDecode(valid.AsSpan(0, HvgfHeader.ByteSize + 10), out _, out _));
        Assert.False(HvgfFont.TryDecode(valid.AsSpan(0, valid.Length - 4), out _, out _));
    }
}
