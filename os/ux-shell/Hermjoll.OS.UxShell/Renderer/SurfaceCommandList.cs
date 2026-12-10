using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Text;
using Hermjoll.OS.UxShell.Scene;
using Laeradr.Isa.Model;

namespace Hermjoll.OS.UxShell.Renderer;

/// <summary>
/// Normative 2D retained SurfaceCommandList opcodes (SPEC-UX-RENDERING-PIPELINE Section 2.1).
/// </summary>
public enum SurfaceCommandOpcode
{
    None = 0x0000,
    ClipPush = 0x0001,
    ClipPop = 0x0002,
    FillRect = 0x0003,
    NineSliceTactile = 0x0004,
    StrokeLine = 0x0005,
    DrawPolyline = 0x0006,
    BlitImage = 0x0007,
    DrawGlyphRun = 0x0008,
    StructureOverlayBox = 0x0009,
    SetAttentionHint = 0x000A,
}

/// <summary>
/// Theme-consistent anti-flat tactile UI surface tokens (SPEC-UX-PRINCIPLES U4).
/// </summary>
public enum TactileStyleToken
{
    None = 0,
    Button = 1,
    Tab = 2,
    RecessedWell = 3,
    Frame = 4,
    Toggle = 5,
    ArrowButton = 6,
    Badge = 7,
}

/// <summary>
/// Tactile interaction state bitmask passed to NineSliceTactile.
/// </summary>
[Flags]
public enum TactileState
{
    None = 0,
    Hover = 1 << 0,
    Pressed = 1 << 1,
    Disabled = 1 << 2,
    Focused = 1 << 3,
}

/// <summary>
/// Normative confinement limits for retained compartment 2D command lists.
/// </summary>
public static class SurfaceCommandLimits
{
    public const int MaxCommandsPerSurface = 8_192;
    public const int MaxBufferBytes = 256 * 1024;
    public const int MaxClipNestingDepth = 16;
    public const int MaxStructureLabelBytes = 32;
    public const float MaxStrokeThicknessPx = 256f;
}

/// <summary>
/// Validated summary of a SurfaceCommandList payload.
/// </summary>
public readonly record struct SurfaceCommandSummary(
    int CommandCount,
    int MaxClipDepthObserved,
    int GlyphRunCount,
    int StructureOverlayBoxCount,
    AttentionUrgency AttentionUrgency,
    uint AttentionGlowOverrideRgba);

/// <summary>
/// Compact little-endian binary builder for retained 2D compartment SurfaceCommandList buffers.
/// </summary>
public sealed class SurfaceCommandBuilder
{
    private readonly List<byte> _bytes = new(1024);

    public int ByteLength => _bytes.Count;

    public void Clear() => _bytes.Clear();

    public void ClipPush(float x, float y, float w, float h)
    {
        WriteU16((ushort)SurfaceCommandOpcode.ClipPush);
        WriteF32(x);
        WriteF32(y);
        WriteF32(w);
        WriteF32(h);
    }

    public void ClipPop() => WriteU16((ushort)SurfaceCommandOpcode.ClipPop);

    public void FillRect(float x, float y, float w, float h, float radius, uint rgba)
    {
        WriteU16((ushort)SurfaceCommandOpcode.FillRect);
        WriteF32(x);
        WriteF32(y);
        WriteF32(w);
        WriteF32(h);
        WriteF32(radius);
        WriteU32(rgba);
    }

    public void NineSliceTactile(float x, float y, float w, float h, TactileStyleToken style, TactileState state)
    {
        WriteU16((ushort)SurfaceCommandOpcode.NineSliceTactile);
        WriteF32(x);
        WriteF32(y);
        WriteF32(w);
        WriteF32(h);
        WriteU16((ushort)style);
        WriteU16((ushort)state);
    }

    public void StrokeLine(float x1, float y1, float x2, float y2, float thickness, uint rgba)
    {
        WriteU16((ushort)SurfaceCommandOpcode.StrokeLine);
        WriteF32(x1);
        WriteF32(y1);
        WriteF32(x2);
        WriteF32(y2);
        WriteF32(thickness);
        WriteU32(rgba);
    }

    public void DrawPolyline(ReadOnlySpan<(float X, float Y)> points, float thickness, uint rgba)
    {
        if (points.Length > ushort.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(points), "DrawPolyline point count exceeds ushort.MaxValue.");
        }

        WriteU16((ushort)SurfaceCommandOpcode.DrawPolyline);
        WriteU16((ushort)points.Length);
        WriteF32(thickness);
        WriteU32(rgba);
        for (var i = 0; i < points.Length; i++)
        {
            WriteF32(points[i].X);
            WriteF32(points[i].Y);
        }
    }

    public void BlitImage(
        float dstX, float dstY, float dstW, float dstH,
        ContentHash imageHash,
        RectF srcRect,
        uint tintRgba = 0xFFFFFFFF)
    {
        WriteU16((ushort)SurfaceCommandOpcode.BlitImage);
        WriteF32(dstX);
        WriteF32(dstY);
        WriteF32(dstW);
        WriteF32(dstH);
        Span<byte> hashBuf = stackalloc byte[ContentHash.ByteLength];
        imageHash.WriteTo(hashBuf);
        _bytes.AddRange(hashBuf);
        WriteF32(srcRect.X);
        WriteF32(srcRect.Y);
        WriteF32(srcRect.Width);
        WriteF32(srcRect.Height);
        WriteU32(tintRgba);
    }

    public void DrawGlyphRun(
        ContentHash fontHash,
        float originX,
        float originY,
        float sizePx,
        uint rgba,
        ushort flags,
        ReadOnlySpan<(uint GlyphId, float Dx, float Dy)> glyphs)
    {
        if (glyphs.Length > ushort.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(glyphs), "DrawGlyphRun glyph count exceeds ushort.MaxValue.");
        }

        WriteU16((ushort)SurfaceCommandOpcode.DrawGlyphRun);
        Span<byte> hashBuf = stackalloc byte[ContentHash.ByteLength];
        fontHash.WriteTo(hashBuf);
        _bytes.AddRange(hashBuf);
        WriteF32(originX);
        WriteF32(originY);
        WriteF32(sizePx);
        WriteU32(rgba);
        WriteU16(flags);
        WriteU16((ushort)glyphs.Length);
        for (var i = 0; i < glyphs.Length; i++)
        {
            WriteU32(glyphs[i].GlyphId);
            WriteF32(glyphs[i].Dx);
            WriteF32(glyphs[i].Dy);
        }
    }

    public void StructureOverlayBox(float x, float y, float w, float h, ushort nodeKind, byte depth, string label)
    {
        ArgumentNullException.ThrowIfNull(label);
        WriteU16((ushort)SurfaceCommandOpcode.StructureOverlayBox);
        WriteF32(x);
        WriteF32(y);
        WriteF32(w);
        WriteF32(h);
        WriteU16(nodeKind);
        _bytes.Add(depth);
        var utf8 = Encoding.UTF8.GetBytes(label);
        var len = (byte)Math.Min(utf8.Length, SurfaceCommandLimits.MaxStructureLabelBytes);
        _bytes.Add(len);
        _bytes.AddRange(utf8.AsSpan(0, len));
    }

    public void SetAttentionHint(AttentionUrgency urgency, uint glowRgbaOverride = 0)
    {
        WriteU16((ushort)SurfaceCommandOpcode.SetAttentionHint);
        _bytes.Add((byte)urgency);
        WriteU32(glowRgbaOverride);
    }

    public byte[] ToArray() => [.. _bytes];

    private void WriteU16(ushort v)
    {
        Span<byte> b = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(b, v);
        _bytes.AddRange(b);
    }

    private void WriteU32(uint v)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(b, v);
        _bytes.AddRange(b);
    }

    private void WriteF32(float v)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteSingleLittleEndian(b, v);
        _bytes.AddRange(b);
    }
}

