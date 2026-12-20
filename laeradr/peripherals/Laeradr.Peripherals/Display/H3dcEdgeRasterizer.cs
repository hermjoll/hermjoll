using System.Buffers.Binary;
using Laeradr.Peripherals.Bus;

namespace Laeradr.Peripherals.Display;

/// <summary>
/// Normative H3DC v1 edge-tile command opcodes executed by <see cref="H3dcEdgeRasterizer"/>
/// via <see cref="DisplayCommandIds.SubmitCommandList"/> (<c>0x0106</c>).
/// Zero OpenGL/Vulkan/Metal dependencies — pure managed deterministic RGBA8888 software silicon.
/// </summary>
public enum H3dcEdgeOpcode
{
    None = 0x00,
    SetClipRect = 0x01,
    Clear = 0x02,
    FillRect = 0x03,
    DrawSdfGlyph = 0x04,
    BlitCurvedQuad = 0x05,
    DrawDropShadowQuad = 0x06,
    DrawRoundedRectQuad = 0x07,
    BeginCurvedSurface = 0x08,
    EndCurvedSurface = 0x09,
}

/// <summary>
/// 76-byte little-endian request payload for <see cref="DisplayCommandIds.SubmitCommandList"/> (<c>0x0106</c>).
/// </summary>
public readonly record struct SubmitCommandListRequest(
    BufferCap CommandBuffer,
    BufferCap TargetFramebuffer,
    uint CommandByteLength,
    uint CommandSchemaVersion,
    uint PresentFlags = 0)
{
    public const int ByteSize = (BufferCap.ByteSize * 2) + 12;
    public const uint PresentImmediateFlag = 1U << 0;

    public byte[] Encode()
    {
        var bytes = new byte[ByteSize];
        CommandBuffer.WriteTo(bytes.AsSpan(0, BufferCap.ByteSize));
        TargetFramebuffer.WriteTo(bytes.AsSpan(BufferCap.ByteSize, BufferCap.ByteSize));
        var tail = bytes.AsSpan(BufferCap.ByteSize * 2);
        BinaryPrimitives.WriteUInt32LittleEndian(tail[0..4], CommandByteLength);
        BinaryPrimitives.WriteUInt32LittleEndian(tail[4..8], CommandSchemaVersion);
        BinaryPrimitives.WriteUInt32LittleEndian(tail[8..12], PresentFlags);
        return bytes;
    }

    public static bool TryDecode(ReadOnlySpan<byte> source, out SubmitCommandListRequest request)
    {
        if (source.Length < ByteSize
            || !BufferCap.TryReadFrom(source[..BufferCap.ByteSize], out var cmdCap)
            || !BufferCap.TryReadFrom(source.Slice(BufferCap.ByteSize, BufferCap.ByteSize), out var fbCap))
        {
            request = default;
            return false;
        }

        var tail = source[(BufferCap.ByteSize * 2)..];
        request = new SubmitCommandListRequest(
            cmdCap,
            fbCap,
            BinaryPrimitives.ReadUInt32LittleEndian(tail[0..4]),
            BinaryPrimitives.ReadUInt32LittleEndian(tail[4..8]),
            BinaryPrimitives.ReadUInt32LittleEndian(tail[8..12]));
        return true;
    }
}

/// <summary>
/// Compact builder for canonical H3DC v1 binary command buffers (32-byte header + N * 40-byte commands + optional trailing payload).
/// </summary>
public sealed class H3dcCommandBufferBuilder
{
    private readonly List<byte[]> _commands = [];
    private readonly List<byte> _payload = [];

    public H3dcCommandBufferBuilder(uint targetWidth, uint targetHeight, uint clearRgba = 0)
    {
        TargetWidth = targetWidth;
        TargetHeight = targetHeight;
        ClearRgba = clearRgba;
    }

    public uint TargetWidth { get; }

    public uint TargetHeight { get; }

    public uint ClearRgba { get; }

    public ushort DirtyX { get; set; }

    public ushort DirtyY { get; set; }

    public ushort DirtyW { get; set; }

    public ushort DirtyH { get; set; }

    public int CommandCount => _commands.Count;

    public void AddSetClipRect(int x, int y, int width, int height) =>
        AddRawCommand(H3dcEdgeOpcode.SetClipRect, 0, x, y, width, height, 0, 0f, 0f, 0f, 0f);

    public void AddClear(uint rgba) =>
        AddRawCommand(H3dcEdgeOpcode.Clear, 0, 0, 0, 0, 0, rgba, 0f, 0f, 0f, 0f);

    public void AddFillRect(int x, int y, int width, int height, uint rgba) =>
        AddRawCommand(H3dcEdgeOpcode.FillRect, 0, x, y, width, height, rgba, 0f, 0f, 0f, 0f);

    public void AddDrawRoundedRectQuad(int x, int y, int width, int height, float cornerRadius, uint rgba, float strokeThickness = 0f) =>
        AddRawCommand(H3dcEdgeOpcode.DrawRoundedRectQuad, 0, x, y, width, height, rgba, cornerRadius, strokeThickness, 0f, 0f);

    public void AddDrawDropShadowQuad(
        int x,
        int y,
        int width,
        int height,
        float cornerRadius,
        float shadowRadius,
        float offsetX,
        float offsetY,
        uint shadowRgba) =>
        AddRawCommand(H3dcEdgeOpcode.DrawDropShadowQuad, 0, x, y, width, height, shadowRgba, cornerRadius, shadowRadius, offsetX, offsetY);

    public void AddDrawSdfGlyph(
        int dstX,
        int dstY,
        int dstWidth,
        int dstHeight,
        uint tintRgba,
        int glyphSrcWidth,
        int glyphSrcHeight,
        ReadOnlySpan<byte> sdfBitmap,
        float edgeThreshold = 0.5f)
    {
        var payloadOffset = AppendPayload(sdfBitmap);
        AddRawCommand(
            H3dcEdgeOpcode.DrawSdfGlyph,
            0,
            dstX,
            dstY,
            dstWidth,
            dstHeight,
            tintRgba,
            payloadOffset,
            glyphSrcWidth,
            glyphSrcHeight,
            edgeThreshold);
    }

