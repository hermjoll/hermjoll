using System.Buffers.Binary;
using System.Text;
using Hermjoll.OS.UxShell.Renderer;

namespace HvgfFontConverter;

/// <summary>
/// Extracted pure-vector TrueType glyph outline and horizontal metrics (zero bytecode execution).
/// </summary>
internal sealed record ExtractedTtfGlyph(
    short AdvanceWidth,
    short LeftSideBearing,
    short MinX,
    short MinY,
    short MaxX,
    short MaxY,
    IReadOnlyList<HvgfContourCommand> Contours);

/// <summary>
/// Pure-managed, zero-dependency TrueType SFNT (.ttf) table reader extracting glyph metrics,
/// cmap codepoint mappings, and exact quadratic Bezier outlines (both simple and composite glyphs)
/// for conversion into Hermjoll's bytecode-free HVGF format.
/// </summary>
internal sealed class TrueTypeReader
{
    private readonly byte[] _data;
    private readonly Dictionary<string, (int Offset, int Length)> _tables = new(StringComparer.Ordinal);
    private readonly uint[] _locaOffsets;
    private readonly ushort[] _advanceWidths;
    private readonly short[] _leftSideBearings;
    private readonly Dictionary<uint, ushort> _cmap = [];
    private readonly int _glyfOffset;
    private readonly int _glyfLength;

    public TrueTypeReader(byte[] fontBytes)
    {
        ArgumentNullException.ThrowIfNull(fontBytes);
        _data = fontBytes;

        if (_data.Length < 12)
        {
            throw new InvalidDataException("Font file is too small to be a valid TrueType SFNT.");
        }

        var numTables = ReadU16(4);
        for (var i = 0; i < numTables; i++)
        {
            var rec = 12 + (i * 16);
            if (rec + 16 > _data.Length)
            {
                break;
            }

            var tag = Encoding.ASCII.GetString(_data, rec, 4);
            var offset = (int)ReadU32(rec + 8);
            var length = (int)ReadU32(rec + 12);
            if (offset >= 0 && length >= 0 && offset + length <= _data.Length)
            {
                _tables[tag] = (offset, length);
            }
        }

        var (headOff, _) = RequireTable("head");
        UnitsPerEm = ReadU16(headOff + 18);
        var indexToLocFormat = ReadI16(headOff + 50);

        var (hheaOff, _) = RequireTable("hhea");
        Ascender = ReadI16(hheaOff + 4);
        Descender = ReadI16(hheaOff + 6);
        LineGap = ReadI16(hheaOff + 8);
        var numberOfHMetrics = ReadU16(hheaOff + 34);

        var (maxpOff, _) = RequireTable("maxp");
        NumGlyphs = ReadU16(maxpOff + 4);

        var (hmtxOff, _) = RequireTable("hmtx");
        _advanceWidths = new ushort[NumGlyphs];
        _leftSideBearings = new short[NumGlyphs];
        ushort lastAdv = 0;
        for (var g = 0; g < NumGlyphs; g++)
        {
            if (g < numberOfHMetrics)
            {
                lastAdv = ReadU16(hmtxOff + (g * 4));
                _advanceWidths[g] = lastAdv;
                _leftSideBearings[g] = ReadI16(hmtxOff + (g * 4) + 2);
            }
            else
            {
                _advanceWidths[g] = lastAdv;
                var lsbOff = hmtxOff + (numberOfHMetrics * 4) + ((g - numberOfHMetrics) * 2);
                _leftSideBearings[g] = lsbOff + 2 <= _data.Length ? ReadI16(lsbOff) : (short)0;
            }
        }

        var (locaOff, _) = RequireTable("loca");
        _locaOffsets = new uint[NumGlyphs + 1];
        if (indexToLocFormat == 0)
        {
            for (var i = 0; i <= NumGlyphs; i++)
            {
                _locaOffsets[i] = (uint)ReadU16(locaOff + (i * 2)) * 2u;
            }
        }
        else
        {
            for (var i = 0; i <= NumGlyphs; i++)
            {
                _locaOffsets[i] = ReadU32(locaOff + (i * 4));
            }
        }

        (_glyfOffset, _glyfLength) = RequireTable("glyf");
        ParseCmap();
    }

