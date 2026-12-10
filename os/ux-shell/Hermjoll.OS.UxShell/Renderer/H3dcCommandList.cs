using System.Buffers.Binary;
using Hermjoll.OS.UxShell.Scene;

namespace Hermjoll.OS.UxShell.Renderer;

/// <summary>
/// Normative H3DC v1 Display SubmitCommandList opcodes (SPEC-UX-RENDERING-PIPELINE Section 3).
/// </summary>
public enum H3dcOpcode
{
    None = 0x00,
    SetViewportScissor = 0x01,
    ClearColorDepth = 0x02,
    DrawTexturedTriangles = 0x03,
    DrawMsdfGlyphQuads = 0x04,
    DrawBloomGlowQuad = 0x05,
}

/// <summary>
/// Projected screen-space 3D vertex carrying perspective-correct 1/w and UV coordinates.
/// </summary>
public readonly record struct H3dcVertex(
    float X,
    float Y,
    float Z,
    float InvW,
    float U,
    float V,
    uint Rgba);

/// <summary>
/// MSDF glyph quad entry for DrawMsdfGlyphQuads (0x04).
/// </summary>
public readonly record struct H3dcMsdfQuad(
    float X,
    float Y,
    float Width,
    float Height,
    uint GlyphId,
    uint Rgba);

/// <summary>
/// Compact value-type command slot stored in a reusable H3DC command stream (zero heap churn per frame).
/// </summary>
public readonly record struct H3dcCommand(
    H3dcOpcode Opcode,
    int Arg0,
    int Arg1,
    int Arg2,
    int Arg3,
    uint Rgba,
    float Float0,
    float Float1,
    float Float2,
    float Float3);

/// <summary>
/// Bound texture view used by H3dcSoftwareRasterizer (RGBA8888 with arbitrary stride).
/// </summary>
public readonly record struct H3dcTextureView(int Width, int Height, int StrideBytes, ReadOnlyMemory<byte> Pixels);

/// <summary>
/// Reusable H3DC v1 command buffer with deterministic 32-byte little-endian binary header encoding.
/// Designed for zero per-frame LOH allocations across repeated renders.
/// </summary>
public sealed class H3dcCommandList
{
    public const uint SchemaVersion = 1;
    public const int HeaderByteSize = 32;
    private static ReadOnlySpan<byte> Magic => "H3DC"u8;

    private H3dcCommand[] _commands;
    private int _commandCount;

    private H3dcVertex[] _vertices;
    private int _vertexCount;

    private int[] _indices;
    private int _indexCount;

    private H3dcMsdfQuad[] _msdfQuads;
    private int _msdfQuadCount;

    public H3dcCommandList(
        int initialCommandCapacity = 256,
        int initialVertexCapacity = 2048,
        int initialIndexCapacity = 4096,
        int initialQuadCapacity = 256)
    {
        _commands = new H3dcCommand[Math.Max(16, initialCommandCapacity)];
        _vertices = new H3dcVertex[Math.Max(64, initialVertexCapacity)];
        _indices = new int[Math.Max(128, initialIndexCapacity)];
        _msdfQuads = new H3dcMsdfQuad[Math.Max(16, initialQuadCapacity)];
    }

    public uint TargetWidth { get; private set; }

    public uint TargetHeight { get; private set; }

    public uint ClearRgba { get; private set; }

    public ushort DirtyX { get; private set; }

    public ushort DirtyY { get; private set; }

    public ushort DirtyW { get; private set; }

    public ushort DirtyH { get; private set; }

    public int CommandCount => _commandCount;

    public int VertexCount => _vertexCount;

    public int IndexCount => _indexCount;

    public int MsdfQuadCount => _msdfQuadCount;

    public ReadOnlySpan<H3dcCommand> Commands => _commands.AsSpan(0, _commandCount);

    public ReadOnlySpan<H3dcVertex> Vertices => _vertices.AsSpan(0, _vertexCount);

    public ReadOnlySpan<int> Indices => _indices.AsSpan(0, _indexCount);

