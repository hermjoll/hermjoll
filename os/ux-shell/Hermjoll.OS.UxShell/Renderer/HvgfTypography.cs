using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Hermjoll.OS.UxShell.Scene;
using Laeradr.Isa.Model;

namespace Hermjoll.OS.UxShell.Renderer;

/// <summary>
/// Pure Bezier contour command kinds in an immutable HVGF font (zero executable bytecode!).
/// </summary>
public enum HvgfContourCommandKind
{
    None = 0,
    MoveTo = 1,
    LineTo = 2,
    QuadTo = 3,
    CubicTo = 4,
    Close = 5,
}

/// <summary>
/// One pure vector contour command in font design units.
/// </summary>
public readonly record struct HvgfContourCommand(
    HvgfContourCommandKind Kind,
    float X1 = 0f,
    float Y1 = 0f,
    float X2 = 0f,
    float Y2 = 0f,
    float X3 = 0f,
    float Y3 = 0f);

/// <summary>
/// Per-glyph metric and contour slice inside an HVGF font container.
/// </summary>
public readonly record struct HvgfGlyphMetric(
    uint GlyphId,
    short AdvanceWidth,
    short LeftSideBearing,
    short MinX,
    short MinY,
    short MaxX,
    short MaxY,
    int ContourStart,
    int ContourCount);

/// <summary>
/// Sorted codepoint-to-glyph entry for O(log G) binary search.
/// </summary>
public readonly record struct HvgfCmapEntry(uint Codepoint, uint GlyphId);

/// <summary>
/// Declarative base-to-mark attachment anchor (combining Latin diacritics &amp; Arabic harakat).
/// </summary>
public readonly record struct HvgfMarkAnchor(uint BaseGlyphId, uint MarkGlyphId, short Dx, short Dy);

/// <summary>
/// Unicode Arabic joining class (SPEC-UX-RENDERING-PIPELINE Section 4.2).
/// </summary>
public enum ArabicJoiningClass
{
    NonJoining = 0,     // U
    RightJoining = 1,   // R (e.g., Alef, Dal, Reh, Waw)
    DualJoining = 2,    // D (e.g., Beh, Seen, Lam, Meem)
    JoinCausing = 3,    // C (Tatweel U+0640, ZWJ U+200D)
    Transparent = 4,    // T (combining marks / harakat)
}

/// <summary>
/// Contextual Arabic glyph substitution entry.
/// </summary>
public readonly record struct HvgfArabicFormRule(
    uint Codepoint,
    ArabicJoiningClass JoiningClass,
    uint IsolatedGlyphId,
    uint InitialGlyphId,
    uint MedialGlyphId,
    uint FinalGlyphId);

/// <summary>
/// Declarative mandatory ligature rule (e.g. Lam-Alef).
/// </summary>
public readonly record struct HvgfLigatureRule(uint FirstGlyphId, uint SecondGlyphId, uint LigatureGlyphId);

/// <summary>
/// Fixed 40-byte HVGF binary container header (SPEC-UX-RENDERING-PIPELINE Section 4.1).
/// </summary>
public readonly record struct HvgfHeader(
    ushort Version,
    ushort UnitsPerEm,
    short Ascender,
    short Descender,
    short LineGap,
    uint GlyphCount,
    uint CmapEntries,
    uint ShapingRulesCount,
    ushort MsdfAtlasWidth,
    ushort MsdfAtlasHeight,
    float MsdfPxRange)
{
    public const int ByteSize = 40;
    public const ushort CurrentVersion = 1;
}

/// <summary>
/// Immutable content-addressed Hermjoll Vector Glyph Format ("HVGF") font container.
/// Strictly zero TrueType bytecode VM; pure quadratic/cubic Bezier contours + declarative shaping tables.
/// </summary>
public sealed class HvgfFont
{
    private static ReadOnlySpan<byte> Magic => "HVGF"u8;

    private readonly Dictionary<(uint BaseGlyph, uint MarkGlyph), HvgfMarkAnchor> _markAnchorMap;
    private readonly Dictionary<uint, HvgfArabicFormRule> _arabicRuleMap;
    private readonly Dictionary<(uint First, uint Second), uint> _ligatureMap;

    public HvgfFont(
        HvgfHeader header,
        ImmutableArray<HvgfCmapEntry> cmap,
        ImmutableArray<HvgfGlyphMetric> glyphs,
        ImmutableArray<HvgfContourCommand> contours,
        ImmutableArray<HvgfMarkAnchor> markAnchors,
        ImmutableArray<HvgfArabicFormRule> arabicRules,
        ImmutableArray<HvgfLigatureRule> ligatures)
    {
        Header = header;
        Cmap = cmap;
        Glyphs = glyphs;
        Contours = contours;
        MarkAnchors = markAnchors;
        ArabicRules = arabicRules;
        Ligatures = ligatures;

        _markAnchorMap = new Dictionary<(uint, uint), HvgfMarkAnchor>(markAnchors.Length);
        for (var i = 0; i < markAnchors.Length; i++)
        {
            var a = markAnchors[i];
            _markAnchorMap[(a.BaseGlyphId, a.MarkGlyphId)] = a;
        }

        _arabicRuleMap = new Dictionary<uint, HvgfArabicFormRule>(arabicRules.Length);
        for (var i = 0; i < arabicRules.Length; i++)
        {
            _arabicRuleMap[arabicRules[i].Codepoint] = arabicRules[i];
        }

        _ligatureMap = new Dictionary<(uint, uint), uint>(ligatures.Length);
        for (var i = 0; i < ligatures.Length; i++)
        {
            var l = ligatures[i];
            _ligatureMap[(l.FirstGlyphId, l.SecondGlyphId)] = l.LigatureGlyphId;
        }

        EncodedBytes = EncodeInternal();
        FontHash = ContentHash.ComputeSha256(EncodedBytes.Span);
    }

    public HvgfHeader Header { get; }

    public ImmutableArray<HvgfCmapEntry> Cmap { get; }

    public ImmutableArray<HvgfGlyphMetric> Glyphs { get; }

    public ImmutableArray<HvgfContourCommand> Contours { get; }

    public ImmutableArray<HvgfMarkAnchor> MarkAnchors { get; }

    public ImmutableArray<HvgfArabicFormRule> ArabicRules { get; }

    public ImmutableArray<HvgfLigatureRule> Ligatures { get; }

    public ReadOnlyMemory<byte> EncodedBytes { get; }

    public ContentHash FontHash { get; }

    /// <summary>
    /// O(log G) binary search lookup in the sorted codepoint map, falling back to glyph 0 (.notdef tofu).
    /// </summary>
    public uint LookupGlyph(uint codepoint)
    {
        var lo = 0;
        var hi = Cmap.Length - 1;
        while (lo <= hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            var cp = Cmap[mid].Codepoint;
            if (cp == codepoint)
            {
                return Cmap[mid].GlyphId;
            }

            if (cp < codepoint)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return 0u;
    }

    public HvgfGlyphMetric GetMetric(uint glyphId) =>
        glyphId < (uint)Glyphs.Length ? Glyphs[(int)glyphId] : Glyphs[0];

    public bool TryGetMarkAnchor(uint baseGlyphId, uint markGlyphId, out HvgfMarkAnchor anchor) =>
        _markAnchorMap.TryGetValue((baseGlyphId, markGlyphId), out anchor);

    public bool TryGetArabicRule(uint codepoint, out HvgfArabicFormRule rule) =>
        _arabicRuleMap.TryGetValue(codepoint, out rule);

    public bool TryGetLigature(uint firstGlyphId, uint secondGlyphId, out uint ligatureGlyphId) =>
        _ligatureMap.TryGetValue((firstGlyphId, secondGlyphId), out ligatureGlyphId);

    public byte[] Encode() => EncodedBytes.ToArray();

    /// <summary>
    /// Strictly decodes and validates an HVGF binary container, rejecting bad magic, truncated payloads,
    /// unsorted cmap, invalid contour indices, or non-finite Bezier coordinates with InvalidArgument.
    /// </summary>
    public static bool TryDecode(
        ReadOnlySpan<byte> source,
        [NotNullWhen(true)] out HvgfFont? font,
        out ushort errorCode)
    {
        font = null;
        errorCode = UxErrorCodes.InvalidArgument;

        if (source.Length < HvgfHeader.ByteSize || !source[0..4].SequenceEqual(Magic))
        {
            return false;
        }

        var version = BinaryPrimitives.ReadUInt16LittleEndian(source[4..6]);
        var unitsPerEm = BinaryPrimitives.ReadUInt16LittleEndian(source[6..8]);
        var ascender = BinaryPrimitives.ReadInt16LittleEndian(source[8..10]);
        var descender = BinaryPrimitives.ReadInt16LittleEndian(source[10..12]);
        var lineGap = BinaryPrimitives.ReadInt16LittleEndian(source[12..14]);
        // bytes 14..16 reserved
        var glyphCount = BinaryPrimitives.ReadUInt32LittleEndian(source[16..20]);
        var cmapCount = BinaryPrimitives.ReadUInt32LittleEndian(source[20..24]);
        var shapingCount = BinaryPrimitives.ReadUInt32LittleEndian(source[24..28]);
        var atlasW = BinaryPrimitives.ReadUInt16LittleEndian(source[28..30]);
        var atlasH = BinaryPrimitives.ReadUInt16LittleEndian(source[30..32]);
        var pxRange = BinaryPrimitives.ReadSingleLittleEndian(source[32..36]);
        var totalContours = BinaryPrimitives.ReadUInt32LittleEndian(source[36..40]);

        if (version != HvgfHeader.CurrentVersion ||
            unitsPerEm is < 64 or > 16384 ||
            ascender <= descender ||
            glyphCount is 0 or > 65535 ||
            cmapCount > 131072 ||
            shapingCount > 131072 ||
            totalContours > 262144 ||
            !float.IsFinite(pxRange) || pxRange <= 0f)
        {
            return false;
        }

        var cursor = HvgfHeader.ByteSize;

        // 1. Sorted cmap (8 bytes each).
        if (source.Length - cursor < (long)cmapCount * 8)
        {
            return false;
        }

        var cmapBuilder = ImmutableArray.CreateBuilder<HvgfCmapEntry>((int)cmapCount);
        uint prevCp = 0;
        for (var i = 0; i < cmapCount; i++)
        {
            var cp = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(cursor, 4));
            var gid = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(cursor + 4, 4));
            cursor += 8;

            if ((i > 0 && cp <= prevCp) || gid >= glyphCount)
            {
                return false;
            }

            prevCp = cp;
            cmapBuilder.Add(new HvgfCmapEntry(cp, gid));
        }

        // 2. Glyph metrics (24 bytes each).
        if (source.Length - cursor < (long)glyphCount * 24)
        {
            return false;
        }

        var glyphBuilder = ImmutableArray.CreateBuilder<HvgfGlyphMetric>((int)glyphCount);
        for (var i = 0; i < glyphCount; i++)
        {
            var gid = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(cursor, 4));
            var adv = BinaryPrimitives.ReadInt16LittleEndian(source.Slice(cursor + 4, 2));
            var lsb = BinaryPrimitives.ReadInt16LittleEndian(source.Slice(cursor + 6, 2));
            var minX = BinaryPrimitives.ReadInt16LittleEndian(source.Slice(cursor + 8, 2));
            var minY = BinaryPrimitives.ReadInt16LittleEndian(source.Slice(cursor + 10, 2));
            var maxX = BinaryPrimitives.ReadInt16LittleEndian(source.Slice(cursor + 12, 2));
            var maxY = BinaryPrimitives.ReadInt16LittleEndian(source.Slice(cursor + 14, 2));
            var cStart = BinaryPrimitives.ReadInt32LittleEndian(source.Slice(cursor + 16, 4));
            var cCount = BinaryPrimitives.ReadInt32LittleEndian(source.Slice(cursor + 20, 4));
            cursor += 24;

            if (gid != (uint)i || cStart < 0 || cCount < 0 || (long)cStart + cCount > totalContours)
            {
                return false;
            }