    public ushort UnitsPerEm { get; }

    public short Ascender { get; }

    public short Descender { get; }

    public short LineGap { get; }

    public ushort NumGlyphs { get; }

    public bool TryMapCodepoint(uint codepoint, out ushort glyphIndex) =>
        _cmap.TryGetValue(codepoint, out glyphIndex);

    public ExtractedTtfGlyph ExtractGlyph(ushort glyphIndex, float scaleToTargetEm)
    {
        if (glyphIndex >= NumGlyphs)
        {
            glyphIndex = 0;
        }

        var contours = new List<HvgfContourCommand>();
        ExtractGlyphContours(glyphIndex, 1f, 0f, 0f, 1f, 0f, 0f, scaleToTargetEm, contours, depth: 0);

        var minX = float.MaxValue;
        var minY = float.MaxValue;
        var maxX = float.MinValue;
        var maxY = float.MinValue;
        var hasPoint = false;

        void Expand(float x, float y)
        {
            hasPoint = true;
            if (x < minX)
            {
                minX = x;
            }

            if (x > maxX)
            {
                maxX = x;
            }

            if (y < minY)
            {
                minY = y;
            }

            if (y > maxY)
            {
                maxY = y;
            }
        }

        for (var i = 0; i < contours.Count; i++)
        {
            var c = contours[i];
            switch (c.Kind)
            {
                case HvgfContourCommandKind.MoveTo:
                case HvgfContourCommandKind.LineTo:
                    Expand(c.X1, c.Y1);
                    break;
                case HvgfContourCommandKind.QuadTo:
                    Expand(c.X1, c.Y1);
                    Expand(c.X2, c.Y2);
                    break;
                case HvgfContourCommandKind.CubicTo:
                    Expand(c.X1, c.Y1);
                    Expand(c.X2, c.Y2);
                    Expand(c.X3, c.Y3);
                    break;
            }
        }

        var adv = ClampI16(MathF.Round(_advanceWidths[glyphIndex] * scaleToTargetEm));
        var lsb = ClampI16(MathF.Round(_leftSideBearings[glyphIndex] * scaleToTargetEm));
        if (!hasPoint)
        {
            return new ExtractedTtfGlyph(adv, lsb, 0, 0, 0, 0, contours);
        }

        return new ExtractedTtfGlyph(
            adv,
            lsb,
            ClampI16(MathF.Floor(minX)),
            ClampI16(MathF.Floor(minY)),
            ClampI16(MathF.Ceiling(maxX)),
            ClampI16(MathF.Ceiling(maxY)),
            contours);
    }

    private void ExtractGlyphContours(
        ushort glyphIndex,
        float m00, float m01, float m10, float m11,
        float tx, float ty,
        float finalScale,
        List<HvgfContourCommand> output,
        int depth)
    {
        if (depth > 8 || glyphIndex >= NumGlyphs)
        {
            return;
        }

        var start = (int)_locaOffsets[glyphIndex];
        var end = (int)_locaOffsets[glyphIndex + 1];
        if (end <= start || start + 10 > _glyfLength)
        {
            return;
        }

        var off = _glyfOffset + start;
        var numberOfContours = ReadI16(off);
        if (numberOfContours == 0)
        {
            return;
        }

        if (numberOfContours > 0)
        {
            ExtractSimpleGlyph(off, numberOfContours, m00, m01, m10, m11, tx, ty, finalScale, output);
        }
        else
        {
            ExtractCompositeGlyph(off + 10, m00, m01, m10, m11, tx, ty, finalScale, output, depth + 1);
        }
    }

