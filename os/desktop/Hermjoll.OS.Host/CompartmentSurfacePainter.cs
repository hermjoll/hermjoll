using Hermjoll.OS.UxShell.Renderer;
using Hermjoll.OS.UxShell.Scene;

namespace Hermjoll.OS.Host;

/// <summary>
/// Paints structured, legible pure-managed Noto HVGF text and anti-flat tactile cards into
/// <see cref="CompartmentNode.SurfaceCommandBytes"/> (targeting the 416x254 Content Well of a
/// 420x280 compartment surface) so every compartment on the curved 3D Gallery displays crisp,
/// readable live OS state, peer activity, and Verdandi execution results.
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

        // Crisp tactile header card & divider across the 416x254 Content Well.
        builder.NineSliceTactile(8f, 8f, 400f, 46f, TactileStyleToken.Badge, TactileState.None);
        builder.StrokeLine(10f, 60f, 406f, 60f, 1.5f, theme.BorderRgba);

        // Heading (18px) + Subtitle (12.5px).
        var headerBlocks = new SemanticTextBlock[]
        {
            new(Truncate(heading, 34), NodeKind: 1, Depth: 0, StructureLabel: "H1"),
        };
        EmitTextBlocks(builder, font, headerBlocks, originX: 16f, originY: 28f, maxWidthPx: 384f, fontSizePx: 18f, theme.PrimaryTextRgba);

        var subBlocks = new SemanticTextBlock[]
        {
            new(Truncate(subtitle, 48), NodeKind: 2, Depth: 1, StructureLabel: "Meta"),
        };
        EmitTextBlocks(builder, font, subBlocks, originX: 16f, originY: 46f, maxWidthPx: 384f, fontSizePx: 12.5f, theme.SecondaryTextRgba);

        // Body lines (14px Noto Sans).
        var maxBodyLines = Math.Min(lines.Count, 7);
        if (maxBodyLines > 0)
        {
            var bodyBlocks = new List<SemanticTextBlock>(maxBodyLines);
            for (var i = 0; i < maxBodyLines; i++)
            {
                bodyBlocks.Add(new SemanticTextBlock(
                    Truncate(lines[i], 46),
                    NodeKind: 3,
                    Depth: 1,
                    StructureLabel: "Line"));
            }

            EmitTextBlocks(builder, font, bodyBlocks, originX: 16f, originY: 82f, maxWidthPx: 384f, fontSizePx: 14f, theme.PrimaryTextRgba);
        }

        if (!string.IsNullOrWhiteSpace(footerBadge))
        {
            builder.NineSliceTactile(8f, 220f, 400f, 26f, TactileStyleToken.Button, TactileState.Focused);
            var footerBlocks = new SemanticTextBlock[]
            {
                new(Truncate(footerBadge, 44), NodeKind: 4, Depth: 1, StructureLabel: "Action"),
            };
            EmitTextBlocks(builder, font, footerBlocks, originX: 18f, originY: 238f, maxWidthPx: 380f, fontSizePx: 13f, theme.AccentRgba);
        }

        if (attention != AttentionUrgency.None)
        {
            builder.SetAttentionHint(attention, theme.AttentionGlowRgba);
        }

        return builder.ToArray();
    }

    private static void EmitTextBlocks(
        SurfaceCommandBuilder builder,
        HvgfFont font,
        IReadOnlyList<SemanticTextBlock> blocks,
        float originX,
        float originY,
        float maxWidthPx,
        float fontSizePx,
        uint colorRgba)
    {
        var layout = HvgfTextLayoutEngine.LayoutSemanticBlocks(
            font,
            blocks,
            originX,
            originY,
            maxWidthPx,
            fontSizePx,
            structureOverlayActive: false);

        if (layout.Glyphs.Length > 0)
        {
            var glyphSpans = new (uint GlyphId, float Dx, float Dy)[layout.Glyphs.Length];
            for (var i = 0; i < layout.Glyphs.Length; i++)
            {
                var g = layout.Glyphs[i];
                glyphSpans[i] = (g.GlyphId, g.X - originX, g.Y - originY);
            }

            builder.DrawGlyphRun(
                font.FontHash,
                originX,
                originY,
                fontSizePx,
                colorRgba,
                flags: 0,
                glyphs: glyphSpans);
        }

        for (var i = 0; i < layout.StructureBoxes.Length; i++)
        {
            var box = layout.StructureBoxes[i];
            builder.StructureOverlayBox(box.X, box.Y, box.Width, box.Height, box.NodeKind, box.Depth, box.Label);
        }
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
