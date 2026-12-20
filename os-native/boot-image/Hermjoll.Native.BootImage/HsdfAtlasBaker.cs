using System.Buffers.Binary;
using System.Collections.Concurrent;
using Laeradr.Isa.Model;

namespace Hermjoll.Native.BootImage;

/// <summary>
/// Self-contained offline <c>"HSDF"</c> v1 Signed Distance Field atlas baker.
/// Parses immutable <c>"HVGF"</c> v1 binary containers directly (zero reference to <c>Hermjoll.OS.UxShell</c>),
/// flattens quadratic and cubic Bezier contours, evaluates exact non-zero winding + Euclidean SDF at 32x32
/// resolution per glyph with 1:1 square texels and <c>px_range = 6.0</c>, and emits deterministic 99,872-byte
/// <c>"HSDF"</c> v1 containers for ASCII <c>32..126</c> (slots <c>0..94</c>) plus bullet <c>U+2022</c> (slot <c>95</c>).
/// </summary>
public static class HsdfAtlasBaker
{
    public const uint HsdfMagic = 0x4644_5348u; // "HSDF" LE
    public const ushort HsdfVersion = 1;
    public const ushort TileSize = 32;
    public const ushort GlyphCount = 96; // 95 printable ASCII (32..126) + bullet U+2022 (slot 95)
    public const float PxRange = 6.0f;
    public const uint HeaderBytes = 32u;
    public const uint MetricRecordBytes = 16u;
    public const uint MetricsOffset = HeaderBytes;
    public const uint TilesOffset = MetricsOffset + (GlyphCount * MetricRecordBytes); // 1568
    public const uint TileByteSize = TileSize * TileSize; // 1024
    public const uint TotalBytes = TilesOffset + (GlyphCount * TileByteSize); // 99872
    public const uint NoInkTileIndex = 0xFFFF_FFFFu;
    public const ushort FlagHasInk = 1;

    private const uint HvgfMagic = 0x4647_5648u; // "HVGF" LE
    private const ushort HvgfVersion1 = 1;
    private const int HvgfHeaderBytes = 40;
    private const double ActiveTexels = 24.0; // 4-texel border around contour on all 4 sides (> +/-3.0 px_range)
    private const int QuadSubdivisions = 20;
    private const int CubicSubdivisions = 24;
    private const int MaxCachedAtlases = 16;
    private const float MaxAbsContourCoord = 32768f;

    private static readonly ConcurrentDictionary<ContentHash, byte[]> BakedCache = new();

    private readonly record struct HvgfGlyph(
        short AdvanceWidth,
        short MinX,
        short MinY,
        short MaxX,
        short MaxY,
        int ContourStart,
        int ContourCount);

    private readonly record struct HvgfContour(
        byte Kind,
        float X1,
        float Y1,
        float X2,
        float Y2,
        float X3,
        float Y3);

    private readonly record struct Segment(double Ax, double Ay, double Bx, double By);

    /// <summary>
    /// Bakes (or retrieves from deterministic content-hash cache) a canonical 99,872-byte <c>"HSDF"</c> v1 atlas
    /// directly from raw <c>"HVGF"</c> v1 font bytes.
    /// </summary>
    public static byte[] BakeFromHvgfBytes(ReadOnlySpan<byte> hvgfBytes)
    {
        var hvgfHash = ContentHash.ComputeSha256(hvgfBytes);
        if (BakedCache.TryGetValue(hvgfHash, out var cached))
        {
            return (byte[])cached.Clone();
        }

        var baked = BakeFromHvgfBytesUncached(hvgfBytes);
        if (BakedCache.Count < MaxCachedAtlases)
        {
            BakedCache.TryAdd(hvgfHash, baked);
        }

        return (byte[])baked.Clone();
    }