/// <summary>
/// Strict validator for untrusted compartment SurfaceCommandList buffers.
/// Rejects unbalanced ClipPush/ClipPop, clip depth > 16, NaN/non-finite coordinates, unknown opcodes,
/// truncated streams, or oversized buffers with ContractViolation / InvalidArgument.
/// </summary>
public static class SurfaceCommandValidator
{
    public static UxResult<SurfaceCommandSummary> Validate(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length > SurfaceCommandLimits.MaxBufferBytes)
        {
            return UxResult.Fail<SurfaceCommandSummary>(UxErrorCodes.InvalidArgument, "SurfaceCommandList exceeds 256 KiB limit.");
        }

        var cursor = 0;
        var cmdCount = 0;
        var clipDepth = 0;
        var maxClipDepth = 0;
        var glyphRuns = 0;
        var structBoxes = 0;
        var attention = AttentionUrgency.None;
        uint glowOverride = 0;

        while (cursor < bytes.Length)
        {
            if (cmdCount >= SurfaceCommandLimits.MaxCommandsPerSurface)
            {
                return UxResult.Fail<SurfaceCommandSummary>(UxErrorCodes.ContractViolation, "SurfaceCommandList exceeds max command count (8192).");
            }

            if (bytes.Length - cursor < 2)
            {
                return UxResult.Fail<SurfaceCommandSummary>(UxErrorCodes.InvalidArgument, "Truncated opcode.");
            }

            var opcode = (SurfaceCommandOpcode)BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(cursor, 2));
            cursor += 2;
            cmdCount++;

            switch (opcode)
            {
                case SurfaceCommandOpcode.ClipPush:
                    {
                        if (!TryReadFiniteRect(bytes, ref cursor, out var rect))
                        {
                            return UxResult.Fail<SurfaceCommandSummary>(UxErrorCodes.InvalidArgument, "Invalid ClipPush coordinates.");
                        }

                        if (rect.Width < 0f || rect.Height < 0f)
                        {
                            return UxResult.Fail<SurfaceCommandSummary>(UxErrorCodes.InvalidArgument, "Negative ClipPush dimensions.");
                        }

                        clipDepth++;
                        if (clipDepth > SurfaceCommandLimits.MaxClipNestingDepth)
                        {
                            return UxResult.Fail<SurfaceCommandSummary>(UxErrorCodes.ContractViolation, "ClipPush nesting depth exceeds 16.");
                        }

                        if (clipDepth > maxClipDepth)
                        {
                            maxClipDepth = clipDepth;
                        }

                        break;
                    }

                case SurfaceCommandOpcode.ClipPop:
                    if (clipDepth <= 0)
                    {
                        return UxResult.Fail<SurfaceCommandSummary>(UxErrorCodes.ContractViolation, "ClipPop underflow.");
                    }

                    clipDepth--;
                    break;

                case SurfaceCommandOpcode.FillRect:
                    {
                        if (!TryReadFiniteRect(bytes, ref cursor, out var rect) ||
                            !TryReadF32(bytes, ref cursor, out var radius) ||
                            !TryReadU32(bytes, ref cursor, out _))
                        {
                            return UxResult.Fail<SurfaceCommandSummary>(UxErrorCodes.InvalidArgument, "Invalid FillRect command.");
                        }

                        if (rect.Width < 0f || rect.Height < 0f || !float.IsFinite(radius) || radius < 0f)
                        {
                            return UxResult.Fail<SurfaceCommandSummary>(UxErrorCodes.InvalidArgument, "Non-finite or negative FillRect parameters.");
                        }

                        break;
                    }

                case SurfaceCommandOpcode.NineSliceTactile:
                    {
                        if (!TryReadFiniteRect(bytes, ref cursor, out var rect) ||
                            !TryReadU16(bytes, ref cursor, out _) ||
                            !TryReadU16(bytes, ref cursor, out _))
                        {
                            return UxResult.Fail<SurfaceCommandSummary>(UxErrorCodes.InvalidArgument, "Invalid NineSliceTactile command.");
                        }

                        if (rect.Width < 0f || rect.Height < 0f)
                        {
                            return UxResult.Fail<SurfaceCommandSummary>(UxErrorCodes.InvalidArgument, "Negative NineSliceTactile dimensions.");
                        }

                        break;
                    }

                case SurfaceCommandOpcode.StrokeLine:
                    {
                        if (!TryReadF32(bytes, ref cursor, out var x1) ||
                            !TryReadF32(bytes, ref cursor, out var y1) ||
                            !TryReadF32(bytes, ref cursor, out var x2) ||
                            !TryReadF32(bytes, ref cursor, out var y2) ||
                            !TryReadF32(bytes, ref cursor, out var thickness) ||
                            !TryReadU32(bytes, ref cursor, out _))
                        {
                            return UxResult.Fail<SurfaceCommandSummary>(UxErrorCodes.InvalidArgument, "Truncated StrokeLine.");
                        }

                        if (!float.IsFinite(x1) || !float.IsFinite(y1) || !float.IsFinite(x2) || !float.IsFinite(y2) ||
                            !float.IsFinite(thickness) || thickness <= 0f || thickness > SurfaceCommandLimits.MaxStrokeThicknessPx)
                        {
                            return UxResult.Fail<SurfaceCommandSummary>(UxErrorCodes.InvalidArgument, "Non-finite or out-of-range StrokeLine parameters.");
                        }

                        break;
                    }

                case SurfaceCommandOpcode.DrawPolyline:
                    {
                        if (!TryReadU16(bytes, ref cursor, out var ptCount) ||
                            !TryReadF32(bytes, ref cursor, out var thickness) ||
                            !TryReadU32(bytes, ref cursor, out _))
                        {
                            return UxResult.Fail<SurfaceCommandSummary>(UxErrorCodes.InvalidArgument, "Truncated DrawPolyline.");
                        }

                        if (!float.IsFinite(thickness) || thickness <= 0f || thickness > SurfaceCommandLimits.MaxStrokeThicknessPx ||
                            bytes.Length - cursor < ptCount * 8)
                        {
                            return UxResult.Fail<SurfaceCommandSummary>(UxErrorCodes.InvalidArgument, "Invalid DrawPolyline parameters.");
                        }

                        for (var p = 0; p < ptCount; p++)
                        {
                            if (!TryReadF32(bytes, ref cursor, out var px) || !TryReadF32(bytes, ref cursor, out var py) ||
                                !float.IsFinite(px) || !float.IsFinite(py))
                            {
                                return UxResult.Fail<SurfaceCommandSummary>(UxErrorCodes.InvalidArgument, "Non-finite DrawPolyline vertex.");
                            }
                        }

                        break;
                    }

                case SurfaceCommandOpcode.BlitImage:
                    {
                        if (!TryReadFiniteRect(bytes, ref cursor, out var dst) ||
                            bytes.Length - cursor < ContentHash.ByteLength + 20)
                        {
                            return UxResult.Fail<SurfaceCommandSummary>(UxErrorCodes.InvalidArgument, "Truncated BlitImage.");
                        }

                        cursor += ContentHash.ByteLength;
                        if (!TryReadFiniteRect(bytes, ref cursor, out var src) || !TryReadU32(bytes, ref cursor, out _))
                        {
                            return UxResult.Fail<SurfaceCommandSummary>(UxErrorCodes.InvalidArgument, "Invalid BlitImage src rect.");
                        }

                        if (dst.Width < 0f || dst.Height < 0f || src.Width < 0f || src.Height < 0f)
                        {
                            return UxResult.Fail<SurfaceCommandSummary>(UxErrorCodes.InvalidArgument, "Negative BlitImage dimensions.");
                        }

                        break;
                    }

                case SurfaceCommandOpcode.DrawGlyphRun:
                    {
                        if (bytes.Length - cursor < ContentHash.ByteLength + 20)
                        {
                            return UxResult.Fail<SurfaceCommandSummary>(UxErrorCodes.InvalidArgument, "Truncated DrawGlyphRun header.");
                        }

                        cursor += ContentHash.ByteLength;
                        if (!TryReadF32(bytes, ref cursor, out var ox) ||
                            !TryReadF32(bytes, ref cursor, out var oy) ||
                            !TryReadF32(bytes, ref cursor, out var sizePx) ||
                            !TryReadU32(bytes, ref cursor, out _) ||
                            !TryReadU16(bytes, ref cursor, out _) ||
                            !TryReadU16(bytes, ref cursor, out var gCount))
                        {
                            return UxResult.Fail<SurfaceCommandSummary>(UxErrorCodes.InvalidArgument, "Truncated DrawGlyphRun fields.");
                        }

                        if (!float.IsFinite(ox) || !float.IsFinite(oy) || !float.IsFinite(sizePx) || sizePx <= 0f ||
                            bytes.Length - cursor < gCount * 12)
                        {
                            return UxResult.Fail<SurfaceCommandSummary>(UxErrorCodes.InvalidArgument, "Invalid DrawGlyphRun parameters.");
                        }

                        for (var g = 0; g < gCount; g++)
                        {
                            cursor += 4; // glyphId
                            if (!TryReadF32(bytes, ref cursor, out var dx) || !TryReadF32(bytes, ref cursor, out var dy) ||
                                !float.IsFinite(dx) || !float.IsFinite(dy))
                            {
                                return UxResult.Fail<SurfaceCommandSummary>(UxErrorCodes.InvalidArgument, "Non-finite glyph offset.");
                            }
                        }

                        glyphRuns++;
                        break;
                    }

                case SurfaceCommandOpcode.StructureOverlayBox:
                    {
                        if (!TryReadFiniteRect(bytes, ref cursor, out var rect) ||
                            !TryReadU16(bytes, ref cursor, out _) ||
                            bytes.Length - cursor < 2)
                        {
                            return UxResult.Fail<SurfaceCommandSummary>(UxErrorCodes.InvalidArgument, "Truncated StructureOverlayBox.");
                        }

                        cursor++; // depth
                        var labelLen = bytes[cursor++];
                        if (labelLen > SurfaceCommandLimits.MaxStructureLabelBytes || bytes.Length - cursor < labelLen ||
                            rect.Width < 0f || rect.Height < 0f)
                        {
                            return UxResult.Fail<SurfaceCommandSummary>(UxErrorCodes.InvalidArgument, "Invalid StructureOverlayBox label or bounds.");
                        }

                        cursor += labelLen;
                        structBoxes++;
                        break;
                    }

                case SurfaceCommandOpcode.SetAttentionHint:
                    {
                        if (bytes.Length - cursor < 5)
                        {
                            return UxResult.Fail<SurfaceCommandSummary>(UxErrorCodes.InvalidArgument, "Truncated SetAttentionHint.");
                        }

                        var rawUrgency = bytes[cursor++];
                        if (rawUrgency > (byte)AttentionUrgency.ActionRequired)
                        {
                            return UxResult.Fail<SurfaceCommandSummary>(UxErrorCodes.InvalidArgument, "Invalid AttentionUrgency value.");
                        }

                        attention = (AttentionUrgency)rawUrgency;
                        glowOverride = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(cursor, 4));
                        cursor += 4;
                        break;
                    }