    public ReadOnlySpan<H3dcMsdfQuad> MsdfQuads => _msdfQuads.AsSpan(0, _msdfQuadCount);

    public void Reset(uint targetWidth, uint targetHeight, uint clearRgba, ushort dirtyX, ushort dirtyY, ushort dirtyW, ushort dirtyH)
    {
        TargetWidth = targetWidth;
        TargetHeight = targetHeight;
        ClearRgba = clearRgba;
        DirtyX = dirtyX;
        DirtyY = dirtyY;
        DirtyW = dirtyW;
        DirtyH = dirtyH;
        _commandCount = 0;
        _vertexCount = 0;
        _indexCount = 0;
        _msdfQuadCount = 0;
    }

    public void AddSetViewportScissor(int x, int y, int w, int h) =>
        PushCommand(new H3dcCommand(H3dcOpcode.SetViewportScissor, x, y, w, h, 0, 0f, 0f, 0f, 0f));

    public void AddClearColorDepth(uint rgba, float depth = 1.0f) =>
        PushCommand(new H3dcCommand(H3dcOpcode.ClearColorDepth, 0, 0, 0, 0, rgba, depth, 0f, 0f, 0f));

    public int AppendVertex(H3dcVertex vertex)
    {
        if (_vertexCount == _vertices.Length)
        {
            Array.Resize(ref _vertices, _vertices.Length * 2);
        }

        var idx = _vertexCount++;
        _vertices[idx] = vertex;
        return idx;
    }

    public int AppendTriangleIndices(int i0, int i1, int i2)
    {
        if (_indexCount + 3 > _indices.Length)
        {
            Array.Resize(ref _indices, Math.Max(_indices.Length * 2, _indexCount + 3));
        }

        var start = _indexCount;
        _indices[_indexCount++] = i0;
        _indices[_indexCount++] = i1;
        _indices[_indexCount++] = i2;
        return start;
    }

    public void AddDrawTexturedTriangles(
        int vertexOffset,
        int vertexCount,
        int indexOffset,
        int indexCount,
        int textureId,
        float alphaMul = 1.0f)
    {
        PushCommand(new H3dcCommand(
            H3dcOpcode.DrawTexturedTriangles,
            vertexOffset,
            vertexCount,
            indexOffset,
            indexCount,
            (uint)textureId,
            alphaMul,
            0f,
            0f,
            0f));
    }

    public int AppendMsdfQuad(H3dcMsdfQuad quad)
    {
        if (_msdfQuadCount == _msdfQuads.Length)
        {
            Array.Resize(ref _msdfQuads, _msdfQuads.Length * 2);
        }

        var idx = _msdfQuadCount++;
        _msdfQuads[idx] = quad;
        return idx;
    }

    public void AddDrawMsdfGlyphQuads(int quadOffset, int quadCount, float pxRange, uint tintRgba)
    {
        PushCommand(new H3dcCommand(
            H3dcOpcode.DrawMsdfGlyphQuads,
            quadOffset,
            quadCount,
            0,
            0,
            tintRgba,
            pxRange,
            0f,
            0f,
            0f));
    }

    public void AddDrawBloomGlowQuad(RectF rect, float cornerRadius, float glowRadius, uint glowRgba)
    {
        PushCommand(new H3dcCommand(
            H3dcOpcode.DrawBloomGlowQuad,
            (int)MathF.Round(rect.X),
            (int)MathF.Round(rect.Y),
            (int)MathF.Round(rect.Width),
            (int)MathF.Round(rect.Height),
            glowRgba,
            cornerRadius,
            glowRadius,
            0f,
            0f));
    }

