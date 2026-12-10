using System.Collections.Immutable;
using Hermjoll.OS.Microkernel.Capabilities;
using Hermjoll.OS.Microkernel.Isolation;
using Hermjoll.OS.UxShell.Renderer;
using Hermjoll.OS.UxShell.Scene;
using Laeradr.Isa.Model;
using Laeradr.Simulator.Tile;

namespace Hermjoll.OS.UxShell.Shell;

/// <summary>
/// Semantic document node kinds shared across Scrolling Box-Flow and Master-Page Frame-Flow modes.
/// </summary>
public enum DocumentNodeKind
{
    None = 0,
    Heading = 1,
    Paragraph = 2,
    List = 3,
    Quote = 4,
    CodeBlock = 5,
    LiveCodeBlock = 6,
    CapLink = 7,
    AnnotationAnchor = 8,
    Figure = 9,
    InlineEmphasis = 10,
}

/// <summary>
/// Dual semantic layout modes (SPEC-UX-INTERACTION-GRAMMAR Section 4).
/// </summary>
public enum DocumentLayoutMode
{
    ScrollingBoxFlow = 0,
    MasterPageFrameFlow = 1,
}

/// <summary>
/// Typed named style classes in the sane single-parent Style Catalog (anti-CSS).
/// </summary>
public enum StyleKind
{
    ParagraphStyle = 0,
    CharacterStyle = 1,
    FrameStyle = 2,
    MasterPageStyle = 3,
    TableStyle = 4,
}

/// <summary>
/// Named style entry supporting strictly single-parent inheritance plus inspectable local overrides.
/// </summary>
public sealed record NamedStyle(
    string Name,
    StyleKind Kind,
    string? ParentStyleName = null,
    float? FontSizePx = null,
    float? MarginTopPx = null,
    float? MarginBottomPx = null,
    float? IndentLeftPx = null,
    uint? TextColorRgba = null,
    float? LineSpacingMultiplier = null);

/// <summary>
/// Resolved effective style properties plus the exact inspectable inheritance chain.
/// </summary>
public sealed record ResolvedStyle(
    string Name,
    StyleKind Kind,
    float FontSizePx,
    float MarginTopPx,
    float MarginBottomPx,
    float IndentLeftPx,
    uint TextColorRgba,
    float LineSpacingMultiplier,
    ImmutableArray<string> InheritanceChain);

/// <summary>
/// Sane single-parent Named Style Catalog (zero CSS selector specificity wars or !important overrides).
/// </summary>
public sealed class StyleCatalog
{
    private readonly Dictionary<string, NamedStyle> _styles = new(StringComparer.Ordinal);

    public StyleCatalog()
    {
        Register(new NamedStyle("Body", StyleKind.ParagraphStyle, null, FontSizePx: 14f, MarginTopPx: 4f, MarginBottomPx: 8f, IndentLeftPx: 0f, TextColorRgba: 0xFF1E1D1B, LineSpacingMultiplier: 1.25f));
        Register(new NamedStyle("Heading1", StyleKind.ParagraphStyle, "Body", FontSizePx: 22f, MarginTopPx: 12f, MarginBottomPx: 10f));
        Register(new NamedStyle("BlockQuote", StyleKind.ParagraphStyle, "Body", IndentLeftPx: 20f, TextColorRgba: 0xFF4A4740));
        Register(new NamedStyle("Epigraph", StyleKind.ParagraphStyle, "BlockQuote", FontSizePx: 12.5f));
        Register(new NamedStyle("Code", StyleKind.ParagraphStyle, "Body", FontSizePx: 13f, IndentLeftPx: 10f));
        Register(new NamedStyle("Emphasis", StyleKind.CharacterStyle, null, FontSizePx: 14f, TextColorRgba: 0xFF2B6CB0));
        Register(new NamedStyle("PrimaryFrame", StyleKind.FrameStyle, null, MarginTopPx: 8f, MarginBottomPx: 8f));
        Register(new NamedStyle("StandardPage", StyleKind.MasterPageStyle, null));
        Register(new NamedStyle("DataTable", StyleKind.TableStyle, null, FontSizePx: 13f));
    }