                default:
                    return UxResult.Fail<SurfaceCommandSummary>(UxErrorCodes.ContractViolation, $"Unknown SurfaceCommandOpcode 0x{(ushort)opcode:X4}.");
            }
        }

        if (clipDepth != 0)
        {
            return UxResult.Fail<SurfaceCommandSummary>(UxErrorCodes.ContractViolation, $"Unclosed ClipPush stack (depth={clipDepth}).");
        }

        return UxResult.Ok(new SurfaceCommandSummary(
            cmdCount,
            maxClipDepth,
            glyphRuns,
            structBoxes,
            attention,
            glowOverride));
    }

    private static bool TryReadU16(ReadOnlySpan<byte> src, ref int cursor, out ushort v)
    {
        if (src.Length - cursor < 2)
        {
            v = 0;
            return false;
        }

        v = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(cursor, 2));
        cursor += 2;
        return true;
    }

    private static bool TryReadU32(ReadOnlySpan<byte> src, ref int cursor, out uint v)
    {
        if (src.Length - cursor < 4)
        {
            v = 0;
            return false;
        }

        v = BinaryPrimitives.ReadUInt32LittleEndian(src.Slice(cursor, 4));
        cursor += 4;
        return true;
    }

    private static bool TryReadF32(ReadOnlySpan<byte> src, ref int cursor, out float v)
    {
        if (src.Length - cursor < 4)
        {
            v = 0f;
            return false;
        }

        v = BinaryPrimitives.ReadSingleLittleEndian(src.Slice(cursor, 4));
        cursor += 4;
        return true;
    }

    private static bool TryReadFiniteRect(ReadOnlySpan<byte> src, ref int cursor, out RectF rect)
    {
        if (TryReadF32(src, ref cursor, out var x) &&
            TryReadF32(src, ref cursor, out var y) &&
            TryReadF32(src, ref cursor, out var w) &&
            TryReadF32(src, ref cursor, out var h) &&
            float.IsFinite(x) && float.IsFinite(y) && float.IsFinite(w) && float.IsFinite(h))
        {
            rect = new RectF(x, y, w, h);
            return true;
        }

        rect = default;
        return false;
    }
}