    /// <summary>
    /// Writes the canonical 32-byte little-endian H3DC v1 container header for future FPGA SubmitCommandList parity.
    /// </summary>
    public void WriteHeader(Span<byte> destination)
    {
        if (destination.Length < HeaderByteSize)
        {
            throw new ArgumentException($"H3DC header requires at least {HeaderByteSize} bytes.", nameof(destination));
        }

        Magic.CopyTo(destination[0..4]);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[4..8], SchemaVersion);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[8..12], TargetWidth);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[12..16], TargetHeight);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[16..20], ClearRgba);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[20..24], (uint)_commandCount);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[24..26], DirtyX);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[26..28], DirtyY);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[28..30], DirtyW);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[30..32], DirtyH);
    }

    public static bool TryValidateHeader(ReadOnlySpan<byte> source, out uint schemaVersion, out uint width, out uint height, out uint cmdCount)
    {
        schemaVersion = 0;
        width = 0;
        height = 0;
        cmdCount = 0;

        if (source.Length < HeaderByteSize || !source[0..4].SequenceEqual(Magic))
        {
            return false;
        }

        schemaVersion = BinaryPrimitives.ReadUInt32LittleEndian(source[4..8]);
        width = BinaryPrimitives.ReadUInt32LittleEndian(source[8..12]);
        height = BinaryPrimitives.ReadUInt32LittleEndian(source[12..16]);
        cmdCount = BinaryPrimitives.ReadUInt32LittleEndian(source[20..24]);
        return schemaVersion == SchemaVersion && width > 0 && height > 0;
    }

    private void PushCommand(H3dcCommand cmd)
    {
        if (_commandCount == _commands.Length)
        {
            Array.Resize(ref _commands, _commands.Length * 2);
        }

        _commands[_commandCount++] = cmd;
    }
}

/// <summary>
/// Pure-managed deterministic H3DC v1 software 3D rasterizer (ZERO OpenGL/Vulkan/Metal/Direct3D).
/// Executes top-left fill rule with 28.4 fixed-point subpixel edge functions, perspective-correct UV,
/// z-buffer depth testing, straight-alpha compositing, MSDF glyph quads, and analytical rounded-rect bloom.
/// </summary>
public static class H3dcSoftwareRasterizer
{
    public static void Execute(
        H3dcCommandList commandList,
        Span<byte> rgbaFramebuffer,
        int width,
        int height,
        int strideBytes,
        Span<float> depthBuffer,
        ReadOnlySpan<H3dcTextureView> textures,
        HvgfGlyphAtlas? glyphAtlas = null)
    {
        ArgumentNullException.ThrowIfNull(commandList);
        if (width <= 0 || height <= 0 || strideBytes < width * 4 ||
            (long)strideBytes * height > rgbaFramebuffer.Length)
        {
            throw new ArgumentException("Invalid target RGBA8888 framebuffer dimensions or stride.", nameof(rgbaFramebuffer));
        }

        if ((long)width * height > depthBuffer.Length)
        {
            throw new ArgumentException("Depth buffer smaller than viewport.", nameof(depthBuffer));
        }

        var scissorX0 = 0;
        var scissorY0 = 0;
        var scissorX1 = width;
        var scissorY1 = height;

        var cmds = commandList.Commands;
        var verts = commandList.Vertices;
        var indices = commandList.Indices;
        var quads = commandList.MsdfQuads;

        for (var c = 0; c < cmds.Length; c++)
        {
            var cmd = cmds[c];
            switch (cmd.Opcode)
            {
                case H3dcOpcode.SetViewportScissor:
                    scissorX0 = Math.Clamp(cmd.Arg0, 0, width);
                    scissorY0 = Math.Clamp(cmd.Arg1, 0, height);
                    scissorX1 = Math.Clamp(cmd.Arg0 + cmd.Arg2, scissorX0, width);
                    scissorY1 = Math.Clamp(cmd.Arg1 + cmd.Arg3, scissorY0, height);
                    break;

                case H3dcOpcode.ClearColorDepth:
                    ClearRect(rgbaFramebuffer, strideBytes, depthBuffer, width, scissorX0, scissorY0, scissorX1, scissorY1, cmd.Rgba, cmd.Float0);
                    break;

                case H3dcOpcode.DrawTexturedTriangles:
                    {
                        var idxStart = cmd.Arg2;
                        var idxCount = cmd.Arg3;
                        if (idxStart < 0 || idxCount < 0 || (long)idxStart + idxCount > indices.Length)
                        {
                            break;
                        }

                        var texId = (int)cmd.Rgba;
                        var hasTex = texId >= 0 && texId < textures.Length;
                        var tex = hasTex ? textures[texId] : default;
                        var alphaMul = float.IsFinite(cmd.Float0) ? Math.Clamp(cmd.Float0, 0f, 1f) : 0f;

                        for (var i = 0; i + 2 < idxCount; i += 3)
                        {
                            var idx0 = indices[idxStart + i];
                            var idx1 = indices[idxStart + i + 1];
                            var idx2 = indices[idxStart + i + 2];
                            if ((uint)idx0 >= (uint)verts.Length ||
                                (uint)idx1 >= (uint)verts.Length ||
                                (uint)idx2 >= (uint)verts.Length)
                            {
                                continue;
                            }

                            RasterizeTriangle(
                                rgbaFramebuffer, strideBytes, depthBuffer, width,
                                scissorX0, scissorY0, scissorX1, scissorY1,
                                verts[idx0], verts[idx1], verts[idx2], hasTex, tex, alphaMul);
                        }

                        break;
                    }

                case H3dcOpcode.DrawMsdfGlyphQuads:
                    if (glyphAtlas is not null)
                    {
                        var qStart = cmd.Arg0;
                        var qCount = cmd.Arg1;
                        if (qStart < 0 || qCount < 0 || (long)qStart + qCount > quads.Length)
                        {
                            break;
                        }

                        var pxRange = float.IsFinite(cmd.Float0) ? MathF.Max(1f, cmd.Float0) : 2f;
                        for (var q = 0; q < qCount; q++)
                        {
                            RasterizeMsdfQuad(
                                rgbaFramebuffer, strideBytes, scissorX0, scissorY0, scissorX1, scissorY1,
                                quads[qStart + q], glyphAtlas, pxRange);
                        }
                    }

                    break;

                case H3dcOpcode.DrawBloomGlowQuad:
                    RasterizeBloomQuad(
                        rgbaFramebuffer, strideBytes, scissorX0, scissorY0, scissorX1, scissorY1,
                        cmd.Arg0, cmd.Arg1, cmd.Arg2, cmd.Arg3,
                        cmd.Float0, cmd.Float1, cmd.Rgba);
                    break;
            }
        }
    }