    public IReadOnlyDictionary<string, NamedStyle> Styles => _styles;

    public UxResult Register(NamedStyle style)
    {
        ArgumentNullException.ThrowIfNull(style);
        if (string.IsNullOrWhiteSpace(style.Name))
        {
            return UxResult.Fail(UxErrorCodes.InvalidArgument, "Style name cannot be empty.");
        }

        if (style.ParentStyleName is not null)
        {
            if (string.Equals(style.ParentStyleName, style.Name, StringComparison.Ordinal))
            {
                return UxResult.Fail(UxErrorCodes.InvalidArgument, "Style cannot inherit from itself.");
            }

            if (CreatesCycle(style.Name, style.ParentStyleName))
            {
                return UxResult.Fail(UxErrorCodes.InvalidArgument, "Style inheritance cycle detected.");
            }
        }

        _styles[style.Name] = style;
        return UxResult.Ok();
    }

    public ResolvedStyle Resolve(string styleName)
    {
        var chain = new List<NamedStyle>(4);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var curName = styleName;

        while (!string.IsNullOrEmpty(curName) && visited.Add(curName) && _styles.TryGetValue(curName, out var s))
        {
            chain.Add(s);
            curName = s.ParentStyleName;
        }

        if (chain.Count == 0)
        {
            chain.Add(_styles["Body"]);
        }

        var fontSize = 14f;
        var marginTop = 4f;
        var marginBot = 8f;
        var indent = 0f;
        var color = 0xFF1E1D1Bu;
        var lineMul = 1.25f;

        // Walk from root parent down to leaf style (deterministic single-parent inheritance).
        var names = ImmutableArray.CreateBuilder<string>(chain.Count);
        for (var i = chain.Count - 1; i >= 0; i--)
        {
            var s = chain[i];
            names.Add(s.Name);
            if (s.FontSizePx is float fs)
            {
                fontSize = fs;
            }

            if (s.MarginTopPx is float mt)
            {
                marginTop = mt;
            }

            if (s.MarginBottomPx is float mb)
            {
                marginBot = mb;
            }

            if (s.IndentLeftPx is float ind)
            {
                indent = ind;
            }

            if (s.TextColorRgba is uint col)
            {
                color = col;
            }

            if (s.LineSpacingMultiplier is float lm)
            {
                lineMul = lm;
            }
        }

        var leaf = chain[0];
        return new ResolvedStyle(
            leaf.Name,
            leaf.Kind,
            fontSize,
            marginTop,
            marginBot,
            indent,
            color,
            lineMul,
            names.ToImmutable());
    }

    private bool CreatesCycle(string styleName, string parentName)
    {
        var cur = parentName;
        var steps = 0;
        while (!string.IsNullOrEmpty(cur) && steps++ < 64)
        {
            if (string.Equals(cur, styleName, StringComparison.Ordinal))
            {
                return true;
            }

            if (!_styles.TryGetValue(cur, out var s) || s.ParentStyleName is null)
            {
                break;
            }

            cur = s.ParentStyleName;
        }

        return false;
    }
}

/// <summary>
/// Linked content frame inside a FrameMaker-style Master Page template.
/// </summary>
public sealed class FlowFrameDefinition
{
    public FlowFrameDefinition(
        string frameId,
        RectF bounds,
        string? nextFrameId = null,
        string frameStyleName = "PrimaryFrame")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(frameId);
        FrameId = frameId;
        Bounds = bounds;
        NextFrameId = nextFrameId;
        FrameStyleName = frameStyleName;
    }

    public string FrameId { get; }

    public RectF Bounds { get; set; }

    public string? NextFrameId { get; set; }

    public string FrameStyleName { get; set; }
}