/// <summary>
/// Deterministic software 2D surface rasterizer executing validated SurfaceCommandList buffers strictly
/// clipped to [0..width, 0..height] and collecting StructureOverlayBox side-table records with zero reflow.
/// </summary>
public static class Surface2DRasterizer
{
    public static UxResult<ImmutableArray<StructureOverlayBoxRecord>> Rasterize(
        ReadOnlySpan<byte> commandBytes,
        Span<byte> rgbaTarget,
        int width,
        int height,
        ThemeTokenSet theme,
        HvgfGlyphAtlas? atlas = null,
        float textScale = 1.0f,
        bool drawStructureOverlay = false,
        IReadOnlyDictionary<ContentHash, (int Width, int Height, byte[] Rgba)>? imageCache = null)
    {
        ArgumentNullException.ThrowIfNull(theme);
        if (width <= 0 || height <= 0 || rgbaTarget.Length < width * height * 4)
        {
            return UxResult.Fail<ImmutableArray<StructureOverlayBoxRecord>>(UxErrorCodes.InvalidArgument, "Invalid target surface buffer.");
        }

        var valid = SurfaceCommandValidator.Validate(commandBytes);
        if (!valid.Succeeded)
        {
            return UxResult.Fail<ImmutableArray<StructureOverlayBoxRecord>>(valid.ErrorCode, valid.Message);
        }

        var fullClip = new RectF(0f, 0f, width, height);
        Span<RectF> clipStack = stackalloc RectF[SurfaceCommandLimits.MaxClipNestingDepth + 1];
        clipStack[0] = fullClip;
        var clipTop = 0;

        var boxes = ImmutableArray.CreateBuilder<StructureOverlayBoxRecord>();
        var cursor = 0;
        var clampedTextScale = Math.Clamp(textScale, AccessibilitySettings.MinTextScale, AccessibilitySettings.MaxTextScale);

        while (cursor < commandBytes.Length)
        {
            var opcode = (SurfaceCommandOpcode)BinaryPrimitives.ReadUInt16LittleEndian(commandBytes.Slice(cursor, 2));
            cursor += 2;
            var activeClip = clipStack[clipTop];

            switch (opcode)
            {
                case SurfaceCommandOpcode.ClipPush:
                    {
                        var r = ReadRect(commandBytes, ref cursor);
                        clipStack[++clipTop] = activeClip.Intersect(r);
                        break;
                    }

                case SurfaceCommandOpcode.ClipPop:
                    clipTop--;
                    break;

                case SurfaceCommandOpcode.FillRect:
                    {
                        var r = ReadRect(commandBytes, ref cursor);
                        var radius = ReadF32(commandBytes, ref cursor);
                        var rgba = ReadU32(commandBytes, ref cursor);
                        DrawFilledRect(rgbaTarget, width, height, r, radius, rgba, activeClip);
                        break;
                    }

                case SurfaceCommandOpcode.NineSliceTactile:
                    {
                        var r = ReadRect(commandBytes, ref cursor);
                        var style = (TactileStyleToken)ReadU16(commandBytes, ref cursor);
                        var state = (TactileState)ReadU16(commandBytes, ref cursor);
                        DrawNineSliceTactile(rgbaTarget, width, height, r, style, state, theme, activeClip);
                        break;
                    }

                case SurfaceCommandOpcode.StrokeLine:
                    {
                        var x1 = ReadF32(commandBytes, ref cursor);
                        var y1 = ReadF32(commandBytes, ref cursor);
                        var x2 = ReadF32(commandBytes, ref cursor);
                        var y2 = ReadF32(commandBytes, ref cursor);
                        var thickness = ReadF32(commandBytes, ref cursor);
                        var rgba = ReadU32(commandBytes, ref cursor);
                        DrawLine(rgbaTarget, width, height, x1, y1, x2, y2, thickness, rgba, activeClip);
                        break;
                    }

                case SurfaceCommandOpcode.DrawPolyline:
                    {
                        var ptCount = ReadU16(commandBytes, ref cursor);
                        var thickness = ReadF32(commandBytes, ref cursor);
                        var rgba = ReadU32(commandBytes, ref cursor);
                        float prevX = 0f, prevY = 0f;
                        for (var p = 0; p < ptCount; p++)
                        {
                            var px = ReadF32(commandBytes, ref cursor);
                            var py = ReadF32(commandBytes, ref cursor);
                            if (p > 0)
                            {
                                DrawLine(rgbaTarget, width, height, prevX, prevY, px, py, thickness, rgba, activeClip);
                            }

                            prevX = px;
                            prevY = py;
                        }

                        break;
                    }

                case SurfaceCommandOpcode.BlitImage:
                    {
                        var dst = ReadRect(commandBytes, ref cursor);
                        var hash = ContentHash.FromBytes(commandBytes.Slice(cursor, ContentHash.ByteLength));
                        cursor += ContentHash.ByteLength;
                        var src = ReadRect(commandBytes, ref cursor);
                        var tint = ReadU32(commandBytes, ref cursor);
                        if (imageCache is not null && imageCache.TryGetValue(hash, out var img))
                        {
                            BlitImageInternal(rgbaTarget, width, height, dst, img.Rgba, img.Width, img.Height, src, tint, activeClip);
                        }
                        else
                        {
                            DrawFilledRect(rgbaTarget, width, height, dst, 0f, tint, activeClip);
                        }

                        break;
                    }

                case SurfaceCommandOpcode.DrawGlyphRun:
                    {
                        cursor += ContentHash.ByteLength; // font hash
                        var ox = ReadF32(commandBytes, ref cursor);
                        var oy = ReadF32(commandBytes, ref cursor);
                        var sizePx = ReadF32(commandBytes, ref cursor) * clampedTextScale;
                        var rgba = ReadU32(commandBytes, ref cursor);
                        cursor += 2; // flags
                        var gCount = ReadU16(commandBytes, ref cursor);

                        for (var g = 0; g < gCount; g++)
                        {
                            var gid = ReadU32(commandBytes, ref cursor);
                            var dx = ReadF32(commandBytes, ref cursor);
                            var dy = ReadF32(commandBytes, ref cursor);
                            if (atlas is not null)
                            {
                                DrawMsdfGlyph(rgbaTarget, width, height, atlas, gid, ox + dx, oy + dy, sizePx, rgba, activeClip);
                            }
                        }

                        break;
                    }

                case SurfaceCommandOpcode.StructureOverlayBox:
                    {
                        var r = ReadRect(commandBytes, ref cursor);
                        var nodeKind = ReadU16(commandBytes, ref cursor);
                        var depth = commandBytes[cursor++];
                        var labelLen = commandBytes[cursor++];
                        var label = Encoding.UTF8.GetString(commandBytes.Slice(cursor, labelLen));
                        cursor += labelLen;
                        boxes.Add(new StructureOverlayBoxRecord(r.X, r.Y, r.Width, r.Height, nodeKind, depth, label));
                        break;
                    }

                case SurfaceCommandOpcode.SetAttentionHint:
                    cursor += 5;
                    break;
            }
        }

        // Paint StructureOverlay STRICTLY on top of unchanged glyph pixels when active!
        if (drawStructureOverlay)
        {
            for (var i = 0; i < boxes.Count; i++)
            {
                var b = boxes[i];
                var r = new RectF(b.X, b.Y, b.Width, b.Height);
                DrawRectOutline(rgbaTarget, width, height, r, 1f, 0xCC0088FF, fullClip);
                // Corner tag pill indicator.
                DrawFilledRect(rgbaTarget, width, height, new RectF(b.X, b.Y, MathF.Min(b.Width, 32f), 8f), 0f, 0xAA0088FF, fullClip);
            }
        }

        return UxResult.Ok(boxes.ToImmutable());
    }