    private static void ClearRect(
        Span<byte> fb, int strideBytes, Span<float> depthBuf, int width,
        int x0, int y0, int x1, int y1, uint rgba, float depth)
    {
        var r = (byte)(rgba & 0xFF);
        var g = (byte)((rgba >> 8) & 0xFF);
        var b = (byte)((rgba >> 16) & 0xFF);
        var a = (byte)((rgba >> 24) & 0xFF);

        for (var y = y0; y < y1; y++)
        {
            var rowFb = y * strideBytes;
            var rowZ = y * width;
            for (var x = x0; x < x1; x++)
            {
                var off = rowFb + (x * 4);
                fb[off] = r;
                fb[off + 1] = g;
                fb[off + 2] = b;
                fb[off + 3] = a;
                depthBuf[rowZ + x] = depth;
            }
        }
    }

    /// <summary>
    /// Deterministic 28.4 fixed-point subpixel triangle rasterizer with top-left fill rule,
    /// perspective-correct UV interpolation, bilinear sampling, and z-buffer test.
    /// </summary>
    private static void RasterizeTriangle(
        Span<byte> fb, int strideBytes, Span<float> depthBuf, int width,
        int scissorX0, int scissorY0, int scissorX1, int scissorY1,
        in H3dcVertex v0, in H3dcVertex v1, in H3dcVertex v2,
        bool hasTexture, in H3dcTextureView tex, float alphaMul)
    {
        // Guard against NaN/Infinity or extreme out-of-range coordinates before fixed-point conversion.
        if (!IsFiniteVertex(in v0) || !IsFiniteVertex(in v1) || !IsFiniteVertex(in v2))
        {
            return;
        }

        // Convert to 28.4 fixed point using clamped long intermediates to prevent int overflow.
        var x0 = ToFixed28_4(v0.X);
        var y0 = ToFixed28_4(v0.Y);
        var x1 = ToFixed28_4(v1.X);
        var y1 = ToFixed28_4(v1.Y);
        var x2 = ToFixed28_4(v2.X);
        var y2 = ToFixed28_4(v2.Y);

        long area = (((long)x1 - x0) * ((long)y2 - y0)) - (((long)y1 - y0) * ((long)x2 - x0));
        if (area == 0)
        {
            return;
        }

        // Ensure positive winding for consistent top-left fill rule.
        var a0 = v0;
        var a1 = v1;
        var a2 = v2;
        if (area < 0)
        {
            (x1, x2) = (x2, x1);
            (y1, y2) = (y2, y1);
            (a1, a2) = (a2, a1);
            area = -area;
        }

        var minX = Math.Max(scissorX0, (Math.Min(x0, Math.Min(x1, x2)) + 15) >> 4);
        var maxX = Math.Min(scissorX1 - 1, (Math.Max(x0, Math.Max(x1, x2)) + 15) >> 4);
        var minY = Math.Max(scissorY0, (Math.Min(y0, Math.Min(y1, y2)) + 15) >> 4);
        var maxY = Math.Min(scissorY1 - 1, (Math.Max(y0, Math.Max(y1, y2)) + 15) >> 4);

        if (minX > maxX || minY > maxY)
        {
            return;
        }

        // Top-left bias for strictly deterministic tie-breaking on shared quad edges.
        var bias0 = IsTopLeftEdge(x1, y1, x2, y2) ? 0L : -1L;
        var bias1 = IsTopLeftEdge(x2, y2, x0, y0) ? 0L : -1L;
        var bias2 = IsTopLeftEdge(x0, y0, x1, y1) ? 0L : -1L;

        var invArea = 1f / area;

        // Precompute perspective-weighted attributes.
        var u0w = a0.U * a0.InvW;
        var v0w = a0.V * a0.InvW;
        var u1w = a1.U * a1.InvW;
        var v1w = a1.V * a1.InvW;
        var u2w = a2.U * a2.InvW;
        var v2w = a2.V * a2.InvW;

        var cr = (byte)(a0.Rgba & 0xFF);
        var cg = (byte)((a0.Rgba >> 8) & 0xFF);
        var cb = (byte)((a0.Rgba >> 16) & 0xFF);
        var ca = (byte)((a0.Rgba >> 24) & 0xFF);

        long dx12 = (long)x2 - x1, dy12 = (long)y2 - y1;
        long dx20 = (long)x0 - x2, dy20 = (long)y0 - y2;
        long dx01 = (long)x1 - x0, dy01 = (long)y1 - y0;

        for (var py = minY; py <= maxY; py++)
        {
            var sy = (py << 4) + 8;
            var rowFb = py * strideBytes;
            var rowZ = py * width;

            for (var px = minX; px <= maxX; px++)
            {
                var sx = (px << 4) + 8;
                var e0 = (dx12 * (sy - y1)) - (dy12 * (sx - x1));
                var e1 = (dx20 * (sy - y2)) - (dy20 * (sx - x2));
                var e2 = (dx01 * (sy - y0)) - (dy01 * (sx - x0));

                if (e0 + bias0 < 0 || e1 + bias1 < 0 || e2 + bias2 < 0)
                {
                    continue;
                }

                var w0 = e0 * invArea;
                var w1 = e1 * invArea;
                var w2 = e2 * invArea;

                var z = (w0 * a0.Z) + (w1 * a1.Z) + (w2 * a2.Z);
                var zIdx = rowZ + px;
                if (z > depthBuf[zIdx])
                {
                    continue;
                }

                byte sr = cr, sg = cg, sb = cb, sa = ca;
                if (hasTexture && tex.Width > 0 && tex.Height > 0)
                {
                    var invW = (w0 * a0.InvW) + (w1 * a1.InvW) + (w2 * a2.InvW);
                    var recW = invW > 1e-7f ? 1f / invW : 1f;
                    var u = Math.Clamp(((w0 * u0w) + (w1 * u1w) + (w2 * u2w)) * recW, 0f, 1f);
                    var v = Math.Clamp(((w0 * v0w) + (w1 * v1w) + (w2 * v2w)) * recW, 0f, 1f);
                    SampleBilinear(tex, u, v, out sr, out sg, out sb, out sa);
                    sr = (byte)((sr * cr) / 255);
                    sg = (byte)((sg * cg) / 255);
                    sb = (byte)((sb * cb) / 255);
                    sa = (byte)((sa * ca) / 255);
                }

                sa = (byte)Math.Clamp((int)(sa * alphaMul), 0, 255);
                if (sa == 0)
                {
                    continue;
                }

                if (sa >= 250)
                {
                    depthBuf[zIdx] = z;
                }

                Surface2DRasterizer.BlendPixel(fb, rowFb + (px * 4), sr, sg, sb, sa);
            }
        }
    }