    public void AddBlitCurvedQuad(
        int dstX,
        int dstY,
        int dstWidth,
        int dstHeight,
        uint tintRgba,
        float curvature,
        int srcWidth = 0,
        int srcHeight = 0,
        ReadOnlySpan<byte> srcRgbaPixels = default)
    {
        var payloadOffset = srcRgbaPixels.IsEmpty ? 0 : AppendPayload(srcRgbaPixels);
        AddRawCommand(
            H3dcEdgeOpcode.BlitCurvedQuad,
            0,
            dstX,
            dstY,
            dstWidth,
            dstHeight,
            tintRgba,
            curvature,
            payloadOffset,
            srcWidth,
            srcHeight);
    }

    public void AddBeginCurvedSurface(int surfaceWidth, int surfaceHeight, uint clearRgba, float cornerRadius) =>
        AddRawCommand(H3dcEdgeOpcode.BeginCurvedSurface, 0, surfaceWidth, surfaceHeight, 0, 0, clearRgba, cornerRadius, 0f, 0f, 0f);

    public void AddEndCurvedSurface(
        int vpWidth,
        int vpHeight,
        int flags,
        uint shadowRgba,
        float relYawRad,
        float slotArcRad,
        float yCenterOffsetMeters,
        float focalPx,
        int halfHeightMm = 0) =>
        AddRawCommand(H3dcEdgeOpcode.EndCurvedSurface, 0, vpWidth, vpHeight, flags, halfHeightMm, shadowRgba, relYawRad, slotArcRad, yCenterOffsetMeters, focalPx);

    public byte[] Build()
    {
        var cmdBytes = _commands.Count * H3dcEdgeRasterizer.CommandByteSize;
        var totalBytes = H3dcEdgeRasterizer.HeaderByteSize + cmdBytes + _payload.Count;
        var buffer = new byte[totalBytes];
        WriteTo(buffer);
        return buffer;
    }

    public int WriteTo(Span<byte> destination)
    {
        var cmdBytes = _commands.Count * H3dcEdgeRasterizer.CommandByteSize;
        var totalBytes = H3dcEdgeRasterizer.HeaderByteSize + cmdBytes + _payload.Count;
        if (destination.Length < totalBytes)
        {
            throw new ArgumentException($"Destination requires at least {totalBytes} bytes.", nameof(destination));
        }

        H3dcEdgeRasterizer.MagicBytes.CopyTo(destination[0..4]);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[4..8], H3dcEdgeRasterizer.SchemaVersion);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[8..12], TargetWidth);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[12..16], TargetHeight);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[16..20], ClearRgba);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[20..24], (uint)_commands.Count);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[24..26], DirtyX);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[26..28], DirtyY);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[28..30], DirtyW);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[30..32], DirtyH);

        var offset = H3dcEdgeRasterizer.HeaderByteSize;
        for (var i = 0; i < _commands.Count; i++)
        {
            _commands[i].AsSpan().CopyTo(destination.Slice(offset, H3dcEdgeRasterizer.CommandByteSize));
            offset += H3dcEdgeRasterizer.CommandByteSize;
        }

        if (_payload.Count > 0)
        {
            for (var i = 0; i < _payload.Count; i++)
            {
                destination[offset + i] = _payload[i];
            }
        }

        return totalBytes;
    }

    private int AppendPayload(ReadOnlySpan<byte> bytes)
    {
        var start = _payload.Count;
        for (var i = 0; i < bytes.Length; i++)
        {
            _payload.Add(bytes[i]);
        }

        return start;
    }

    private void AddRawCommand(
        H3dcEdgeOpcode opcode,
        ushort flags,
        int arg0,
        int arg1,
        int arg2,
        int arg3,
        uint rgba,
        float f0,
        float f1,
        float f2,
        float f3)
    {
        var rec = new byte[H3dcEdgeRasterizer.CommandByteSize];
        BinaryPrimitives.WriteUInt16LittleEndian(rec.AsSpan(0, 2), (ushort)opcode);
        BinaryPrimitives.WriteUInt16LittleEndian(rec.AsSpan(2, 2), flags);
        BinaryPrimitives.WriteInt32LittleEndian(rec.AsSpan(4, 4), arg0);
        BinaryPrimitives.WriteInt32LittleEndian(rec.AsSpan(8, 4), arg1);
        BinaryPrimitives.WriteInt32LittleEndian(rec.AsSpan(12, 4), arg2);
        BinaryPrimitives.WriteInt32LittleEndian(rec.AsSpan(16, 4), arg3);
        BinaryPrimitives.WriteUInt32LittleEndian(rec.AsSpan(20, 4), rgba);
        BinaryPrimitives.WriteSingleLittleEndian(rec.AsSpan(24, 4), f0);
        BinaryPrimitives.WriteSingleLittleEndian(rec.AsSpan(28, 4), f1);
        BinaryPrimitives.WriteSingleLittleEndian(rec.AsSpan(32, 4), f2);
        BinaryPrimitives.WriteSingleLittleEndian(rec.AsSpan(36, 4), f3);
        _commands.Add(rec);
    }
}

/// <summary>
/// Self-contained deterministic H3DC v1 edge-tile software rasterizer executing inside
/// <see cref="DisplayEdgeActor"/> directly over RGBA8888 <see cref="BufferCap"/> spans with zero heap allocations.
/// </summary>
public static class H3dcEdgeRasterizer
{
    public const uint SchemaVersion = 1;
    public const int HeaderByteSize = 32;
    public const int CommandByteSize = 40;
    public const int MaxCurvedSurfaceWidth = 512;
    public const int MaxCurvedSurfaceHeight = 640;

    private const float CylinderRadiusMeters = 5.0f;
    private const float SlotHalfHeightMeters = 0.81f;

    [ThreadStatic]
    private static byte[]? s_curvedSurfaceScratch;

    public static ReadOnlySpan<byte> MagicBytes => "H3DC"u8;