/// <summary>
/// Named Master Page template defining reusable paginated layout frames (FrameMaker-style).
/// </summary>
public sealed class MasterPageDefinition
{
    private readonly List<FlowFrameDefinition> _frames = [];

    public MasterPageDefinition(string name, float pageWidthPx, float pageHeightPx, string? headerText = null, string? footerText = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        Name = name;
        PageWidthPx = pageWidthPx;
        PageHeightPx = pageHeightPx;
        HeaderText = headerText ?? string.Empty;
        FooterText = footerText ?? string.Empty;
    }

    public string Name { get; }

    public float PageWidthPx { get; }

    public float PageHeightPx { get; }

    public string HeaderText { get; set; }

    public string FooterText { get; set; }

    public IReadOnlyList<FlowFrameDefinition> Frames => _frames;

    public FlowFrameDefinition AddFrame(string frameId, RectF bounds, string? nextFrameId = null, string frameStyleName = "PrimaryFrame")
    {
        var frame = new FlowFrameDefinition(frameId, bounds, nextFrameId, frameStyleName);
        _frames.Add(frame);
        return frame;
    }
}

/// <summary>
/// One semantic node inside a Hermjoll structured document.
/// </summary>
public sealed class DocumentNode
{
    public DocumentNode(
        ulong nodeId,
        DocumentNodeKind kind,
        string text,
        string styleName = "Body",
        byte depth = 1,
        BidiDirection baseDirection = BidiDirection.LeftToRight,
        ContentHash? linkTargetHash = null,
        string? liveVerdandiSource = null)
    {
        NodeId = nodeId;
        Kind = kind;
        Text = text ?? string.Empty;
        StyleName = styleName;
        Depth = depth;
        BaseDirection = baseDirection;
        LinkTargetHash = linkTargetHash;
        LiveVerdandiSource = liveVerdandiSource;
    }

    public ulong NodeId { get; }

    public DocumentNodeKind Kind { get; }

    public string Text { get; set; }

    public string StyleName { get; set; }

    public byte Depth { get; }

    public BidiDirection BaseDirection { get; set; }

    public ContentHash? LinkTargetHash { get; set; }

    public string? LiveVerdandiSource { get; set; }
}

/// <summary>
/// Laid-out page in Master-Page Frame-Flow mode (or single continuous page in Scrolling Box-Flow mode).
/// </summary>
public sealed record LaidOutDocumentPage(
    int PageIndex,
    string MasterPageName,
    ImmutableArray<PositionedGlyph> Glyphs,
    ImmutableArray<StructureOverlayBoxRecord> StructureBoxes,
    ImmutableArray<(string FrameId, string? NextFrameId, RectF Bounds)> FlowFrames);

/// <summary>
/// Complete dual-mode semantic document layout result with zero-reflow StructureOverlay side-table.
/// </summary>
public sealed record DocumentLayoutResult(
    DocumentLayoutMode Mode,
    ImmutableArray<LaidOutDocumentPage> Pages,
    int TotalGlyphCount,
    int TotalStructureBoxCount);

/// <summary>
/// Dual semantic document layout engine supporting Scrolling Box-Flow AND FrameMaker-style
/// Master-Page Frame-Flow over one typed semantic tree + sane single-parent StyleCatalog,
/// with direct Structure Overlay malleability and zero-reflow glyph coordinate guarantee.
/// </summary>
public sealed class DocumentEngine
{
    private readonly List<DocumentNode> _nodes = [];
    private readonly Dictionary<string, MasterPageDefinition> _masterPages = new(StringComparer.Ordinal);
    private ulong _nextNodeId = 1;

    public DocumentEngine(StyleCatalog? styleCatalog = null)
    {
        Styles = styleCatalog ?? new StyleCatalog();

        // Register a default two-column Master Page with linked FlowFrames.
        var defaultMaster = new MasterPageDefinition("TwoColumnSpread", 640f, 480f, "Hermjoll Document", "Page");
        defaultMaster.AddFrame("col-left", new RectF(24f, 40f, 284f, 400f), nextFrameId: "col-right");
        defaultMaster.AddFrame("col-right", new RectF(332f, 40f, 284f, 400f), nextFrameId: null);
        _masterPages[defaultMaster.Name] = defaultMaster;
    }