            glyphBuilder.Add(new HvgfGlyphMetric(gid, adv, lsb, minX, minY, maxX, maxY, cStart, cCount));
        }

        // 3. Pure Bezier contours (28 bytes each: kind u8 + pad[3] + 6*f32).
        if (source.Length - cursor < (long)totalContours * 28)
        {
            return false;
        }

        var contourBuilder = ImmutableArray.CreateBuilder<HvgfContourCommand>((int)totalContours);
        for (var i = 0; i < totalContours; i++)
        {
            var kind = (HvgfContourCommandKind)source[cursor];
            if (kind is < HvgfContourCommandKind.MoveTo or > HvgfContourCommandKind.Close)
            {
                return false;
            }

            var x1 = BinaryPrimitives.ReadSingleLittleEndian(source.Slice(cursor + 4, 4));
            var y1 = BinaryPrimitives.ReadSingleLittleEndian(source.Slice(cursor + 8, 4));
            var x2 = BinaryPrimitives.ReadSingleLittleEndian(source.Slice(cursor + 12, 4));
            var y2 = BinaryPrimitives.ReadSingleLittleEndian(source.Slice(cursor + 16, 4));
            var x3 = BinaryPrimitives.ReadSingleLittleEndian(source.Slice(cursor + 20, 4));
            var y3 = BinaryPrimitives.ReadSingleLittleEndian(source.Slice(cursor + 24, 4));
            cursor += 28;

            if (!float.IsFinite(x1) || !float.IsFinite(y1) ||
                !float.IsFinite(x2) || !float.IsFinite(y2) ||
                !float.IsFinite(x3) || !float.IsFinite(y3))
            {
                return false;
            }

            contourBuilder.Add(new HvgfContourCommand(kind, x1, y1, x2, y2, x3, y3));
        }

        // 4. Declarative shaping tables (counts prefix: 3 * u32).
        if (source.Length - cursor < 12)
        {
            return false;
        }

        var anchorCount = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(cursor, 4));
        var arabicCount = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(cursor + 4, 4));
        var ligatureCount = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(cursor + 8, 4));
        cursor += 12;

        if ((long)anchorCount + arabicCount + ligatureCount != shapingCount)
        {
            return false;
        }

        var requiredShapingBytes = ((long)anchorCount * 12) + ((long)arabicCount * 24) + ((long)ligatureCount * 12);
        if (source.Length - cursor != requiredShapingBytes)
        {
            return false;
        }

        var anchors = ImmutableArray.CreateBuilder<HvgfMarkAnchor>((int)anchorCount);
        for (var i = 0; i < anchorCount; i++)
        {
            var baseG = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(cursor, 4));
            var markG = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(cursor + 4, 4));
            var dx = BinaryPrimitives.ReadInt16LittleEndian(source.Slice(cursor + 8, 2));
            var dy = BinaryPrimitives.ReadInt16LittleEndian(source.Slice(cursor + 10, 2));
            cursor += 12;

            if (baseG >= glyphCount || markG >= glyphCount)
            {
                return false;
            }

            anchors.Add(new HvgfMarkAnchor(baseG, markG, dx, dy));
        }

        var arabicRules = ImmutableArray.CreateBuilder<HvgfArabicFormRule>((int)arabicCount);
        for (var i = 0; i < arabicCount; i++)
        {
            var cp = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(cursor, 4));
            var jcRaw = source[cursor + 4];
            var jc = (ArabicJoiningClass)jcRaw;
            var iso = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(cursor + 8, 4));
            var ini = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(cursor + 12, 4));
            var med = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(cursor + 16, 4));
            var fin = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(cursor + 20, 4));
            cursor += 24;

            if (jcRaw > (byte)ArabicJoiningClass.Transparent ||
                iso >= glyphCount || ini >= glyphCount || med >= glyphCount || fin >= glyphCount)
            {
                return false;
            }

            arabicRules.Add(new HvgfArabicFormRule(cp, jc, iso, ini, med, fin));
        }

        var ligatures = ImmutableArray.CreateBuilder<HvgfLigatureRule>((int)ligatureCount);
        for (var i = 0; i < ligatureCount; i++)
        {
            var first = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(cursor, 4));
            var second = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(cursor + 4, 4));
            var lig = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(cursor + 8, 4));
            cursor += 12;

            if (first >= glyphCount || second >= glyphCount || lig >= glyphCount)
            {
                return false;
            }

            ligatures.Add(new HvgfLigatureRule(first, second, lig));
        }

        var header = new HvgfHeader(
            version, unitsPerEm, ascender, descender, lineGap,
            glyphCount, cmapCount, shapingCount,
            atlasW, atlasH, pxRange);

        font = new HvgfFont(
            header,
            cmapBuilder.MoveToImmutable(),
            glyphBuilder.MoveToImmutable(),
            contourBuilder.MoveToImmutable(),
            anchors.MoveToImmutable(),
            arabicRules.MoveToImmutable(),
            ligatures.MoveToImmutable());
        errorCode = UxErrorCodes.None;
        return true;
    }

    private byte[] EncodeInternal()
    {
        var totalSize = HvgfHeader.ByteSize
            + (Cmap.Length * 8)
            + (Glyphs.Length * 24)
            + (Contours.Length * 28)
            + 12
            + (MarkAnchors.Length * 12)
            + (ArabicRules.Length * 24)
            + (Ligatures.Length * 12);

        var buf = new byte[totalSize];
        var span = buf.AsSpan();

        // 40-byte header.
        Magic.CopyTo(span[0..4]);
        BinaryPrimitives.WriteUInt16LittleEndian(span[4..6], Header.Version);
        BinaryPrimitives.WriteUInt16LittleEndian(span[6..8], Header.UnitsPerEm);
        BinaryPrimitives.WriteInt16LittleEndian(span[8..10], Header.Ascender);
        BinaryPrimitives.WriteInt16LittleEndian(span[10..12], Header.Descender);
        BinaryPrimitives.WriteInt16LittleEndian(span[12..14], Header.LineGap);
        BinaryPrimitives.WriteUInt32LittleEndian(span[16..20], (uint)Glyphs.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(span[20..24], (uint)Cmap.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(span[24..28], (uint)(MarkAnchors.Length + ArabicRules.Length + Ligatures.Length));
        BinaryPrimitives.WriteUInt16LittleEndian(span[28..30], Header.MsdfAtlasWidth);
        BinaryPrimitives.WriteUInt16LittleEndian(span[30..32], Header.MsdfAtlasHeight);
        BinaryPrimitives.WriteSingleLittleEndian(span[32..36], Header.MsdfPxRange);
        BinaryPrimitives.WriteUInt32LittleEndian(span[36..40], (uint)Contours.Length);

        var cursor = HvgfHeader.ByteSize;
        for (var i = 0; i < Cmap.Length; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(cursor, 4), Cmap[i].Codepoint);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(cursor + 4, 4), Cmap[i].GlyphId);
            cursor += 8;
        }

        for (var i = 0; i < Glyphs.Length; i++)
        {
            var g = Glyphs[i];
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(cursor, 4), g.GlyphId);
            BinaryPrimitives.WriteInt16LittleEndian(span.Slice(cursor + 4, 2), g.AdvanceWidth);
            BinaryPrimitives.WriteInt16LittleEndian(span.Slice(cursor + 6, 2), g.LeftSideBearing);
            BinaryPrimitives.WriteInt16LittleEndian(span.Slice(cursor + 8, 2), g.MinX);
            BinaryPrimitives.WriteInt16LittleEndian(span.Slice(cursor + 10, 2), g.MinY);
            BinaryPrimitives.WriteInt16LittleEndian(span.Slice(cursor + 12, 2), g.MaxX);
            BinaryPrimitives.WriteInt16LittleEndian(span.Slice(cursor + 14, 2), g.MaxY);
            BinaryPrimitives.WriteInt32LittleEndian(span.Slice(cursor + 16, 4), g.ContourStart);
            BinaryPrimitives.WriteInt32LittleEndian(span.Slice(cursor + 20, 4), g.ContourCount);
            cursor += 24;
        }

        for (var i = 0; i < Contours.Length; i++)
        {
            var c = Contours[i];
            span[cursor] = (byte)c.Kind;
            BinaryPrimitives.WriteSingleLittleEndian(span.Slice(cursor + 4, 4), c.X1);
            BinaryPrimitives.WriteSingleLittleEndian(span.Slice(cursor + 8, 4), c.Y1);
            BinaryPrimitives.WriteSingleLittleEndian(span.Slice(cursor + 12, 4), c.X2);
            BinaryPrimitives.WriteSingleLittleEndian(span.Slice(cursor + 16, 4), c.Y2);
            BinaryPrimitives.WriteSingleLittleEndian(span.Slice(cursor + 20, 4), c.X3);
            BinaryPrimitives.WriteSingleLittleEndian(span.Slice(cursor + 24, 4), c.Y3);
            cursor += 28;
        }

        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(cursor, 4), (uint)MarkAnchors.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(cursor + 4, 4), (uint)ArabicRules.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(cursor + 8, 4), (uint)Ligatures.Length);
        cursor += 12;

        for (var i = 0; i < MarkAnchors.Length; i++)
        {
            var a = MarkAnchors[i];
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(cursor, 4), a.BaseGlyphId);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(cursor + 4, 4), a.MarkGlyphId);
            BinaryPrimitives.WriteInt16LittleEndian(span.Slice(cursor + 8, 2), a.Dx);
            BinaryPrimitives.WriteInt16LittleEndian(span.Slice(cursor + 10, 2), a.Dy);
            cursor += 12;
        }

        for (var i = 0; i < ArabicRules.Length; i++)
        {
            var r = ArabicRules[i];
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(cursor, 4), r.Codepoint);
            span[cursor + 4] = (byte)r.JoiningClass;
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(cursor + 8, 4), r.IsolatedGlyphId);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(cursor + 12, 4), r.InitialGlyphId);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(cursor + 16, 4), r.MedialGlyphId);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(cursor + 20, 4), r.FinalGlyphId);
            cursor += 24;
        }

        for (var i = 0; i < Ligatures.Length; i++)
        {
            var l = Ligatures[i];
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(cursor, 4), l.FirstGlyphId);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(cursor + 4, 4), l.SecondGlyphId);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(cursor + 8, 4), l.LigatureGlyphId);
            cursor += 12;
        }

        return buf;
    }
}

/// <summary>
/// Built-in pure-managed vector font generator producing a complete content-addressed HVGF typeface
/// covering ASCII, Latin combining diacritics with mark anchors, and Arabic contextual joining + Lam-Alef ligatures.
/// </summary>
public static class HvgfBuiltinFontBuilder
{
    public const ushort DefaultUnitsPerEm = 1000;

    private const string NotoSansResourceName = "Hermjoll.OS.UxShell.Assets.NotoSans-Hermjoll.hvgf";
    private const string NotoSansMonoResourceName = "Hermjoll.OS.UxShell.Assets.NotoSansMono-Hermjoll.hvgf";

    private static readonly Lazy<HvgfFont> EmbeddedNotoSans = new(() => LoadEmbeddedOrFallback(NotoSansResourceName));
    private static readonly Lazy<HvgfFont> EmbeddedNotoSansMono = new(() => LoadEmbeddedOrFallback(NotoSansMonoResourceName));

    /// <summary>
    /// Returns the default HermjollOS system typeface (embedded SIL OFL Noto Sans + Noto Sans Arabic
    /// converted to bytecode-free HVGF Bezier contours, cached lazily per process).
    /// </summary>
    public static HvgfFont CreateDefaultFont() => EmbeddedNotoSans.Value;

    /// <summary>
    /// Returns the embedded SIL OFL Noto Sans + Noto Sans Arabic HVGF typeface.
    /// </summary>
    public static HvgfFont LoadNotoSans() => EmbeddedNotoSans.Value;

    /// <summary>
    /// Returns the embedded SIL OFL Noto Sans Mono + Noto Sans Arabic HVGF monospace typeface (for Live Code &amp; Logs).
    /// </summary>
    public static HvgfFont LoadNotoSansMono() => EmbeddedNotoSansMono.Value;

    private static HvgfFont LoadEmbeddedOrFallback(string resourceName)
    {
        var assembly = typeof(HvgfBuiltinFontBuilder).Assembly;
        using var stream = assembly.GetManifestResourceStream(resourceName);
        if (stream is not null)
        {
            using var ms = new MemoryStream((int)stream.Length);
            stream.CopyTo(ms);
            if (HvgfFont.TryDecode(ms.GetBuffer().AsSpan(0, (int)ms.Length), out var font, out _) && font is not null)
            {
                return font;
            }
        }

        return CreateProceduralFallbackFont();
    }