    public static bool TryExecute(
        ReadOnlySpan<byte> commandBuffer,
        Span<byte> targetFramebuffer,
        out uint targetWidth,
        out uint targetHeight,
        out uint targetStride,
        out uint commandsExecuted,
        out ushort errorCode)
    {
        targetWidth = 0;
        targetHeight = 0;
        targetStride = 0;
        commandsExecuted = 0;
        errorCode = HardwareErrorCodes.ContractViolation;

        if (commandBuffer.Length < HeaderByteSize || !commandBuffer[0..4].SequenceEqual(MagicBytes))
        {
            return false;
        }

        var version = BinaryPrimitives.ReadUInt32LittleEndian(commandBuffer[4..8]);
        targetWidth = BinaryPrimitives.ReadUInt32LittleEndian(commandBuffer[8..12]);
        targetHeight = BinaryPrimitives.ReadUInt32LittleEndian(commandBuffer[12..16]);
        var cmdCount = BinaryPrimitives.ReadUInt32LittleEndian(commandBuffer[20..24]);

        if (version != SchemaVersion || targetWidth == 0 || targetHeight == 0 || targetWidth > 7680 || targetHeight > 4320)
        {
            return false;
        }

        if (!DisplayMode.TryComputeAlignedStride(targetWidth, PixelFormat.Rgba8888Srgb, out targetStride))
        {
            errorCode = HardwareErrorCodes.BufferFault;
            return false;
        }

        var requiredFbBytes = (ulong)targetStride * targetHeight;
        if (requiredFbBytes > (ulong)targetFramebuffer.Length)
        {
            errorCode = HardwareErrorCodes.BufferFault;
            return false;
        }

        var cmdTableBytes = (ulong)cmdCount * CommandByteSize;
        if (cmdTableBytes > (ulong)(commandBuffer.Length - HeaderByteSize))
        {
            errorCode = HardwareErrorCodes.ContractViolation;
            return false;
        }

        var payloadStart = HeaderByteSize + (int)cmdTableBytes;
        var trailingPayload = commandBuffer[payloadStart..];

        var width = (int)targetWidth;
        var height = (int)targetHeight;
        var stride = (int)targetStride;

        // First pass: strictly validate every command record (fail-closed before mutating targetFramebuffer!).
        for (uint i = 0; i < cmdCount; i++)
        {
            var rec = commandBuffer.Slice(HeaderByteSize + ((int)i * CommandByteSize), CommandByteSize);
            var opcode = (H3dcEdgeOpcode)BinaryPrimitives.ReadUInt16LittleEndian(rec[0..2]);
            var f0 = BinaryPrimitives.ReadSingleLittleEndian(rec[24..28]);
            var f1 = BinaryPrimitives.ReadSingleLittleEndian(rec[28..32]);
            var f2 = BinaryPrimitives.ReadSingleLittleEndian(rec[32..36]);
            var f3 = BinaryPrimitives.ReadSingleLittleEndian(rec[36..40]);
            if (!float.IsFinite(f0) || !float.IsFinite(f1) || !float.IsFinite(f2) || !float.IsFinite(f3))
            {
                return false;
            }

            switch (opcode)
            {
                case H3dcEdgeOpcode.SetClipRect:
                case H3dcEdgeOpcode.Clear:
                case H3dcEdgeOpcode.FillRect:
                case H3dcEdgeOpcode.DrawDropShadowQuad:
                case H3dcEdgeOpcode.DrawRoundedRectQuad:
                case H3dcEdgeOpcode.BeginCurvedSurface:
                case H3dcEdgeOpcode.EndCurvedSurface:
                    break;

                case H3dcEdgeOpcode.DrawSdfGlyph:
                    {
                        // Validate floating-point bounds BEFORE integer casts (deterministic across x86-64 and ARM64).
                        if (f0 < 0f || f0 > trailingPayload.Length || f1 < 1f || f1 > 4096f || f2 < 1f || f2 > 4096f)
                        {
                            return false;
                        }

                        var pOff = (long)f0;
                        var srcW = (long)f1;
                        var srcH = (long)f2;
                        var needed = srcW * srcH;
                        if (pOff + needed > trailingPayload.Length)
                        {
                            return false;
                        }

                        break;
                    }

                case H3dcEdgeOpcode.BlitCurvedQuad:
                    {
                        if (f2 < 0f || f2 > 4096f || f3 < 0f || f3 > 4096f)
                        {
                            return false;
                        }

                        var srcW = (long)f2;
                        var srcH = (long)f3;
                        if (srcW > 0 && srcH > 0)
                        {
                            if (f1 < 0f || f1 > trailingPayload.Length)
                            {
                                return false;
                            }

                            var pOff = (long)f1;
                            if (pOff + (srcW * srcH * 4L) > trailingPayload.Length)
                            {
                                return false;
                            }
                        }

                        break;
                    }

                default:
                    return false;
            }
        }

        // Second pass: deterministic zero-allocation execution into targetFramebuffer.
        var activeFb = targetFramebuffer;
        var activeW = width;
        var activeH = height;
        var activeStride = stride;
        var clipX0 = 0;
        var clipY0 = 0;
        var clipX1 = width;
        var clipY1 = height;

        var inCurvedSurface = false;
        var surfW = 0;
        var surfH = 0;
        var surfStride = 0;
        var surfCornerRadius = 0f;
        var savedClipX0 = 0;
        var savedClipY0 = 0;
        var savedClipX1 = width;
        var savedClipY1 = height;

        for (uint i = 0; i < cmdCount; i++)
        {
            var rec = commandBuffer.Slice(HeaderByteSize + ((int)i * CommandByteSize), CommandByteSize);
            var opcode = (H3dcEdgeOpcode)BinaryPrimitives.ReadUInt16LittleEndian(rec[0..2]);
            var arg0 = BinaryPrimitives.ReadInt32LittleEndian(rec[4..8]);
            var arg1 = BinaryPrimitives.ReadInt32LittleEndian(rec[8..12]);
            var arg2 = BinaryPrimitives.ReadInt32LittleEndian(rec[12..16]);
            var arg3 = BinaryPrimitives.ReadInt32LittleEndian(rec[16..20]);
            var rgba = BinaryPrimitives.ReadUInt32LittleEndian(rec[20..24]);
            var f0 = BinaryPrimitives.ReadSingleLittleEndian(rec[24..28]);
            var f1 = BinaryPrimitives.ReadSingleLittleEndian(rec[28..32]);
            var f2 = BinaryPrimitives.ReadSingleLittleEndian(rec[32..36]);
            var f3 = BinaryPrimitives.ReadSingleLittleEndian(rec[36..40]);

            switch (opcode)
            {
                case H3dcEdgeOpcode.SetClipRect:
                    clipX0 = Math.Clamp(arg0, 0, activeW);
                    clipY0 = Math.Clamp(arg1, 0, activeH);
                    clipX1 = (int)Math.Clamp((long)arg0 + arg2, clipX0, activeW);
                    clipY1 = (int)Math.Clamp((long)arg1 + arg3, clipY0, activeH);
                    break;

                case H3dcEdgeOpcode.Clear:
                    ClearRegion(activeFb, activeStride, clipX0, clipY0, clipX1, clipY1, rgba);
                    break;

                case H3dcEdgeOpcode.FillRect:
                    FillRect(activeFb, activeStride, clipX0, clipY0, clipX1, clipY1, arg0, arg1, arg2, arg3, rgba);
                    break;

                case H3dcEdgeOpcode.DrawSdfGlyph:
                    DrawSdfGlyph(
                        activeFb,
                        activeStride,
                        clipX0,
                        clipY0,
                        clipX1,
                        clipY1,
                        arg0,
                        arg1,
                        arg2,
                        arg3,
                        rgba,
                        trailingPayload.Slice((int)f0, (int)f1 * (int)f2),
                        (int)f1,
                        (int)f2,
                        f3);
                    break;

                case H3dcEdgeOpcode.BlitCurvedQuad:
                    BlitCurvedQuad(
                        activeFb,
                        activeStride,
                        clipX0,
                        clipY0,
                        clipX1,
                        clipY1,
                        arg0,
                        arg1,
                        arg2,
                        arg3,
                        rgba,
                        f0,
                        (int)f2 > 0 && (int)f3 > 0 ? trailingPayload.Slice((int)f1, (int)f2 * (int)f3 * 4) : ReadOnlySpan<byte>.Empty,
                        (int)f2,
                        (int)f3);
                    break;

                case H3dcEdgeOpcode.DrawDropShadowQuad:
                    DrawDropShadowQuad(
                        activeFb,
                        activeStride,
                        clipX0,
                        clipY0,
                        clipX1,
                        clipY1,
                        arg0,
                        arg1,
                        arg2,
                        arg3,
                        f0,
                        f1,
                        f2,
                        f3,
                        rgba);
                    break;

                case H3dcEdgeOpcode.DrawRoundedRectQuad:
                    DrawRoundedRectQuad(
                        activeFb,
                        activeStride,
                        clipX0,
                        clipY0,
                        clipX1,
                        clipY1,
                        arg0,
                        arg1,
                        arg2,
                        arg3,
                        f0,
                        f1,
                        rgba);
                    break;

                case H3dcEdgeOpcode.BeginCurvedSurface:
                    if (!inCurvedSurface
                        && arg0 > 0
                        && arg1 > 0
                        && arg0 <= MaxCurvedSurfaceWidth
                        && arg1 <= MaxCurvedSurfaceHeight)
                    {
                        var scratch = s_curvedSurfaceScratch;
                        const int maxScratchBytes = MaxCurvedSurfaceWidth * MaxCurvedSurfaceHeight * 4;
                        if (scratch is null || scratch.Length < maxScratchBytes)
                        {
                            scratch = new byte[maxScratchBytes];
                            s_curvedSurfaceScratch = scratch;
                        }

                        surfW = arg0;
                        surfH = arg1;
                        surfStride = surfW * 4;
                        surfCornerRadius = Math.Clamp(f0, 0f, MathF.Min(surfW, surfH) * 0.5f);

                        savedClipX0 = clipX0;
                        savedClipY0 = clipY0;
                        savedClipX1 = clipX1;
                        savedClipY1 = clipY1;

                        activeFb = scratch.AsSpan(0, surfH * surfStride);
                        activeW = surfW;
                        activeH = surfH;
                        activeStride = surfStride;
                        clipX0 = 0;
                        clipY0 = 0;
                        clipX1 = surfW;
                        clipY1 = surfH;

                        ClearRegion(activeFb, surfStride, 0, 0, surfW, surfH, rgba);
                        inCurvedSurface = true;
                    }

                    break;

                case H3dcEdgeOpcode.EndCurvedSurface:
                    if (inCurvedSurface)
                    {
                        var surfSpan = activeFb;
                        inCurvedSurface = false;
                        activeFb = targetFramebuffer;
                        activeW = width;
                        activeH = height;
                        activeStride = stride;
                        clipX0 = savedClipX0;
                        clipY0 = savedClipY0;
                        clipX1 = savedClipX1;
                        clipY1 = savedClipY1;

                        if (arg0 > 0 && arg1 > 0 && f1 > 0.005f && f3 > 10f)
                        {
                            var slotHalfHeightMeters = arg3 > 0
                                ? Math.Clamp(arg3 * 0.001f, 0.05f, 4.0f)
                                : SlotHalfHeightMeters;
                            ApplyRoundedCornerAlphaMask(surfSpan, surfW, surfH, surfStride, surfCornerRadius);
                            ProjectCurvedSurfaceToFramebuffer(
                                targetFramebuffer,
                                stride,
                                clipX0,
                                clipY0,
                                clipX1,
                                clipY1,
                                surfSpan,
                                surfW,
                                surfH,
                                surfCornerRadius,
                                arg0,
                                arg1,
                                arg2,
                                rgba,
                                f0,
                                f1,
                                f2,
                                f3,
                                slotHalfHeightMeters);
                        }
                    }

                    break;
            }
        }

        commandsExecuted = cmdCount;
        errorCode = 0;
        return true;
    }