    public StyleCatalog Styles { get; }

    public IReadOnlyList<DocumentNode> Nodes => _nodes;

    public IReadOnlyDictionary<string, MasterPageDefinition> MasterPages => _masterPages;

    public DocumentNode AddNode(
        DocumentNodeKind kind,
        string text,
        string styleName = "Body",
        byte depth = 1,
        BidiDirection baseDirection = BidiDirection.LeftToRight,
        ContentHash? linkTargetHash = null,
        string? liveVerdandiSource = null)
    {
        var node = new DocumentNode(_nextNodeId++, kind, text, styleName, depth, baseDirection, linkTargetHash, liveVerdandiSource);
        _nodes.Add(node);
        return node;
    }

    public void RegisterMasterPage(MasterPageDefinition masterPage)
    {
        ArgumentNullException.ThrowIfNull(masterPage);
        _masterPages[masterPage.Name] = masterPage;
    }

    /// <summary>
    /// Direct in-place style reassignment triggered via Structure Overlay selection.
    /// </summary>
    public UxResult ReassignNodeStyle(ulong nodeId, string newStyleName)
    {
        if (!Styles.Styles.ContainsKey(newStyleName))
        {
            return UxResult.Fail(UxErrorCodes.NotFound, $"Style '{newStyleName}' not found in catalog.");
        }

        for (var i = 0; i < _nodes.Count; i++)
        {
            if (_nodes[i].NodeId == nodeId)
            {
                _nodes[i].StyleName = newStyleName;
                return UxResult.Ok();
            }
        }

        return UxResult.Fail(UxErrorCodes.NotFound, "Document node not found.");
    }

    /// <summary>
    /// Direct in-place frame link rewiring triggered via Structure Overlay selection in Master-Page mode.
    /// </summary>
    public UxResult RewireFrameLink(string masterPageName, string frameId, string? nextFrameId)
    {
        if (!_masterPages.TryGetValue(masterPageName, out var master))
        {
            return UxResult.Fail(UxErrorCodes.NotFound, "Master page not found.");
        }

        FlowFrameDefinition? target = null;
        for (var i = 0; i < master.Frames.Count; i++)
        {
            if (string.Equals(master.Frames[i].FrameId, frameId, StringComparison.Ordinal))
            {
                target = master.Frames[i];
                break;
            }
        }

        if (target is null)
        {
            return UxResult.Fail(UxErrorCodes.NotFound, "Flow frame not found.");
        }

        target.NextFrameId = nextFrameId;
        return UxResult.Ok();
    }

    /// <summary>
    /// Lays out the document in either Scrolling Box-Flow or Master-Page Frame-Flow mode.
    /// Toggling <paramref name="structureOverlayActive"/> NEVER changes any glyph (x, y) position!
    /// </summary>
    public DocumentLayoutResult Layout(
        HvgfFont font,
        DocumentLayoutMode mode,
        float viewportWidthPx = 420f,
        string masterPageName = "TwoColumnSpread",
        bool structureOverlayActive = false)
    {
        ArgumentNullException.ThrowIfNull(font);
        _ = structureOverlayActive;

        return mode == DocumentLayoutMode.MasterPageFrameFlow
            ? LayoutMasterPageFrameFlow(font, masterPageName)
            : LayoutScrollingBoxFlow(font, viewportWidthPx);
    }