    /// <summary>
    /// Minimal synthetic fallback font used only if embedded HVGF font resources are unavailable.
    /// </summary>
    public static HvgfFont CreateProceduralFallbackFont()
    {
        var glyphs = new List<HvgfGlyphMetric>();
        var contours = new List<HvgfContourCommand>();
        var cmap = new List<HvgfCmapEntry>();
        var anchors = new List<HvgfMarkAnchor>();
        var arabicRules = new List<HvgfArabicFormRule>();
        var ligatures = new List<HvgfLigatureRule>();

        uint AddRectGlyph(short adv, short minX, short minY, short maxX, short maxY, bool curvedTop = false)
        {
            var gid = (uint)glyphs.Count;
            var start = contours.Count;
            if (maxX > minX && maxY > minY)
            {
                contours.Add(new HvgfContourCommand(HvgfContourCommandKind.MoveTo, minX, minY));
                contours.Add(new HvgfContourCommand(HvgfContourCommandKind.LineTo, maxX, minY));
                if (curvedTop)
                {
                    var midX = (minX + maxX) * 0.5f;
                    contours.Add(new HvgfContourCommand(HvgfContourCommandKind.QuadTo, maxX, maxY, midX, maxY));
                    contours.Add(new HvgfContourCommand(HvgfContourCommandKind.QuadTo, minX, maxY, minX, minY));
                }
                else
                {
                    contours.Add(new HvgfContourCommand(HvgfContourCommandKind.LineTo, maxX, maxY));
                    contours.Add(new HvgfContourCommand(HvgfContourCommandKind.LineTo, minX, maxY));
                }

                contours.Add(new HvgfContourCommand(HvgfContourCommandKind.Close));
            }

            glyphs.Add(new HvgfGlyphMetric(gid, adv, minX, minX, minY, maxX, maxY, start, contours.Count - start));
            return gid;
        }

        // Glyph 0: .notdef tofu box.
        AddRectGlyph(600, 80, 50, 520, 700);

        // Printable ASCII 0x20..0x7E.
        var asciiGlyphByCp = new Dictionary<uint, uint>();
        for (uint cp = 0x20; cp <= 0x7E; cp++)
        {
            uint gid;
            if (cp == 0x20)
            {
                gid = AddRectGlyph(340, 0, 0, 0, 0);
            }
            else
            {
                var isUpper = cp is >= 'A' and <= 'Z';
                var isDescender = cp is 'g' or 'j' or 'p' or 'q' or 'y';
                short top = isUpper ? (short)740 : (short)540;
                short bottom = isDescender ? (short)-180 : (short)0;
                var curved = cp is 'O' or 'o' or 'e' or 'c' or 'a' or 's' or '0' or '8';
                short width = cp is 'i' or 'l' or '!' or '.' or ',' or ':' or ';' ? (short)320 : (short)560;
                gid = AddRectGlyph(width, 60, bottom, (short)(width - 60), top, curved);
            }

            cmap.Add(new HvgfCmapEntry(cp, gid));
            asciiGlyphByCp[cp] = gid;
        }

        // Non-breaking space (U+00A0) & soft hyphen (U+00AD).
        cmap.Add(new HvgfCmapEntry(0x00A0, asciiGlyphByCp[0x20]));
        var softHyphenGid = AddRectGlyph(320, 40, 260, 280, 320);
        cmap.Add(new HvgfCmapEntry(0x00AD, softHyphenGid));

        // Latin combining diacritics U+0300..U+0308 (zero advance width!).
        var combiningAcuteGid = AddRectGlyph(0, 120, 600, 380, 780);
        var combiningGraveGid = AddRectGlyph(0, 120, 600, 380, 780);
        var combiningCircumflexGid = AddRectGlyph(0, 100, 600, 420, 780, curvedTop: true);
        var combiningDiaeresisGid = AddRectGlyph(0, 100, 620, 420, 740);
        cmap.Add(new HvgfCmapEntry(0x0300, combiningGraveGid));
        cmap.Add(new HvgfCmapEntry(0x0301, combiningAcuteGid));
        cmap.Add(new HvgfCmapEntry(0x0302, combiningCircumflexGid));
        cmap.Add(new HvgfCmapEntry(0x0308, combiningDiaeresisGid));

        // Mark anchors for Latin vowels + common consonants.
        uint[] anchorBases = ['a', 'e', 'i', 'o', 'u', 'n', 'c', 'A', 'E', 'I', 'O', 'U'];
        uint[] latinMarks = [combiningGraveGid, combiningAcuteGid, combiningCircumflexGid, combiningDiaeresisGid];
        for (var i = 0; i < anchorBases.Length; i++)
        {
            var baseGid = asciiGlyphByCp[anchorBases[i]];
            var isUpper = anchorBases[i] <= 'Z';
            short dy = isUpper ? (short)180 : (short)40;
            for (var m = 0; m < latinMarks.Length; m++)
            {
                anchors.Add(new HvgfMarkAnchor(baseGid, latinMarks[m], Dx: 40, Dy: dy));
            }
        }

        // Arabic core block U+0621..U+064A + harakat U+064B..U+0652.
        var arabicLetters = new (uint Codepoint, ArabicJoiningClass Joining)[]
        {
            (0x0621, ArabicJoiningClass.NonJoining),  // Hamza
            (0x0622, ArabicJoiningClass.RightJoining), // Alef with Madda
            (0x0623, ArabicJoiningClass.RightJoining), // Alef with Hamza above
            (0x0625, ArabicJoiningClass.RightJoining), // Alef with Hamza below
            (0x0627, ArabicJoiningClass.RightJoining), // Alef
            (0x0628, ArabicJoiningClass.DualJoining),  // Beh
            (0x062A, ArabicJoiningClass.DualJoining),  // Teh
            (0x062B, ArabicJoiningClass.DualJoining),  // Theh
            (0x062C, ArabicJoiningClass.DualJoining),  // Jeem
            (0x062D, ArabicJoiningClass.DualJoining),  // Hah
            (0x062E, ArabicJoiningClass.DualJoining),  // Khah
            (0x062F, ArabicJoiningClass.RightJoining), // Dal
            (0x0630, ArabicJoiningClass.RightJoining), // Thal
            (0x0631, ArabicJoiningClass.RightJoining), // Reh
            (0x0632, ArabicJoiningClass.RightJoining), // Zain
            (0x0633, ArabicJoiningClass.DualJoining),  // Seen
            (0x0634, ArabicJoiningClass.DualJoining),  // Sheen
            (0x0635, ArabicJoiningClass.DualJoining),  // Sad
            (0x0636, ArabicJoiningClass.DualJoining),  // Dad
            (0x0637, ArabicJoiningClass.DualJoining),  // Tah
            (0x0638, ArabicJoiningClass.DualJoining),  // Zah
            (0x0639, ArabicJoiningClass.DualJoining),  // Ain
            (0x063A, ArabicJoiningClass.DualJoining),  // Ghain
            (0x0640, ArabicJoiningClass.JoinCausing),  // Tatweel
            (0x0641, ArabicJoiningClass.DualJoining),  // Feh
            (0x0642, ArabicJoiningClass.DualJoining),  // Qaf
            (0x0643, ArabicJoiningClass.DualJoining),  // Kaf
            (0x0644, ArabicJoiningClass.DualJoining),  // Lam
            (0x0645, ArabicJoiningClass.DualJoining),  // Meem
            (0x0646, ArabicJoiningClass.DualJoining),  // Noon
            (0x0647, ArabicJoiningClass.DualJoining),  // Heh
            (0x0648, ArabicJoiningClass.RightJoining), // Waw
            (0x0649, ArabicJoiningClass.RightJoining), // Alef Maksura
            (0x064A, ArabicJoiningClass.DualJoining),  // Yeh
        };

        var arabicRuleByCp = new Dictionary<uint, HvgfArabicFormRule>();
        for (var i = 0; i < arabicLetters.Length; i++)
        {
            var (cp, jc) = arabicLetters[i];
            var iso = AddRectGlyph(520, 60, 0, 460, 620, curvedTop: true);
            var fin = jc is ArabicJoiningClass.RightJoining or ArabicJoiningClass.DualJoining
                ? AddRectGlyph(500, 40, 0, 480, 600, curvedTop: true)
                : iso;
            var ini = jc == ArabicJoiningClass.DualJoining
                ? AddRectGlyph(480, 20, 40, 440, 580, curvedTop: true)
                : iso;
            var med = jc == ArabicJoiningClass.DualJoining
                ? AddRectGlyph(460, 0, 40, 460, 560, curvedTop: true)
                : fin;

            cmap.Add(new HvgfCmapEntry(cp, iso));
            var rule = new HvgfArabicFormRule(cp, jc, iso, ini, med, fin);
            arabicRules.Add(rule);
            arabicRuleByCp[cp] = rule;
        }

        // Arabic harakat marks U+064E (Fatha), U+064F (Damma), U+0650 (Kasra).
        var fathaGid = AddRectGlyph(0, 140, 640, 340, 720);
        var dammaGid = AddRectGlyph(0, 140, 640, 340, 740, curvedTop: true);
        var kasraGid = AddRectGlyph(0, 140, -160, 340, -80);
        cmap.Add(new HvgfCmapEntry(0x064E, fathaGid));
        cmap.Add(new HvgfCmapEntry(0x064F, dammaGid));
        cmap.Add(new HvgfCmapEntry(0x0650, kasraGid));

        foreach (var r in arabicRules)
        {
            anchors.Add(new HvgfMarkAnchor(r.IsolatedGlyphId, fathaGid, 20, 40));
            anchors.Add(new HvgfMarkAnchor(r.InitialGlyphId, fathaGid, 20, 40));
            anchors.Add(new HvgfMarkAnchor(r.MedialGlyphId, fathaGid, 20, 40));
            anchors.Add(new HvgfMarkAnchor(r.FinalGlyphId, fathaGid, 20, 40));
        }

        // Mandatory Lam-Alef ligatures (isolated & final forms for Alef, Alef Madda, Alef Hamza Above/Below).
        var lamRule = arabicRuleByCp[0x0644];
        uint[] alefCps = [0x0627, 0x0622, 0x0623, 0x0625];
        for (var i = 0; i < alefCps.Length; i++)
        {
            var alefRule = arabicRuleByCp[alefCps[i]];
            var lamAlefIso = AddRectGlyph(640, 50, 0, 590, 720, curvedTop: true);
            var lamAlefFin = AddRectGlyph(620, 40, 0, 600, 720, curvedTop: true);
            ligatures.Add(new HvgfLigatureRule(lamRule.InitialGlyphId, alefRule.FinalGlyphId, lamAlefIso));
            ligatures.Add(new HvgfLigatureRule(lamRule.MedialGlyphId, alefRule.FinalGlyphId, lamAlefFin));
        }

        cmap.Sort(static (a, b) => a.Codepoint.CompareTo(b.Codepoint));

        var header = new HvgfHeader(
            Version: HvgfHeader.CurrentVersion,
            UnitsPerEm: DefaultUnitsPerEm,
            Ascender: 800,
            Descender: -200,
            LineGap: 120,
            GlyphCount: (uint)glyphs.Count,
            CmapEntries: (uint)cmap.Count,
            ShapingRulesCount: (uint)(anchors.Count + arabicRules.Count + ligatures.Count),
            MsdfAtlasWidth: 256,
            MsdfAtlasHeight: 256,
            MsdfPxRange: 4.0f);

        return new HvgfFont(
            header,
            [.. cmap],
            [.. glyphs],
            [.. contours],
            [.. anchors],
            [.. arabicRules],
            [.. ligatures]);
    }
}

/// <summary>
/// Cached RGB8 MSDF glyph tile stored in a bounded LRU glyph atlas.
/// </summary>
public sealed class HvgfMsdfTile
{
    public HvgfMsdfTile(uint glyphId, int sizePx, byte[] rgbPixels, bool hasInk)
    {
        GlyphId = glyphId;
        SizePx = sizePx;
        RgbPixels = rgbPixels;
        HasInk = hasInk;
    }