    private static void ClearRegion(Span<byte> fb, int stride, int x0, int y0, int x1, int y1, uint rgba)
    {
        if (x0 >= x1 || y0 >= y1)
        {
            return;
        }

        var r = (byte)(rgba & 0xFF);
        var g = (byte)((rgba >> 8) & 0xFF);
        var b = (byte)((rgba >> 16) & 0xFF);
        var a = (byte)((rgba >> 24) & 0xFF);

        // Fill first scanline then memcpy subsequent scanlines for maximum memory throughput.
        var firstRowStart = (y0 * stride) + (x0 * 4);
        var rowByteCount = (x1 - x0) * 4;
        var firstRow = fb.Slice(firstRowStart, rowByteCount);
        for (var i = 0; i < rowByteCount; i += 4)
        {
            firstRow[i] = r;
            firstRow[i + 1] = g;
            firstRow[i + 2] = b;
            firstRow[i + 3] = a;
        }

        for (var y = y0 + 1; y < y1; y++)
        {
            firstRow.CopyTo(fb.Slice((y * stride) + (x0 * 4), rowByteCount));
        }
    }

    private static void FillRect(
        Span<byte> fb,
        int stride,
        int clipX0,
        int clipY0,
        int clipX1,
        int clipY1,
        int x,
        int y,
        int w,
        int h,
        uint rgba)
    {
        if (w <= 0 || h <= 0)
        {
            return;
        }

        var a = (byte)((rgba >> 24) & 0xFF);
        if (a == 0)
        {
            return;
        }

        var rx0 = Math.Max(clipX0, x);
        var ry0 = Math.Max(clipY0, y);
        var rx1 = (int)Math.Min((long)clipX1, (long)x + w);
        var ry1 = (int)Math.Min((long)clipY1, (long)y + h);
        if (rx0 >= rx1 || ry0 >= ry1)
        {
            return;
        }

        if (a == 255)
        {
            ClearRegion(fb, stride, rx0, ry0, rx1, ry1, rgba);
            return;
        }

        var r = (byte)(rgba & 0xFF);
        var g = (byte)((rgba >> 8) & 0xFF);
        var b = (byte)((rgba >> 16) & 0xFF);
        for (var py = ry0; py < ry1; py++)
        {
            var row = py * stride;
            for (var px = rx0; px < rx1; px++)
            {
                BlendPixel(fb, row + (px * 4), r, g, b, a);
            }
        }
    }