    private DocumentLayoutResult LayoutScrollingBoxFlow(HvgfFont font, float viewportWidthPx)
    {
        var glyphs = ImmutableArray.CreateBuilder<PositionedGlyph>();
        var boxes = ImmutableArray.CreateBuilder<StructureOverlayBoxRecord>(_nodes.Count);
        var cursorY = 12f;

        for (var i = 0; i < _nodes.Count; i++)
        {
            var node = _nodes[i];
            var style = Styles.Resolve(node.StyleName);
            cursorY += style.MarginTopPx;
            var blockX = 12f + style.IndentLeftPx;
            var availW = MathF.Max(40f, viewportWidthPx - blockX - 12f);

            var layout = HvgfTextLayoutEngine.LayoutSemanticBlocks(
                font,
                [new SemanticTextBlock(node.Text, (ushort)node.Kind, node.Depth, $"{node.Kind}:{style.Name}", node.BaseDirection)],
                blockX,
                cursorY,
                availW,
                style.FontSizePx);

            glyphs.AddRange(layout.Glyphs);
            boxes.AddRange(layout.StructureBoxes);
            cursorY += layout.TotalHeight + style.MarginBottomPx;
        }

        var page = new LaidOutDocumentPage(
            0,
            "ScrollingBoxFlow",
            glyphs.ToImmutable(),
            boxes.ToImmutable(),
            []);

        return new DocumentLayoutResult(
            DocumentLayoutMode.ScrollingBoxFlow,
            [page],
            page.Glyphs.Length,
            page.StructureBoxes.Length);
    }

    private DocumentLayoutResult LayoutMasterPageFrameFlow(HvgfFont font, string masterPageName)
    {
        if (!_masterPages.TryGetValue(masterPageName, out var master) || master.Frames.Count == 0)
        {
            master = _masterPages.Values.First();
        }

        // Follow linked FlowFrame chain starting from frame 0.
        var orderedFrames = BuildLinkedFrameOrder(master);
        var pages = ImmutableArray.CreateBuilder<LaidOutDocumentPage>();

        var pageIdx = 0;
        var frameIdx = 0;
        var frameY = orderedFrames[0].Bounds.Y;
        var pageGlyphs = ImmutableArray.CreateBuilder<PositionedGlyph>();
        var pageBoxes = ImmutableArray.CreateBuilder<StructureOverlayBoxRecord>();

        var frameDescriptors = orderedFrames
            .Select(static f => (f.FrameId, f.NextFrameId, f.Bounds))
            .ToImmutableArray();

        for (var i = 0; i < _nodes.Count; i++)
        {
            var node = _nodes[i];
            var style = Styles.Resolve(node.StyleName);
            var frame = orderedFrames[frameIdx];
            var blockW = MathF.Max(40f, frame.Bounds.Width - style.IndentLeftPx);

            // Compute height needed for this node in the active frame.
            var preview = HvgfTextLayoutEngine.LayoutSemanticBlocks(
                font,
                [new SemanticTextBlock(node.Text, (ushort)node.Kind, node.Depth, $"{node.Kind}:{style.Name}@{frame.FrameId}", node.BaseDirection)],
                frame.Bounds.X + style.IndentLeftPx,
                frameY + style.MarginTopPx,
                blockW,
                style.FontSizePx);

            // Flow across linked frames, and when the last frame on the page fills, turn to a new page!
            if (frameY + style.MarginTopPx + preview.TotalHeight > frame.Bounds.Bottom &&
                frameY > frame.Bounds.Y + 1f)
            {
                frameIdx++;
                if (frameIdx >= orderedFrames.Count)
                {
                    pages.Add(new LaidOutDocumentPage(
                        pageIdx++,
                        master.Name,
                        pageGlyphs.ToImmutable(),
                        pageBoxes.ToImmutable(),
                        frameDescriptors));
                    pageGlyphs = ImmutableArray.CreateBuilder<PositionedGlyph>();
                    pageBoxes = ImmutableArray.CreateBuilder<StructureOverlayBoxRecord>();
                    frameIdx = 0;
                }

                frame = orderedFrames[frameIdx];
                frameY = frame.Bounds.Y;
                blockW = MathF.Max(40f, frame.Bounds.Width - style.IndentLeftPx);

                preview = HvgfTextLayoutEngine.LayoutSemanticBlocks(
                    font,
                    [new SemanticTextBlock(node.Text, (ushort)node.Kind, node.Depth, $"{node.Kind}:{style.Name}@{frame.FrameId}", node.BaseDirection)],
                    frame.Bounds.X + style.IndentLeftPx,
                    frameY + style.MarginTopPx,
                    blockW,
                    style.FontSizePx);
            }

            pageGlyphs.AddRange(preview.Glyphs);
            pageBoxes.AddRange(preview.StructureBoxes);
            frameY += style.MarginTopPx + preview.TotalHeight + style.MarginBottomPx;
        }

        pages.Add(new LaidOutDocumentPage(
            pageIdx,
            master.Name,
            pageGlyphs.ToImmutable(),
            pageBoxes.ToImmutable(),
            frameDescriptors));

        var builtPages = pages.ToImmutable();
        var totalGlyphs = 0;
        var totalBoxes = 0;
        for (var p = 0; p < builtPages.Length; p++)
        {
            totalGlyphs += builtPages[p].Glyphs.Length;
            totalBoxes += builtPages[p].StructureBoxes.Length;
        }

        return new DocumentLayoutResult(DocumentLayoutMode.MasterPageFrameFlow, builtPages, totalGlyphs, totalBoxes);
    }

