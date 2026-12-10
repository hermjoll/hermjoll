using System.Collections.Immutable;
using Hermjoll.OS.UxShell.Renderer;
using Hermjoll.OS.UxShell.Scene;
using Hermjoll.OS.UxShell.Shell;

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

        // Crisp tactile header card [8..56] & divider [y=62] across the 416x256 Content Well.
        builder.NineSliceTactile(8f, 8f, 400f, 48f, TactileStyleToken.Badge, TactileState.None);
        builder.StrokeLine(10f, 62f, 406f, 62f, 1.5f, theme.BorderRgba);

        // Heading (17px) + Subtitle (12px) strictly contained inside header badge [8..56].
        var headerBlocks = new SemanticTextBlock[]
        {
            new(Truncate(heading, 34), NodeKind: 1, Depth: 0, StructureLabel: "H1"),
        };
        var headingOriginY = HvgfTextLayoutEngine.ComputeTopAlignedOriginY(font, capTopY: 14f, fontSizePx: 17f);
        EmitTextBlocks(builder, font, headerBlocks, originX: 16f, originY: headingOriginY, maxWidthPx: 384f, fontSizePx: 17f, theme.PrimaryTextRgba);

        var subBlocks = new SemanticTextBlock[]
        {
            new(Truncate(subtitle, 48), NodeKind: 2, Depth: 1, StructureLabel: "Meta"),
        };
        var subOriginY = HvgfTextLayoutEngine.ComputeTopAlignedOriginY(font, capTopY: 36f, fontSizePx: 12f);
        EmitTextBlocks(builder, font, subBlocks, originX: 16f, originY: subOriginY, maxWidthPx: 384f, fontSizePx: 12f, theme.SecondaryTextRgba);

        // Body lines (13.5px Noto Sans) cleanly positioned between divider [y=62] and footer [y=218].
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

            var bodyOriginY = HvgfTextLayoutEngine.ComputeTopAlignedOriginY(font, capTopY: 72f, fontSizePx: 13.5f);
            EmitTextBlocks(builder, font, bodyBlocks, originX: 16f, originY: bodyOriginY, maxWidthPx: 384f, fontSizePx: 13.5f, theme.PrimaryTextRgba);
        }

        if (!string.IsNullOrWhiteSpace(footerBadge))
        {
            builder.NineSliceTactile(8f, 218f, 400f, 28f, TactileStyleToken.Button, TactileState.Focused);
            var footerBlocks = new SemanticTextBlock[]
            {
                new(Truncate(footerBadge, 44), NodeKind: 4, Depth: 1, StructureLabel: "Action"),
            };
            var footerOriginY = HvgfTextLayoutEngine.ComputeCenteredOriginY(font, boxY: 218f, boxHeight: 28f, fontSizePx: 13f);
            EmitTextBlocks(builder, font, footerBlocks, originX: 18f, originY: footerOriginY, maxWidthPx: 380f, fontSizePx: 13f, theme.AccentRgba);
        }

        if (attention != AttentionUrgency.None)
        {
            builder.SetAttentionHint(attention, theme.AttentionGlowRgba);
        }

        return builder.ToArray();
    }

    /// <summary>
    /// Paints a standard tactile card surface and registers an interactive Content Well footer button
    /// matching the exact painted rectangle <c>(8, 218, 400, 28)</c> when <paramref name="footerControlId"/> is provided.
    /// </summary>
    public static (byte[] CommandBytes, ImmutableArray<CompartmentControlRegion> Controls) BuildCardSurfaceWithControls(
        HvgfFont font,
        ThemeTokenSet theme,
        string heading,
        string subtitle,
        IReadOnlyList<string> lines,
        AttentionUrgency attention = AttentionUrgency.None,
        string? footerBadge = null,
        string? footerControlId = null)
    {
        var commandBytes = BuildCardSurface(font, theme, heading, subtitle, lines, attention, footerBadge);
        if (!string.IsNullOrWhiteSpace(footerBadge) && !string.IsNullOrWhiteSpace(footerControlId))
        {
            var control = new CompartmentControlRegion(
                ControlId: footerControlId,
                Kind: CompartmentControlKind.Button,
                LocalBounds: new RectF(8f, 218f, 400f, 28f),
                Label: footerBadge);
            return (commandBytes, [control]);
        }

        return (commandBytes, []);
    }

    /// <summary>
    /// Paints the interactive 3D Persona Picker compartment surface with clickable Persona selection rows,
    /// <c>[ON]</c>/<c>[OFF]</c> Gallery visibility toggle pills, and a <c>+ New Persona</c> footer action button.
    /// </summary>
    public static (byte[] CommandBytes, ImmutableArray<CompartmentControlRegion> Controls) BuildPersonaPickerSurface(
        HvgfFont font,
        ThemeTokenSet theme,
        string machineDomainLabel,
        string personalDomainLabel,
        IReadOnlyList<PersonaPickerRow> rows,
        AttentionUrgency attention = AttentionUrgency.None)
    {
        ArgumentNullException.ThrowIfNull(font);
        ArgumentNullException.ThrowIfNull(theme);
        ArgumentNullException.ThrowIfNull(machineDomainLabel);
        ArgumentNullException.ThrowIfNull(personalDomainLabel);
        ArgumentNullException.ThrowIfNull(rows);

        var builder = new SurfaceCommandBuilder();
        var controls = ImmutableArray.CreateBuilder<CompartmentControlRegion>((Math.Min(rows.Count, 4) * 2) + 1);

        // Header card [8..56] & divider [y=62] across 416x256 Content Well.
        builder.NineSliceTactile(8f, 8f, 400f, 48f, TactileStyleToken.Badge, TactileState.None);
        builder.StrokeLine(10f, 62f, 406f, 62f, 1.5f, theme.BorderRgba);

        var headingOriginY = HvgfTextLayoutEngine.ComputeTopAlignedOriginY(font, capTopY: 14f, fontSizePx: 17f);
        EmitTextBlocks(
            builder,
            font,
            [new SemanticTextBlock("Persona Picker", NodeKind: 1, Depth: 0, StructureLabel: "H1")],
            originX: 16f,
            originY: headingOriginY,
            maxWidthPx: 384f,
            fontSizePx: 17f,
            theme.PrimaryTextRgba);

        var subOriginY = HvgfTextLayoutEngine.ComputeTopAlignedOriginY(font, capTopY: 36f, fontSizePx: 12f);
        EmitTextBlocks(
            builder,
            font,
            [new SemanticTextBlock(Truncate($"{machineDomainLabel} -> {personalDomainLabel}", 48), NodeKind: 2, Depth: 1, StructureLabel: "Meta")],
            originX: 16f,
            originY: subOriginY,
            maxWidthPx: 384f,
            fontSizePx: 12f,
            theme.SecondaryTextRgba);

        // Up to 4 interactive Persona rows [y=68..208], each 30px tall with 6px spacing.
        var maxVisibleRows = Math.Min(rows.Count, 4);
        for (var i = 0; i < maxVisibleRows; i++)
        {
            var row = rows[i];
            var rowY = 68f + (i * 36f);
            const float rowH = 30f;

            var bodyRect = new RectF(8f, rowY, 324f, rowH);
            var toggleRect = new RectF(338f, rowY, 70f, rowH);

            builder.NineSliceTactile(
                bodyRect.X,
                bodyRect.Y,
                bodyRect.Width,
                bodyRect.Height,
                TactileStyleToken.Button,
                row.IsActiveCreationTarget ? TactileState.Focused : TactileState.None);

            var activeMark = row.IsActiveCreationTarget ? "* " : "  ";
            var rowLabel = Truncate($"{activeMark}{row.Petname} ({row.FormattedBalance}) [{row.CompartmentCount}]", 36);
            var rowTextY = HvgfTextLayoutEngine.ComputeCenteredOriginY(font, boxY: rowY, boxHeight: rowH, fontSizePx: 12.5f);
            EmitTextBlocks(
                builder,
                font,
                [new SemanticTextBlock(rowLabel, NodeKind: 3, Depth: 1, StructureLabel: "PersonaRow")],
                originX: bodyRect.X + 8f,
                originY: rowTextY,
                maxWidthPx: bodyRect.Width - 16f,
                fontSizePx: 12.5f,
                row.IsVisibleInGallery ? theme.PrimaryTextRgba : theme.SecondaryTextRgba);

            var pidHex = row.PersonaId.ToString();
            controls.Add(new CompartmentControlRegion(
                ControlId: $"persona:select:{pidHex}",
                Kind: CompartmentControlKind.Button,
                LocalBounds: bodyRect,
                Label: row.Petname,
                Payload: pidHex));

            builder.NineSliceTactile(
                toggleRect.X,
                toggleRect.Y,
                toggleRect.Width,
                toggleRect.Height,
                TactileStyleToken.Button,
                row.IsVisibleInGallery ? TactileState.Focused : TactileState.Disabled);

            var toggleLabel = row.IsVisibleInGallery ? "[ON]" : "[OFF]";
            var toggleTextY = HvgfTextLayoutEngine.ComputeCenteredOriginY(font, boxY: rowY, boxHeight: rowH, fontSizePx: 12f);
            EmitTextBlocks(
                builder,
                font,
                [new SemanticTextBlock(toggleLabel, NodeKind: 4, Depth: 1, StructureLabel: "Toggle")],
                originX: toggleRect.X + 12f,
                originY: toggleTextY,
                maxWidthPx: toggleRect.Width - 16f,
                fontSizePx: 12f,
                row.IsVisibleInGallery ? theme.AccentRgba : theme.SecondaryTextRgba);

            controls.Add(new CompartmentControlRegion(
                ControlId: $"persona:toggle:{pidHex}",
                Kind: CompartmentControlKind.Toggle,
                LocalBounds: toggleRect,
                Label: row.IsVisibleInGallery ? "ON" : "OFF",
                Payload: pidHex));
        }

        // Footer button [8, 218, 400, 28]: + New Persona.
        var footerRect = new RectF(8f, 218f, 400f, 28f);
        builder.NineSliceTactile(footerRect.X, footerRect.Y, footerRect.Width, footerRect.Height, TactileStyleToken.Button, TactileState.Focused);
        var footerOriginY = HvgfTextLayoutEngine.ComputeCenteredOriginY(font, boxY: footerRect.Y, boxHeight: footerRect.Height, fontSizePx: 13f);
        EmitTextBlocks(
            builder,
            font,
            [new SemanticTextBlock("+ New Persona", NodeKind: 4, Depth: 1, StructureLabel: "Action")],
            originX: 18f,
            originY: footerOriginY,
            maxWidthPx: 380f,
            fontSizePx: 13f,
            theme.AccentRgba);

        controls.Add(new CompartmentControlRegion(
            ControlId: "persona:create",
            Kind: CompartmentControlKind.Button,
            LocalBounds: footerRect,
            Label: "+ New Persona"));

        if (attention != AttentionUrgency.None)
        {
            builder.SetAttentionHint(attention, theme.AttentionGlowRgba);
        }

        return (builder.ToArray(), controls.MoveToImmutable());
    }

    /// <summary>
    /// Paints crisp Noto HVGF content inside a Layer 2 <see cref="TransientSheetNode"/> Content Well
    /// (Notes, System Log, Live Code, History/Undo), dynamically sized to the sheet's well bounds.
    /// </summary>
    public static byte[] BuildSheetSurface(
        HvgfFont font,
        ThemeTokenSet theme,
        float wellWidth,
        float wellHeight,
        string subtitle,
        IReadOnlyList<string> lines,
        string? hintFooter = null)
    {
        ArgumentNullException.ThrowIfNull(font);
        ArgumentNullException.ThrowIfNull(theme);
        ArgumentNullException.ThrowIfNull(subtitle);
        ArgumentNullException.ThrowIfNull(lines);

        var w = MathF.Max(160f, wellWidth);
        var h = MathF.Max(120f, wellHeight);
        var builder = new SurfaceCommandBuilder();

        // Subtle subtitle banner + divider.
        var subOriginY = HvgfTextLayoutEngine.ComputeTopAlignedOriginY(font, capTopY: 10f, fontSizePx: 12f);
        EmitTextBlocks(
            builder,
            font,
            [new SemanticTextBlock(Truncate(subtitle, 64), NodeKind: 2, Depth: 0, StructureLabel: "SheetMeta")],
            originX: 12f,
            originY: subOriginY,
            maxWidthPx: w - 24f,
            fontSizePx: 12f,
            theme.SecondaryTextRgba);
        builder.StrokeLine(10f, 30f, w - 10f, 30f, 1f, theme.BorderRgba);

        // Scrollable/fitted body lines cleanly above footer hint.
        var footerReserve = string.IsNullOrWhiteSpace(hintFooter) ? 10f : 30f;
        var availBodyH = MathF.Max(20f, h - 40f - footerReserve);
        var maxLines = Math.Clamp((int)(availBodyH / 18f), 1, Math.Min(lines.Count, 14));
        if (maxLines > 0)
        {
            var maxChars = Math.Clamp((int)((w - 24f) / 7.2f), 24, 72);
            var bodyBlocks = new List<SemanticTextBlock>(maxLines);
            for (var i = 0; i < maxLines; i++)
            {
                bodyBlocks.Add(new SemanticTextBlock(
                    Truncate(lines[i], maxChars),
                    NodeKind: 3,
                    Depth: 1,
                    StructureLabel: "SheetLine"));
            }

            var bodyOriginY = HvgfTextLayoutEngine.ComputeTopAlignedOriginY(font, capTopY: 38f, fontSizePx: 13f);
            EmitTextBlocks(builder, font, bodyBlocks, originX: 12f, originY: bodyOriginY, maxWidthPx: w - 24f, fontSizePx: 13f, theme.PrimaryTextRgba);
        }

        if (!string.IsNullOrWhiteSpace(hintFooter))
        {
            var footY = h - 24f;
            builder.StrokeLine(10f, footY - 4f, w - 10f, footY - 4f, 1f, theme.BorderRgba);
            var footOriginY = HvgfTextLayoutEngine.ComputeCenteredOriginY(font, boxY: footY, boxHeight: 20f, fontSizePx: 11.5f);
            EmitTextBlocks(
                builder,
                font,
                [new SemanticTextBlock(Truncate(hintFooter, 64), NodeKind: 4, Depth: 1, StructureLabel: "SheetHint")],
                originX: 12f,
                originY: footOriginY,
                maxWidthPx: w - 24f,
                fontSizePx: 11.5f,
                theme.SecondaryTextRgba);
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