    public uint GlyphId { get; }

    public int SizePx { get; }

    public ReadOnlyMemory<byte> RgbPixels { get; }

    public bool HasInk { get; }

    /// <summary>
    /// Samples the multi-channel signed distance field at normalized UV (0..1, 0..1)
    /// using bilinear interpolation, exact median-of-three evaluation, and smoothstep anti-aliasing.
    /// </summary>
    public float SampleCoverage(float u, float v, float screenPxRange = 2.0f)
    {
        if (!HasInk || u < 0f || u > 1f || v < 0f || v > 1f)
        {
            return 0f;
        }

        var maxCoord = SizePx - 1;
        var fx = Math.Clamp((u * SizePx) - 0.5f, 0f, maxCoord);
        var fy = Math.Clamp((v * SizePx) - 0.5f, 0f, maxCoord);
        var ix0 = (int)fx;
        var iy0 = (int)fy;
        var ix1 = Math.Min(ix0 + 1, maxCoord);
        var iy1 = Math.Min(iy0 + 1, maxCoord);
        var tx = fx - ix0;
        var ty = fy - iy0;

        var span = RgbPixels.Span;
        var i00 = ((iy0 * SizePx) + ix0) * 3;
        var i10 = ((iy0 * SizePx) + ix1) * 3;
        var i01 = ((iy1 * SizePx) + ix0) * 3;
        var i11 = ((iy1 * SizePx) + ix1) * 3;

        static float Lerp(float a, float b, float t) => a + ((b - a) * t);

        var r = Lerp(Lerp(span[i00], span[i10], tx), Lerp(span[i01], span[i11], tx), ty) / 255f;
        var g = Lerp(Lerp(span[i00 + 1], span[i10 + 1], tx), Lerp(span[i01 + 1], span[i11 + 1], tx), ty) / 255f;
        var b = Lerp(Lerp(span[i00 + 2], span[i10 + 2], tx), Lerp(span[i01 + 2], span[i11 + 2], tx), ty) / 255f;

        var sd = Median3(r, g, b) - 0.5f;
        var dist = (sd * MathF.Max(1f, screenPxRange)) + 0.5f;
        var clamped = Math.Clamp(dist, 0f, 1f);
        return clamped * clamped * (3f - (2f * clamped));
    }

    private static float Median3(float a, float b, float c) =>
        MathF.Max(MathF.Min(a, b), MathF.Min(MathF.Max(a, b), c));
}

/// <summary>
/// Pure-managed bounded LRU MSDF glyph atlas rasterizing HVGF Bezier contours with zero native font engines.
/// </summary>
public sealed class HvgfGlyphAtlas
{
    /// <summary>
    /// Fractional glyph bounding-box padding applied around each rasterized SDF/MSDF tile.
    /// Shared by <see cref="Surface2DRasterizer"/> so glyphs map accurately onto their exact TrueType baseline.
    /// </summary>
    public const float TilePadRatio = 0.12f;

    private readonly HvgfFont _font;
    private readonly int _tileSizePx;
    private readonly int _maxCachedTiles;
    private readonly Dictionary<uint, LinkedListNode<(uint GlyphId, HvgfMsdfTile Tile)>> _cache = [];
    private readonly LinkedList<(uint GlyphId, HvgfMsdfTile Tile)> _lru = new();

    public HvgfGlyphAtlas(HvgfFont font, int tileSizePx = 28, int maxCachedTiles = 512)
    {
        ArgumentNullException.ThrowIfNull(font);
        ArgumentOutOfRangeException.ThrowIfLessThan(tileSizePx, 8);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCachedTiles, 16);

        _font = font;
        _tileSizePx = tileSizePx;
        _maxCachedTiles = maxCachedTiles;
    }

    public HvgfFont Font => _font;

    public int TileSizePx => _tileSizePx;

    public int CachedTileCount => _cache.Count;

    public HvgfMsdfTile GetOrRasterize(uint glyphId)
    {
        if (_cache.TryGetValue(glyphId, out var existing))
        {
            _lru.Remove(existing);
            _lru.AddFirst(existing);
            return existing.Value.Tile;
        }

        var tile = RasterizeMsdfTile(glyphId);
        var node = new LinkedListNode<(uint, HvgfMsdfTile)>((glyphId, tile));
        _lru.AddFirst(node);
        _cache[glyphId] = node;

        if (_cache.Count > _maxCachedTiles && _lru.Last is { } victim)
        {
            _cache.Remove(victim.Value.GlyphId);
            _lru.RemoveLast();
        }

        return tile;
    }

    private HvgfMsdfTile RasterizeMsdfTile(uint glyphId)
    {
        var metric = _font.GetMetric(glyphId);
        var size = _tileSizePx;
        var rgb = new byte[size * size * 3];

        if (metric.ContourCount <= 0 || metric.MaxX <= metric.MinX || metric.MaxY <= metric.MinY)
        {
            return new HvgfMsdfTile(glyphId, size, rgb, hasInk: false);
        }

        // Flatten Bezier contour segments into deterministic polyline edges for analytical signed distance.
        var edges = new List<(float X0, float Y0, float X1, float Y1, int Channel)>(16);
        float curX = 0f, curY = 0f, startX = 0f, startY = 0f;
        var edgeIdx = 0;

        for (var i = 0; i < metric.ContourCount; i++)
        {
            var cmd = _font.Contours[metric.ContourStart + i];
            switch (cmd.Kind)
            {
                case HvgfContourCommandKind.MoveTo:
                    curX = startX = cmd.X1;
                    curY = startY = cmd.Y1;
                    break;
                case HvgfContourCommandKind.LineTo:
                    edges.Add((curX, curY, cmd.X1, cmd.Y1, edgeIdx++ % 3));
                    curX = cmd.X1;
                    curY = cmd.Y1;
                    break;
                case HvgfContourCommandKind.QuadTo:
                    {
                        const int steps = 4;
                        var px = curX;
                        var py = curY;
                        for (var s = 1; s <= steps; s++)
                        {
                            var t = s / (float)steps;
                            var u = 1f - t;
                            var nx = (u * u * curX) + (2f * u * t * cmd.X1) + (t * t * cmd.X2);
                            var ny = (u * u * curY) + (2f * u * t * cmd.Y1) + (t * t * cmd.Y2);
                            edges.Add((px, py, nx, ny, edgeIdx % 3));
                            px = nx;
                            py = ny;
                        }

                        edgeIdx++;
                        curX = cmd.X2;
                        curY = cmd.Y2;
                        break;
                    }
                case HvgfContourCommandKind.CubicTo:
                    {
                        const int steps = 6;
                        var px = curX;
                        var py = curY;
                        for (var s = 1; s <= steps; s++)
                        {
                            var t = s / (float)steps;
                            var u = 1f - t;
                            var nx = (u * u * u * curX) + (3f * u * u * t * cmd.X1) + (3f * u * t * t * cmd.X2) + (t * t * t * cmd.X3);
                            var ny = (u * u * u * curY) + (3f * u * u * t * cmd.Y1) + (3f * u * t * t * cmd.Y2) + (t * t * t * cmd.Y3);
                            edges.Add((px, py, nx, ny, edgeIdx % 3));
                            px = nx;
                            py = ny;
                        }

                        edgeIdx++;
                        curX = cmd.X3;
                        curY = cmd.Y3;
                        break;
                    }
                case HvgfContourCommandKind.Close:
                    if (MathF.Abs(curX - startX) > 1e-3f || MathF.Abs(curY - startY) > 1e-3f)
                    {
                        edges.Add((curX, curY, startX, startY, edgeIdx++ % 3));
                    }

                    curX = startX;
                    curY = startY;
                    break;
            }
        }

        if (edges.Count == 0)
        {
            return new HvgfMsdfTile(glyphId, size, rgb, hasInk: false);
        }

        var pad = MathF.Max(metric.MaxX - metric.MinX, metric.MaxY - metric.MinY) * TilePadRatio;
        var minX = metric.MinX - pad;
        var maxX = metric.MaxX + pad;
        var minY = metric.MinY - pad;
        var maxY = metric.MaxY + pad;
        var invRange = 1f / MathF.Max(1f, pad * 2f);
        var hasInk = false;

        for (var py = 0; py < size; py++)
        {
            var y = maxY - ((py + 0.5f) / size * (maxY - minY));
            for (var px = 0; px < size; px++)
            {
                var x = minX + ((px + 0.5f) / size * (maxX - minX));

                // Determine inside/outside via deterministic even-odd ray crossing (handles TrueType holes cleanly).
                var inside = false;
                var dMin = float.MaxValue;

                for (var e = 0; e < edges.Count; e++)
                {
                    var (x0, y0, x1, y1, _) = edges[e];
                    if (((y0 > y) != (y1 > y)) &&
                        (x < (((x1 - x0) * (y - y0)) / (y1 - y0)) + x0))
                    {
                        inside = !inside;
                    }

                    var dist = PointToSegmentDistance(x, y, x0, y0, x1, y1);
                    if (dist < dMin)
                    {
                        dMin = dist;
                    }
                }

                var sign = inside ? 1f : -1f;
                if (inside)
                {
                    hasInk = true;
                }

                var encoded = EncodeSd(sign * dMin * invRange);
                var off = ((py * size) + px) * 3;
                rgb[off] = encoded;
                rgb[off + 1] = encoded;
                rgb[off + 2] = encoded;
            }
        }

        return new HvgfMsdfTile(glyphId, size, rgb, hasInk);
    }

    private static byte EncodeSd(float normalizedSignedDistance) =>
        (byte)Math.Clamp((int)MathF.Round((normalizedSignedDistance + 0.5f) * 255f), 0, 255);

    private static float PointToSegmentDistance(float px, float py, float x0, float y0, float x1, float y1)
    {
        var dx = x1 - x0;
        var dy = y1 - y0;
        var lenSq = (dx * dx) + (dy * dy);
        if (lenSq <= 1e-6f)
        {
            var d0x = px - x0;
            var d0y = py - y0;
            return MathF.Sqrt((d0x * d0x) + (d0y * d0y));
        }

        var t = Math.Clamp((((px - x0) * dx) + ((py - y0) * dy)) / lenSq, 0f, 1f);
        var projX = x0 + (t * dx);
        var projY = y0 + (t * dy);
        var ex = px - projX;
        var ey = py - projY;
        return MathF.Sqrt((ex * ex) + (ey * ey));
    }
}

/// <summary>
/// Paragraph base direction for UAX #9 Bidirectional layout.
/// </summary>
public enum BidiDirection
{
    LeftToRight = 0,
    RightToLeft = 1,
}

/// <summary>
/// One extended grapheme cluster slice (UAX #29).
/// </summary>
public readonly record struct GraphemeCluster(int StartIndex, int Length);

/// <summary>
/// One positioned shaped glyph emitted by the HVGF 5-stage Unicode layout pipeline.
/// Uses a packed flags byte to minimize memory footprint and prevent LOH reallocations.
/// </summary>
public readonly record struct PositionedGlyph(
    uint GlyphId,
    float X,
    float Y,
    float AdvanceX,
    int LogicalClusterStart,
    byte Flags)
{
    private const byte FlagRightToLeft = 1 << 0;
    private const byte FlagMark = 1 << 1;

    public PositionedGlyph(
        uint glyphId,
        float x,
        float y,
        float advanceX,
        int logicalClusterStart,
        bool isRightToLeft,
        bool isMark)
        : this(
            glyphId,
            x,
            y,
            advanceX,
            logicalClusterStart,
            (byte)((isRightToLeft ? FlagRightToLeft : 0) | (isMark ? FlagMark : 0)))
    {
    }

    public bool IsRightToLeft => (Flags & FlagRightToLeft) != 0;

    public bool IsMark => (Flags & FlagMark) != 0;
}

/// <summary>
/// One semantic box entry recorded in the side-table during layout for mathematically guaranteed 0 px reflow.
/// </summary>
public readonly record struct StructureOverlayBoxRecord(
    float X,
    float Y,
    float Width,
    float Height,
    ushort NodeKind,
    byte Depth,
    string Label);