    private static List<FlowFrameDefinition> BuildLinkedFrameOrder(MasterPageDefinition master)
    {
        var byId = new Dictionary<string, FlowFrameDefinition>(StringComparer.Ordinal);
        for (var i = 0; i < master.Frames.Count; i++)
        {
            byId[master.Frames[i].FrameId] = master.Frames[i];
        }

        var ordered = new List<FlowFrameDefinition>(master.Frames.Count);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var cur = master.Frames[0];
        while (cur is not null && visited.Add(cur.FrameId))
        {
            ordered.Add(cur);
            cur = cur.NextFrameId is not null && byId.TryGetValue(cur.NextFrameId, out var next) ? next : null;
        }

        for (var i = 0; i < master.Frames.Count; i++)
        {
            if (visited.Add(master.Frames[i].FrameId))
            {
                ordered.Add(master.Frames[i]);
            }
        }

        return ordered;
    }
}

/// <summary>
/// Execution outcome for an embedded Document LiveCodeBlock actor.
/// </summary>
public sealed record LiveCodeBlockRunResult(
    bool Succeeded,
    bool FrozenForDebug,
    ushort ErrorCode,
    ulong StepsExecuted,
    string DiagnosticMessage,
    ReadOnlyMemory<byte> OutputSurfaceCommands);