    /// <summary>
    /// Exact analytical signed distance to an axis-aligned rounded box centered at (<paramref name="cx"/>, <paramref name="cy"/>)
    /// with inner half-extents (<paramref name="innerW"/>, <paramref name="innerH"/>) and corner <paramref name="radius"/>.
    /// Negative inside, 0 on boundary, positive outside.
    /// </summary>
    internal static float SdRoundedBox(float px, float py, float cx, float cy, float innerW, float innerH, float radius)
    {
        var qx = MathF.Abs(px - cx) - innerW;
        var qy = MathF.Abs(py - cy) - innerH;
        var ox = MathF.Max(qx, 0f);
        var oy = MathF.Max(qy, 0f);
        return MathF.Min(MathF.Max(qx, qy), 0f) + MathF.Sqrt((ox * ox) + (oy * oy)) - radius;
    }

    internal static void DrawFilledRect(Span<byte> target, int w, int h, RectF rect, float radius, uint rgba, RectF clip)
    {
        var clipped = rect.Intersect(clip);
        if (clipped.IsEmpty)
        {
            return;
        }

        var x0 = Math.Clamp((int)MathF.Floor(clipped.X), 0, w);
        var y0 = Math.Clamp((int)MathF.Floor(clipped.Y), 0, h);
        var x1 = Math.Clamp((int)MathF.Ceiling(clipped.Right), 0, w);
        var y1 = Math.Clamp((int)MathF.Ceiling(clipped.Bottom), 0, h);
        if (x0 >= x1 || y0 >= y1)
        {
            return;
        }

        var sr = (byte)(rgba & 0xFF);
        var sg = (byte)((rgba >> 8) & 0xFF);
        var sb = (byte)((rgba >> 16) & 0xFF);
        var sa = (byte)((rgba >> 24) & 0xFF);
        if (sa == 0)
        {
            return;
        }

        var effRadius = MathF.Min(MathF.Max(0f, radius), MathF.Min(rect.Width, rect.Height) * 0.5f);
        if (effRadius <= 0.01f)
        {
            for (var y = y0; y < y1; y++)
            {
                var rowOff = y * w * 4;
                for (var x = x0; x < x1; x++)
                {
                    BlendPixel(target, rowOff + (x * 4), sr, sg, sb, sa);
                }
            }

            return;
        }

        var cx = rect.X + (rect.Width * 0.5f);
        var cy = rect.Y + (rect.Height * 0.5f);
        var innerW = MathF.Max(0f, (rect.Width * 0.5f) - effRadius);
        var innerH = MathF.Max(0f, (rect.Height * 0.5f) - effRadius);

        // Fast solid interior column bounds for the middle vertical band (|py - cy| <= innerH).
        var solidMidX0 = Math.Clamp((int)MathF.Ceiling(rect.X), x0, x1);
        var solidMidX1 = Math.Clamp((int)MathF.Floor(rect.Right), x0, x1);
        var innerBandX0 = Math.Clamp((int)MathF.Ceiling(cx - innerW), x0, x1);
        var innerBandX1 = Math.Clamp((int)MathF.Floor(cx + innerW), x0, x1);

        for (var y = y0; y < y1; y++)
        {
            var py = y + 0.5f;
            var qy = MathF.Abs(py - cy) - innerH;
            var rowOff = y * w * 4;

            if (qy <= 0f)
            {
                // Middle straight-sided vertical band: no corner arcs -> zero Sqrt!
                for (var x = x0; x < solidMidX0; x++)
                {
                    var sd = MathF.Abs((x + 0.5f) - cx) - (innerW + effRadius);
                    var cov = Math.Clamp(0.5f - sd, 0f, 1f);
                    if (cov > 0f)
                    {
                        BlendPixel(target, rowOff + (x * 4), sr, sg, sb, (byte)Math.Clamp((int)MathF.Round(sa * cov), 0, 255));
                    }
                }

                for (var x = solidMidX0; x < solidMidX1; x++)
                {
                    BlendPixel(target, rowOff + (x * 4), sr, sg, sb, sa);
                }

                for (var x = Math.Max(solidMidX1, solidMidX0); x < x1; x++)
                {
                    var sd = MathF.Abs((x + 0.5f) - cx) - (innerW + effRadius);
                    var cov = Math.Clamp(0.5f - sd, 0f, 1f);
                    if (cov > 0f)
                    {
                        BlendPixel(target, rowOff + (x * 4), sr, sg, sb, (byte)Math.Clamp((int)MathF.Round(sa * cov), 0, 255));
                    }
                }

                continue;
            }

            // Top/bottom corner bands: left corner arc -> straight middle span -> right corner arc.
            for (var x = x0; x < innerBandX0; x++)
            {
                var sd = SdRoundedBox(x + 0.5f, py, cx, cy, innerW, innerH, effRadius);
                var cov = Math.Clamp(0.5f - sd, 0f, 1f);
                if (cov > 0f)
                {
                    BlendPixel(target, rowOff + (x * 4), sr, sg, sb, (byte)Math.Clamp((int)MathF.Round(sa * cov), 0, 255));
                }
            }

            var straightSd = qy - effRadius;
            var straightCov = Math.Clamp(0.5f - straightSd, 0f, 1f);
            if (straightCov > 0f && innerBandX0 < innerBandX1)
            {
                var spanA = straightCov >= 0.999f ? sa : (byte)Math.Clamp((int)MathF.Round(sa * straightCov), 0, 255);
                for (var x = innerBandX0; x < innerBandX1; x++)
                {
                    BlendPixel(target, rowOff + (x * 4), sr, sg, sb, spanA);
                }
            }

            for (var x = Math.Max(innerBandX1, innerBandX0); x < x1; x++)
            {
                var sd = SdRoundedBox(x + 0.5f, py, cx, cy, innerW, innerH, effRadius);
                var cov = Math.Clamp(0.5f - sd, 0f, 1f);
                if (cov > 0f)
                {
                    BlendPixel(target, rowOff + (x * 4), sr, sg, sb, (byte)Math.Clamp((int)MathF.Round(sa * cov), 0, 255));
                }
            }
        }
    }