    private void ExtractSimpleGlyph(
        int off,
        short numberOfContours,
        float m00, float m01, float m10, float m11,
        float tx, float ty,
        float finalScale,
        List<HvgfContourCommand> output)
    {
        var cursor = off + 10;
        var endPtsOfContours = new ushort[numberOfContours];
        for (var i = 0; i < numberOfContours; i++)
        {
            endPtsOfContours[i] = ReadU16(cursor);
            cursor += 2;
        }

        var numPoints = endPtsOfContours[^1] + 1;
        var instructionLength = ReadU16(cursor);
        cursor += 2 + instructionLength;

        var flags = new byte[numPoints];
        for (var i = 0; i < numPoints; i++)
        {
            var flag = _data[cursor++];
            flags[i] = flag;
            if ((flag & 0x08) != 0) // repeat flag
            {
                var repeatCount = _data[cursor++];
                for (var r = 0; r < repeatCount && i + 1 < numPoints; r++)
                {
                    flags[++i] = flag;
                }
            }
        }

        var xs = new float[numPoints];
        var curX = 0;
        for (var i = 0; i < numPoints; i++)
        {
            var f = flags[i];
            if ((f & 0x02) != 0) // x-Short Vector
            {
                var dx = _data[cursor++];
                curX += (f & 0x10) != 0 ? dx : -dx;
            }
            else if ((f & 0x10) == 0) // 16-bit signed delta
            {
                curX += ReadI16(cursor);
                cursor += 2;
            }

            xs[i] = curX;
        }

        var ys = new float[numPoints];
        var curY = 0;
        for (var i = 0; i < numPoints; i++)
        {
            var f = flags[i];
            if ((f & 0x04) != 0) // y-Short Vector
            {
                var dy = _data[cursor++];
                curY += (f & 0x20) != 0 ? dy : -dy;
            }
            else if ((f & 0x20) == 0) // 16-bit signed delta
            {
                curY += ReadI16(cursor);
                cursor += 2;
            }

            ys[i] = curY;
        }

        (float X, float Y) Transform(float px, float py) =>
            (((px * m00) + (py * m01) + tx) * finalScale,
             ((px * m10) + (py * m11) + ty) * finalScale);

        var contourStart = 0;
        for (var c = 0; c < numberOfContours; c++)
        {
            var contourEnd = endPtsOfContours[c];
            var count = contourEnd - contourStart + 1;
            if (count < 2)
            {
                contourStart = contourEnd + 1;
                continue;
            }

            var pts = new (float X, float Y, bool OnCurve)[count];
            for (var i = 0; i < count; i++)
            {
                var idx = contourStart + i;
                var (px, py) = Transform(xs[idx], ys[idx]);
                pts[i] = (px, py, (flags[idx] & 0x01) != 0);
            }

            // Determine contour starting on-curve point (synthesizing midpoint if all off-curve).
            float startX;
            float startY;
            int firstIdx;
            if (pts[0].OnCurve)
            {
                startX = pts[0].X;
                startY = pts[0].Y;
                firstIdx = 1;
            }
            else if (pts[^1].OnCurve)
            {
                startX = pts[^1].X;
                startY = pts[^1].Y;
                firstIdx = 0;
            }
            else
            {
                startX = (pts[^1].X + pts[0].X) * 0.5f;
                startY = (pts[^1].Y + pts[0].Y) * 0.5f;
                firstIdx = 0;
            }

            output.Add(new HvgfContourCommand(HvgfContourCommandKind.MoveTo, startX, startY));

            var totalSteps = pts[0].OnCurve ? count - 1 : (pts[^1].OnCurve ? count - 1 : count);
            var step = 0;
            while (step < totalSteps)
            {
                var curr = pts[(firstIdx + step) % count];
                if (curr.OnCurve)
                {
                    output.Add(new HvgfContourCommand(HvgfContourCommandKind.LineTo, curr.X, curr.Y));
                    step++;
                }
                else
                {
                    // Off-curve control point for quadratic Bezier!
                    if (step + 1 < totalSteps)
                    {
                        var next = pts[(firstIdx + step + 1) % count];
                        if (next.OnCurve)
                        {
                            output.Add(new HvgfContourCommand(HvgfContourCommandKind.QuadTo, curr.X, curr.Y, next.X, next.Y));
                            step += 2;
                        }
                        else
                        {
                            var midX = (curr.X + next.X) * 0.5f;
                            var midY = (curr.Y + next.Y) * 0.5f;
                            output.Add(new HvgfContourCommand(HvgfContourCommandKind.QuadTo, curr.X, curr.Y, midX, midY));
                            step++;
                        }
                    }
                    else
                    {
                        output.Add(new HvgfContourCommand(HvgfContourCommandKind.QuadTo, curr.X, curr.Y, startX, startY));
                        step++;
                    }
                }
            }

            output.Add(new HvgfContourCommand(HvgfContourCommandKind.Close));
            contourStart = contourEnd + 1;
        }
    }

