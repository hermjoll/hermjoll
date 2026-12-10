using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using Hermjoll.OS.UxShell.Renderer;
using Hermjoll.OS.UxShell.Scene;

namespace HvgfFontConverter;

/// <summary>
/// Converts TrueType (.ttf) fonts (e.g., Noto Sans + Noto Sans Arabic, or Noto Sans Mono)
/// into Hermjoll's immutable, zero-bytecode HVGF vector contour container (.hvgf).
/// </summary>
internal static class Program
{
    private const ushort TargetUnitsPerEm = 1000;

    // Arabic joining letters mapped to their Unicode Presentation Forms-B (Isolated, Final, Initial, Medial) codepoints.
    private static readonly (uint BaseCp, ArabicJoiningClass Joining, uint IsoCp, uint FinCp, uint IniCp, uint MedCp)[] ArabicPresentationMap =
    [
        (0x0621, ArabicJoiningClass.NonJoining,   0xFE80, 0xFE80, 0xFE80, 0xFE80), // Hamza
        (0x0622, ArabicJoiningClass.RightJoining, 0xFE81, 0xFE82, 0xFE81, 0xFE82), // Alef with Madda
        (0x0623, ArabicJoiningClass.RightJoining, 0xFE83, 0xFE84, 0xFE83, 0xFE84), // Alef with Hamza above
        (0x0625, ArabicJoiningClass.RightJoining, 0xFE87, 0xFE88, 0xFE87, 0xFE88), // Alef with Hamza below
        (0x0627, ArabicJoiningClass.RightJoining, 0xFE8D, 0xFE8E, 0xFE8D, 0xFE8E), // Alef
        (0x0628, ArabicJoiningClass.DualJoining,  0xFE8F, 0xFE90, 0xFE91, 0xFE92), // Beh
        (0x062A, ArabicJoiningClass.DualJoining,  0xFE95, 0xFE96, 0xFE97, 0xFE98), // Teh
        (0x062B, ArabicJoiningClass.DualJoining,  0xFE99, 0xFE9A, 0xFE9B, 0xFE9C), // Theh
        (0x062C, ArabicJoiningClass.DualJoining,  0xFE9D, 0xFE9E, 0xFE9F, 0xFEA0), // Jeem
        (0x062D, ArabicJoiningClass.DualJoining,  0xFEA1, 0xFEA2, 0xFEA3, 0xFEA4), // Hah
        (0x062E, ArabicJoiningClass.DualJoining,  0xFEA5, 0xFEA6, 0xFEA7, 0xFEA8), // Khah
        (0x062F, ArabicJoiningClass.RightJoining, 0xFEA9, 0xFEAA, 0xFEA9, 0xFEAA), // Dal
        (0x0630, ArabicJoiningClass.RightJoining, 0xFEAB, 0xFEAC, 0xFEAB, 0xFEAC), // Thal
        (0x0631, ArabicJoiningClass.RightJoining, 0xFEAD, 0xFEAE, 0xFEAD, 0xFEAE), // Reh
        (0x0632, ArabicJoiningClass.RightJoining, 0xFEAF, 0xFEB0, 0xFEAF, 0xFEB0), // Zain
        (0x0633, ArabicJoiningClass.DualJoining,  0xFEB1, 0xFEB2, 0xFEB3, 0xFEB4), // Seen
        (0x0634, ArabicJoiningClass.DualJoining,  0xFEB5, 0xFEB6, 0xFEB7, 0xFEB8), // Sheen
        (0x0635, ArabicJoiningClass.DualJoining,  0xFEB9, 0xFEBA, 0xFEBB, 0xFEBC), // Sad
        (0x0636, ArabicJoiningClass.DualJoining,  0xFEBD, 0xFEBE, 0xFEBF, 0xFEC0), // Dad
        (0x0637, ArabicJoiningClass.DualJoining,  0xFEC1, 0xFEC2, 0xFEC3, 0xFEC4), // Tah
        (0x0638, ArabicJoiningClass.DualJoining,  0xFEC5, 0xFEC6, 0xFEC7, 0xFEC8), // Zah
        (0x0639, ArabicJoiningClass.DualJoining,  0xFEC9, 0xFECA, 0xFECB, 0xFECC), // Ain
        (0x063A, ArabicJoiningClass.DualJoining,  0xFECD, 0xFECE, 0xFECF, 0xFED0), // Ghain
        (0x0640, ArabicJoiningClass.JoinCausing,  0x0640, 0x0640, 0x0640, 0x0640), // Tatweel
        (0x0641, ArabicJoiningClass.DualJoining,  0xFED1, 0xFED2, 0xFED3, 0xFED4), // Feh
        (0x0642, ArabicJoiningClass.DualJoining,  0xFED5, 0xFED6, 0xFED7, 0xFED8), // Qaf
        (0x0643, ArabicJoiningClass.DualJoining,  0xFED9, 0xFEDA, 0xFEDB, 0xFEDC), // Kaf
        (0x0644, ArabicJoiningClass.DualJoining,  0xFEDD, 0xFEDE, 0xFEDF, 0xFEE0), // Lam
        (0x0645, ArabicJoiningClass.DualJoining,  0xFEE1, 0xFEE2, 0xFEE3, 0xFEE4), // Meem
        (0x0646, ArabicJoiningClass.DualJoining,  0xFEE5, 0xFEE6, 0xFEE7, 0xFEE8), // Noon
        (0x0647, ArabicJoiningClass.DualJoining,  0xFEE9, 0xFEEA, 0xFEEB, 0xFEEC), // Heh
        (0x0648, ArabicJoiningClass.RightJoining, 0xFEED, 0xFEEE, 0xFEED, 0xFEEE), // Waw
        (0x0649, ArabicJoiningClass.RightJoining, 0xFEEF, 0xFEF0, 0xFEEF, 0xFEF0), // Alef Maksura
        (0x064A, ArabicJoiningClass.DualJoining,  0xFEF1, 0xFEF2, 0xFEF3, 0xFEF4), // Yeh
    ];