    internal static void DrawRectOutline(
        Span<byte> target, int w, int h, RectF rect, float thickness, uint rgba, RectF clip, float radius = 0f)
    {
        var t = MathF.Max(1f, thickness);
        var effRadius = MathF.Min(MathF.Max(0f, radius), MathF.Min(rect.Width, rect.Height) * 0.5f);
        if (effRadius <= 0.01f)
        {
            DrawFilledRect(target, w, h, new RectF(rect.X, rect.Y, rect.Width, t), 0f, rgba, clip);
            DrawFilledRect(target, w, h, new RectF(rect.X, rect.Bottom - t, rect.Width, t), 0f, rgba, clip);
            DrawFilledRect(target, w, h, new RectF(rect.X, rect.Y, t, rect.Height), 0f, rgba, clip);
            DrawFilledRect(target, w, h, new RectF(rect.Right - t, rect.Y, t, rect.Height), 0f, rgba, clip);
            return;
        }

        var clipped = rect.Intersect(clip);
        if (clipped.IsEmpty)
        {
            return;
        }

        var x0 = Math.Clamp((int)MathF.Floor(clipped.X), 0, w);
        var y0 = Math.Clamp((int)MathF.Floor(clipped.Y), 0, h);
        var x1 = Math.Clamp((int)MathF.Ceiling(clipped.Right), 0, w);
        var y1 = Math.Clamp((int)MathF.Ceiling(clipped.Bottom), 0, h);
        if (x0 >= x1 || y0 >= y1)
        {
            return;
        }

        var sr = (byte)(rgba & 0xFF);
        var sg = (byte)((rgba >> 8) & 0xFF);
        var sb = (byte)((rgba >> 16) & 0xFF);
        var sa = (byte)((rgba >> 24) & 0xFF);
        if (sa == 0)
        {
            return;
        }

        var cx = rect.X + (rect.Width * 0.5f);
        var cy = rect.Y + (rect.Height * 0.5f);
        var innerW = MathF.Max(0f, (rect.Width * 0.5f) - effRadius);
        var innerH = MathF.Max(0f, (rect.Height * 0.5f) - effRadius);

        // Skip hollow center scanlines where both horizontal and vertical distance exceed stroke thickness.
        var holeX0 = Math.Clamp((int)MathF.Ceiling(rect.X + t + 1f), x0, x1);
        var holeX1 = Math.Clamp((int)MathF.Floor(rect.Right - t - 1f), x0, x1);
        var holeY0 = rect.Y + MathF.Max(effRadius, t + 1f);
        var holeY1 = rect.Bottom - MathF.Max(effRadius, t + 1f);

        for (var y = y0; y < y1; y++)
        {
            var py = y + 0.5f;
            var rowOff = y * w * 4;
            var skipHole = py > holeY0 && py < holeY1 && holeX0 < holeX1;

            if (skipHole)
            {
                for (var x = x0; x < holeX0; x++)
                {
                    var sd = SdRoundedBox(x + 0.5f, py, cx, cy, innerW, innerH, effRadius);
                    var cov = MathF.Min(Math.Clamp(0.5f - sd, 0f, 1f), Math.Clamp(0.5f + sd + t, 0f, 1f));
                    if (cov > 0f)
                    {
                        BlendPixel(target, rowOff + (x * 4), sr, sg, sb, (byte)Math.Clamp((int)MathF.Round(sa * cov), 0, 255));
                    }
                }

                for (var x = holeX1; x < x1; x++)
                {
                    var sd = SdRoundedBox(x + 0.5f, py, cx, cy, innerW, innerH, effRadius);
                    var cov = MathF.Min(Math.Clamp(0.5f - sd, 0f, 1f), Math.Clamp(0.5f + sd + t, 0f, 1f));
                    if (cov > 0f)
                    {
                        BlendPixel(target, rowOff + (x * 4), sr, sg, sb, (byte)Math.Clamp((int)MathF.Round(sa * cov), 0, 255));
                    }
                }
            }
            else
            {
                for (var x = x0; x < x1; x++)
                {
                    var sd = SdRoundedBox(x + 0.5f, py, cx, cy, innerW, innerH, effRadius);
                    var cov = MathF.Min(Math.Clamp(0.5f - sd, 0f, 1f), Math.Clamp(0.5f + sd + t, 0f, 1f));
                    if (cov > 0f)
                    {
                        BlendPixel(target, rowOff + (x * 4), sr, sg, sb, (byte)Math.Clamp((int)MathF.Round(sa * cov), 0, 255));
                    }
                }
            }
        }
    }

    /// <summary>
    /// Applies an analytical 1 px anti-aliased rounded-corner silhouette alpha mask to an RGBA surface buffer,
    /// zeroing pixels outside <paramref name="cardRect"/> and softening the 1 px rounded boundary.
    /// </summary>
    internal static void ApplyRoundedCornerMask(Span<byte> target, int w, int h, RectF cardRect, float radius)
    {
        if (w <= 0 || h <= 0 || target.Length < (long)w * h * 4)
        {
            return;
        }

        if (!float.IsFinite(cardRect.X) || !float.IsFinite(cardRect.Y) ||
            !float.IsFinite(cardRect.Width) || !float.IsFinite(cardRect.Height) ||
            cardRect.Width <= 0f || cardRect.Height <= 0f)
        {
            target.Slice(0, w * h * 4).Clear();
            return;
        }

        var safeRadius = float.IsFinite(radius) ? MathF.Max(0f, radius) : 0f;
        var effRadius = MathF.Min(safeRadius, MathF.Min(cardRect.Width, cardRect.Height) * 0.5f);
        var cx = cardRect.X + (cardRect.Width * 0.5f);
        var cy = cardRect.Y + (cardRect.Height * 0.5f);
        var innerW = MathF.Max(0f, (cardRect.Width * 0.5f) - effRadius);
        var innerH = MathF.Max(0f, (cardRect.Height * 0.5f) - effRadius);

        // Zero outer gutter outside cardRect and mask rounded corner zones.
        var minInnerX = Math.Clamp((int)MathF.Ceiling(cx - innerW), 0, w);
        var maxInnerX = Math.Clamp((int)MathF.Floor(cx + innerW), 0, w);
        var minInnerY = Math.Clamp((int)MathF.Ceiling(cy - innerH), 0, h);
        var maxInnerY = Math.Clamp((int)MathF.Floor(cy + innerH), 0, h);

        for (var y = 0; y < h; y++)
        {
            var py = y + 0.5f;
            var rowOff = y * w * 4;
            var inMidY = y >= minInnerY && y < maxInnerY;

            if (inMidY)
            {
                // Only left/right margin columns outside inner box need masking.
                for (var x = 0; x < minInnerX; x++)
                {
                    MaskPixel(target, rowOff + (x * 4), SdRoundedBox(x + 0.5f, py, cx, cy, innerW, innerH, effRadius));
                }

                for (var x = Math.Max(maxInnerX, minInnerX); x < w; x++)
                {
                    MaskPixel(target, rowOff + (x * 4), SdRoundedBox(x + 0.5f, py, cx, cy, innerW, innerH, effRadius));
                }
            }
            else
            {
                for (var x = 0; x < w; x++)
                {
                    MaskPixel(target, rowOff + (x * 4), SdRoundedBox(x + 0.5f, py, cx, cy, innerW, innerH, effRadius));
                }
            }
        }
    }

    private static void MaskPixel(Span<byte> target, int off, float sd)
    {
        var cov = Math.Clamp(0.5f - sd, 0f, 1f);
        if (cov >= 0.999f)
        {
            return;
        }

        if (cov <= 0f)
        {
            target[off] = 0;
            target[off + 1] = 0;
            target[off + 2] = 0;
            target[off + 3] = 0;
            return;
        }

        target[off + 3] = (byte)Math.Clamp((int)MathF.Round(target[off + 3] * cov), 0, 255);
    }