    private void ExtractCompositeGlyph(
        int cursor,
        float pm00, float pm01, float pm10, float pm11,
        float ptx, float pty,
        float finalScale,
        List<HvgfContourCommand> output,
        int depth)
    {
        while (cursor + 4 <= _data.Length)
        {
            var flags = ReadU16(cursor);
            var subGlyphIdx = ReadU16(cursor + 2);
            cursor += 4;

            float dx = 0f;
            float dy = 0f;
            if ((flags & 0x0001) != 0) // ARG_1_AND_2_ARE_WORDS
            {
                if ((flags & 0x0002) != 0) // ARGS_ARE_XY_VALUES
                {
                    dx = ReadI16(cursor);
                    dy = ReadI16(cursor + 2);
                }

                cursor += 4;
            }
            else
            {
                if ((flags & 0x0002) != 0)
                {
                    dx = (sbyte)_data[cursor];
                    dy = (sbyte)_data[cursor + 1];
                }

                cursor += 2;
            }

            float cm00 = 1f, cm01 = 0f, cm10 = 0f, cm11 = 1f;
            if ((flags & 0x0008) != 0) // WE_HAVE_A_SCALE
            {
                cm00 = cm11 = ReadF2Dot14(cursor);
                cursor += 2;
            }
            else if ((flags & 0x0040) != 0) // WE_HAVE_AN_X_AND_Y_SCALE
            {
                cm00 = ReadF2Dot14(cursor);
                cm11 = ReadF2Dot14(cursor + 2);
                cursor += 4;
            }
            else if ((flags & 0x0080) != 0) // WE_HAVE_A_TWO_BY_TWO
            {
                cm00 = ReadF2Dot14(cursor);
                cm01 = ReadF2Dot14(cursor + 2);
                cm10 = ReadF2Dot14(cursor + 4);
                cm11 = ReadF2Dot14(cursor + 6);
                cursor += 8;
            }

            // Compose parent * child affine transforms.
            var nm00 = (pm00 * cm00) + (pm01 * cm10);
            var nm01 = (pm00 * cm01) + (pm01 * cm11);
            var nm10 = (pm10 * cm00) + (pm11 * cm10);
            var nm11 = (pm10 * cm01) + (pm11 * cm11);
            var ntx = (pm00 * dx) + (pm01 * dy) + ptx;
            var nty = (pm10 * dx) + (pm11 * dy) + pty;

            ExtractGlyphContours(subGlyphIdx, nm00, nm01, nm10, nm11, ntx, nty, finalScale, output, depth);

            if ((flags & 0x0020) == 0) // MORE_COMPONENTS
            {
                break;
            }
        }
    }