    private static bool IsFiniteVertex(in H3dcVertex v) =>
        float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z) &&
        float.IsFinite(v.InvW) && float.IsFinite(v.U) && float.IsFinite(v.V);

    private static int ToFixed28_4(float coord)
    {
        var scaled = Math.Clamp(coord * 16f, -32_768f * 16f, 32_768f * 16f);
        return (int)MathF.Round(scaled);
    }

    private static bool IsTopLeftEdge(int x0, int y0, int x1, int y1) =>
        (y0 == y1 && x1 < x0) || y1 > y0;

    private static void SampleBilinear(
        in H3dcTextureView tex, float u, float v, out byte r, out byte g, out byte b, out byte a)
    {
        var fx = u * (tex.Width - 1);
        var fy = v * (tex.Height - 1);
        var ix0 = Math.Clamp((int)fx, 0, tex.Width - 1);
        var iy0 = Math.Clamp((int)fy, 0, tex.Height - 1);
        var ix1 = Math.Min(ix0 + 1, tex.Width - 1);
        var iy1 = Math.Min(iy0 + 1, tex.Height - 1);
        var tx = fx - ix0;
        var ty = fy - iy0;

        var p00 = (iy0 * tex.StrideBytes) + (ix0 * 4);
        var p10 = (iy0 * tex.StrideBytes) + (ix1 * 4);
        var p01 = (iy1 * tex.StrideBytes) + (ix0 * 4);
        var p11 = (iy1 * tex.StrideBytes) + (ix1 * 4);
        var px = tex.Pixels.Span;

        var w00 = (1f - tx) * (1f - ty);
        var w10 = tx * (1f - ty);
        var w01 = (1f - tx) * ty;
        var w11 = tx * ty;

        r = (byte)Math.Clamp((int)((px[p00] * w00) + (px[p10] * w10) + (px[p01] * w01) + (px[p11] * w11)), 0, 255);
        g = (byte)Math.Clamp((int)((px[p00 + 1] * w00) + (px[p10 + 1] * w10) + (px[p01 + 1] * w01) + (px[p11 + 1] * w11)), 0, 255);
        b = (byte)Math.Clamp((int)((px[p00 + 2] * w00) + (px[p10 + 2] * w10) + (px[p01 + 2] * w01) + (px[p11 + 2] * w11)), 0, 255);
        a = (byte)Math.Clamp((int)((px[p00 + 3] * w00) + (px[p10 + 3] * w10) + (px[p01 + 3] * w01) + (px[p11 + 3] * w11)), 0, 255);
    }

    private static void RasterizeMsdfQuad(
        Span<byte> fb, int strideBytes, int sx0, int sy0, int sx1, int sy1,
        in H3dcMsdfQuad quad, HvgfGlyphAtlas atlas, float pxRange)
    {
        if (quad.Width <= 0f || quad.Height <= 0f)
        {
            return;
        }

        var tile = atlas.GetOrRasterize(quad.GlyphId);
        if (!tile.HasInk)
        {
            return;
        }

        var x0 = Math.Clamp((int)MathF.Floor(quad.X), sx0, sx1);
        var y0 = Math.Clamp((int)MathF.Floor(quad.Y), sy0, sy1);
        var x1 = Math.Clamp((int)MathF.Ceiling(quad.X + quad.Width), sx0, sx1);
        var y1 = Math.Clamp((int)MathF.Ceiling(quad.Y + quad.Height), sy0, sy1);

        var sr = (byte)(quad.Rgba & 0xFF);
        var sg = (byte)((quad.Rgba >> 8) & 0xFF);
        var sb = (byte)((quad.Rgba >> 16) & 0xFF);
        var saBase = (quad.Rgba >> 24) & 0xFF;

        for (var y = y0; y < y1; y++)
        {
            var v = (y + 0.5f - quad.Y) / quad.Height;
            var rowFb = y * strideBytes;
            for (var x = x0; x < x1; x++)
            {
                var u = (x + 0.5f - quad.X) / quad.Width;
                var cov = tile.SampleCoverage(u, v, pxRange);
                if (cov <= 0.01f)
                {
                    continue;
                }

                var a = (byte)Math.Clamp((int)(saBase * cov), 0, 255);
                Surface2DRasterizer.BlendPixel(fb, rowFb + (x * 4), sr, sg, sb, a);
            }
        }
    }

    /// <summary>
    /// Analytical signed-distance rounded-rectangle soft bloom glow (H3DC opcode 0x05).
    /// </summary>
    private static void RasterizeBloomQuad(
        Span<byte> fb, int strideBytes, int sx0, int sy0, int sx1, int sy1,
        int rx, int ry, int rw, int rh, float cornerRadius, float glowRadius, uint glowRgba)
    {
        if (rw <= 0 || rh <= 0 || glowRadius <= 0f)
        {
            return;
        }

        var pad = (int)MathF.Ceiling(glowRadius);
        var x0 = Math.Clamp(rx - pad, sx0, sx1);
        var y0 = Math.Clamp(ry - pad, sy0, sy1);
        var x1 = Math.Clamp(rx + rw + pad, sx0, sx1);
        var y1 = Math.Clamp(ry + rh + pad, sy0, sy1);

        var cx = rx + (rw * 0.5f);
        var cy = ry + (rh * 0.5f);
        var halfW = MathF.Max(1f, (rw * 0.5f) - cornerRadius);
        var halfH = MathF.Max(1f, (rh * 0.5f) - cornerRadius);

        var sr = (byte)(glowRgba & 0xFF);
        var sg = (byte)((glowRgba >> 8) & 0xFF);
        var sb = (byte)((glowRgba >> 16) & 0xFF);
        var baseA = (glowRgba >> 24) & 0xFF;

        for (var y = y0; y < y1; y++)
        {
            var dy = MathF.Abs((y + 0.5f) - cy) - halfH;
            var rowFb = y * strideBytes;
            for (var x = x0; x < x1; x++)
            {
                var dx = MathF.Abs((x + 0.5f) - cx) - halfW;
                var ox = MathF.Max(dx, 0f);
                var oy = MathF.Max(dy, 0f);
                var sd = MathF.Sqrt((ox * ox) + (oy * oy)) - cornerRadius;
                if (sd <= 0f || sd >= glowRadius)
                {
                    continue;
                }

                var falloff = 1f - (sd / glowRadius);
                var alpha = (byte)Math.Clamp((int)(baseA * falloff * falloff), 0, 255);
                if (alpha > 0)
                {
                    Surface2DRasterizer.BlendPixel(fb, rowFb + (x * 4), sr, sg, sb, alpha);
                }
            }
        }
    }
}