    private static void DrawNineSliceTactile(
        Span<byte> target, int w, int h, RectF r, TactileStyleToken style, TactileState state, ThemeTokenSet theme, RectF clip)
    {
        var fill = style switch
        {
            TactileStyleToken.RecessedWell => theme.ContentWellRgba,
            TactileStyleToken.Frame => theme.ChromeSurfaceRgba,
            _ when (state & TactileState.Pressed) != 0 => theme.TactileButtonPressedRgba,
            _ when (state & TactileState.Hover) != 0 => theme.TactileButtonHoverRgba,
            _ => theme.TactileButtonRgba,
        };

        var radius = MathF.Min(5f, MathF.Min(r.Width, r.Height) * 0.42f);
        DrawFilledRect(target, w, h, r, radius, fill, clip);

        // Anti-flat subtle rounded 1 px bevel along the SDF perimeter: top/left highlight, bottom/right shadow
        // (inverted for recessed wells or pressed state), strictly clipped to the rounded silhouette.
        var recessed = style == TactileStyleToken.RecessedWell || (state & TactileState.Pressed) != 0;
        var topCol = recessed ? theme.ChromeBevelDarkRgba : theme.ChromeBevelLightRgba;
        var botCol = recessed ? theme.ChromeBevelLightRgba : theme.ChromeBevelDarkRgba;
        DrawRoundedBevelRing(target, w, h, r, radius, topCol, botCol, clip);

        if ((state & TactileState.Focused) != 0 || theme.IsWcaGaaaHighContrast)
        {
            DrawRectOutline(target, w, h, r, theme.FrameBorderWidthPx, theme.AccentRgba, clip, radius);
        }
    }

    private static void DrawRoundedBevelRing(
        Span<byte> target, int w, int h, RectF rect, float radius, uint topRgba, uint botRgba, RectF clip)
    {
        var clipped = rect.Intersect(clip);
        if (clipped.IsEmpty)
        {
            return;
        }

        var x0 = Math.Clamp((int)MathF.Floor(clipped.X), 0, w);
        var y0 = Math.Clamp((int)MathF.Floor(clipped.Y), 0, h);
        var x1 = Math.Clamp((int)MathF.Ceiling(clipped.Right), 0, w);
        var y1 = Math.Clamp((int)MathF.Ceiling(clipped.Bottom), 0, h);
        if (x0 >= x1 || y0 >= y1)
        {
            return;
        }

        var effRadius = MathF.Min(MathF.Max(0f, radius), MathF.Min(rect.Width, rect.Height) * 0.5f);
        var cx = rect.X + (rect.Width * 0.5f);
        var cy = rect.Y + (rect.Height * 0.5f);
        var innerW = MathF.Max(0f, (rect.Width * 0.5f) - effRadius);
        var innerH = MathF.Max(0f, (rect.Height * 0.5f) - effRadius);

        var tr = (byte)(topRgba & 0xFF);
        var tg = (byte)((topRgba >> 8) & 0xFF);
        var tb = (byte)((topRgba >> 16) & 0xFF);
        var ta = (byte)((topRgba >> 24) & 0xFF);

        var br = (byte)(botRgba & 0xFF);
        var bg = (byte)((botRgba >> 8) & 0xFF);
        var bb = (byte)((botRgba >> 16) & 0xFF);
        var ba = (byte)((botRgba >> 24) & 0xFF);

        var holeX0 = Math.Clamp((int)MathF.Ceiling(rect.X + 2f), x0, x1);
        var holeX1 = Math.Clamp((int)MathF.Floor(rect.Right - 2f), x0, x1);
        var holeY0 = rect.Y + MathF.Max(effRadius, 2f);
        var holeY1 = rect.Bottom - MathF.Max(effRadius, 2f);

        for (var y = y0; y < y1; y++)
        {
            var py = y + 0.5f;
            var rowOff = y * w * 4;
            var isTopHalf = py <= cy;
            var skipHole = py > holeY0 && py < holeY1 && holeX0 < holeX1;

            var xStart = x0;
            var xEnd = skipHole ? holeX0 : x1;
            for (var pass = 0; pass < (skipHole ? 2 : 1); pass++)
            {
                if (pass == 1)
                {
                    xStart = holeX1;
                    xEnd = x1;
                }

                for (var x = xStart; x < xEnd; x++)
                {
                    var px = x + 0.5f;
                    var sd = SdRoundedBox(px, py, cx, cy, innerW, innerH, effRadius);
                    var cov = MathF.Min(Math.Clamp(0.5f - sd, 0f, 1f), Math.Clamp(1.5f + sd, 0f, 1f));
                    if (cov <= 0f)
                    {
                        continue;
                    }

                    // Top & upper-left edges take highlight; bottom & lower-right edges take shadow.
                    var useTop = isTopHalf ? (px <= rect.Right - effRadius) : (px <= rect.X + 1.5f);
                    var sr = useTop ? tr : br;
                    var sg = useTop ? tg : bg;
                    var sb = useTop ? tb : bb;
                    var sa = useTop ? ta : ba;
                    if (sa > 0)
                    {
                        BlendPixel(target, rowOff + (x * 4), sr, sg, sb, (byte)Math.Clamp((int)MathF.Round(sa * cov), 0, 255));
                    }
                }
            }
        }
    }

    private static void DrawLine(
        Span<byte> target, int w, int h, float x1, float y1, float x2, float y2, float thickness, uint rgba, RectF clip)
    {
        if (clip.IsEmpty || thickness <= 0f)
        {
            return;
        }

        var clampedThickness = MathF.Min(thickness, SurfaceCommandLimits.MaxStrokeThicknessPx);
        var halfT = clampedThickness * 0.5f;

        // Liang-Barsky clip expanded by halfT BEFORE stepping so huge off-screen segments take O(1) time!
        var minX = clip.X - halfT;
        var maxX = clip.Right + halfT;
        var minY = clip.Y - halfT;
        var maxY = clip.Bottom + halfT;

        var dx = x2 - x1;
        var dy = y2 - y1;
        var t0 = 0f;
        var t1 = 1f;

        if (!ClipLineEdge(-dx, x1 - minX, ref t0, ref t1) ||
            !ClipLineEdge(dx, maxX - x1, ref t0, ref t1) ||
            !ClipLineEdge(-dy, y1 - minY, ref t0, ref t1) ||
            !ClipLineEdge(dy, maxY - y1, ref t0, ref t1))
        {
            return;
        }

        var cx1 = x1 + (t0 * dx);
        var cy1 = y1 + (t0 * dy);
        var cx2 = x1 + (t1 * dx);
        var cy2 = y1 + (t1 * dy);

        var cdx = cx2 - cx1;
        var cdy = cy2 - cy1;
        var maxSteps = Math.Max(1, (w + h) * 2);
        var steps = Math.Clamp((int)MathF.Ceiling(MathF.Max(MathF.Abs(cdx), MathF.Abs(cdy))), 1, maxSteps);
        for (var i = 0; i <= steps; i++)
        {
            var t = i / (float)steps;
            var px = cx1 + (cdx * t);
            var py = cy1 + (cdy * t);
            DrawFilledRect(target, w, h, new RectF(px - halfT, py - halfT, clampedThickness, clampedThickness), 0f, rgba, clip);
        }
    }