    private static void DrawSdfGlyph(
        Span<byte> fb,
        int stride,
        int clipX0,
        int clipY0,
        int clipX1,
        int clipY1,
        int dstX,
        int dstY,
        int dstW,
        int dstH,
        uint rgba,
        ReadOnlySpan<byte> sdf,
        int srcW,
        int srcH,
        float edgeThreshold)
    {
        if (dstW <= 0 || dstH <= 0 || srcW <= 0 || srcH <= 0 || (long)srcW * srcH > sdf.Length)
        {
            return;
        }

        var r = (byte)(rgba & 0xFF);
        var g = (byte)((rgba >> 8) & 0xFF);
        var b = (byte)((rgba >> 16) & 0xFF);
        var baseA = (byte)((rgba >> 24) & 0xFF);
        if (baseA == 0)
        {
            return;
        }

        var rx0 = Math.Max(clipX0, dstX);
        var ry0 = Math.Max(clipY0, dstY);
        var rx1 = (int)Math.Min((long)clipX1, (long)dstX + dstW);
        var ry1 = (int)Math.Min((long)clipY1, (long)dstY + dstH);
        if (rx0 >= rx1 || ry0 >= ry1)
        {
            return;
        }

        var threshold = Math.Clamp(edgeThreshold, 0.05f, 0.95f);
        var scaleX = (float)srcW / dstW;
        var scaleY = (float)srcH / dstH;
        var texelsPerPx = MathF.Max(scaleX, scaleY);
        var halfSmooth = Math.Clamp(0.0625f * texelsPerPx, 0.025f, 0.22f);
        halfSmooth = MathF.Min(halfSmooth, MathF.Min(threshold, 1f - threshold));
        var edge0 = threshold - halfSmooth;
        var edge1 = threshold + halfSmooth;

        var maxSrcX = srcW - 1;
        var maxSrcY = srcH - 1;
        const float inv255 = 1f / 255f;

        for (var py = ry0; py < ry1; py++)
        {
            var fy = Math.Clamp((((py - dstY) + 0.5f) * scaleY) - 0.5f, 0f, maxSrcY);
            var y0 = (int)fy;
            var y1 = y0 < maxSrcY ? y0 + 1 : maxSrcY;
            var ty = fy - y0;
            var oneMinusTy = 1f - ty;

            var row = py * stride;
            var srcRow0 = y0 * srcW;
            var srcRow1 = y1 * srcW;

            for (var px = rx0; px < rx1; px++)
            {
                var fx = Math.Clamp((((px - dstX) + 0.5f) * scaleX) - 0.5f, 0f, maxSrcX);
                var x0 = (int)fx;
                var x1 = x0 < maxSrcX ? x0 + 1 : maxSrcX;
                var tx = fx - x0;
                var oneMinusTx = 1f - tx;

                var s00 = sdf[srcRow0 + x0];
                var s10 = sdf[srcRow0 + x1];
                var s01 = sdf[srcRow1 + x0];
                var s11 = sdf[srcRow1 + x1];

                var top = (s00 * oneMinusTx) + (s10 * tx);
                var bot = (s01 * oneMinusTx) + (s11 * tx);
                var sample = ((top * oneMinusTy) + (bot * ty)) * inv255;

                var cov = SmoothStep(edge0, edge1, sample);
                var alpha = (byte)Math.Clamp((int)MathF.Round(baseA * cov), 0, 255);
                if (alpha > 0)
                {
                    BlendPixel(fb, row + (px * 4), r, g, b, alpha);
                }
            }
        }
    }

    private static void BlitCurvedQuad(
        Span<byte> fb,
        int stride,
        int clipX0,
        int clipY0,
        int clipX1,
        int clipY1,
        int dstX,
        int dstY,
        int dstW,
        int dstH,
        uint rgba,
        float curvature,
        ReadOnlySpan<byte> srcRgba,
        int srcW,
        int srcH)
    {
        if (dstW <= 0 || dstH <= 0)
        {
            return;
        }

        var tr = (byte)(rgba & 0xFF);
        var tg = (byte)((rgba >> 8) & 0xFF);
        var tb = (byte)((rgba >> 16) & 0xFF);
        var ta = (byte)((rgba >> 24) & 0xFF);
        if (ta == 0)
        {
            return;
        }

        var hasTex = !srcRgba.IsEmpty && srcW > 0 && srcH > 0;
        var curveAmp = Math.Clamp(curvature, -0.35f, 0.35f);
        var padY = (long)Math.Ceiling(Math.Abs((double)curveAmp) * dstH) + 1L;

        var rx0 = Math.Max(clipX0, dstX);
        var rx1 = (int)Math.Min((long)clipX1, (long)dstX + dstW);
        var ry0 = (int)Math.Max((long)clipY0, (long)dstY - padY);
        var ry1 = (int)Math.Min((long)clipY1, (long)dstY + dstH + padY);
        if (rx0 >= rx1 || ry0 >= ry1)
        {
            return;
        }

        var invW = 1f / dstW;

        for (var px = rx0; px < rx1; px++)
        {
            var u = ((px - dstX) + 0.5f) * invW;
            var centered = (u * 2f) - 1f;
            var bend = curveAmp * (1f - (centered * centered)) * dstH;
            var colTop = dstY - bend;
            var colH = dstH + (2f * bend);
            if (colH <= 0.5f)
            {
                continue;
            }

            var invColH = 1f / colH;
            var colY0 = (int)Math.Clamp(Math.Floor((double)colTop), ry0, ry1);
            var colY1 = (int)Math.Clamp(Math.Ceiling((double)colTop + colH), ry0, ry1);

            for (var py = colY0; py < colY1; py++)
            {
                var v = ((py - colTop) + 0.5f) * invColH;
                if (v < 0f || v > 1f)
                {
                    continue;
                }

                byte r = tr, g = tg, b = tb, a = ta;
                if (hasTex)
                {
                    SampleBilinearRgba(srcRgba, srcW, srcH, u, v, out var sr, out var sg, out var sb, out var sa);
                    r = (byte)((sr * tr) / 255);
                    g = (byte)((sg * tg) / 255);
                    b = (byte)((sb * tb) / 255);
                    a = (byte)((sa * ta) / 255);
                }

                if (a > 0)
                {
                    BlendPixel(fb, (py * stride) + (px * 4), r, g, b, a);
                }
            }
        }
    }