/// <summary>
/// Result of laying out one or more semantic text paragraphs in a single deterministic pass.
/// </summary>
public sealed record TextLayoutResult(
    ImmutableArray<PositionedGlyph> Glyphs,
    ImmutableArray<StructureOverlayBoxRecord> StructureBoxes,
    int LineCount,
    float TotalWidth,
    float TotalHeight);

/// <summary>
/// Input semantic text span for single-pass glyph + StructureOverlay side-table layout.
/// </summary>
public readonly record struct SemanticTextBlock(
    string Text,
    ushort NodeKind,
    byte Depth,
    string StructureLabel,
    BidiDirection BaseDirection = BidiDirection.LeftToRight);

/// <summary>
/// Reusable caller-owned layout output buffer preventing per-frame LOH allocations during real-time text layout.
/// </summary>
public sealed class TextLayoutBuffer
{
    internal List<PositionedGlyph> GlyphList { get; }
    internal List<StructureOverlayBoxRecord> BoxList { get; }

    public TextLayoutBuffer(int glyphCapacity = 256, int boxCapacity = 32)
    {
        GlyphList = new List<PositionedGlyph>(Math.Max(0, glyphCapacity));
        BoxList = new List<StructureOverlayBoxRecord>(Math.Max(0, boxCapacity));
    }

    public IReadOnlyList<PositionedGlyph> Glyphs => GlyphList;
    public IReadOnlyList<StructureOverlayBoxRecord> StructureBoxes => BoxList;
    public int LineCount { get; internal set; }
    public float MaxLineWidthPx { get; internal set; }
    public float TotalHeightPx { get; internal set; }
}

/// <summary>
/// Deterministic 5-stage v1 Unicode Text Layout Engine (SPEC-UX-RENDERING-PIPELINE Section 4.2):
/// 1. UAX #29 Extended Grapheme Cluster segmentation
/// 2. UAX #9 Bidirectional reordering (LTR, RTL, numbers, explicit isolates LRI/RLI/FSI/PDI)
/// 3. Latin diacritic mark anchoring &amp; Arabic contextual joining (Iso/Ini/Med/Fin + Lam-Alef ligature)
/// 4. UAX #14 deterministic line breaking
/// 5. Single-pass GlyphRun + StructureOverlayBox side-table emission (0 px reflow guarantee!).
/// </summary>
public static class HvgfTextLayoutEngine
{
    private const uint Lri = 0x2066;
    private const uint Rli = 0x2067;
    private const uint Fsi = 0x2068;
    private const uint Pdi = 0x2069;

    private enum BidiClass : byte
    {
        L,
        R,
        AL,
        EN,
        ES,
        ET,
        AN,
        CS,
        NSM,
        WS,
        ON,
        LRI,
        RLI,
        FSI,
        PDI,
    }

    /// <summary>
    /// Stage 1: UAX #29 Extended Grapheme Cluster segmentation.
    /// Guarantees combining marks, CRLF, ZWJ sequences, and regional indicators never split mid-cluster.
    /// </summary>
    public static ImmutableArray<GraphemeCluster> SegmentGraphemeClusters(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length == 0)
        {
            return [];
        }

        var clusters = ImmutableArray.CreateBuilder<GraphemeCluster>();
        var i = 0;
        while (i < text.Length)
        {
            var start = i;
            if (text[i] == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
            {
                i += 2;
                clusters.Add(new GraphemeCluster(start, 2));
                continue;
            }

            var rune = DecodeRuneAt(text, ref i);
            var isRi = IsRegionalIndicator(rune);
            var riCount = isRi ? 1 : 0;

            while (i < text.Length)
            {
                var peekIdx = i;
                var next = DecodeRuneAt(text, ref peekIdx);
                if (next == 0x200D) // ZWJ joins with following cluster
                {
                    i = peekIdx;
                    if (i < text.Length)
                    {
                        DecodeRuneAt(text, ref i);
                    }

                    continue;
                }

                if (IsExtendOrSpacingMark(next))
                {
                    i = peekIdx;
                    continue;
                }

                if (isRi && IsRegionalIndicator(next) && (riCount & 1) == 1)
                {
                    i = peekIdx;
                    riCount++;
                    continue;
                }

                break;
            }

            clusters.Add(new GraphemeCluster(start, i - start));
        }

        return clusters.ToImmutable();
    }

    private const int StackAllocLimit = 256;

    private readonly record struct BidiRune(int CharIndex, uint Codepoint, BidiClass Class);

    private readonly record struct BidiVisualEntry(int LogicalCharIndex, uint Codepoint, byte Level);

    private readonly record struct ShapedGlyphEntry(
        uint GlyphId,
        int LogicalIndex,
        int ClusterBaseLogicalIndex,
        bool IsMark,
        short AnchorDx,
        short AnchorDy);