    private static bool ClipLineEdge(float p, float q, ref float t0, ref float t1)
    {
        if (MathF.Abs(p) <= 1e-7f)
        {
            return q >= 0f;
        }

        var r = q / p;
        if (p < 0f)
        {
            if (r > t1)
            {
                return false;
            }

            if (r > t0)
            {
                t0 = r;
            }
        }
        else
        {
            if (r < t0)
            {
                return false;
            }

            if (r < t1)
            {
                t1 = r;
            }
        }

        return true;
    }

    private static void BlitImageInternal(
        Span<byte> target, int w, int h, RectF dst, byte[] srcRgba, int srcW, int srcH, RectF srcRect, uint tint, RectF clip)
    {
        var clipped = dst.Intersect(clip);
        if (clipped.IsEmpty || dst.Width <= 0f || dst.Height <= 0f || srcW <= 0 || srcH <= 0)
        {
            return;
        }

        var x0 = Math.Clamp((int)MathF.Floor(clipped.X), 0, w);
        var y0 = Math.Clamp((int)MathF.Floor(clipped.Y), 0, h);
        var x1 = Math.Clamp((int)MathF.Ceiling(clipped.Right), 0, w);
        var y1 = Math.Clamp((int)MathF.Ceiling(clipped.Bottom), 0, h);

        var tr = (tint & 0xFF) / 255f;
        var tg = ((tint >> 8) & 0xFF) / 255f;
        var tb = ((tint >> 16) & 0xFF) / 255f;
        var ta = ((tint >> 24) & 0xFF) / 255f;

        for (var y = y0; y < y1; y++)
        {
            var v = (y - dst.Y) / dst.Height;
            var sy = Math.Clamp((int)(srcRect.Y + (v * srcRect.Height)), 0, srcH - 1);
            for (var x = x0; x < x1; x++)
            {
                var u = (x - dst.X) / dst.Width;
                var sx = Math.Clamp((int)(srcRect.X + (u * srcRect.Width)), 0, srcW - 1);
                var sOff = ((sy * srcW) + sx) * 4;
                if (sOff + 3 >= srcRgba.Length)
                {
                    continue;
                }

                var sr = (byte)(srcRgba[sOff] * tr);
                var sg = (byte)(srcRgba[sOff + 1] * tg);
                var sb = (byte)(srcRgba[sOff + 2] * tb);
                var sa = (byte)(srcRgba[sOff + 3] * ta);
                BlendPixel(target, ((y * w) + x) * 4, sr, sg, sb, sa);
            }
        }
    }

    internal static void DrawMsdfGlyph(
        Span<byte> target, int w, int h, HvgfGlyphAtlas atlas, uint glyphId, float x, float y, float sizePx, uint rgba, RectF clip)
    {
        var tile = atlas.GetOrRasterize(glyphId);
        if (!tile.HasInk)
        {
            return;
        }

        var metric = atlas.Font.GetMetric(glyphId);
        var scale = sizePx / atlas.Font.Header.UnitsPerEm;
        var bboxW = metric.MaxX - metric.MinX;
        var bboxH = metric.MaxY - metric.MinY;
        var padDesign = MathF.Max(bboxW, bboxH) * HvgfGlyphAtlas.TilePadRatio;

        var gw = MathF.Max(1f, (bboxW + (padDesign * 2f)) * scale);
        var gh = MathF.Max(1f, (bboxH + (padDesign * 2f)) * scale);
        var gx = x + ((metric.MinX - padDesign) * scale);
        var gy = y - ((metric.MaxY + padDesign) * scale);
        var rect = new RectF(gx, gy, gw, gh);
        var clipped = rect.Intersect(clip);
        if (clipped.IsEmpty)
        {
            return;
        }

        var x0 = Math.Clamp((int)MathF.Floor(clipped.X), 0, w);
        var y0 = Math.Clamp((int)MathF.Floor(clipped.Y), 0, h);
        var x1 = Math.Clamp((int)MathF.Ceiling(clipped.Right), 0, w);
        var y1 = Math.Clamp((int)MathF.Ceiling(clipped.Bottom), 0, h);

        var sr = (byte)(rgba & 0xFF);
        var sg = (byte)((rgba >> 8) & 0xFF);
        var sb = (byte)((rgba >> 16) & 0xFF);
        var baseA = (rgba >> 24) & 0xFF;
        var pxRange = Math.Clamp(sizePx * 0.35f, 2.5f, 8.0f);

        for (var py = y0; py < y1; py++)
        {
            var v = (py + 0.5f - gy) / gh;
            for (var px = x0; px < x1; px++)
            {
                var u = (px + 0.5f - gx) / gw;
                var cov = tile.SampleCoverage(u, v, screenPxRange: pxRange);
                if (cov <= 0.01f)
                {
                    continue;
                }

                var a = (byte)Math.Clamp((int)(baseA * cov), 0, 255);
                BlendPixel(target, ((py * w) + px) * 4, sr, sg, sb, a);
            }
        }
    }

    internal static void BlendPixel(Span<byte> target, int offset, byte sr, byte sg, byte sb, byte sa)
    {
        if (sa == 255)
        {
            target[offset] = sr;
            target[offset + 1] = sg;
            target[offset + 2] = sb;
            target[offset + 3] = 255;
            return;
        }

        var invA = 255 - sa;
        target[offset] = (byte)(((sr * sa) + (target[offset] * invA)) / 255);
        target[offset + 1] = (byte)(((sg * sa) + (target[offset + 1] * invA)) / 255);
        target[offset + 2] = (byte)(((sb * sa) + (target[offset + 2] * invA)) / 255);
        target[offset + 3] = (byte)Math.Min(255, sa + ((target[offset + 3] * invA) / 255));
    }

    private static ushort ReadU16(ReadOnlySpan<byte> src, ref int c)
    {
        var v = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(c, 2));
        c += 2;
        return v;
    }

    private static uint ReadU32(ReadOnlySpan<byte> src, ref int c)
    {
        var v = BinaryPrimitives.ReadUInt32LittleEndian(src.Slice(c, 4));
        c += 4;
        return v;
    }

    private static float ReadF32(ReadOnlySpan<byte> src, ref int c)
    {
        var v = BinaryPrimitives.ReadSingleLittleEndian(src.Slice(c, 4));
        c += 4;
        return v;
    }

    private static RectF ReadRect(ReadOnlySpan<byte> src, ref int c) =>
        new(ReadF32(src, ref c), ReadF32(src, ref c), ReadF32(src, ref c), ReadF32(src, ref c));
}

/// <summary>
/// Tracks networked FLIP SurfaceCommandList revision diffs so unchanged compartments transmit zero bytes.
/// </summary>
public sealed class NetworkedSurfaceRevisionTracker
{
    private readonly Dictionary<ulong, (ulong Revision, ContentHash Hash)> _ackedRevisions = [];

    public bool TryComputeRevisionDelta(
        ulong compartmentId,
        ulong revision,
        ReadOnlySpan<byte> commandBytes,
        out ContentHash newHash)
    {
        newHash = ContentHash.ComputeSha256(commandBytes);
        if (_ackedRevisions.TryGetValue(compartmentId, out var prev) &&
            prev.Revision == revision &&
            prev.Hash == newHash)
        {
            return false;
        }

        _ackedRevisions[compartmentId] = (revision, newHash);
        return true;
    }

    public void Invalidate(ulong compartmentId) => _ackedRevisions.Remove(compartmentId);
}