    private static void DrawDropShadowQuad(
        Span<byte> fb,
        int stride,
        int clipX0,
        int clipY0,
        int clipX1,
        int clipY1,
        int x,
        int y,
        int w,
        int h,
        float cornerRadius,
        float shadowRadius,
        float offsetX,
        float offsetY,
        uint rgba)
    {
        if (w <= 0 || h <= 0)
        {
            return;
        }

        var a = (byte)((rgba >> 24) & 0xFF);
        if (a == 0)
        {
            return;
        }

        var r = (byte)(rgba & 0xFF);
        var g = (byte)((rgba >> 8) & 0xFF);
        var b = (byte)((rgba >> 16) & 0xFF);
        var spread = Math.Clamp(shadowRadius, 1f, 256f);
        var rad = MathF.Min(MathF.Max(0f, cornerRadius), MathF.Min(w, h) * 0.5f);
        var cx = (double)x + offsetX + (w * 0.5);
        var cy = (double)y + offsetY + (h * 0.5);
        var hx = (w * 0.5) - rad;
        var hy = (h * 0.5) - rad;

        var rx0 = (int)Math.Clamp(Math.Floor((double)x + offsetX - spread), clipX0, clipX1);
        var ry0 = (int)Math.Clamp(Math.Floor((double)y + offsetY - spread), clipY0, clipY1);
        var rx1 = (int)Math.Clamp(Math.Ceiling((double)x + offsetX + w + spread), clipX0, clipX1);
        var ry1 = (int)Math.Clamp(Math.Ceiling((double)y + offsetY + h + spread), clipY0, clipY1);

        for (var py = ry0; py < ry1; py++)
        {
            var dy = (float)(Math.Abs((py + 0.5) - cy) - hy);
            var qy = MathF.Max(dy, 0f);
            var row = py * stride;
            for (var px = rx0; px < rx1; px++)
            {
                var dx = (float)(Math.Abs((px + 0.5) - cx) - hx);
                var qx = MathF.Max(dx, 0f);
                var dist = MathF.Sqrt((qx * qx) + (qy * qy)) + MathF.Min(MathF.Max(dx, dy), 0f) - rad;
                if (dist >= spread)
                {
                    continue;
                }

                var t = dist <= 0f ? 1f : 1f - (dist / spread);
                var falloff = t * t;
                var alpha = (byte)Math.Clamp((int)MathF.Round(a * falloff), 0, 255);
                if (alpha > 0)
                {
                    BlendPixel(fb, row + (px * 4), r, g, b, alpha);
                }
            }
        }
    }

    private static void DrawRoundedRectQuad(
        Span<byte> fb,
        int stride,
        int clipX0,
        int clipY0,
        int clipX1,
        int clipY1,
        int x,
        int y,
        int w,
        int h,
        float cornerRadius,
        float strokeThickness,
        uint rgba)
    {
        if (w <= 0 || h <= 0)
        {
            return;
        }

        var a = (byte)((rgba >> 24) & 0xFF);
        if (a == 0)
        {
            return;
        }

        var r = (byte)(rgba & 0xFF);
        var g = (byte)((rgba >> 8) & 0xFF);
        var b = (byte)((rgba >> 16) & 0xFF);
        var rad = MathF.Min(MathF.Max(0f, cornerRadius), MathF.Min(w, h) * 0.5f);
        var isOutline = strokeThickness > 0f;
        var halfStroke = strokeThickness * 0.5f;

        var rx0 = (int)Math.Max((long)clipX0, (long)x - 1);
        var ry0 = (int)Math.Max((long)clipY0, (long)y - 1);
        var rx1 = (int)Math.Min((long)clipX1, (long)x + w + 1);
        var ry1 = (int)Math.Min((long)clipY1, (long)y + h + 1);

        var cx = x + (w * 0.5f);
        var cy = y + (h * 0.5f);
        var hx = (w * 0.5f) - rad;
        var hy = (h * 0.5f) - rad;

        for (var py = ry0; py < ry1; py++)
        {
            var dy = MathF.Abs((py + 0.5f) - cy) - hy;
            var qy = MathF.Max(dy, 0f);
            var row = py * stride;

            for (var px = rx0; px < rx1; px++)
            {
                var dx = MathF.Abs((px + 0.5f) - cx) - hx;
                var qx = MathF.Max(dx, 0f);
                var dist = MathF.Sqrt((qx * qx) + (qy * qy)) + MathF.Min(MathF.Max(dx, dy), 0f) - rad;

                float cov;
                if (isOutline)
                {
                    var edgeDist = MathF.Abs(dist + halfStroke) - halfStroke;
                    cov = Math.Clamp(0.5f - edgeDist, 0f, 1f);
                }
                else
                {
                    cov = Math.Clamp(0.5f - dist, 0f, 1f);
                }

                var alpha = (byte)Math.Clamp((int)MathF.Round(a * cov), 0, 255);
                if (alpha > 0)
                {
                    BlendPixel(fb, row + (px * 4), r, g, b, alpha);
                }
            }
        }
    }

    private static void ApplyRoundedCornerAlphaMask(
        Span<byte> surf,
        int surfW,
        int surfH,
        int surfStride,
        float cornerRadius)
    {
        if (cornerRadius <= 0.5f)
        {
            return;
        }

        var rad = MathF.Min(cornerRadius, MathF.Min(surfW, surfH) * 0.5f);
        var cx = surfW * 0.5f;
        var cy = surfH * 0.5f;
        var hx = cx - rad;
        var hy = cy - rad;
        var cornerBound = Math.Min((int)MathF.Ceiling(rad) + 1, Math.Min(surfW, surfH));

        // Mask only the 4 corner regions (interior pixels strictly have 1.0 coverage).
        MaskCornerBand(surf, surfW, surfStride, 0, cornerBound, cornerBound, cx, cy, hx, hy, rad);
        var botY0 = Math.Max(cornerBound, surfH - cornerBound);
        MaskCornerBand(surf, surfW, surfStride, botY0, surfH, cornerBound, cx, cy, hx, hy, rad);
    }