    /// <summary>
    /// Stage 2: UAX #9 Bidirectional reordering resolving L/R/AL/EN/AN/NSM and explicit isolates (LRI/RLI/FSI/PDI)
    /// into visual order indices paired with resolved embedding levels.
    /// </summary>
    public static ImmutableArray<(int LogicalCharIndex, uint Codepoint, byte Level)> ComputeBidiVisualOrder(
        string text,
        BidiDirection baseDirection = BidiDirection.LeftToRight)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length == 0)
        {
            return [];
        }

        BidiVisualEntry[]? rentedOut = null;
        Span<BidiVisualEntry> outSpan = text.Length <= StackAllocLimit
            ? stackalloc BidiVisualEntry[text.Length]
            : (rentedOut = ArrayPool<BidiVisualEntry>.Shared.Rent(text.Length));

        try
        {
            var count = ComputeBidiVisualOrderIntoSpan(text.AsSpan(), baseDirection, outSpan);
            var builder = ImmutableArray.CreateBuilder<(int LogicalCharIndex, uint Codepoint, byte Level)>(count);
            for (var i = 0; i < count; i++)
            {
                var e = outSpan[i];
                builder.Add((e.LogicalCharIndex, e.Codepoint, e.Level));
            }

            return builder.MoveToImmutable();
        }
        finally
        {
            if (rentedOut is not null)
            {
                ArrayPool<BidiVisualEntry>.Shared.Return(rentedOut);
            }
        }
    }

    private static int ComputeBidiVisualOrderIntoSpan(
        ReadOnlySpan<char> text,
        BidiDirection baseDirection,
        Span<BidiVisualEntry> visualOut)
    {
        var maxLen = text.Length;
        BidiRune[]? rentedRunes = null;
        byte[]? rentedLevels = null;
        BidiClass[]? rentedClasses = null;

        Span<BidiRune> runes = maxLen <= StackAllocLimit
            ? stackalloc BidiRune[maxLen]
            : (rentedRunes = ArrayPool<BidiRune>.Shared.Rent(maxLen));
        Span<byte> levels = maxLen <= StackAllocLimit
            ? stackalloc byte[maxLen]
            : (rentedLevels = ArrayPool<byte>.Shared.Rent(maxLen));
        Span<BidiClass> classes = maxLen <= StackAllocLimit
            ? stackalloc BidiClass[maxLen]
            : (rentedClasses = ArrayPool<BidiClass>.Shared.Rent(maxLen));

        try
        {
            var n = 0;
            var idx = 0;
            while (idx < maxLen)
            {
                var start = idx;
                var cp = DecodeRuneAt(text, ref idx);
                var cls = ClassifyBidi(cp);
                runes[n] = new BidiRune(start, cp, cls);
                classes[n] = cls;
                n++;
            }

            var baseLevel = baseDirection == BidiDirection.RightToLeft ? (byte)1 : (byte)0;
            Span<byte> isolateStack = stackalloc byte[128];
            isolateStack[0] = baseLevel;
            var stackTop = 0;

            for (var i = 0; i < n; i++)
            {
                var cls = classes[i];
                var curLevel = isolateStack[stackTop];

                if (cls is BidiClass.LRI or BidiClass.RLI or BidiClass.FSI)
                {
                    levels[i] = curLevel;
                    byte nextLevel;
                    if (cls == BidiClass.LRI)
                    {
                        nextLevel = (byte)((curLevel + 2) & ~1);
                    }
                    else if (cls == BidiClass.RLI)
                    {
                        nextLevel = (byte)((curLevel + 1) | 1);
                    }
                    else
                    {
                        var firstStrongRtl = DetectFirstStrongRtl(classes[..n], i + 1);
                        nextLevel = firstStrongRtl
                            ? (byte)((curLevel + 1) | 1)
                            : (byte)((curLevel + 2) & ~1);
                    }

                    if (stackTop + 1 < isolateStack.Length)
                    {
                        isolateStack[++stackTop] = Math.Min(nextLevel, (byte)125);
                    }
                }
                else if (cls == BidiClass.PDI)
                {
                    if (stackTop > 0)
                    {
                        stackTop--;
                    }

                    levels[i] = isolateStack[stackTop];
                }
                else
                {
                    levels[i] = curLevel;
                }
            }

            // Weak & neutral resolution (UAX #9 W1..W7 + N1..N2 + I1..I2).
            // W1: Examine each nonspacing mark (NSM) and change its type to that of the previous character
            // (or sos at the start of an isolate run).
            for (var i = 0; i < n; i++)
            {
                if (classes[i] == BidiClass.NSM)
                {
                    classes[i] = i > 0 && classes[i - 1] is not (BidiClass.LRI or BidiClass.RLI or BidiClass.FSI or BidiClass.PDI)
                        ? classes[i - 1]
                        : ((levels[i] & 1) == 1 ? BidiClass.R : BidiClass.L);
                }
            }

            // W2: Search backward from each EN within its isolate run to the first strong type (R, L, AL, or sos).
            // If AL, change EN to AN. Track isolate scopes on a small stack so AL inside RLI..PDI never leaks out.
            Span<BidiClass> strongStack = stackalloc BidiClass[128];
            strongStack[0] = baseDirection == BidiDirection.RightToLeft ? BidiClass.R : BidiClass.L;
            var strongTop = 0;
            for (var i = 0; i < n; i++)
            {
                var c = classes[i];
                if (c is BidiClass.LRI or BidiClass.RLI or BidiClass.FSI)
                {
                    if (strongTop + 1 < strongStack.Length)
                    {
                        var innerLevel = i + 1 < n ? levels[i + 1] : levels[i];
                        strongStack[++strongTop] = (innerLevel & 1) == 1 ? BidiClass.R : BidiClass.L;
                    }
                }
                else if (c == BidiClass.PDI)
                {
                    if (strongTop > 0)
                    {
                        strongTop--;
                    }
                }
                else if (c is BidiClass.L or BidiClass.R or BidiClass.AL)
                {
                    strongStack[strongTop] = c;
                }
                else if (c == BidiClass.EN && strongStack[strongTop] == BidiClass.AL)
                {
                    classes[i] = BidiClass.AN;
                }
            }

            // W3: Change all ALs to R.
            for (var i = 0; i < n; i++)
            {
                if (classes[i] == BidiClass.AL)
                {
                    classes[i] = BidiClass.R;
                }
            }

            // W4: Single European separator (ES) between two ENs becomes EN; single common separator (CS: '.', ':', '/', ',')
            // between two numbers of the same type (EN..EN or AN..AN) becomes that number type.
            for (var i = 1; i + 1 < n; i++)
            {
                var c = classes[i];
                if (c == BidiClass.ES)
                {
                    if (levels[i - 1] == levels[i] && levels[i + 1] == levels[i] &&
                        classes[i - 1] == BidiClass.EN && classes[i + 1] == BidiClass.EN)
                    {
                        classes[i] = BidiClass.EN;
                    }
                }
                else if (c == BidiClass.CS)
                {
                    if (levels[i - 1] == levels[i] && levels[i + 1] == levels[i])
                    {
                        if (classes[i - 1] == BidiClass.EN && classes[i + 1] == BidiClass.EN)
                        {
                            classes[i] = BidiClass.EN;
                        }
                        else if (classes[i - 1] == BidiClass.AN && classes[i + 1] == BidiClass.AN)
                        {
                            classes[i] = BidiClass.AN;
                        }
                    }
                }
            }

            // W5: Sequences of European terminators (ET) adjacent to EN (at the same level) become EN.
            for (var i = 0; i < n; i++)
            {
                if (classes[i] != BidiClass.ET)
                {
                    continue;
                }

                var runEnd = i;
                while (runEnd + 1 < n && classes[runEnd + 1] == BidiClass.ET && levels[runEnd + 1] == levels[i])
                {
                    runEnd++;
                }

                var prevIsEn = i > 0 && levels[i - 1] == levels[i] && classes[i - 1] == BidiClass.EN;
                var nextIsEn = runEnd + 1 < n && levels[runEnd + 1] == levels[i] && classes[runEnd + 1] == BidiClass.EN;
                if (prevIsEn || nextIsEn)
                {
                    for (var k = i; k <= runEnd; k++)
                    {
                        classes[k] = BidiClass.EN;
                    }
                }

                i = runEnd;
            }

            // W6: Remaining separators (ES, CS) and terminators (ET) become Other Neutral (ON).
            for (var i = 0; i < n; i++)
            {
                if (classes[i] is BidiClass.ES or BidiClass.CS or BidiClass.ET)
                {
                    classes[i] = BidiClass.ON;
                }
            }

            // W7: Search backward from each EN within its isolate run to the first strong type (R, L, or sos).
            // If L, change EN to L so LTR numbers and numeric runs like "127.0.0.1:4318" stay strictly LTR (level 0).
            strongStack[0] = baseDirection == BidiDirection.RightToLeft ? BidiClass.R : BidiClass.L;
            strongTop = 0;
            for (var i = 0; i < n; i++)
            {
                var c = classes[i];
                if (c is BidiClass.LRI or BidiClass.RLI or BidiClass.FSI)
                {
                    if (strongTop + 1 < strongStack.Length)
                    {
                        var innerLevel = i + 1 < n ? levels[i + 1] : levels[i];
                        strongStack[++strongTop] = (innerLevel & 1) == 1 ? BidiClass.R : BidiClass.L;
                    }
                }
                else if (c == BidiClass.PDI)
                {
                    if (strongTop > 0)
                    {
                        strongTop--;
                    }
                }
                else if (c is BidiClass.L or BidiClass.R)
                {
                    strongStack[strongTop] = c;
                }
                else if (c == BidiClass.EN && strongStack[strongTop] == BidiClass.L)
                {
                    classes[i] = BidiClass.L;
                }
            }

            // N1 / N2: O(n) contiguous neutral & whitespace run resolution between strong runs at the same level.
            var classSlice = classes[..n];
            var levelSlice = levels[..n];
            for (var i = 0; i < n; i++)
            {
                if (classes[i] is BidiClass.WS or BidiClass.ON)
                {
                    var runLevel = levels[i];
                    var runEnd = i;
                    while (runEnd + 1 < n &&
                           levels[runEnd + 1] == runLevel &&
                           classes[runEnd + 1] is BidiClass.WS or BidiClass.ON)
                    {
                        runEnd++;
                    }

                    var prevDir = FindAdjacentStrong(classSlice, levelSlice, i, -1, runLevel);
                    var nextDir = FindAdjacentStrong(classSlice, levelSlice, runEnd, +1, runLevel);
                    var resolved = prevDir == nextDir
                        ? prevDir
                        : ((runLevel & 1) == 1 ? BidiClass.R : BidiClass.L);
                    for (var k = i; k <= runEnd; k++)
                    {
                        classes[k] = resolved;
                    }

                    i = runEnd;
                }
            }

            // Implicit level resolution (I1 / I2).
            for (var i = 0; i < n; i++)
            {
                var c = classes[i];
                if (c is BidiClass.LRI or BidiClass.RLI or BidiClass.FSI or BidiClass.PDI)
                {
                    continue;
                }

                if ((levels[i] & 1) == 0)
                {
                    if (c == BidiClass.R)
                    {
                        levels[i]++;
                    }
                    else if (c is BidiClass.EN or BidiClass.AN)
                    {
                        levels[i] += 2;
                    }
                }
                else
                {
                    if (c is BidiClass.L or BidiClass.EN or BidiClass.AN)
                    {
                        levels[i]++;
                    }
                }
            }

            // Emit visible entries (excluding explicit isolate controls) and apply L2 run reversals.
            var visCount = 0;
            byte maxLevel = 0;
            for (var i = 0; i < n; i++)
            {
                var cp = runes[i].Codepoint;
                if (cp is Lri or Rli or Fsi or Pdi)
                {
                    continue;
                }

                var lvl = levels[i];
                if (lvl > maxLevel)
                {
                    maxLevel = lvl;
                }

                visualOut[visCount++] = new BidiVisualEntry(runes[i].CharIndex, cp, lvl);
            }

            for (int lvl = maxLevel; lvl >= 1; lvl--)
            {
                var start = -1;
                for (var i = 0; i <= visCount; i++)
                {
                    var inRun = i < visCount && visualOut[i].Level >= lvl;
                    if (inRun && start < 0)
                    {
                        start = i;
                    }
                    else if (!inRun && start >= 0)
                    {
                        ReverseSpan(visualOut, start, i - 1);
                        start = -1;
                    }
                }
            }

            return visCount;
        }
        finally
        {
            if (rentedRunes is not null)
            {
                ArrayPool<BidiRune>.Shared.Return(rentedRunes);
            }

            if (rentedLevels is not null)
            {
                ArrayPool<byte>.Shared.Return(rentedLevels);
            }

            if (rentedClasses is not null)
            {
                ArrayPool<BidiClass>.Shared.Return(rentedClasses);
            }
        }
    }

    /// <summary>
    /// Stage 3: Shapes logical Arabic contextual forms (Iso/Ini/Med/Fin + Lam-Alef ligatures,
    /// including Lam + Harakat + Alef) and Latin combining diacritic mark anchors.
    /// </summary>
    public static ImmutableArray<(uint GlyphId, int LogicalIndex, bool IsMark, short AnchorDx, short AnchorDy)> ShapeRunLogical(
        HvgfFont font,
        string text)
    {
        ArgumentNullException.ThrowIfNull(font);
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length == 0)
        {
            return [];
        }

        ShapedGlyphEntry[]? rentedOut = null;
        Span<ShapedGlyphEntry> outSpan = text.Length <= StackAllocLimit
            ? stackalloc ShapedGlyphEntry[text.Length]
            : (rentedOut = ArrayPool<ShapedGlyphEntry>.Shared.Rent(text.Length));

        try
        {
            var count = ShapeRunLogicalIntoSpan(font, text.AsSpan(), outSpan);
            var builder = ImmutableArray.CreateBuilder<(uint GlyphId, int LogicalIndex, bool IsMark, short AnchorDx, short AnchorDy)>(count);
            for (var i = 0; i < count; i++)
            {
                var e = outSpan[i];
                builder.Add((e.GlyphId, e.LogicalIndex, e.IsMark, e.AnchorDx, e.AnchorDy));
            }

            return builder.MoveToImmutable();
        }
        finally
        {
            if (rentedOut is not null)
            {
                ArrayPool<ShapedGlyphEntry>.Shared.Return(rentedOut);
            }
        }
    }

    private static int ShapeRunLogicalIntoSpan(
        HvgfFont font,
        ReadOnlySpan<char> text,
        Span<ShapedGlyphEntry> shapedOut)
    {
        var maxLen = text.Length;
        int[]? rentedCharIdx = null;
        uint[]? rentedCps = null;
        byte[]? rentedJoining = null;

        Span<int> charIndices = maxLen <= StackAllocLimit
            ? stackalloc int[maxLen]
            : (rentedCharIdx = ArrayPool<int>.Shared.Rent(maxLen));
        Span<uint> codepoints = maxLen <= StackAllocLimit
            ? stackalloc uint[maxLen]
            : (rentedCps = ArrayPool<uint>.Shared.Rent(maxLen));
        Span<byte> joining = maxLen <= StackAllocLimit
            ? stackalloc byte[maxLen]
            : (rentedJoining = ArrayPool<byte>.Shared.Rent(maxLen));

        try
        {
            var count = 0;
            var idx = 0;
            while (idx < maxLen)
            {
                var s = idx;
                var cp = DecodeRuneAt(text, ref idx);
                if (cp is Lri or Rli or Fsi or Pdi)
                {
                    continue;
                }

                charIndices[count] = s;
                codepoints[count] = cp;
                if (font.TryGetArabicRule(cp, out var rule))
                {
                    joining[count] = (byte)rule.JoiningClass;
                }
                else if (IsExtendOrSpacingMark(cp))
                {
                    joining[count] = (byte)ArabicJoiningClass.Transparent;
                }
                else
                {
                    joining[count] = (byte)ArabicJoiningClass.NonJoining;
                }

                count++;
            }

            var joinSlice = joining[..count];
            var outCount = 0;
            uint lastBaseGlyph = 0;
            var lastBaseLogicalIdx = 0;
            var lastBaseOutIdx = -1;

            for (var i = 0; i < count; i++)
            {
                var charIdx = charIndices[i];
                var cp = codepoints[i];

                if (font.TryGetArabicRule(cp, out var rule))
                {
                    var prevJoin = FindNonTransparentJoining(joinSlice, i, -1);
                    var nextJoin = FindNonTransparentJoining(joinSlice, i, +1);
                    var joinsPrev = prevJoin is ArabicJoiningClass.DualJoining or ArabicJoiningClass.JoinCausing;
                    var joinsNext = nextJoin is ArabicJoiningClass.DualJoining or ArabicJoiningClass.RightJoining or ArabicJoiningClass.JoinCausing;

                    uint glyphId = rule.JoiningClass switch
                    {
                        ArabicJoiningClass.DualJoining when joinsPrev && joinsNext => rule.MedialGlyphId,
                        ArabicJoiningClass.DualJoining when joinsPrev => rule.FinalGlyphId,
                        ArabicJoiningClass.DualJoining when joinsNext => rule.InitialGlyphId,
                        ArabicJoiningClass.RightJoining when joinsPrev => rule.FinalGlyphId,
                        _ => rule.IsolatedGlyphId,
                    };

                    // Scan backward over transparent harakat marks so Lam + Harakat + Alef forms Lam-Alef ligature!
                    if (lastBaseOutIdx >= 0 &&
                        font.TryGetLigature(shapedOut[lastBaseOutIdx].GlyphId, glyphId, out var ligGid))
                    {
                        var prevBase = shapedOut[lastBaseOutIdx];
                        shapedOut[lastBaseOutIdx] = new ShapedGlyphEntry(
                            ligGid,
                            prevBase.LogicalIndex,
                            prevBase.ClusterBaseLogicalIndex,
                            IsMark: false,
                            AnchorDx: 0,
                            AnchorDy: 0);
                        lastBaseGlyph = ligGid;
                        // Any intervening harakat marks already point to prevBase.ClusterBaseLogicalIndex!
                    }
                    else
                    {
                        lastBaseOutIdx = outCount;
                        lastBaseGlyph = glyphId;
                        lastBaseLogicalIdx = charIdx;
                        shapedOut[outCount++] = new ShapedGlyphEntry(glyphId, charIdx, charIdx, IsMark: false, 0, 0);
                    }

                    continue;
                }

                var gid = font.LookupGlyph(cp);
                if (IsExtendOrSpacingMark(cp))
                {
                    short dx = 0;
                    short dy = 0;
                    if (font.TryGetMarkAnchor(lastBaseGlyph, gid, out var anchor))
                    {
                        dx = anchor.Dx;
                        dy = anchor.Dy;
                    }

                    // Attach mark directly to its preceding base's logical cluster so RTL & LTR emit marks with their base!
                    var clusterBase = lastBaseOutIdx >= 0 ? lastBaseLogicalIdx : charIdx;
                    shapedOut[outCount++] = new ShapedGlyphEntry(gid, charIdx, clusterBase, IsMark: true, dx, dy);
                }
                else
                {
                    lastBaseOutIdx = outCount;
                    lastBaseGlyph = gid;
                    lastBaseLogicalIdx = charIdx;
                    shapedOut[outCount++] = new ShapedGlyphEntry(gid, charIdx, charIdx, IsMark: false, 0, 0);
                }
            }

            return outCount;
        }
        finally
        {
            if (rentedCharIdx is not null)
            {
                ArrayPool<int>.Shared.Return(rentedCharIdx);
            }

            if (rentedCps is not null)
            {
                ArrayPool<uint>.Shared.Return(rentedCps);
            }

            if (rentedJoining is not null)
            {
                ArrayPool<byte>.Shared.Return(rentedJoining);
            }
        }
    }

    private readonly record struct LineSlice(int Start, int Length, bool AppendHyphen);

    /// <summary>
    /// Stage 4: UAX #14 deterministic line breaking respecting hard breaks, soft hyphens (stripping unbroken U+00AD),
    /// non-breaking spaces, and UAX #29 grapheme cluster boundaries on forced wraps.
    /// </summary>
    public static ImmutableArray<string> BreakLines(
        HvgfFont font,
        string text,
        float fontSizePx,
        float maxWidthPx)
    {
        ArgumentNullException.ThrowIfNull(font);
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length == 0)
        {
            return [string.Empty];
        }

        var scale = fontSizePx / font.Header.UnitsPerEm;
        var limit = maxWidthPx > 0f ? maxWidthPx : float.MaxValue;
        var lines = ImmutableArray.CreateBuilder<string>();
        Span<LineSlice> inlineSlices = stackalloc LineSlice[32];
        List<LineSlice>? overflowSlices = null;

        var paraStart = 0;
        while (paraStart <= text.Length)
        {
            var relNl = text.AsSpan(paraStart).IndexOf('\n');
            var nlIdx = relNl >= 0 ? paraStart + relNl : -1;
            var paraEnd = nlIdx >= 0 ? nlIdx : text.Length;
            var trimmedEnd = paraEnd > paraStart && text[paraEnd - 1] == '\r' ? paraEnd - 1 : paraEnd;

            if (trimmedEnd == paraStart)
            {
                lines.Add(string.Empty);
            }
            else
            {
                overflowSlices?.Clear();
                var count = BreakParagraphSlices(
                    font,
                    text.AsSpan(paraStart, trimmedEnd - paraStart),
                    paraStart,
                    scale,
                    limit,
                    inlineSlices,
                    ref overflowSlices);
                var sliceSpan = overflowSlices is not null ? CollectionsMarshal.AsSpan(overflowSlices) : inlineSlices[..count];
                for (var s = 0; s < sliceSpan.Length; s++)
                {
                    var seg = sliceSpan[s];
                    lines.Add(CleanLineSegment(text.AsSpan(seg.Start, seg.Length), seg.AppendHyphen));
                }
            }

            if (nlIdx < 0)
            {
                break;
            }

            paraStart = nlIdx + 1;
        }

        return lines.ToImmutable();
    }

    private static int BreakParagraphSlices(
        HvgfFont font,
        ReadOnlySpan<char> para,
        int baseOffset,
        float scale,
        float limit,
        Span<LineSlice> inlineSlices,
        ref List<LineSlice>? overflowSlices)
    {
        var count = 0;
        var lineStart = 0;
        var lastBreakOpp = -1;
        var curWidth = 0f;
        var i = 0;

        static void AppendSlice(
            LineSlice slice,
            Span<LineSlice> inlineBuf,
            ref int countRef,
            ref List<LineSlice>? overflowRef)
        {
            if (overflowRef is not null)
            {
                overflowRef.Add(slice);
                countRef++;
                return;
            }

            if (countRef < inlineBuf.Length)
            {
                inlineBuf[countRef++] = slice;
                return;
            }

            overflowRef = new List<LineSlice>(inlineBuf.Length * 2);
            for (var idx = 0; idx < countRef; idx++)
            {
                overflowRef.Add(inlineBuf[idx]);
            }

            overflowRef.Add(slice);
            countRef++;
        }

        while (i < para.Length)
        {
            var clusterStart = i;
            var clusterEnd = NextGraphemeClusterEnd(para, clusterStart);
            var firstChar = para[clusterStart];

            if (firstChar == ' ' || firstChar == '\t' || firstChar == '\u00AD')
            {
                lastBreakOpp = clusterStart;
            }

            float clusterAdv = 0f;
            var k = clusterStart;
            while (k < clusterEnd)
            {
                var cp = DecodeRuneAt(para, ref k);
                if (cp == '\u00AD' || cp is Lri or Rli or Fsi or Pdi)
                {
                    continue;
                }

                var gid = font.LookupGlyph(cp);
                clusterAdv += font.GetMetric(gid).AdvanceWidth * scale;
            }

            if (curWidth + clusterAdv > limit && clusterStart > lineStart)
            {
                if (lastBreakOpp >= lineStart)
                {
                    var isSoftHyphen = para[lastBreakOpp] == '\u00AD';
                    AppendSlice(
                        new LineSlice(baseOffset + lineStart, lastBreakOpp - lineStart, isSoftHyphen),
                        inlineSlices,
                        ref count,
                        ref overflowSlices);
                    lineStart = lastBreakOpp + 1;
                }
                else
                {
                    // Forced break strictly at grapheme cluster boundary (never splits combining marks/surrogates!).
                    AppendSlice(
                        new LineSlice(baseOffset + lineStart, clusterStart - lineStart, false),
                        inlineSlices,
                        ref count,
                        ref overflowSlices);
                    lineStart = clusterStart;
                }

                lastBreakOpp = -1;
                curWidth = 0f;
                i = lineStart;
                continue;
            }

            curWidth += clusterAdv;
            i = clusterEnd;
        }

        if (lineStart <= para.Length)
        {
            AppendSlice(
                new LineSlice(baseOffset + lineStart, para.Length - lineStart, false),
                inlineSlices,
                ref count,
                ref overflowSlices);
        }

        return count;
    }

    private static string CleanLineSegment(ReadOnlySpan<char> slice, bool appendHyphen)
    {
        var hasSoftHyphen = slice.IndexOf('\u00AD') >= 0;
        if (!hasSoftHyphen && !appendHyphen)
        {
            return slice.ToString();
        }

        var sb = new StringBuilder(slice.Length + (appendHyphen ? 1 : 0));
        for (var i = 0; i < slice.Length; i++)
        {
            if (slice[i] != '\u00AD')
            {
                sb.Append(slice[i]);
            }
        }

        if (appendHyphen)
        {
            sb.Append('-');
        }

        return sb.ToString();
    }

    private static int NextGraphemeClusterEnd(ReadOnlySpan<char> text, int start)
    {
        var i = start;
        if (i >= text.Length)
        {
            return i;
        }

        var rune = DecodeRuneAt(text, ref i);
        var isRi = IsRegionalIndicator(rune);
        var riCount = isRi ? 1 : 0;

        while (i < text.Length)
        {
            var peekIdx = i;
            var next = DecodeRuneAt(text, ref peekIdx);
            if (next == 0x200D)
            {
                i = peekIdx;
                if (i < text.Length)
                {
                    DecodeRuneAt(text, ref i);
                }

                continue;
            }

            if (IsExtendOrSpacingMark(next))
            {
                i = peekIdx;
                continue;
            }

            if (isRi && IsRegionalIndicator(next) && (riCount & 1) == 1)
            {
                i = peekIdx;
                riCount++;
                continue;
            }

            break;
        }

        return i;
    }

    /// <summary>
    /// Computes the vertical <c>originY</c> argument for <see cref="LayoutSemanticBlocks"/> so that the
    /// first line's visual cap-height is vertically centered inside <c>[boxY, boxY + boxHeight]</c>.
    /// </summary>
    public static float ComputeCenteredOriginY(HvgfFont font, float boxY, float boxHeight, float fontSizePx)
    {
        ArgumentNullException.ThrowIfNull(font);
        var scale = fontSizePx / font.Header.UnitsPerEm;
        var ascenderPx = font.Header.Ascender * scale;
        var capMetric = font.GetMetric(font.LookupGlyph('H'));
        var capHeightPx = capMetric.MaxY > 0 ? capMetric.MaxY * scale : ascenderPx * 0.7f;
        var desiredBaselineY = boxY + (boxHeight * 0.5f) + (capHeightPx * 0.5f);
        return desiredBaselineY - ascenderPx;
    }

    /// <summary>
    /// Computes the vertical <c>originY</c> argument for <see cref="LayoutSemanticBlocks"/> so that the
    /// first line's visual cap top sits at <paramref name="capTopY"/>.
    /// </summary>
    public static float ComputeTopAlignedOriginY(HvgfFont font, float capTopY, float fontSizePx)
    {
        ArgumentNullException.ThrowIfNull(font);
        var scale = fontSizePx / font.Header.UnitsPerEm;
        var ascenderPx = font.Header.Ascender * scale;
        var capMetric = font.GetMetric(font.LookupGlyph('H'));
        var capHeightPx = capMetric.MaxY > 0 ? capMetric.MaxY * scale : ascenderPx * 0.7f;
        var desiredBaselineY = capTopY + capHeightPx;
        return desiredBaselineY - ascenderPx;
    }

    /// <summary>
    /// Stage 5: Single-pass zero-churn layout producing positioned glyphs AND exact StructureOverlayBox side-table.
    /// <paramref name="structureOverlayActive"/> does NOT affect line breaking or any glyph (x, y) position,
    /// mathematically guaranteeing delta_x == 0 &amp;&amp; delta_y == 0!
    /// </summary>
    public static TextLayoutResult LayoutSemanticBlocks(
        HvgfFont font,
        IReadOnlyList<SemanticTextBlock> blocks,
        float originX,
        float originY,
        float maxWidthPx,
        float fontSizePx,
        bool structureOverlayActive = false)
    {
        ArgumentNullException.ThrowIfNull(font);
        ArgumentNullException.ThrowIfNull(blocks);

        var estimatedGlyphs = 0;
        for (var b = 0; b < blocks.Count; b++)
        {
            estimatedGlyphs += blocks[b].Text?.Length ?? 0;
        }

        var buffer = new TextLayoutBuffer(Math.Max(16, estimatedGlyphs), blocks.Count);
        LayoutSemanticBlocksInto(
            font,
            blocks,
            originX,
            originY,
            maxWidthPx,
            fontSizePx,
            buffer,
            structureOverlayActive);

        return new TextLayoutResult(
            ImmutableArray.Create(CollectionsMarshal.AsSpan(buffer.GlyphList)),
            ImmutableArray.Create(CollectionsMarshal.AsSpan(buffer.BoxList)),
            buffer.LineCount,
            buffer.MaxLineWidthPx,
            buffer.TotalHeightPx);
    }

    /// <summary>
    /// Zero-LOH reusable-buffer Stage 5 layout writing positioned glyphs and StructureOverlayBox records
    /// directly into a caller-owned <see cref="TextLayoutBuffer"/> with zero per-line string allocations.
    /// </summary>
    public static void LayoutSemanticBlocksInto(
        HvgfFont font,
        IReadOnlyList<SemanticTextBlock> blocks,
        float originX,
        float originY,
        float maxWidthPx,
        float fontSizePx,
        TextLayoutBuffer buffer,
        bool structureOverlayActive = false)
    {
        ArgumentNullException.ThrowIfNull(font);
        ArgumentNullException.ThrowIfNull(blocks);
        ArgumentNullException.ThrowIfNull(buffer);

        // Intentionally unused in glyph placement: toggling StructureOverlay MUST NEVER alter layout!
        _ = structureOverlayActive;

        var glyphsOut = buffer.GlyphList;
        var boxesOut = buffer.BoxList;
        glyphsOut.Clear();
        boxesOut.Clear();

        var scale = fontSizePx / font.Header.UnitsPerEm;
        var lineHeight = (font.Header.Ascender - font.Header.Descender + font.Header.LineGap) * scale;
        var limit = maxWidthPx > 0f ? maxWidthPx : float.MaxValue;

        var cursorY = originY;
        var maxLineWidth = 0f;
        var totalLines = 0;
        Span<LineSlice> inlineSlices = stackalloc LineSlice[32];
        List<LineSlice>? overflowSlices = null;
        Span<char> cleanedScratch = stackalloc char[StackAllocLimit];

        for (var b = 0; b < blocks.Count; b++)
        {
            var block = blocks[b];
            var blockTopY = cursorY;
            var blockMaxW = 0f;
            var text = block.Text ?? string.Empty;

            if (text.Length == 0)
            {
                cursorY += lineHeight;
                totalLines++;
            }
            else
            {
                var paraStart = 0;
                while (paraStart <= text.Length)
                {
                    var relNl = text.AsSpan(paraStart).IndexOf('\n');
                    var nlIdx = relNl >= 0 ? paraStart + relNl : -1;
                    var paraEnd = nlIdx >= 0 ? nlIdx : text.Length;
                    var trimmedEnd = paraEnd > paraStart && text[paraEnd - 1] == '\r' ? paraEnd - 1 : paraEnd;

                    if (trimmedEnd == paraStart)
                    {
                        cursorY += lineHeight;
                        totalLines++;
                    }
                    else
                    {
                        overflowSlices?.Clear();
                        var sliceCount = BreakParagraphSlices(
                            font,
                            text.AsSpan(paraStart, trimmedEnd - paraStart),
                            paraStart,
                            scale,
                            limit,
                            inlineSlices,
                            ref overflowSlices);
                        var sliceSpan = overflowSlices is not null ? CollectionsMarshal.AsSpan(overflowSlices) : inlineSlices[..sliceCount];

                        for (var li = 0; li < sliceSpan.Length; li++)
                        {
                            var seg = sliceSpan[li];
                            var rawSlice = text.AsSpan(seg.Start, seg.Length);
                            var baselineY = cursorY + (font.Header.Ascender * scale);
                            float lineWidth;

                            if (!seg.AppendHyphen && rawSlice.IndexOf('\u00AD') < 0)
                            {
                                lineWidth = LayoutSingleLineZeroChurn(
                                    font,
                                    rawSlice,
                                    block.BaseDirection,
                                    originX,
                                    baselineY,
                                    scale,
                                    glyphsOut);
                            }
                            else
                            {
                                var needed = rawSlice.Length + (seg.AppendHyphen ? 1 : 0);
                                char[]? rentedChars = null;
                                var dst = needed <= cleanedScratch.Length
                                    ? cleanedScratch[..needed]
                                    : (rentedChars = ArrayPool<char>.Shared.Rent(needed)).AsSpan(0, needed);
                                try
                                {
                                    var w = 0;
                                    for (var ci = 0; ci < rawSlice.Length; ci++)
                                    {
                                        if (rawSlice[ci] != '\u00AD')
                                        {
                                            dst[w++] = rawSlice[ci];
                                        }
                                    }

                                    if (seg.AppendHyphen)
                                    {
                                        dst[w++] = '-';
                                    }

                                    lineWidth = LayoutSingleLineZeroChurn(
                                        font,
                                        dst[..w],
                                        block.BaseDirection,
                                        originX,
                                        baselineY,
                                        scale,
                                        glyphsOut);
                                }
                                finally
                                {
                                    if (rentedChars is not null)
                                    {
                                        ArrayPool<char>.Shared.Return(rentedChars);
                                    }
                                }
                            }

                            if (lineWidth > blockMaxW)
                            {
                                blockMaxW = lineWidth;
                            }

                            if (lineWidth > maxLineWidth)
                            {
                                maxLineWidth = lineWidth;
                            }

                            cursorY += lineHeight;
                            totalLines++;
                        }
                    }

                    if (nlIdx < 0)
                    {
                        break;
                    }

                    paraStart = nlIdx + 1;
                }
            }

            boxesOut.Add(new StructureOverlayBoxRecord(
                originX,
                blockTopY,
                MathF.Max(blockMaxW, 8f),
                MathF.Max(cursorY - blockTopY, lineHeight),
                block.NodeKind,
                block.Depth,
                block.StructureLabel));
        }

        buffer.LineCount = totalLines;
        buffer.MaxLineWidthPx = maxLineWidth;
        buffer.TotalHeightPx = cursorY - originY;
    }

    private static float LayoutSingleLineZeroChurn(
        HvgfFont font,
        ReadOnlySpan<char> line,
        BidiDirection baseDirection,
        float originX,
        float baselineY,
        float scale,
        List<PositionedGlyph> glyphs)
    {
        var len = line.Length;
        if (len == 0)
        {
            return 0f;
        }

        ShapedGlyphEntry[]? rentedShaped = null;
        BidiVisualEntry[]? rentedBidi = null;
        int[]? rentedClusterStart = null;
        int[]? rentedClusterCount = null;
        byte[]? rentedEmitted = null;

        Span<ShapedGlyphEntry> shaped = len <= StackAllocLimit
            ? stackalloc ShapedGlyphEntry[len]
            : (rentedShaped = ArrayPool<ShapedGlyphEntry>.Shared.Rent(len));
        Span<BidiVisualEntry> bidi = len <= StackAllocLimit
            ? stackalloc BidiVisualEntry[len]
            : (rentedBidi = ArrayPool<BidiVisualEntry>.Shared.Rent(len));
        Span<int> clusterStart = len <= StackAllocLimit
            ? stackalloc int[len]
            : (rentedClusterStart = ArrayPool<int>.Shared.Rent(len));
        Span<int> clusterCount = len <= StackAllocLimit
            ? stackalloc int[len]
            : (rentedClusterCount = ArrayPool<int>.Shared.Rent(len));
        Span<byte> emitted = len <= StackAllocLimit
            ? stackalloc byte[len]
            : (rentedEmitted = ArrayPool<byte>.Shared.Rent(len));

        try
        {
            var shapedCount = ShapeRunLogicalIntoSpan(font, line, shaped);
            var bidiCount = ComputeBidiVisualOrderIntoSpan(line, baseDirection, bidi);

            clusterStart[..len].Fill(-1);
            clusterCount[..len].Clear();
            emitted[..len].Clear();

            // Each cluster in `shaped` is contiguous (base followed immediately by its combining marks).
            for (var s = 0; s < shapedCount; s++)
            {
                var baseIdx = shaped[s].ClusterBaseLogicalIndex;
                if ((uint)baseIdx < (uint)len)
                {
                    if (clusterStart[baseIdx] < 0)
                    {
                        clusterStart[baseIdx] = s;
                    }

                    clusterCount[baseIdx]++;
                }
            }

            var penX = originX;
            for (var vi = 0; vi < bidiCount; vi++)
            {
                var logIdx = bidi[vi].LogicalCharIndex;
                if ((uint)logIdx >= (uint)len || emitted[logIdx] != 0)
                {
                    continue;
                }

                var start = clusterStart[logIdx];
                var cnt = clusterCount[logIdx];
                if (start < 0 || cnt <= 0)
                {
                    continue;
                }

                emitted[logIdx] = 1;
                var isRtl = (bidi[vi].Level & 1) == 1;
                var clusterBaseX = penX;

                for (var k = 0; k < cnt; k++)
                {
                    var item = shaped[start + k];
                    var metric = font.GetMetric(item.GlyphId);
                    var adv = metric.AdvanceWidth * scale;

                    if (item.IsMark)
                    {
                        glyphs.Add(new PositionedGlyph(
                            item.GlyphId,
                            clusterBaseX + (item.AnchorDx * scale),
                            baselineY - (item.AnchorDy * scale),
                            0f,
                            logIdx,
                            isRtl,
                            isMark: true));
                    }
                    else
                    {
                        glyphs.Add(new PositionedGlyph(
                            item.GlyphId,
                            penX,
                            baselineY,
                            adv,
                            logIdx,
                            isRtl,
                            isMark: false));
                        clusterBaseX = penX;
                        penX += adv;
                    }
                }
            }

            return penX - originX;
        }
        finally
        {
            if (rentedShaped is not null)
            {
                ArrayPool<ShapedGlyphEntry>.Shared.Return(rentedShaped);
            }

            if (rentedBidi is not null)
            {
                ArrayPool<BidiVisualEntry>.Shared.Return(rentedBidi);
            }

            if (rentedClusterStart is not null)
            {
                ArrayPool<int>.Shared.Return(rentedClusterStart);
            }

            if (rentedClusterCount is not null)
            {
                ArrayPool<int>.Shared.Return(rentedClusterCount);
            }

            if (rentedEmitted is not null)
            {
                ArrayPool<byte>.Shared.Return(rentedEmitted);
            }
        }
    }

    private static uint DecodeRuneAt(ReadOnlySpan<char> text, ref int index)
    {
        var c = text[index++];
        if (char.IsHighSurrogate(c) && index < text.Length && char.IsLowSurrogate(text[index]))
        {
            return (uint)char.ConvertToUtf32(c, text[index++]);
        }

        return c;
    }

    private static bool IsRegionalIndicator(uint cp) => cp is >= 0x1F1E6 and <= 0x1F1FF;

    private static bool IsExtendOrSpacingMark(uint cp)
    {
        if (cp <= 0xFFFF)
        {
            var cat = CharUnicodeInfo.GetUnicodeCategory((char)cp);
            if (cat is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark)
            {
                return true;
            }
        }

        return cp is 0x200C or (>= 0xFE00 and <= 0xFE0F);
    }

    private static BidiClass ClassifyBidi(uint cp) => cp switch
    {
        Lri => BidiClass.LRI,
        Rli => BidiClass.RLI,
        Fsi => BidiClass.FSI,
        Pdi => BidiClass.PDI,
        >= '0' and <= '9' => BidiClass.EN,
        '+' or '-' => BidiClass.ES,
        '.' or ',' or ':' or '/' => BidiClass.CS,
        '#' or '$' or '%' or '\u00B0' or '\u20AC' or '\u00A3' or '\u00A5' => BidiClass.ET,
        >= 0x0660 and <= 0x0669 => BidiClass.AN,
        >= 0x0600 and <= 0x06FF when !IsExtendOrSpacingMark(cp) => BidiClass.AL,
        >= 0x0590 and <= 0x05FF when !IsExtendOrSpacingMark(cp) => BidiClass.R,
        ' ' or '\t' or '\u00A0' => BidiClass.WS,
        _ when IsExtendOrSpacingMark(cp) => BidiClass.NSM,
        >= 'A' and <= 'Z' => BidiClass.L,
        >= 'a' and <= 'z' => BidiClass.L,
        >= 0x00C0 and <= 0x024F => BidiClass.L,
        >= 0x0370 and <= 0x03FF => BidiClass.L,
        >= 0x0400 and <= 0x04FF => BidiClass.L,
        _ => BidiClass.ON,
    };

    private static bool DetectFirstStrongRtl(ReadOnlySpan<BidiClass> classes, int startIndex)
    {
        var depth = 0;
        for (var i = startIndex; i < classes.Length; i++)
        {
            var c = classes[i];
            if (c is BidiClass.LRI or BidiClass.RLI or BidiClass.FSI)
            {
                depth++;
                continue;
            }

            if (c == BidiClass.PDI)
            {
                if (depth == 0)
                {
                    return false;
                }

                depth--;
                continue;
            }

            if (depth > 0)
            {
                continue;
            }

            if (c is BidiClass.R or BidiClass.AL)
            {
                return true;
            }

            if (c == BidiClass.L)
            {
                return false;
            }
        }

        return false;
    }

    private static BidiClass FindAdjacentStrong(
        ReadOnlySpan<BidiClass> classes, ReadOnlySpan<byte> levels, int index, int step, byte level)
    {
        for (var i = index + step; i >= 0 && i < classes.Length; i += step)
        {
            if (levels[i] != level)
            {
                break;
            }

            var c = classes[i];
            if (c is BidiClass.L or BidiClass.R)
            {
                return c;
            }

            // Per UAX #9 N1: AN and any EN surviving W7 (i.e. preceded by R) act as R for neutral resolution.
            if (c is BidiClass.EN or BidiClass.AN)
            {
                return BidiClass.R;
            }

            if (c is BidiClass.LRI or BidiClass.RLI or BidiClass.FSI or BidiClass.PDI)
            {
                break;
            }
        }

        return (level & 1) == 1 ? BidiClass.R : BidiClass.L;
    }

    private static ArabicJoiningClass FindNonTransparentJoining(ReadOnlySpan<byte> joining, int index, int step)
    {
        for (var i = index + step; i >= 0 && i < joining.Length; i += step)
        {
            if (joining[i] != (byte)ArabicJoiningClass.Transparent)
            {
                return (ArabicJoiningClass)joining[i];
            }
        }

        return ArabicJoiningClass.NonJoining;
    }

    private static void ReverseSpan<T>(Span<T> span, int lo, int hi)
    {
        while (lo < hi)
        {
            (span[lo], span[hi]) = (span[hi], span[lo]);
            lo++;
            hi--;
        }
    }
}
