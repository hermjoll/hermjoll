using Hermjoll.OS.UxShell.Renderer;
using Hermjoll.OS.UxShell.Scene;

namespace Hermjoll.OS.Host;

/// <summary>
/// Paints structured, legible pure-managed HVGF text and anti-flat tactile cards into
/// <see cref="CompartmentNode.SurfaceCommandBytes"/> so every compartment on the curved 3D Gallery
/// displays live OS state, peer activity, and Verdandi execution results.
/// </summary>
public static class CompartmentSurfacePainter
{
    public static byte[] BuildCardSurface(
        HvgfFont font,
        ThemeTokenSet theme,
        string heading,
        string subtitle,
        IReadOnlyList<string> lines,
        AttentionUrgency attention = AttentionUrgency.None,
        string? footerBadge = null)
    {
        ArgumentNullException.ThrowIfNull(font);
        ArgumentNullException.ThrowIfNull(theme);
        ArgumentNullException.ThrowIfNull(heading);
        ArgumentNullException.ThrowIfNull(subtitle);
        ArgumentNullException.ThrowIfNull(lines);

        var builder = new SurfaceCommandBuilder();

        // Outer subtle panel + header band inside Content Well (252 x 168 nominal texture coords).
        builder.NineSliceTactile(4f, 4f, 244f, 26f, TactileStyleToken.Badge, TactileState.None);
        builder.StrokeLine(6f, 34f, 246f, 34f, 1f, theme.BorderRgba);

        var blocks = new List<SemanticTextBlock>(lines.Count + 2)
        {
            new(Truncate(heading, 30), NodeKind: 1, Depth: 0, StructureLabel: "H1"),
            new(Truncate(subtitle, 36), NodeKind: 2, Depth: 1, StructureLabel: "Meta"),
        };

        var maxBodyLines = Math.Min(lines.Count, 7);
        for (var i = 0; i < maxBodyLines; i++)
        {
            blocks.Add(new SemanticTextBlock(
                Truncate(lines[i], 36),
                NodeKind: 3,
                Depth: 1,
                StructureLabel: "Line"));
        }

        if (!string.IsNullOrWhiteSpace(footerBadge))
        {
            builder.NineSliceTactile(4f, 144f, 244f, 18f, TactileStyleToken.Button, TactileState.Focused);
            blocks.Add(new SemanticTextBlock(
                Truncate(footerBadge, 34),
                NodeKind: 4,
                Depth: 1,
                StructureLabel: "Action"));
        }

        var layout = HvgfTextLayoutEngine.LayoutSemanticBlocks(
            font,
            blocks,
            originX: 10f,
            originY: 16f,
            maxWidthPx: 232f,
            fontSizePx: 11f,
            structureOverlayActive: false);

        if (layout.Glyphs.Length > 0)
        {
            var glyphSpans = new (uint GlyphId, float Dx, float Dy)[layout.Glyphs.Length];
            for (var i = 0; i < layout.Glyphs.Length; i++)
            {
                var g = layout.Glyphs[i];
                glyphSpans[i] = (g.GlyphId, g.X - 10f, g.Y - 16f);
            }

            builder.DrawGlyphRun(
                font.FontHash,
                originX: 10f,
                originY: 16f,
                sizePx: 11f,
                rgba: theme.PrimaryTextRgba,
                flags: 0,
                glyphs: glyphSpans);
        }

        for (var i = 0; i < layout.StructureBoxes.Length; i++)
        {
            var box = layout.StructureBoxes[i];
            builder.StructureOverlayBox(box.X, box.Y, box.Width, box.Height, box.NodeKind, box.Depth, box.Label);
        }

        if (attention != AttentionUrgency.None)
        {
            builder.SetAttentionHint(attention, theme.AttentionGlowRgba);
        }

        return builder.ToArray();
    }

    private static string Truncate(string value, int maxChars)
    {
        if (string.IsNullOrEmpty(value))
        {
            return " ";
        }

        return value.Length <= maxChars ? value : string.Concat(value.AsSpan(0, maxChars - 1), "~");
    }
}