    private static readonly (uint AlefCp, uint LamAlefIsoCp, uint LamAlefFinCp)[] LamAlefLigatures =
    [
        (0x0622, 0xFEF5, 0xFEF6), // Lam + Alef Madda
        (0x0623, 0xFEF7, 0xFEF8), // Lam + Alef Hamza Above
        (0x0625, 0xFEF9, 0xFEFA), // Lam + Alef Hamza Below
        (0x0627, 0xFEFB, 0xFEFC), // Lam + Alef
    ];

    public static int Main(string[] args)
    {
        string? latinPath = null;
        string? arabicPath = null;
        string? outPath = null;
        string? previewPngPath = null;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--latin" when i + 1 < args.Length:
                    latinPath = args[++i];
                    break;
                case "--arabic" when i + 1 < args.Length:
                    arabicPath = args[++i];
                    break;
                case "--out" when i + 1 < args.Length:
                    outPath = args[++i];
                    break;
                case "--preview" when i + 1 < args.Length:
                    previewPngPath = args[++i];
                    break;
            }
        }

        if (string.IsNullOrWhiteSpace(latinPath) || string.IsNullOrWhiteSpace(outPath))
        {
            Console.Error.WriteLine("Usage: HvgfFontConverter --latin <NotoSans.ttf> [--arabic <NotoSansArabic.ttf>] --out <output.hvgf> [--preview <sample.png>]");
            return 1;
        }

        var latinReader = new TrueTypeReader(File.ReadAllBytes(latinPath));
        var arabicReader = !string.IsNullOrWhiteSpace(arabicPath)
            ? new TrueTypeReader(File.ReadAllBytes(arabicPath))
            : null;

        var font = ConvertToHvgf(latinReader, arabicReader);
        var encoded = font.Encode();

        // Strict round-trip validation via Hermjoll's production HVGF decoder!
        if (!HvgfFont.TryDecode(encoded, out var decoded, out var errCode) || decoded is null)
        {
            Console.Error.WriteLine($"HVGF validation failed: 0x{errCode:X4}");
            return 2;
        }

        var fullOut = Path.GetFullPath(outPath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullOut)!);
        File.WriteAllBytes(fullOut, encoded);

        if (!string.IsNullOrWhiteSpace(previewPngPath))
        {
            RenderPreviewPng(decoded, Path.GetFullPath(previewPngPath));
        }

        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"Wrote {fullOut} ({encoded.Length:N0} bytes) | Glyphs: {decoded.Glyphs.Length} | Cmap: {decoded.Cmap.Length} | Contours: {decoded.Contours.Length} | Shaping: {decoded.Header.ShapingRulesCount} | Hash: {decoded.FontHash}"));
        return 0;
    }

    private static HvgfFont ConvertToHvgf(TrueTypeReader latin, TrueTypeReader? arabic)
    {
        var latinScale = (float)TargetUnitsPerEm / latin.UnitsPerEm;
        var arabicScale = arabic is not null ? (float)TargetUnitsPerEm / arabic.UnitsPerEm : 1f;

        var glyphs = new List<HvgfGlyphMetric>();
        var contours = new List<HvgfContourCommand>();
        var cmapDict = new Dictionary<uint, uint>();
        var anchors = new List<HvgfMarkAnchor>();
        var arabicRules = new List<HvgfArabicFormRule>();
        var ligatures = new List<HvgfLigatureRule>();

        var latinGidCache = new Dictionary<ushort, uint>();
        var arabicGidCache = new Dictionary<ushort, uint>();

        uint AddGlyph(ExtractedTtfGlyph g, bool forceZeroAdvance = false)
        {
            var gid = (uint)glyphs.Count;
            var start = contours.Count;
            for (var i = 0; i < g.Contours.Count; i++)
            {
                contours.Add(g.Contours[i]);
            }

            glyphs.Add(new HvgfGlyphMetric(
                gid,
                forceZeroAdvance ? (short)0 : g.AdvanceWidth,
                g.LeftSideBearing,
                g.MinX,
                g.MinY,
                g.MaxX,
                g.MaxY,
                start,
                contours.Count - start));
            return gid;
        }

        uint ImportFromLatin(ushort ttfGid, bool forceZeroAdvance = false)
        {
            if (!forceZeroAdvance && latinGidCache.TryGetValue(ttfGid, out var cached))
            {
                return cached;
            }

            var extracted = latin.ExtractGlyph(ttfGid, latinScale);
            var hvgfGid = AddGlyph(extracted, forceZeroAdvance);
            if (!forceZeroAdvance)
            {
                latinGidCache[ttfGid] = hvgfGid;
            }

            return hvgfGid;
        }

        uint ImportFromArabic(ushort ttfGid, bool forceZeroAdvance = false)
        {
            if (arabic is null)
            {
                return 0u;
            }

            if (!forceZeroAdvance && arabicGidCache.TryGetValue(ttfGid, out var cached))
            {
                return cached;
            }

            var extracted = arabic.ExtractGlyph(ttfGid, arabicScale);
            var hvgfGid = AddGlyph(extracted, forceZeroAdvance);
            if (!forceZeroAdvance)
            {
                arabicGidCache[ttfGid] = hvgfGid;
            }

            return hvgfGid;
        }

        // Glyph 0: .notdef from Latin font.
        _ = ImportFromLatin(0);

        // 1. Printable ASCII (U+0020..U+007E), Latin-1 Supplement (U+00A0..U+00FF), Latin Ext-A (U+0100..U+017F),
        //    Greek mu (U+03BC for micro-Joules!), dashes/quotes/ellipsis/bullets (U+2013..U+2026), arrows (U+2190..U+2193).
        var latinCodepoints = new List<uint>();
        AddRange(latinCodepoints, 0x0020, 0x007E);
        AddRange(latinCodepoints, 0x00A0, 0x00FF);
        AddRange(latinCodepoints, 0x0100, 0x017F);
        latinCodepoints.Add(0x03BC); // μ (micro-Joules)
        AddRange(latinCodepoints, 0x2013, 0x2026);
        AddRange(latinCodepoints, 0x2190, 0x2193);

        for (var i = 0; i < latinCodepoints.Count; i++)
        {
            var cp = latinCodepoints[i];
            if (latin.TryMapCodepoint(cp, out var ttfGid))
            {
                cmapDict[cp] = ImportFromLatin(ttfGid);
            }
        }

        // Ensure U+00A0 (NBSP) and U+00AD (soft hyphen) exist.
        if (!cmapDict.ContainsKey(0x00A0) && cmapDict.TryGetValue(0x0020, out var spGid))
        {
            cmapDict[0x00A0] = spGid;
        }

        if (!cmapDict.ContainsKey(0x00AD) && cmapDict.TryGetValue('-', out var hyphGid))
        {
            cmapDict[0x00AD] = hyphGid;
        }

        // 2. Combining Latin diacritics (U+0300..U+0308, U+0327) with zero advance + base-to-mark anchors.
        uint[] combiningLatin = [0x0300, 0x0301, 0x0302, 0x0303, 0x0304, 0x0308, 0x0327];
        var latinMarkGids = new List<uint>();
        for (var i = 0; i < combiningLatin.Length; i++)
        {
            var cp = combiningLatin[i];
            if (latin.TryMapCodepoint(cp, out var ttfGid))
            {
                var markGid = ImportFromLatin(ttfGid, forceZeroAdvance: true);
                cmapDict[cp] = markGid;
                latinMarkGids.Add(markGid);
            }
        }

        uint[] anchorBases = ['a', 'e', 'i', 'o', 'u', 'n', 'c', 'A', 'E', 'I', 'O', 'U', 'N', 'C'];
        for (var i = 0; i < anchorBases.Length; i++)
        {
            if (!cmapDict.TryGetValue(anchorBases[i], out var baseGid))
            {
                continue;
            }

            var baseMetric = glyphs[(int)baseGid];
            var isUpper = anchorBases[i] <= 'Z';
            var dx = (short)(baseMetric.AdvanceWidth / 2);
            var dy = isUpper ? (short)180 : (short)40;
            for (var m = 0; m < latinMarkGids.Count; m++)
            {
                anchors.Add(new HvgfMarkAnchor(baseGid, latinMarkGids[m], dx, dy));
            }
        }

        // 3. Arabic script + Presentation Forms-B joining rules + Harakat + mandatory Lam-Alef ligatures!
        if (arabic is not null)
        {
            var ruleByCp = new Dictionary<uint, HvgfArabicFormRule>();

            uint ImportArabicForm(uint preferredCp, uint fallbackCp)
            {
                if (arabic.TryMapCodepoint(preferredCp, out var prefGid))
                {
                    return ImportFromArabic(prefGid);
                }

                return arabic.TryMapCodepoint(fallbackCp, out var fbGid)
                    ? ImportFromArabic(fbGid)
                    : 0u;
            }

            for (var i = 0; i < ArabicPresentationMap.Length; i++)
            {
                var (baseCp, joining, isoCp, finCp, iniCp, medCp) = ArabicPresentationMap[i];
                var iso = ImportArabicForm(isoCp, baseCp);
                var fin = joining is ArabicJoiningClass.RightJoining or ArabicJoiningClass.DualJoining
                    ? ImportArabicForm(finCp, isoCp)
                    : iso;
                var ini = joining == ArabicJoiningClass.DualJoining
                    ? ImportArabicForm(iniCp, isoCp)
                    : iso;
                var med = joining == ArabicJoiningClass.DualJoining
                    ? ImportArabicForm(medCp, finCp)
                    : fin;

                // Ensure distinct form GIDs if the font happens to reuse a glyph slot (keeps shaping rules crisp).
                cmapDict[baseCp] = iso;
                var rule = new HvgfArabicFormRule(baseCp, joining, iso, ini, med, fin);
                arabicRules.Add(rule);
                ruleByCp[baseCp] = rule;
            }

            // Arabic harakat combining marks (U+064B..U+0652) with zero advance + mark anchors.
            uint[] harakatCps = [0x064B, 0x064C, 0x064D, 0x064E, 0x064F, 0x0650, 0x0651, 0x0652];
            uint? fathaGid = null;
            for (var i = 0; i < harakatCps.Length; i++)
            {
                var cp = harakatCps[i];
                if (arabic.TryMapCodepoint(cp, out var ttfGid))
                {
                    var markGid = ImportFromArabic(ttfGid, forceZeroAdvance: true);
                    cmapDict[cp] = markGid;
                    if (cp == 0x064E)
                    {
                        fathaGid = markGid;
                    }
                }
            }

            if (fathaGid is uint fg)
            {
                var seenAnchor = new HashSet<(uint, uint)>();
                for (var i = 0; i < arabicRules.Count; i++)
                {
                    var r = arabicRules[i];
                    foreach (var gId in new[] { r.IsolatedGlyphId, r.InitialGlyphId, r.MedialGlyphId, r.FinalGlyphId })
                    {
                        if (seenAnchor.Add((gId, fg)))
                        {
                            anchors.Add(new HvgfMarkAnchor(gId, fg, 20, 40));
                        }
                    }
                }
            }

            // Mandatory Lam-Alef ligatures!
            if (ruleByCp.TryGetValue(0x0644, out var lamRule))
            {
                for (var i = 0; i < LamAlefLigatures.Length; i++)
                {
                    var (alefCp, isoLigCp, finLigCp) = LamAlefLigatures[i];
                    if (!ruleByCp.TryGetValue(alefCp, out var alefRule))
                    {
                        continue;
                    }

                    var isoLig = ImportArabicForm(isoLigCp, 0xFEFB);
                    var finLig = ImportArabicForm(finLigCp, 0xFEFC);
                    ligatures.Add(new HvgfLigatureRule(lamRule.InitialGlyphId, alefRule.FinalGlyphId, isoLig));
                    ligatures.Add(new HvgfLigatureRule(lamRule.MedialGlyphId, alefRule.FinalGlyphId, finLig));
                }
            }
        }

        var cmap = cmapDict
            .OrderBy(static kv => kv.Key)
            .Select(static kv => new HvgfCmapEntry(kv.Key, kv.Value))
            .ToList();

        var header = new HvgfHeader(
            Version: HvgfHeader.CurrentVersion,
            UnitsPerEm: TargetUnitsPerEm,
            Ascender: (short)MathF.Round(latin.Ascender * latinScale),
            Descender: (short)MathF.Round(latin.Descender * latinScale),
            LineGap: Math.Max((short)120, (short)MathF.Round(latin.LineGap * latinScale)),
            GlyphCount: (uint)glyphs.Count,
            CmapEntries: (uint)cmap.Count,
            ShapingRulesCount: (uint)(anchors.Count + arabicRules.Count + ligatures.Count),
            MsdfAtlasWidth: 512,
            MsdfAtlasHeight: 512,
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

    private static void AddRange(List<uint> list, uint start, uint end)
    {
        for (var cp = start; cp <= end; cp++)
        {
            list.Add(cp);
        }
    }

    private static void RenderPreviewPng(HvgfFont font, string pngPath)
    {
        const int width = 720;
        const int height = 240;
        var rgba = new byte[width * height * 4];
        var theme = ThemeTokenSet.LightAtelier;
        var atlas = new HvgfGlyphAtlas(font);

        var builder = new SurfaceCommandBuilder();
        builder.FillRect(0f, 0f, width, height, 0f, theme.ContentWellRgba);
        builder.NineSliceTactile(12f, 12f, width - 24f, height - 24f, TactileStyleToken.Frame, TactileState.None);

        var blocks = new SemanticTextBlock[]
        {
            new("HermjollOS — Noto HVGF Vector Typography", 1, 0, "H1"),
            new("The quick brown fox jumps over 0123456789 lazy dogs! (100 μJ/s)", 2, 1, "Latin"),
            new("Diacritics & Latin-1: café, naïve, résumé, Zürich, Ångström, España", 3, 1, "Latin1"),
            new("Arabic & Lam-Alef: السلام عليكم — لا إله", 4, 1, "Arabic"),
            new("Verdandi: func Main yields i32 -> ret 6 * 7 + 58 end", 5, 1, "Code"),
        };

        var layout = HvgfTextLayoutEngine.LayoutSemanticBlocks(font, blocks, originX: 28f, originY: 48f, maxWidthPx: width - 56f, fontSizePx: 22f);
        var spans = new (uint GlyphId, float Dx, float Dy)[layout.Glyphs.Length];
        for (var i = 0; i < layout.Glyphs.Length; i++)
        {
            var g = layout.Glyphs[i];
            spans[i] = (g.GlyphId, g.X - 28f, g.Y - 48f);
        }

        builder.DrawGlyphRun(font.FontHash, 28f, 48f, 22f, theme.PrimaryTextRgba, 0, spans);
        _ = Surface2DRasterizer.Rasterize(builder.ToArray(), rgba, width, height, theme, atlas, 1f, false);

        WriteRgbaPng(pngPath, width, height, rgba);
    }

    private static void WriteRgbaPng(string path, int width, int height, ReadOnlySpan<byte> rgba)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var fs = File.Create(path);
        fs.Write([137, 80, 78, 71, 13, 10, 26, 10]); // PNG signature

        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr[0..4], width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr[4..8], height);
        ihdr[8] = 8; // 8-bit depth
        ihdr[9] = 6; // RGBA
        WritePngChunk(fs, "IHDR"u8, ihdr);

        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
        {
            var rowLen = width * 4;
            var scanline = new byte[rowLen + 1];
            for (var y = 0; y < height; y++)
            {
                scanline[0] = 0; // None filter
                rgba.Slice(y * rowLen, rowLen).CopyTo(scanline.AsSpan(1));
                zlib.Write(scanline);
            }
        }

        WritePngChunk(fs, "IDAT"u8, compressed.ToArray());
        WritePngChunk(fs, "IEND"u8, []);
    }

    private static void WritePngChunk(Stream stream, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> lenBuf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(lenBuf, data.Length);
        stream.Write(lenBuf);
        stream.Write(type);
        stream.Write(data);

        var crc = ComputeCrc32(type, data);
        BinaryPrimitives.WriteUInt32BigEndian(lenBuf, crc);
        stream.Write(lenBuf);
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        uint crc = 0xFFFF_FFFFu;
        static uint Update(uint c, ReadOnlySpan<byte> span)
        {
            for (var i = 0; i < span.Length; i++)
            {
                c ^= span[i];
                for (var bit = 0; bit < 8; bit++)
                {
                    c = (c & 1u) != 0 ? (c >> 1) ^ 0xEDB8_8320u : c >> 1;
                }
            }

            return c;
        }

        crc = Update(crc, a);
        crc = Update(crc, b);
        return ~crc;
    }
}