    internal static byte[] BakeFromHvgfBytesUncached(ReadOnlySpan<byte> hvgf)
    {
        if (hvgf.Length < HvgfHeaderBytes || BinaryPrimitives.ReadUInt32LittleEndian(hvgf[0..4]) != HvgfMagic)
        {
            throw new InvalidDataException("Invalid HVGF magic header.");
        }

        var version = BinaryPrimitives.ReadUInt16LittleEndian(hvgf[4..6]);
        var unitsPerEm = BinaryPrimitives.ReadUInt16LittleEndian(hvgf[6..8]);
        var ascender = BinaryPrimitives.ReadInt16LittleEndian(hvgf[8..10]);
        var descender = BinaryPrimitives.ReadInt16LittleEndian(hvgf[10..12]);
        var glyphCount = BinaryPrimitives.ReadUInt32LittleEndian(hvgf[16..20]);
        var cmapEntries = BinaryPrimitives.ReadUInt32LittleEndian(hvgf[20..24]);
        var totalContours = BinaryPrimitives.ReadUInt32LittleEndian(hvgf[36..40]);

        if (version != HvgfVersion1
            || unitsPerEm is < 64 or > 16384
            || ascender <= descender
            || glyphCount is 0 or > 65535
            || cmapEntries > 131072
            || totalContours > 262144)
        {
            throw new InvalidDataException("Invalid HVGF v1 header parameters.");
        }

        var cursor = HvgfHeaderBytes;
        var cmapBytes = (long)cmapEntries * 8L;
        var glyphsBytes = (long)glyphCount * 24L;
        var contoursBytes = (long)totalContours * 28L;
        if (cursor + cmapBytes + glyphsBytes + contoursBytes > hvgf.Length)
        {
            throw new InvalidDataException("Truncated HVGF v1 container.");
        }

        var cmap = new Dictionary<uint, uint>((int)cmapEntries);
        for (uint i = 0; i < cmapEntries; i++)
        {
            var cp = BinaryPrimitives.ReadUInt32LittleEndian(hvgf.Slice(cursor, 4));
            var gid = BinaryPrimitives.ReadUInt32LittleEndian(hvgf.Slice(cursor + 4, 4));
            cursor += 8;
            if (gid < glyphCount)
            {
                cmap[cp] = gid;
            }
        }

        var glyphs = new HvgfGlyph[glyphCount];
        for (uint i = 0; i < glyphCount; i++)
        {
            var adv = BinaryPrimitives.ReadInt16LittleEndian(hvgf.Slice(cursor + 4, 2));
            var minX = BinaryPrimitives.ReadInt16LittleEndian(hvgf.Slice(cursor + 8, 2));
            var minY = BinaryPrimitives.ReadInt16LittleEndian(hvgf.Slice(cursor + 10, 2));
            var maxX = BinaryPrimitives.ReadInt16LittleEndian(hvgf.Slice(cursor + 12, 2));
            var maxY = BinaryPrimitives.ReadInt16LittleEndian(hvgf.Slice(cursor + 14, 2));
            var cStart = BinaryPrimitives.ReadInt32LittleEndian(hvgf.Slice(cursor + 16, 4));
            var cCount = BinaryPrimitives.ReadInt32LittleEndian(hvgf.Slice(cursor + 20, 4));
            cursor += 24;
            if (adv < 0 || cStart < 0 || cCount < 0 || (long)cStart + cCount > totalContours)
            {
                throw new InvalidDataException($"Invalid HVGF glyph {i} advance or contour slice.");
            }

            glyphs[i] = new HvgfGlyph(adv, minX, minY, maxX, maxY, cStart, cCount);
        }

        var contours = new HvgfContour[totalContours];
        for (uint i = 0; i < totalContours; i++)
        {
            var kind = hvgf[cursor];
            if (kind is < 1 or > 5)
            {
                throw new InvalidDataException($"Invalid HVGF contour kind {kind} at index {i}.");
            }

            var x1 = BinaryPrimitives.ReadSingleLittleEndian(hvgf.Slice(cursor + 4, 4));
            var y1 = BinaryPrimitives.ReadSingleLittleEndian(hvgf.Slice(cursor + 8, 4));
            var x2 = BinaryPrimitives.ReadSingleLittleEndian(hvgf.Slice(cursor + 12, 4));
            var y2 = BinaryPrimitives.ReadSingleLittleEndian(hvgf.Slice(cursor + 16, 4));
            var x3 = BinaryPrimitives.ReadSingleLittleEndian(hvgf.Slice(cursor + 20, 4));
            var y3 = BinaryPrimitives.ReadSingleLittleEndian(hvgf.Slice(cursor + 24, 4));
            cursor += 28;

            var coordsValid = kind switch
            {
                1 or 2 => IsValidContourCoord(x1) && IsValidContourCoord(y1),
                3 => IsValidContourCoord(x1) && IsValidContourCoord(y1) && IsValidContourCoord(x2) && IsValidContourCoord(y2),
                4 => IsValidContourCoord(x1) && IsValidContourCoord(y1) && IsValidContourCoord(x2) && IsValidContourCoord(y2) && IsValidContourCoord(x3) && IsValidContourCoord(y3),
                _ => true,
            };
            if (!coordsValid)
            {
                throw new InvalidDataException($"Non-finite or out-of-range HVGF contour coordinate at index {i}.");
            }

            contours[i] = new HvgfContour(kind, x1, y1, x2, y2, x3, y3);
        }

        var output = new byte[TotalBytes];
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(0, 4), HsdfMagic);
        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(4, 2), HsdfVersion);
        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(6, 2), TileSize);
        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(8, 2), unitsPerEm);
        BinaryPrimitives.WriteInt16LittleEndian(output.AsSpan(10, 2), ascender);
        BinaryPrimitives.WriteInt16LittleEndian(output.AsSpan(12, 2), descender);
        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(14, 2), GlyphCount);
        BinaryPrimitives.WriteSingleLittleEndian(output.AsSpan(16, 4), PxRange);
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(20, 4), MetricsOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(24, 4), TilesOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(28, 4), TotalBytes);

        // Detect monospace font (advance('i') == advance('m')) so fallback bullet preserves uniform cell advance.
        var defaultBulletAdv = (short)Math.Round(Math.Clamp(unitsPerEm * 0.55, 1.0, short.MaxValue));
        var isMono = cmap.TryGetValue('i', out var iGid)
            && cmap.TryGetValue('m', out var mGid)
            && glyphs[iGid].AdvanceWidth == glyphs[mGid].AdvanceWidth;
        var monoAdvance = isMono && cmap.TryGetValue('o', out var oGid) && glyphs[oGid].AdvanceWidth > 0
            ? glyphs[oGid].AdvanceWidth
            : defaultBulletAdv;

        var segments = new List<Segment>(256);

        for (var slot = 0; slot < GlyphCount; slot++)
        {
            var cp = slot < 95 ? (uint)(32 + slot) : 0x2022u;
            var metricOff = (int)(MetricsOffset + ((uint)slot * MetricRecordBytes));
            var tileOff = (int)(TilesOffset + ((uint)slot * TileByteSize));

            var foundInCmap = cmap.TryGetValue(cp, out var gid) && gid < glyphCount;
            if (slot == 95 && (!foundInCmap || glyphs[gid].ContourCount == 0))
            {
                BakeSyntheticBullet(
                    output.AsSpan(metricOff, (int)MetricRecordBytes),
                    output.AsSpan(tileOff, (int)TileByteSize),
                    (uint)slot,
                    unitsPerEm,
                    isMono ? monoAdvance : (short)Math.Round(unitsPerEm * 0.55));
                continue;
            }

            if (!foundInCmap)
            {
                gid = 0;
            }

            var g = glyphs[gid];
            segments.Clear();
            FlattenContours(contours, g.ContourStart, g.ContourCount, segments);

            if (segments.Count == 0 || cp == 32u)
            {
                WriteMetric(
                    output.AsSpan(metricOff, (int)MetricRecordBytes),
                    advanceFu: g.AdvanceWidth,
                    tileX0Fu: 0,
                    tileYTopFu: 0,
                    tileWFu: 0,
                    tileHFu: 0,
                    flags: 0,
                    tileIndex: NoInkTileIndex);
                continue;
            }

            var minX = double.PositiveInfinity;
            var minY = double.PositiveInfinity;
            var maxX = double.NegativeInfinity;
            var maxY = double.NegativeInfinity;
            for (var s = 0; s < segments.Count; s++)
            {
                var seg = segments[s];
                minX = Math.Min(minX, Math.Min(seg.Ax, seg.Bx));
                maxX = Math.Max(maxX, Math.Max(seg.Ax, seg.Bx));
                minY = Math.Min(minY, Math.Min(seg.Ay, seg.By));
                maxY = Math.Max(maxY, Math.Max(seg.Ay, seg.By));
            }

            var glyphW = Math.Max(1.0, maxX - minX);
            var glyphH = Math.Max(1.0, maxY - minY);
            var boxMax = Math.Max(unitsPerEm * 0.45, Math.Max(glyphW, glyphH));
            var scale = ActiveTexels / boxMax; // texels per font unit (square 1:1 aspect ratio)
            var tileSpanFu = TileSize / scale;
            var cxFu = 0.5 * (minX + maxX);
            var cyFu = 0.5 * (minY + maxY);

            var tileWInt = (ushort)Math.Round(Math.Clamp(tileSpanFu, 1.0, ushort.MaxValue));
            var tileHInt = tileWInt;
            var tileX0Int = (short)Math.Round(Math.Clamp(cxFu - (0.5 * tileWInt), short.MinValue, short.MaxValue));
            var tileYTopInt = (short)Math.Round(Math.Clamp(cyFu + (0.5 * tileHInt), short.MinValue, short.MaxValue));
            var exactScale = TileSize / (double)tileWInt;

            WriteMetric(
                output.AsSpan(metricOff, (int)MetricRecordBytes),
                advanceFu: g.AdvanceWidth,
                tileX0Fu: tileX0Int,
                tileYTopFu: tileYTopInt,
                tileWFu: tileWInt,
                tileHFu: tileHInt,
                flags: FlagHasInk,
                tileIndex: (uint)slot);

            RasterizeSegmentsToSdfTile(
                segments,
                tileX0Int,
                tileYTopInt,
                tileWInt,
                exactScale,
                output.AsSpan(tileOff, (int)TileByteSize));
        }

        return output;
    }

    private static void BakeSyntheticBullet(
        Span<byte> metricDst,
        Span<byte> tileDst,
        uint tileIndex,
        ushort unitsPerEm,
        short advanceFu)
    {
        var radius = unitsPerEm * 0.165;
        var cx = advanceFu * 0.5;
        var cy = unitsPerEm * 0.34;
        var boxMax = Math.Max(unitsPerEm * 0.45, radius * 2.0);
        var scale = ActiveTexels / boxMax;
        var tileWInt = (ushort)Math.Round(Math.Clamp(TileSize / scale, 1.0, ushort.MaxValue));
        var tileX0Int = (short)Math.Round(Math.Clamp(cx - (0.5 * tileWInt), short.MinValue, short.MaxValue));
        var tileYTopInt = (short)Math.Round(Math.Clamp(cy + (0.5 * tileWInt), short.MinValue, short.MaxValue));
        var exactScale = TileSize / (double)tileWInt;

        WriteMetric(metricDst, advanceFu, tileX0Int, tileYTopInt, tileWInt, tileWInt, FlagHasInk, tileIndex);

        for (var ty = 0; ty < TileSize; ty++)
        {
            var fy = tileYTopInt - (((ty + 0.5) / TileSize) * tileWInt);
            var dy = fy - cy;
            var rowOff = ty * TileSize;
            for (var tx = 0; tx < TileSize; tx++)
            {
                var fx = tileX0Int + (((tx + 0.5) / TileSize) * tileWInt);
                var dx = fx - cx;
                var signedFu = radius - Math.Sqrt((dx * dx) + (dy * dy));
                var signedTexels = signedFu * exactScale;
                var norm = Math.Clamp(0.5 + (signedTexels / PxRange), 0.0, 1.0);
                tileDst[rowOff + tx] = (byte)Math.Clamp((int)Math.Round(norm * 255.0), 0, 255);
            }
        }
    }

    private static void FlattenContours(
        HvgfContour[] contours,
        int start,
        int count,
        List<Segment> output)
    {
        var curX = 0.0;
        var curY = 0.0;
        var startX = 0.0;
        var startY = 0.0;
        var hasStart = false;

        for (var i = 0; i < count; i++)
        {
            var c = contours[start + i];
            switch (c.Kind)
            {
                case 1: // MoveTo
                    if (hasStart)
                    {
                        AddSegmentIfNonZero(output, curX, curY, startX, startY);
                    }

                    curX = c.X1;
                    curY = c.Y1;
                    startX = c.X1;
                    startY = c.Y1;
                    hasStart = true;
                    break;

                case 2: // LineTo
                    if (!hasStart)
                    {
                        throw new InvalidDataException("HVGF LineTo contour command encountered before MoveTo.");
                    }

                    AddSegmentIfNonZero(output, curX, curY, c.X1, c.Y1);
                    curX = c.X1;
                    curY = c.Y1;
                    break;

                case 3: // QuadTo
                    {
                        if (!hasStart)
                        {
                            throw new InvalidDataException("HVGF QuadTo contour command encountered before MoveTo.");
                        }

                        var p0x = curX;
                        var p0y = curY;
                        var p1x = (double)c.X1;
                        var p1y = (double)c.Y1;
                        var p2x = (double)c.X2;
                        var p2y = (double)c.Y2;
                        var prevX = p0x;
                        var prevY = p0y;
                        for (var s = 1; s <= QuadSubdivisions; s++)
                        {
                            var t = s / (double)QuadSubdivisions;
                            var mt = 1.0 - t;
                            var nx = (mt * mt * p0x) + (2.0 * mt * t * p1x) + (t * t * p2x);
                            var ny = (mt * mt * p0y) + (2.0 * mt * t * p1y) + (t * t * p2y);
                            AddSegmentIfNonZero(output, prevX, prevY, nx, ny);
                            prevX = nx;
                            prevY = ny;
                        }

                        curX = p2x;
                        curY = p2y;
                        break;
                    }

                case 4: // CubicTo
                    {
                        if (!hasStart)
                        {
                            throw new InvalidDataException("HVGF CubicTo contour command encountered before MoveTo.");
                        }

                        var p0x = curX;
                        var p0y = curY;
                        var p1x = (double)c.X1;
                        var p1y = (double)c.Y1;
                        var p2x = (double)c.X2;
                        var p2y = (double)c.Y2;
                        var p3x = (double)c.X3;
                        var p3y = (double)c.Y3;
                        var prevX = p0x;
                        var prevY = p0y;
                        for (var s = 1; s <= CubicSubdivisions; s++)
                        {
                            var t = s / (double)CubicSubdivisions;
                            var mt = 1.0 - t;
                            var mt2 = mt * mt;
                            var t2 = t * t;
                            var nx = (mt2 * mt * p0x) + (3.0 * mt2 * t * p1x) + (3.0 * mt * t2 * p2x) + (t2 * t * p3x);
                            var ny = (mt2 * mt * p0y) + (3.0 * mt2 * t * p1y) + (3.0 * mt * t2 * p2y) + (t2 * t * p3y);
                            AddSegmentIfNonZero(output, prevX, prevY, nx, ny);
                            prevX = nx;
                            prevY = ny;
                        }

                        curX = p3x;
                        curY = p3y;
                        break;
                    }

                case 5: // Close
                    if (hasStart)
                    {
                        AddSegmentIfNonZero(output, curX, curY, startX, startY);
                        curX = startX;
                        curY = startY;
                        hasStart = false;
                    }

                    break;
            }
        }

        if (hasStart)
        {
            AddSegmentIfNonZero(output, curX, curY, startX, startY);
        }
    }

    private static void AddSegmentIfNonZero(List<Segment> output, double ax, double ay, double bx, double by)
    {
        var dx = bx - ax;
        var dy = by - ay;
        if ((dx * dx) + (dy * dy) > 1.0e-8)
        {
            output.Add(new Segment(ax, ay, bx, by));
        }
    }

    private static void RasterizeSegmentsToSdfTile(
        List<Segment> segments,
        short tileX0Fu,
        short tileYTopFu,
        ushort tileSpanFu,
        double scaleTexelsPerFu,
        Span<byte> tileDst)
    {
        var segCount = segments.Count;
        var span = (double)tileSpanFu;

        for (var ty = 0; ty < TileSize; ty++)
        {
            var fy = tileYTopFu - (((ty + 0.5) / TileSize) * span);
            var rowOff = ty * TileSize;

            for (var tx = 0; tx < TileSize; tx++)
            {
                var fx = tileX0Fu + (((tx + 0.5) / TileSize) * span);
                var minDistSq = double.PositiveInfinity;
                var winding = 0;

                for (var s = 0; s < segCount; s++)
                {
                    var seg = segments[s];
                    var abx = seg.Bx - seg.Ax;
                    var aby = seg.By - seg.Ay;
                    var apx = fx - seg.Ax;
                    var apy = fy - seg.Ay;
                    var abLen2 = (abx * abx) + (aby * aby);
                    var t = abLen2 > 1.0e-12 ? Math.Clamp(((apx * abx) + (apy * aby)) / abLen2, 0.0, 1.0) : 0.0;
                    var dx = apx - (abx * t);
                    var dy = apy - (aby * t);
                    var d2 = (dx * dx) + (dy * dy);
                    if (d2 < minDistSq)
                    {
                        minDistSq = d2;
                    }

                    // Exact non-zero winding rule via horizontal ray to +infinity.
                    if (seg.Ay <= fy)
                    {
                        if (seg.By > fy)
                        {
                            var xInt = seg.Ax + (((fy - seg.Ay) * abx) / aby);
                            if (fx < xInt)
                            {
                                winding++;
                            }
                        }
                    }
                    else
                    {
                        if (seg.By <= fy)
                        {
                            var xInt = seg.Ax + (((fy - seg.Ay) * abx) / aby);
                            if (fx < xInt)
                            {
                                winding--;
                            }
                        }
                    }
                }

                var distFu = Math.Sqrt(minDistSq);
                var signedTexels = (winding != 0 ? distFu : -distFu) * scaleTexelsPerFu;
                var norm = Math.Clamp(0.5 + (signedTexels / PxRange), 0.0, 1.0);
                tileDst[rowOff + tx] = (byte)Math.Clamp((int)Math.Round(norm * 255.0), 0, 255);
            }
        }
    }

    private static void WriteMetric(
        Span<byte> dst,
        short advanceFu,
        short tileX0Fu,
        short tileYTopFu,
        ushort tileWFu,
        ushort tileHFu,
        ushort flags,
        uint tileIndex)
    {
        BinaryPrimitives.WriteInt16LittleEndian(dst[0..2], advanceFu);
        BinaryPrimitives.WriteInt16LittleEndian(dst[2..4], tileX0Fu);
        BinaryPrimitives.WriteInt16LittleEndian(dst[4..6], tileYTopFu);
        BinaryPrimitives.WriteUInt16LittleEndian(dst[6..8], tileWFu);
        BinaryPrimitives.WriteUInt16LittleEndian(dst[8..10], tileHFu);
        BinaryPrimitives.WriteUInt16LittleEndian(dst[10..12], flags);
        BinaryPrimitives.WriteUInt32LittleEndian(dst[12..16], tileIndex);
    }

    private static bool IsValidContourCoord(float v) => float.IsFinite(v) && MathF.Abs(v) <= MaxAbsContourCoord;
}
