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
        string? footerBadge = null,
        int wellWidth = 416,
        int wellHeight = 256)
    {
        ArgumentNullException.ThrowIfNull(font);
        ArgumentNullException.ThrowIfNull(theme);
        ArgumentNullException.ThrowIfNull(heading);
        ArgumentNullException.ThrowIfNull(subtitle);
        ArgumentNullException.ThrowIfNull(lines);

        var builder = new SurfaceCommandBuilder();
        var spacious = wellHeight >= 340;
        var cardW = MathF.Max(160f, wellWidth - 16f);
        var headerH = spacious ? 58f : 48f;
        var dividerY = 8f + headerH + 6f;
        var textMaxW = MathF.Max(120f, cardW - 16f);
        var headingFontPx = spacious ? 19f : 17f;
        var subFontPx = spacious ? 13f : 12f;
        var bodyFontPx = spacious ? 14.5f : 13.5f;
        var footerH = spacious ? 34f : 28f;
        var footerY = MathF.Max(dividerY + 40f, wellHeight - footerH - 10f);
        var footerFontPx = spacious ? 13.5f : 13f;

        // Crisp tactile header card & divider across the Content Well.
        builder.NineSliceTactile(8f, 8f, cardW, headerH, TactileStyleToken.Badge, TactileState.None);
        builder.StrokeLine(10f, dividerY, 8f + cardW - 2f, dividerY, 1.5f, theme.BorderRgba);

        // Heading + Subtitle strictly contained inside header badge.
        var maxHeadingChars = Math.Max(20, (int)(textMaxW / (headingFontPx * 0.55f)));
        var maxSubChars = Math.Max(26, (int)(textMaxW / (subFontPx * 0.55f)));
        var headerBlocks = new SemanticTextBlock[]
        {
            new(Truncate(heading, maxHeadingChars), NodeKind: 1, Depth: 0, StructureLabel: "H1"),
        };
        var headingOriginY = HvgfTextLayoutEngine.ComputeTopAlignedOriginY(font, capTopY: spacious ? 15f : 14f, fontSizePx: headingFontPx);
        EmitTextBlocks(builder, font, headerBlocks, originX: 16f, originY: headingOriginY, maxWidthPx: textMaxW, fontSizePx: headingFontPx, theme.PrimaryTextRgba);

        var subBlocks = new SemanticTextBlock[]
        {
            new(Truncate(subtitle, maxSubChars), NodeKind: 2, Depth: 1, StructureLabel: "Meta"),
        };
        var subOriginY = HvgfTextLayoutEngine.ComputeTopAlignedOriginY(font, capTopY: spacious ? 41f : 36f, fontSizePx: subFontPx);
        EmitTextBlocks(builder, font, subBlocks, originX: 16f, originY: subOriginY, maxWidthPx: textMaxW, fontSizePx: subFontPx, theme.SecondaryTextRgba);

        // Body lines cleanly positioned between divider and footer.
        var maxLineBudget = Math.Max(1, (int)((footerY - (dividerY + 14f)) / (bodyFontPx * 1.45f)));
        var maxBodyLines = Math.Min(lines.Count, spacious ? Math.Min(16, maxLineBudget) : 7);
        if (maxBodyLines > 0)
        {
            var bodyBlocks = new List<SemanticTextBlock>(maxBodyLines);
            var maxLineChars = Math.Max(28, (int)(textMaxW / (bodyFontPx * 0.54f)));
            for (var i = 0; i < maxBodyLines; i++)
            {
                bodyBlocks.Add(new SemanticTextBlock(
                    Truncate(lines[i], maxLineChars),
                    NodeKind: 3,
                    Depth: 1,
                    StructureLabel: "Line"));
            }

            var bodyOriginY = HvgfTextLayoutEngine.ComputeTopAlignedOriginY(font, capTopY: dividerY + 10f, fontSizePx: bodyFontPx);
            EmitTextBlocks(builder, font, bodyBlocks, originX: 16f, originY: bodyOriginY, maxWidthPx: textMaxW, fontSizePx: bodyFontPx, theme.PrimaryTextRgba);
        }

        if (!string.IsNullOrWhiteSpace(footerBadge))
        {
            builder.NineSliceTactile(8f, footerY, cardW, footerH, TactileStyleToken.Button, TactileState.Focused);
            var maxFooterChars = Math.Max(24, (int)((cardW - 20f) / (footerFontPx * 0.55f)));
            var footerBlocks = new SemanticTextBlock[]
            {
                new(Truncate(footerBadge, maxFooterChars), NodeKind: 4, Depth: 1, StructureLabel: "Action"),
            };
            var footerOriginY = HvgfTextLayoutEngine.ComputeCenteredOriginY(font, boxY: footerY, boxHeight: footerH, fontSizePx: footerFontPx);
            EmitTextBlocks(builder, font, footerBlocks, originX: 18f, originY: footerOriginY, maxWidthPx: MathF.Max(120f, cardW - 20f), fontSizePx: footerFontPx, theme.AccentRgba);
        }

        if (attention != AttentionUrgency.None)
        {
            builder.SetAttentionHint(attention, theme.AttentionGlowRgba);
        }

        return builder.ToArray();
    }

    /// <summary>
    /// Paints a standard tactile card surface and registers an interactive Content Well footer button
    /// matching the exact painted footer rectangle when <paramref name="footerControlId"/> is provided.
    /// </summary>
    public static (byte[] CommandBytes, ImmutableArray<CompartmentControlRegion> Controls) BuildCardSurfaceWithControls(
        HvgfFont font,
        ThemeTokenSet theme,
        string heading,
        string subtitle,
        IReadOnlyList<string> lines,
        AttentionUrgency attention = AttentionUrgency.None,
        string? footerBadge = null,
        string? footerControlId = null,
        int wellWidth = 416,
        int wellHeight = 256)
    {
        var commandBytes = BuildCardSurface(font, theme, heading, subtitle, lines, attention, footerBadge, wellWidth, wellHeight);
        if (!string.IsNullOrWhiteSpace(footerBadge) && !string.IsNullOrWhiteSpace(footerControlId))
        {
            var spacious = wellHeight >= 340;
            var cardW = MathF.Max(160f, wellWidth - 16f);
            var headerH = spacious ? 58f : 48f;
            var dividerY = 8f + headerH + 6f;
            var footerH = spacious ? 34f : 28f;
            var footerY = MathF.Max(dividerY + 40f, wellHeight - footerH - 10f);
            var control = new CompartmentControlRegion(
                ControlId: footerControlId,
                Kind: CompartmentControlKind.Button,
                LocalBounds: new RectF(8f, footerY, cardW, footerH),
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
        AttentionUrgency attention = AttentionUrgency.None,
        int wellWidth = 416,
        int wellHeight = 256)
    {
        ArgumentNullException.ThrowIfNull(font);
        ArgumentNullException.ThrowIfNull(theme);
        ArgumentNullException.ThrowIfNull(machineDomainLabel);
        ArgumentNullException.ThrowIfNull(personalDomainLabel);
        ArgumentNullException.ThrowIfNull(rows);

        var spacious = wellHeight >= 340;
        var cardW = MathF.Max(160f, wellWidth - 16f);
        var headerH = spacious ? 58f : 48f;
        var dividerY = 8f + headerH + 6f;
        var textMaxW = MathF.Max(120f, cardW - 16f);
        var headingFontPx = spacious ? 20f : 17f;
        var subFontPx = spacious ? 13.5f : 12f;
        var rowH = spacious ? 38f : 30f;
        var rowStep = spacious ? 46f : 36f;
        var footerH = spacious ? 34f : 28f;
        var footerY = MathF.Max(dividerY + 40f, wellHeight - footerH - 10f);
        var maxRowsBudget = Math.Max(1, (int)((footerY - (dividerY + 10f)) / rowStep));
        var maxVisibleRows = Math.Min(rows.Count, maxRowsBudget);
        var toggleW = spacious ? 76f : 70f;
        var bodyW = MathF.Max(100f, cardW - toggleW - 6f);

        var builder = new SurfaceCommandBuilder();
        var controls = ImmutableArray.CreateBuilder<CompartmentControlRegion>((maxVisibleRows * 2) + 1);

        // Header card & divider across Content Well.
        builder.NineSliceTactile(8f, 8f, cardW, headerH, TactileStyleToken.Badge, TactileState.None);
        builder.StrokeLine(10f, dividerY, 8f + cardW - 2f, dividerY, 1.5f, theme.BorderRgba);

        var headingOriginY = HvgfTextLayoutEngine.ComputeTopAlignedOriginY(font, capTopY: spacious ? 15f : 14f, fontSizePx: headingFontPx);
        EmitTextBlocks(
            builder,
            font,
            [new SemanticTextBlock("Persona Picker", NodeKind: 1, Depth: 0, StructureLabel: "H1")],
            originX: 16f,
            originY: headingOriginY,
            maxWidthPx: textMaxW,
            fontSizePx: headingFontPx,
            theme.PrimaryTextRgba);

        var subOriginY = HvgfTextLayoutEngine.ComputeTopAlignedOriginY(font, capTopY: spacious ? 42f : 36f, fontSizePx: subFontPx);
        EmitTextBlocks(
            builder,
            font,
            [new SemanticTextBlock(Truncate($"{machineDomainLabel} -> {personalDomainLabel}", spacious ? 58 : 48), NodeKind: 2, Depth: 1, StructureLabel: "Meta")],
            originX: 16f,
            originY: subOriginY,
            maxWidthPx: textMaxW,
            fontSizePx: subFontPx,
            theme.SecondaryTextRgba);

        // Interactive Persona rows.
        var rowFontPx = spacious ? 14f : 12.5f;
        var toggleFontPx = spacious ? 13.5f : 12f;
        for (var i = 0; i < maxVisibleRows; i++)
        {
            var row = rows[i];
            var rowY = (dividerY + 6f) + (i * rowStep);

            var bodyRect = new RectF(8f, rowY, bodyW, rowH);
            var toggleRect = new RectF(8f + bodyW + 6f, rowY, toggleW, rowH);

            builder.NineSliceTactile(
                bodyRect.X,
                bodyRect.Y,
                bodyRect.Width,
                bodyRect.Height,
                TactileStyleToken.Button,
                row.IsActiveCreationTarget ? TactileState.Focused : TactileState.None);

            var activeMark = row.IsActiveCreationTarget ? "* " : "  ";
            var maxRowChars = Math.Max(22, (int)((bodyRect.Width - 20f) / (rowFontPx * 0.55f)));
            var rowLabel = Truncate($"{activeMark}{row.Petname} ({row.FormattedBalance}) [{row.CompartmentCount}]", maxRowChars);
            var rowTextY = HvgfTextLayoutEngine.ComputeCenteredOriginY(font, boxY: rowY, boxHeight: rowH, fontSizePx: rowFontPx);
            EmitTextBlocks(
                builder,
                font,
                [new SemanticTextBlock(rowLabel, NodeKind: 3, Depth: 1, StructureLabel: "PersonaRow")],
                originX: bodyRect.X + 10f,
                originY: rowTextY,
                maxWidthPx: bodyRect.Width - 20f,
                fontSizePx: rowFontPx,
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
            var toggleTextY = HvgfTextLayoutEngine.ComputeCenteredOriginY(font, boxY: rowY, boxHeight: rowH, fontSizePx: toggleFontPx);
            EmitTextBlocks(
                builder,
                font,
                [new SemanticTextBlock(toggleLabel, NodeKind: 4, Depth: 1, StructureLabel: "Toggle")],
                originX: toggleRect.X + (spacious ? 18f : 12f),
                originY: toggleTextY,
                maxWidthPx: toggleRect.Width - 16f,
                fontSizePx: toggleFontPx,
                row.IsVisibleInGallery ? theme.AccentRgba : theme.SecondaryTextRgba);

            controls.Add(new CompartmentControlRegion(
                ControlId: $"persona:toggle:{pidHex}",
                Kind: CompartmentControlKind.Toggle,
                LocalBounds: toggleRect,
                Label: row.IsVisibleInGallery ? "ON" : "OFF",
                Payload: pidHex));
        }

        // Footer button: + New Persona.
        var footerRect = new RectF(8f, footerY, cardW, footerH);
        builder.NineSliceTactile(footerRect.X, footerRect.Y, footerRect.Width, footerRect.Height, TactileStyleToken.Button, TactileState.Focused);
        var footerOriginY = HvgfTextLayoutEngine.ComputeCenteredOriginY(font, boxY: footerRect.Y, boxHeight: footerRect.Height, fontSizePx: spacious ? 14f : 13f);
        EmitTextBlocks(
            builder,
            font,
            [new SemanticTextBlock("+ New Persona", NodeKind: 4, Depth: 1, StructureLabel: "Action")],
            originX: 18f,
            originY: footerOriginY,
            maxWidthPx: MathF.Max(120f, cardW - 20f),
            fontSizePx: spacious ? 14f : 13f,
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