    private void ParseCmap()
    {
        var (cmapOff, _) = RequireTable("cmap");
        var numSubtables = ReadU16(cmapOff + 2);
        var bestFormat12 = -1;
        var bestFormat4 = -1;

        for (var i = 0; i < numSubtables; i++)
        {
            var rec = cmapOff + 4 + (i * 8);
            var platformId = ReadU16(rec);
            var encodingId = ReadU16(rec + 2);
            var subOff = cmapOff + (int)ReadU32(rec + 4);
            var format = ReadU16(subOff);

            if (format == 12 && (platformId == 0 || (platformId == 3 && encodingId == 10)))
            {
                bestFormat12 = subOff;
            }
            else if (format == 4 && (platformId == 0 || (platformId == 3 && encodingId == 1)))
            {
                bestFormat4 = subOff;
            }
        }

        if (bestFormat4 >= 0)
        {
            ParseCmapFormat4(bestFormat4);
        }

        if (bestFormat12 >= 0)
        {
            ParseCmapFormat12(bestFormat12);
        }
    }

    private void ParseCmapFormat4(int off)
    {
        var segCount = ReadU16(off + 6) / 2;
        var endCodeOff = off + 14;
        var startCodeOff = endCodeOff + (segCount * 2) + 2;
        var idDeltaOff = startCodeOff + (segCount * 2);
        var idRangeOffsetOff = idDeltaOff + (segCount * 2);

        for (var s = 0; s < segCount; s++)
        {
            var endCode = ReadU16(endCodeOff + (s * 2));
            var startCode = ReadU16(startCodeOff + (s * 2));
            var idDelta = ReadI16(idDeltaOff + (s * 2));
            var idRangeOffsetPos = idRangeOffsetOff + (s * 2);
            var idRangeOffset = ReadU16(idRangeOffsetPos);

            if (startCode == 0xFFFF && endCode == 0xFFFF)
            {
                break;
            }

            for (var cp = (uint)startCode; cp <= endCode; cp++)
            {
                ushort gid;
                if (idRangeOffset == 0)
                {
                    gid = (ushort)((cp + idDelta) & 0xFFFF);
                }
                else
                {
                    var glyphIdxAddr = idRangeOffsetPos + idRangeOffset + (int)((cp - startCode) * 2);
                    if (glyphIdxAddr + 2 > _data.Length)
                    {
                        continue;
                    }

                    var raw = ReadU16(glyphIdxAddr);
                    gid = raw == 0 ? (ushort)0 : (ushort)((raw + idDelta) & 0xFFFF);
                }

                if (gid != 0 && gid < NumGlyphs)
                {
                    _cmap[cp] = gid;
                }
            }
        }
    }

    private void ParseCmapFormat12(int off)
    {
        var numGroups = ReadU32(off + 12);
        var cursor = off + 16;
        for (uint g = 0; g < numGroups; g++)
        {
            var startChar = ReadU32(cursor);
            var endChar = ReadU32(cursor + 4);
            var startGid = ReadU32(cursor + 8);
            cursor += 12;

            // Only map BMP + SMP codepoints we care about (cap huge empty spans cleanly).
            var clampedEnd = Math.Min(endChar, 0x10FFFFu);
            for (var cp = startChar; cp <= clampedEnd; cp++)
            {
                var gid = startGid + (cp - startChar);
                if (gid < NumGlyphs)
                {
                    _cmap[cp] = (ushort)gid;
                }
            }
        }
    }

    private (int Offset, int Length) RequireTable(string tag) =>
        _tables.TryGetValue(tag, out var info)
            ? info
            : throw new InvalidDataException($"Required TrueType table '{tag}' is missing.");

    private ushort ReadU16(int off) => BinaryPrimitives.ReadUInt16BigEndian(_data.AsSpan(off, 2));

    private short ReadI16(int off) => BinaryPrimitives.ReadInt16BigEndian(_data.AsSpan(off, 2));

    private uint ReadU32(int off) => BinaryPrimitives.ReadUInt32BigEndian(_data.AsSpan(off, 4));

    private float ReadF2Dot14(int off) => ReadI16(off) / 16384f;

    private static short ClampI16(float value) => (short)Math.Clamp((int)value, short.MinValue, short.MaxValue);
}