    private static void MaskCornerBand(
        Span<byte> surf,
        int surfW,
        int surfStride,
        int y0,
        int y1,
        int cornerBoundX,
        float cx,
        float cy,
        float hx,
        float hy,
        float rad)
    {
        var rightX0 = Math.Max(cornerBoundX, surfW - cornerBoundX);
        for (var py = y0; py < y1; py++)
        {
            var dy = MathF.Abs((py + 0.5f) - cy) - hy;
            if (dy <= 0f)
            {
                continue;
            }

            var row = py * surfStride;
            for (var px = 0; px < cornerBoundX; px++)
            {
                var dx = MathF.Abs((px + 0.5f) - cx) - hx;
                if (dx > 0f)
                {
                    var dist = MathF.Sqrt((dx * dx) + (dy * dy)) - rad;
                    var cov = Math.Clamp(0.5f - dist, 0f, 1f);
                    var aOff = row + (px * 4) + 3;
                    surf[aOff] = (byte)Math.Clamp((int)MathF.Round(surf[aOff] * cov), 0, 255);
                }
            }

            for (var px = rightX0; px < surfW; px++)
            {
                var dx = MathF.Abs((px + 0.5f) - cx) - hx;
                if (dx > 0f)
                {
                    var dist = MathF.Sqrt((dx * dx) + (dy * dy)) - rad;
                    var cov = Math.Clamp(0.5f - dist, 0f, 1f);
                    var aOff = row + (px * 4) + 3;
                    surf[aOff] = (byte)Math.Clamp((int)MathF.Round(surf[aOff] * cov), 0, 255);
                }
            }
        }
    }

    private static void ProjectCurvedSurfaceToFramebuffer(
        Span<byte> fb,
        int fbStride,
        int clipX0,
        int clipY0,
        int clipX1,
        int clipY1,
        ReadOnlySpan<byte> surface,
        int surfW,
        int surfH,
        float surfCornerRadius,
        int vpW,
        int vpH,
        int flags,
        uint shadowRgba,
        float relYawRad,
        float slotArcRad,
        float yCenterOffsetMeters,
        float focalPx,
        float slotHalfHeightMeters)
    {
        if (clipX0 >= clipX1 || clipY0 >= clipY1)
        {
            return;
        }

        const float maxVisAngle = 1.490f; // cos(1.490) ~= 0.0807 > 0.08
        const float shadowOffsetY = 6f;
        const float shadowSpread = 14f;

        var halfVpW = vpW * 0.5f;
        var halfVpH = vpH * 0.5f;
        var halfArc = slotArcRad * 0.5f;
        var theta0 = relYawRad - halfArc;
        var theta1 = relYawRad + halfArc;
        var invSlotArc = 1f / slotArcRad;

        var drawShadow = (flags & 1) != 0 && ((shadowRgba >> 24) & 0xFF) > 0;
        if (drawShadow)
        {
            var shadowR = (byte)(shadowRgba & 0xFF);
            var shadowG = (byte)((shadowRgba >> 8) & 0xFF);
            var shadowB = (byte)((shadowRgba >> 16) & 0xFF);
            var shadowA = (byte)((shadowRgba >> 24) & 0xFF);

            var shadowMarginRad = MathF.Min((shadowSpread + 4f) / focalPx, 0.25f);
            var sThetaMin = MathF.Max(theta0 - shadowMarginRad, -maxVisAngle);
            var sThetaMax = MathF.Min(theta1 + shadowMarginRad, maxVisAngle);

            if (sThetaMin < sThetaMax)
            {
                var sx0 = (int)Math.Clamp(Math.Floor((double)halfVpW + (MathF.Tan(sThetaMin) * focalPx) - shadowSpread - 2.0), clipX0, clipX1);
                var sx1 = (int)Math.Clamp(Math.Ceiling((double)halfVpW + (MathF.Tan(sThetaMax) * focalPx) + shadowSpread + 2.0), clipX0, clipX1);

                for (var px = sx0; px < sx1; px++)
                {
                    var dxCam = (px + 0.5f) - halfVpW;
                    var cosTheta = focalPx / MathF.Sqrt((dxCam * dxCam) + (focalPx * focalPx));
                    if (cosTheta <= 0.08f)
                    {
                        continue;
                    }

                    var thetaCam = MathF.Atan2(dxCam, focalPx);
                    var u = ((thetaCam - relYawRad) * invSlotArc) + 0.5f;
                    var pxPerU = (slotArcRad * focalPx) / (cosTheta * cosTheta);
                    var marginU = (shadowSpread + 2f) / MathF.Max(pxPerU, 1f);
                    if (u < -marginU || u > 1f + marginU)
                    {
                        continue;
                    }

                    var wz = CylinderRadiusMeters * cosTheta;
                    var invWzFocal = focalPx / wz;
                    var yTop = halfVpH - ((yCenterOffsetMeters + slotHalfHeightMeters) * invWzFocal);
                    var yBot = halfVpH - ((yCenterOffsetMeters - slotHalfHeightMeters) * invWzFocal);
                    var colH = yBot - yTop;
                    if (colH <= 1f)
                    {
                        continue;
                    }

                    var sTop = yTop + shadowOffsetY;
                    var sBot = yBot + shadowOffsetY;
                    var screenRad = MathF.Min(surfCornerRadius * (colH / surfH), MathF.Min(pxPerU, colH) * 0.5f);
                    var hx = (pxPerU * 0.5f) - screenRad;
                    var hy = (colH * 0.5f) - screenRad;
                    var dxBox = (MathF.Abs(u - 0.5f) * pxPerU) - hx;
                    var qx = MathF.Max(dxBox, 0f);
                    var cyShadow = (sTop + sBot) * 0.5f;

                    var py0 = (int)Math.Clamp(Math.Floor((double)sTop - shadowSpread), clipY0, clipY1);
                    var py1 = (int)Math.Clamp(Math.Ceiling((double)sBot + shadowSpread), clipY0, clipY1);

                    for (var py = py0; py < py1; py++)
                    {
                        var dyBox = MathF.Abs((py + 0.5f) - cyShadow) - hy;
                        var qy = MathF.Max(dyBox, 0f);
                        var dist = MathF.Sqrt((qx * qx) + (qy * qy)) + MathF.Min(MathF.Max(dxBox, dyBox), 0f) - screenRad;
                        if (dist >= shadowSpread)
                        {
                            continue;
                        }

                        var t = dist <= 0f ? 1f : 1f - (dist / shadowSpread);
                        var alpha = (byte)Math.Clamp((int)MathF.Round(shadowA * t * t), 0, 255);
                        if (alpha > 0)
                        {
                            BlendPixel(fb, (py * fbStride) + (px * 4), shadowR, shadowG, shadowB, alpha);
                        }
                    }
                }
            }
        }

        // Second pass: exact analytical pinhole cylindrical surface projection with antialiased edges.
        var bThetaMin = MathF.Max(theta0, -maxVisAngle);
        var bThetaMax = MathF.Min(theta1, maxVisAngle);
        if (bThetaMin >= bThetaMax)
        {
            return;
        }

        var rx0 = (int)Math.Clamp(Math.Floor((double)halfVpW + (MathF.Tan(bThetaMin) * focalPx)) - 2.0, clipX0, clipX1);
        var rx1 = (int)Math.Clamp(Math.Ceiling((double)halfVpW + (MathF.Tan(bThetaMax) * focalPx)) + 2.0, clipX0, clipX1);

        for (var px = rx0; px < rx1; px++)
        {
            var dxCam = (px + 0.5f) - halfVpW;
            var cosTheta = focalPx / MathF.Sqrt((dxCam * dxCam) + (focalPx * focalPx));
            if (cosTheta <= 0.08f)
            {
                continue;
            }

            var thetaCam = MathF.Atan2(dxCam, focalPx);
            var u = ((thetaCam - relYawRad) * invSlotArc) + 0.5f;
            var pxPerU = (slotArcRad * focalPx) / (cosTheta * cosTheta);
            var uEdgePx = MathF.Min(u, 1f - u) * pxPerU;
            var covX = Math.Clamp(uEdgePx + 0.5f, 0f, 1f);
            if (covX <= 0f)
            {
                continue;
            }

            var wz = CylinderRadiusMeters * cosTheta;
            var invWzFocal = focalPx / wz;
            var yTop = halfVpH - ((yCenterOffsetMeters + slotHalfHeightMeters) * invWzFocal);
            var yBot = halfVpH - ((yCenterOffsetMeters - slotHalfHeightMeters) * invWzFocal);
            var colH = yBot - yTop;
            if (colH <= 0.5f)
            {
                continue;
            }

            var invColH = 1f / colH;
            var py0 = (int)Math.Clamp(Math.Floor((double)yTop) - 1.0, clipY0, clipY1);
            var py1 = (int)Math.Clamp(Math.Ceiling((double)yBot) + 1.0, clipY0, clipY1);

            for (var py = py0; py < py1; py++)
            {
                var pyCenter = py + 0.5f;
                var vEdgePx = MathF.Min(pyCenter - yTop, yBot - pyCenter);
                var covY = Math.Clamp(vEdgePx + 0.5f, 0f, 1f);
                if (covY <= 0f)
                {
                    continue;
                }

                var v = (pyCenter - yTop) * invColH;
                SampleBilinearRgba(surface, surfW, surfH, u, v, out var sr, out var sg, out var sb, out var sa);
                if (sa == 0)
                {
                    continue;
                }

                var edgeCov = covX * covY;
                var finalA = edgeCov >= 0.999f ? sa : (byte)Math.Clamp((int)MathF.Round(sa * edgeCov), 0, 255);
                if (finalA > 0)
                {
                    BlendPixel(fb, (py * fbStride) + (px * 4), sr, sg, sb, finalA);
                }
            }
        }
    }