/// <summary>
/// Strictly isolated embedded Document LiveCodeBlock sandbox (SPEC-UX-LIVE-CODING Section 1 &amp; Negative Controls).
/// Holds ZERO ambient viewer capabilities (empty initial CapabilityTable) and enforces a hard compute BudgetSlice.
/// Exhausting its BudgetSlice pauses cleanly in FreezeForDebug with a Notification Drawer diagnostic
/// without ever freezing the parent viewer compartment or Gallery compositor!
/// </summary>
public sealed class SandboxedLiveCodeBlock
{
    public SandboxedLiveCodeBlock(
        ulong blockId,
        ulong parentCompartmentId,
        string verdandiSource,
        BudgetSlice budgetSlice)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(verdandiSource);
        BlockId = blockId;
        ParentCompartmentId = parentCompartmentId;
        VerdandiSource = verdandiSource;
        Budget = budgetSlice;
        // Strictly empty initial capability table: ZERO ambient viewer capabilities!
        Capabilities = new CapabilityTable();
    }

    public ulong BlockId { get; }

    public ulong ParentCompartmentId { get; }

    public string VerdandiSource { get; set; }

    public BudgetSlice Budget { get; }

    public CapabilityTable Capabilities { get; }

    public CompartmentState State { get; private set; } = CompartmentState.Running;

    public string? LastDiagnostic { get; private set; }

    /// <summary>
    /// Attempts to invoke a capability handle from inside Document Code.
    /// Accessing any parent viewer handle absent from this empty sandbox table fails closed!
    /// </summary>
    public CapResult<(ReadOnlyMemory<byte> Payload, uint? ReturnedCapHandle)> TryInvokeCapability(
        uint handle,
        CapPermissions requiredPerms,
        ulong clockTicks)
    {
        var inspect = Capabilities.InspectCap(handle);
        if (!inspect.Succeeded)
        {
            return CapResult.Fail<(ReadOnlyMemory<byte>, uint?)>(CapErrorCodes.PermissionDenied);
        }

        return Capabilities.AuthorizeAndInvoke(handle, requiredPerms, new CaveatEvaluationContext(clockTicks));
    }

    /// <summary>
    /// Runs the embedded live code snippet strictly within its bounded <see cref="Budget"/> step limit.
    /// If the snippet requests/consumes more steps than <c>Budget.StepsPerEpoch</c> (e.g. infinite loop),
    /// pauses cleanly in <see cref="CompartmentState.FrozenFault"/> (<c>FreezeForDebug</c>) and emits a
    /// Notification Drawer diagnostic onto <paramref name="parentCompartment"/> without disturbing the parent!
    /// </summary>
    public LiveCodeBlockRunResult ExecuteBounded(
        ulong simulatedWorkSteps,
        CompartmentNode? parentCompartment = null,
        ulong clockTicks = 0)
    {
        // Fail closed while paused in FreezeForDebug until ResumeFromDebug() is explicitly called!
        if (State == CompartmentState.FrozenFault)
        {
            return new LiveCodeBlockRunResult(
                Succeeded: false,
                FrozenForDebug: true,
                ErrorCode: UxErrorCodes.ContractViolation,
                StepsExecuted: 0,
                DiagnosticMessage: LastDiagnostic ?? $"Document LiveCodeBlock {BlockId} is paused in FreezeForDebug.",
                OutputSurfaceCommands: ReadOnlyMemory<byte>.Empty);
        }

        var maxSteps = Budget.StepsPerEpoch;
        if (simulatedWorkSteps > maxSteps)
        {
            State = CompartmentState.FrozenFault;
            LastDiagnostic = $"Document LiveCodeBlock {BlockId} exhausted BudgetSlice ({maxSteps} steps) and paused in FreezeForDebug.";
            parentCompartment?.PushNotification(
                new NotificationAlert(
                    BlockId,
                    "FreezeForDebug",
                    "Embedded Document Code Paused",
                    LastDiagnostic,
                    clockTicks,
                    RequiresAction: true),
                AttentionUrgency.ActionRequired);

            return new LiveCodeBlockRunResult(
                Succeeded: false,
                FrozenForDebug: true,
                ErrorCode: UxErrorCodes.BudgetExhausted,
                StepsExecuted: maxSteps,
                DiagnosticMessage: LastDiagnostic,
                OutputSurfaceCommands: ReadOnlyMemory<byte>.Empty);
        }

        State = CompartmentState.Running;
        LastDiagnostic = null;

        // Emit bounded local clipped 2D draw command representing the live diagram output.
        var builder = new SurfaceCommandBuilder();
        builder.FillRect(4f, 4f, 120f, 64f, 2f, 0xFF2B6CB0);
        return new LiveCodeBlockRunResult(
            Succeeded: true,
            FrozenForDebug: false,
            ErrorCode: UxErrorCodes.None,
            StepsExecuted: simulatedWorkSteps,
            DiagnosticMessage: "OK",
            OutputSurfaceCommands: builder.ToArray());
    }

    public void ResumeFromDebug()
    {
        if (State is CompartmentState.Frozen or CompartmentState.FrozenFault)
        {
            State = CompartmentState.Running;
        }
    }
}