    private static void SampleBilinearRgba(
        ReadOnlySpan<byte> tex,
        int w,
        int h,
        float u,
        float v,
        out byte r,
        out byte g,
        out byte b,
        out byte a)
    {
        var fx = Math.Clamp(u, 0f, 1f) * (w - 1);
        var fy = Math.Clamp(v, 0f, 1f) * (h - 1);
        var x0 = (int)fx;
        var y0 = (int)fy;
        var x1 = Math.Min(x0 + 1, w - 1);
        var y1 = Math.Min(y0 + 1, h - 1);
        var tx = fx - x0;
        var ty = fy - y0;

        var stride = w * 4;
        var i00 = (y0 * stride) + (x0 * 4);
        var i10 = (y0 * stride) + (x1 * 4);
        var i01 = (y1 * stride) + (x0 * 4);
        var i11 = (y1 * stride) + (x1 * 4);

        var w00 = (1f - tx) * (1f - ty);
        var w10 = tx * (1f - ty);
        var w01 = (1f - tx) * ty;
        var w11 = tx * ty;

        r = (byte)Math.Clamp((int)MathF.Round((tex[i00] * w00) + (tex[i10] * w10) + (tex[i01] * w01) + (tex[i11] * w11)), 0, 255);
        g = (byte)Math.Clamp((int)MathF.Round((tex[i00 + 1] * w00) + (tex[i10 + 1] * w10) + (tex[i01 + 1] * w01) + (tex[i11 + 1] * w11)), 0, 255);
        b = (byte)Math.Clamp((int)MathF.Round((tex[i00 + 2] * w00) + (tex[i10 + 2] * w10) + (tex[i01 + 2] * w01) + (tex[i11 + 2] * w11)), 0, 255);
        a = (byte)Math.Clamp((int)MathF.Round((tex[i00 + 3] * w00) + (tex[i10 + 3] * w10) + (tex[i01 + 3] * w01) + (tex[i11 + 3] * w11)), 0, 255);
    }

    private static float SmoothStep(float edge0, float edge1, float x)
    {
        var t = Math.Clamp((x - edge0) / (edge1 - edge0), 0f, 1f);
        return t * t * (3f - (2f * t));
    }

    private static void BlendPixel(Span<byte> fb, int offset, byte sr, byte sg, byte sb, byte sa)
    {
        if (sa == 255)
        {
            fb[offset] = sr;
            fb[offset + 1] = sg;
            fb[offset + 2] = sb;
            fb[offset + 3] = 255;
            return;
        }

        var invA = 255 - sa;
        fb[offset] = (byte)(((sr * sa) + (fb[offset] * invA) + 127) / 255);
        fb[offset + 1] = (byte)(((sg * sa) + (fb[offset + 1] * invA) + 127) / 255);
        fb[offset + 2] = (byte)(((sb * sa) + (fb[offset + 2] * invA) + 127) / 255);
        fb[offset + 3] = (byte)Math.Min(255, sa + ((fb[offset + 3] * invA + 127) / 255));
    }
}
