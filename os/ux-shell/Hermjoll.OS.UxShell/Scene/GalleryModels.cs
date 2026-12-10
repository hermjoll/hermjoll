using System.Collections.Immutable;
using Hermjoll.Network.CacheEngine.Transport;
using Hermjoll.OS.IdentityPayments.Identity;
using Hermjoll.OS.IdentityPayments.Payments;
using Hermjoll.OS.Microkernel.Capabilities;
using Laeradr.Isa.Model;
using Laeradr.Peripherals.Bus;
using Laeradr.Simulator.Observability;

namespace Hermjoll.OS.UxShell.Scene;

/// <summary>
/// Standardized UX shell error codes mapping cleanly onto hardware, capability, and identity error spaces.
/// </summary>
public static class UxErrorCodes
{
    public const ushort None = 0x0000;
    public const ushort ContractViolation = HardwareErrorCodes.ContractViolation;
    public const ushort InvalidArgument = HardwareErrorCodes.InvalidArgument;
    public const ushort PermissionDenied = CapErrorCodes.PermissionDenied;
    public const ushort Revoked = CapErrorCodes.Revoked;
    public const ushort NonDelegatable = CapErrorCodes.NonDelegatable;
    public const ushort VaultLocked = IdentityErrorCodes.VaultLocked;
    public const ushort SlotOverlap = 0x8400;
    public const ushort NotFound = 0x8401;
    public const ushort InputLocked = 0x8402;
    public const ushort PersonaFilteredOut = 0x8403;
    public const ushort NonceReplayedOrExpired = 0x8404;
    public const ushort BudgetExhausted = PaymentErrorCodes.BudgetExhausted;
    public const ushort ConfirmationRequired = PaymentErrorCodes.ConfirmationRequired;
    public const ushort IntroductionRequired = IdentityErrorCodes.IntroductionRequired;
}

/// <summary>
/// Allocation-free result for UX shell operations returning no payload.
/// </summary>
public readonly record struct UxResult(bool Succeeded, ushort ErrorCode, string? Message = null)
{
    public static UxResult Ok() => new(true, UxErrorCodes.None, null);

    public static UxResult Fail(ushort errorCode, string? message = null) => new(false, errorCode, message);

    public static UxResult<T> Ok<T>(T value) => new(true, UxErrorCodes.None, value, null);

    public static UxResult<T> Fail<T>(ushort errorCode, string? message = null) => new(false, errorCode, default, message);
}

/// <summary>
/// Allocation-free result for UX shell operations returning a typed value.
/// </summary>
public readonly record struct UxResult<T>(bool Succeeded, ushort ErrorCode, T? Value, string? Message = null);

/// <summary>
/// Multi-device projection profile operating over the exact same persisted GalleryState.
/// </summary>
public enum DeviceProfile
{
    Desktop = 0,
    ArPassThrough = 1,
    Phone = 2,
}

/// <summary>
/// Four strictly ordered Z-depth layers (Back -> Front, SPEC-UX-SPATIAL-WORKSPACES Section 3).
/// </summary>
public enum ZLayer
{
    RealWorldAnchorLayer = 0,
    GalleryCylinderLayer = 1,
    TransientSheetLayer = 2,
    ViewportHudLayer = 3,
}

/// <summary>
/// Universal companion sheet kinds rendered on Layer 2 without bumping Layer 1 slots.
/// </summary>
public enum CompanionSheetKind
{
    Notes = 0,
    Log = 1,
    Code = 2,
    History = 3,
    ForkMerge = 4,
    SystemLog = 5,
}

/// <summary>
/// Side docking preference for beside-parent Notes sheets or modal overlays.
/// </summary>
public enum SheetDockPlacement
{
    OverParent = 0,
    BesideRight = 1,
    BesideLeft = 2,
}

/// <summary>
/// Multi-machine execution &amp; migration state for a compartment in a Gallery.
/// </summary>
public enum MigrationTransitState
{
    Local = 0,
    RemoteNetworked = 1,
    MigratingInTransit = 2,
}

/// <summary>
/// Attention glow urgency level signaled by a compartment without stealing keyboard focus.
/// </summary>
public enum AttentionUrgency
{
    None = 0,
    Ambient = 1,
    ActionRequired = 2,
}

/// <summary>
/// Built-in decoupled theme presets (SPEC-UX-PRINCIPLES Section 5).
/// </summary>
public enum ThemeKind
{
    LightAtelier = 0,
    DarkDrafting = 1,
    HighContrast = 2,
}

/// <summary>
/// Versioned theme token set owned by the compositor, decoupling visual styling from layout semantics.
/// </summary>
public sealed record ThemeTokenSet(
    uint Version,
    ThemeKind Kind,
    uint BackdropRgba,
    uint ChromeSurfaceRgba,
    uint ChromeBevelLightRgba,
    uint ChromeBevelDarkRgba,
    uint ContentWellRgba,
    uint CodeWellRgba,
    uint PrimaryTextRgba,
    uint SecondaryTextRgba,
    uint AccentRgba,
    uint AttentionGlowRgba,
    uint BorderRgba,
    uint TactileButtonRgba,
    uint TactileButtonHoverRgba,
    uint TactileButtonPressedRgba,
    uint IdleVeilRgba,
    uint TransitVeilRgba,
    float FrameBorderWidthPx,
    bool IsWcaGaaaHighContrast)
{
    public static ThemeTokenSet LightAtelier { get; } = new(
        Version: 1,
        Kind: ThemeKind.LightAtelier,
        BackdropRgba: 0xFFECE9E2,
        ChromeSurfaceRgba: 0xFFE3DED4,
        ChromeBevelLightRgba: 0xFFF7F5F0,
        ChromeBevelDarkRgba: 0xFFB5AEA1,
        ContentWellRgba: 0xFFFDFCF9,
        CodeWellRgba: 0xFF1F242D,
        PrimaryTextRgba: 0xFF1E1D1B,
        SecondaryTextRgba: 0xFF5A564E,
        AccentRgba: 0xFF2B6CB0,
        AttentionGlowRgba: 0xFFD97706,
        BorderRgba: 0xFF9C9588,
        TactileButtonRgba: 0xFFEDEAE2,
        TactileButtonHoverRgba: 0xFFF6F4EE,
        TactileButtonPressedRgba: 0xFFD5CFC2,
        IdleVeilRgba: 0x88DCD9D0,
        TransitVeilRgba: 0x99C4CDD6,
        FrameBorderWidthPx: 1.5f,
        IsWcaGaaaHighContrast: false);

    public static ThemeTokenSet DarkDrafting { get; } = new(
        Version: 1,
        Kind: ThemeKind.DarkDrafting,
        BackdropRgba: 0xFF12151B,
        ChromeSurfaceRgba: 0xFF222731,
        ChromeBevelLightRgba: 0xFF394150,
        ChromeBevelDarkRgba: 0xFF0E1117,
        ContentWellRgba: 0xFF191D26,
        CodeWellRgba: 0xFF13171F,
        PrimaryTextRgba: 0xFFF2F4F8,
        SecondaryTextRgba: 0xFFA5B0C2,
        AccentRgba: 0xFF5EA1F2,
        AttentionGlowRgba: 0xFFF59E0B,
        BorderRgba: 0xFF475166,
        TactileButtonRgba: 0xFF2C3340,
        TactileButtonHoverRgba: 0xFF384152,
        TactileButtonPressedRgba: 0xFF1D222B,
        IdleVeilRgba: 0x8810141C,
        TransitVeilRgba: 0x991C2B3A,
        FrameBorderWidthPx: 1.5f,
        IsWcaGaaaHighContrast: false);

    public static ThemeTokenSet HighContrast { get; } = new(
        Version: 1,
        Kind: ThemeKind.HighContrast,
        BackdropRgba: 0xFF000000,
        ChromeSurfaceRgba: 0xFF0B0B0B,
        ChromeBevelLightRgba: 0xFFFFFFFF,
        ChromeBevelDarkRgba: 0xFF707070,
        ContentWellRgba: 0xFF000000,
        CodeWellRgba: 0xFF000000,
        PrimaryTextRgba: 0xFFFFFFFF,
        SecondaryTextRgba: 0xFFE6E6E6,
        AccentRgba: 0xFF00E5FF,
        AttentionGlowRgba: 0xFFFFEA00,
        BorderRgba: 0xFFFFFFFF,
        TactileButtonRgba: 0xFF181818,
        TactileButtonHoverRgba: 0xFF2C2C2C,
        TactileButtonPressedRgba: 0xFF444444,
        IdleVeilRgba: 0xA0000000,
        TransitVeilRgba: 0xA0002244,
        FrameBorderWidthPx: 3.0f,
        IsWcaGaaaHighContrast: true);

    public static ThemeTokenSet ForKind(ThemeKind kind) => kind switch
    {
        ThemeKind.DarkDrafting => DarkDrafting,
        ThemeKind.HighContrast => HighContrast,
        _ => LightAtelier,
    };
}

/// <summary>
/// Persisted per-user accessibility settings (SPEC-UX-INTERACTION-GRAMMAR Section 7).
/// </summary>
public sealed record AccessibilitySettings
{
    public const float MinTextScale = 0.75f;
    public const float MaxTextScale = 2.50f;

    public AccessibilitySettings(
        float textScale = 1.0f,
        bool highContrast = false,
        bool reducedMotion = false,
        bool enableSpatialAudioAttentionCue = true)
    {
        TextScale = Math.Clamp(float.IsFinite(textScale) ? textScale : 1.0f, MinTextScale, MaxTextScale);
        HighContrast = highContrast;
        ReducedMotion = reducedMotion;
        EnableSpatialAudioAttentionCue = enableSpatialAudioAttentionCue;
    }

    public float TextScale { get; init; }

    public bool HighContrast { get; init; }

    public bool ReducedMotion { get; init; }

    public bool EnableSpatialAudioAttentionCue { get; init; }
}

/// <summary>
/// Deterministic 3D vector for scene graph, raycast, and spatial audio math.
/// </summary>
public readonly record struct Vec3(float X, float Y, float Z)
{
    public static Vec3 Zero => new(0f, 0f, 0f);

    public static Vec3 UnitY => new(0f, 1f, 0f);

    public static Vec3 ForwardNegZ => new(0f, 0f, -1f);

    public float LengthSquared() => (X * X) + (Y * Y) + (Z * Z);

    public float Length() => MathF.Sqrt(LengthSquared());

    public Vec3 Normalized()
    {
        var len = Length();
        if (len <= 1e-7f || !float.IsFinite(len))
        {
            return Zero;
        }

        var inv = 1f / len;
        return new Vec3(X * inv, Y * inv, Z * inv);
    }

    public static Vec3 Add(Vec3 a, Vec3 b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);

    public static Vec3 Subtract(Vec3 a, Vec3 b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);

    public static Vec3 Scale(Vec3 v, float s) => new(v.X * s, v.Y * s, v.Z * s);

    public static float Dot(Vec3 a, Vec3 b) => (a.X * b.X) + (a.Y * b.Y) + (a.Z * b.Z);

    public static Vec3 Cross(Vec3 a, Vec3 b) => new(
        (a.Y * b.Z) - (a.Z * b.Y),
        (a.Z * b.X) - (a.X * b.Z),
        (a.X * b.Y) - (a.Y * b.X));
}

/// <summary>
/// 3D ray O + t * D used by the unified InputRouter across Desktop, Touch, and AR.
/// </summary>
public readonly record struct Ray3(Vec3 Origin, Vec3 Direction)
{
    public Vec3 PointAt(float t) => new(
        Origin.X + (Direction.X * t),
        Origin.Y + (Direction.Y * t),
        Origin.Z + (Direction.Z * t));
}

/// <summary>
/// Axis-aligned 2D rectangle in float pixels or normalized coordinates.
/// </summary>
public readonly record struct RectF(float X, float Y, float Width, float Height)
{
    public float Right => X + Width;

    public float Bottom => Y + Height;

    public bool IsEmpty => Width <= 0f || Height <= 0f;

    public bool Contains(float px, float py) =>
        px >= X && px <= Right && py >= Y && py <= Bottom;

    public RectF Intersect(RectF other)
    {
        var x1 = MathF.Max(X, other.X);
        var y1 = MathF.Max(Y, other.Y);
        var x2 = MathF.Min(Right, other.Right);
        var y2 = MathF.Min(Bottom, other.Bottom);
        return x2 > x1 && y2 > y1
            ? new RectF(x1, y1, x2 - x1, y2 - y1)
            : new RectF(x1, y1, 0f, 0f);
    }

    public RectF Union(RectF other)
    {
        if (IsEmpty)
        {
            return other;
        }

        if (other.IsEmpty)
        {
            return this;
        }

        var x1 = MathF.Min(X, other.X);
        var y1 = MathF.Min(Y, other.Y);
        var x2 = MathF.Max(Right, other.Right);
        var y2 = MathF.Max(Bottom, other.Bottom);
        return new RectF(x1, y1, x2 - x1, y2 - y1);
    }
}

/// <summary>
/// Persistent sparse slot coordinate on the curved multi-row Gallery cylinder.
/// Enforces pairwise non-overlap: Area(slot_i ∩ slot_j) == 0 for all i != j.
/// </summary>
public readonly record struct GallerySlot(int Row, int ColIndex, int ColSpan = 1, int RowSpan = 1)
{
    public bool IsValid(int rowCount) =>
        rowCount is >= 3 and <= 4 &&
        Row >= 0 &&
        RowSpan >= 1 &&
        RowSpan <= 2 &&
        Row + RowSpan <= rowCount &&
        ColSpan >= 1 &&
        ColSpan <= 4;

    public int ColEndExclusive => ColIndex + ColSpan;

    public int RowEndExclusive => Row + RowSpan;

    public int IntersectionArea(GallerySlot other)
    {
        var overlapCols = Math.Min(ColEndExclusive, other.ColEndExclusive) - Math.Max(ColIndex, other.ColIndex);
        if (overlapCols <= 0)
        {
            return 0;
        }

        var overlapRows = Math.Min(RowEndExclusive, other.RowEndExclusive) - Math.Max(Row, other.Row);
        return overlapRows > 0 ? overlapCols * overlapRows : 0;
    }

    public bool Overlaps(GallerySlot other) => IntersectionArea(other) > 0;
}

/// <summary>
/// Asynchronous alert displayed inside a compartment's sliding Notification Drawer without stealing focus.
/// </summary>
public sealed record NotificationAlert(
    ulong AlertId,
    string Kind,
    string Title,
    string Message,
    ulong CreatedAtTicks,
    bool RequiresAction,
    PriceQuote? PendingQuote = null,
    ContentHash? RelatedHash = null);

/// <summary>
/// Semantic kind of an interactive 2D control region exposed inside a 3D compartment's
/// Compositor Chrome header or Content Well.
/// </summary>
public enum CompartmentControlKind
{
    None = 0,
    Button = 1,
    Tab = 2,
    Toggle = 3,
    TextField = 4,
    ChromePersonaBadge = 5,
    ChromeNotesTrigger = 6,
    ChromeLogTrigger = 7,
    ChromeCodeTrigger = 8,
    ChromeHistoryTrigger = 9,
}

/// <summary>
/// Declarative local-coordinate interactive control region registered by a compartment app
/// (or synthesized for unspoofable Compositor Chrome header triggers).
/// </summary>
public readonly record struct CompartmentControlRegion(
    string ControlId,
    CompartmentControlKind Kind,
    RectF LocalBounds,
    string Label,
    string? Payload = null);

/// <summary>
/// Computed canonical Compositor Chrome header pill layout shared between <c>GalleryCompositor</c>
/// (rendering) and <c>InputRouter.HitTestCompartmentControl</c> (hit-testing) for guaranteed 1:1 parity.
/// </summary>
public readonly record struct ChromeHeaderMetrics(
    int TextureWidth,
    int TextureHeight,
    int HeaderHeight,
    bool FullLabels,
    bool CompactLabels,
    RectF PersonaBadge,
    bool HasNotes,
    RectF NotesPill,
    bool HasLog,
    RectF LogPill,
    bool HasCode,
    RectF CodePill,
    bool HasHistory,
    RectF HistoryPill);

/// <summary>
/// Single canonical geometry source of truth for unspoofable Compositor Chrome header bounds and
/// surface texture clamping across renderer and input hit-testing.
/// </summary>
public static class CompartmentChromeLayout
{
    public const int DefaultHeaderHeightPx = 22;
    public const int MinTextureWidthPx = 64;
    public const int MaxTextureWidthPx = 640;
    public const int MinTextureHeightPx = 48;
    public const int MaxTextureHeightPx = 640;

    public static (int TexWidth, int TexHeight) ComputeClampedTextureSize(int surfaceWidthPx, int surfaceHeightPx) =>
        (Math.Clamp(surfaceWidthPx, MinTextureWidthPx, MaxTextureWidthPx),
         Math.Clamp(surfaceHeightPx, MinTextureHeightPx, MaxTextureHeightPx));

    public static ChromeHeaderMetrics ComputeHeaderMetrics(int texWidth, int texHeight, int headerHeight = DefaultHeaderHeightPx)
    {
        var fullLabels = texWidth >= 260;
        var compactLabels = !fullLabels && texWidth >= 120;
        var pillH = MathF.Max(8f, headerHeight - 8f);
        var pillY = 4f;
        var personaBadge = new RectF(7f, pillY, 18f, pillH);

        RectF notes = default, log = default, code = default, history = default;
        bool hasNotes = false, hasLog = false, hasCode = false, hasHistory = false;

        var cursorRight = texWidth - 8f;
        for (var idx = 3; idx >= 0; idx--)
        {
            var pillW = fullLabels
                ? (idx switch { 0 => 38f, 1 => 28f, 2 => 34f, _ => 44f })
                : 15f;
            var bx = cursorRight - pillW;
            if (bx <= 30f)
            {
                break;
            }

            var rect = new RectF(bx, pillY, pillW, pillH);
            switch (idx)
            {
                case 0:
                    notes = rect;
                    hasNotes = true;
                    break;
                case 1:
                    log = rect;
                    hasLog = true;
                    break;
                case 2:
                    code = rect;
                    hasCode = true;
                    break;
                default:
                    history = rect;
                    hasHistory = true;
                    break;
            }

            cursorRight = bx - 4f;
        }

        return new ChromeHeaderMetrics(
            texWidth,
            texHeight,
            headerHeight,
            fullLabels,
            compactLabels,
            personaBadge,
            hasNotes,
            notes,
            hasLog,
            log,
            hasCode,
            code,
            hasHistory,
            history);
    }
}

/// <summary>
/// Browser-style tab hosted inside a compartment viewer (e.g., Journal / Hypertext Mesh).
/// </summary>
public sealed class CompartmentTab
{
    private readonly List<ContentHash> _backHistory = [];
    private readonly List<ContentHash> _forwardHistory = [];

    public CompartmentTab(ulong tabId, string title, ContentHash currentTarget)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        TabId = tabId;
        Title = title;
        CurrentTarget = currentTarget;
    }

    public ulong TabId { get; }

    public string Title { get; set; }

    public ContentHash CurrentTarget { get; private set; }

    public IReadOnlyList<ContentHash> BackHistory => _backHistory;

    public IReadOnlyList<ContentHash> ForwardHistory => _forwardHistory;

    public void NavigateInPlace(string newTitle, ContentHash targetHash)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(newTitle);
        _backHistory.Add(CurrentTarget);
        _forwardHistory.Clear();
        Title = newTitle;
        CurrentTarget = targetHash;
    }

    public bool TryGoBack()
    {
        if (_backHistory.Count == 0)
        {
            return false;
        }

        _forwardHistory.Add(CurrentTarget);
        CurrentTarget = _backHistory[^1];
        _backHistory.RemoveAt(_backHistory.Count - 1);
        return true;
    }

    public bool TryGoForward()
    {
        if (_forwardHistory.Count == 0)
        {
            return false;
        }

        _backHistory.Add(CurrentTarget);
        CurrentTarget = _forwardHistory[^1];
        _forwardHistory.RemoveAt(_forwardHistory.Count - 1);
        return true;
    }

    public CompartmentTab DeepClone()
    {
        var clone = new CompartmentTab(TabId, Title, CurrentTarget);
        clone._backHistory.AddRange(_backHistory);
        clone._forwardHistory.AddRange(_forwardHistory);
        return clone;
    }
}

/// <summary>
/// Layer 1 primary compartment viewer node mounted on a sparse slot of the Gallery cylinder.
/// </summary>
public sealed class CompartmentNode
{
    private readonly List<CompartmentTab> _tabs = [];
    private readonly List<NotificationAlert> _notifications = [];
    private readonly List<string> _privateNotes = [];
    private ImmutableArray<CompartmentControlRegion> _interactiveControls = [];

    public CompartmentNode(
        ulong compartmentId,
        string title,
        PrincipalId owningPersonaId,
        PrincipalId owningDomainId,
        GallerySlot slot,
        string appKind = "hermjoll/utility/generic",
        int surfaceWidthPx = 420,
        int surfaceHeightPx = 280)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(surfaceWidthPx);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(surfaceHeightPx);

        CompartmentId = compartmentId;
        Title = title;
        OwningPersonaId = owningPersonaId;
        OwningDomainId = owningDomainId;
        Slot = slot;
        RememberedSlot = slot;
        AppKind = appKind;
        SurfaceWidthPx = surfaceWidthPx;
        SurfaceHeightPx = surfaceHeightPx;
    }

    public ulong CompartmentId { get; }

    public string Title { get; set; }

    public string AppKind { get; set; }

    public PrincipalId OwningPersonaId { get; set; }

    public PrincipalId OwningDomainId { get; set; }

    public GallerySlot Slot { get; internal set; }

    /// <summary>
    /// The exact sparse slot remembered for this compartment (restored during drag snap-back).
    /// </summary>
    public GallerySlot RememberedSlot { get; internal set; }

    public int SurfaceWidthPx { get; set; }

    public int SurfaceHeightPx { get; set; }

    public ulong SurfaceRevision { get; set; }

    public ReadOnlyMemory<byte> SurfaceCommandBytes { get; set; } = ReadOnlyMemory<byte>.Empty;

    public BufferCap? PixelSurfaceCap { get; set; }

    public uint PixelSurfaceStrideBytes { get; set; }

    public bool NotificationDrawerOpen { get; set; }

    public AttentionUrgency AttentionUrgency { get; set; }

    public uint AttentionGlowOverrideRgba { get; set; }

    public bool IsIdleGrayedOut { get; set; }

    public MigrationTransitState MigrationState { get; set; } = MigrationTransitState.Local;

    public NodeId? RemoteHostNodeId { get; set; }

    public bool IsPinnedToHost { get; set; }

    public uint? AudioInputNodeId { get; set; }

    public uint? AudioDestinationNodeId { get; set; }

    public bool IsAudioPinned { get; set; }

    public bool StereoBypassRequested { get; set; }

    public bool LastAudioMutedState { get; internal set; }

    public ContentHash CodeBundleHash { get; set; }

    public PrincipalId UpstreamPublisherPersonaId { get; set; }

    public bool IsContentRemotePublished { get; set; }

    public PrincipalId ContentCreatorPersonaId { get; set; }

    public int ActiveTabIndex { get; set; }

    /// <summary>
    /// Declarative local-coordinate interactive controls exposed inside this compartment's Content Well
    /// in paint order (hit-tested in reverse paint order so topmost control wins).
    /// </summary>
    public ImmutableArray<CompartmentControlRegion> InteractiveControls
    {
        get => _interactiveControls;
        set => _interactiveControls = value.IsDefault ? [] : value;
    }

    public IReadOnlyList<CompartmentTab> Tabs => _tabs;

    public IReadOnlyList<NotificationAlert> Notifications => _notifications;

    public IReadOnlyList<string> PrivateNotes => _privateNotes;

    public CompartmentTab AddTab(ulong tabId, string title, ContentHash targetHash, bool activate = true)
    {
        var tab = new CompartmentTab(tabId, title, targetHash);
        _tabs.Add(tab);
        if (activate)
        {
            ActiveTabIndex = _tabs.Count - 1;
        }

        return tab;
    }

    public bool SelectTab(int index)
    {
        if (index < 0 || index >= _tabs.Count)
        {
            return false;
        }

        ActiveTabIndex = index;
        return true;
    }

    public void PushNotification(NotificationAlert alert, AttentionUrgency urgency = AttentionUrgency.ActionRequired)
    {
        ArgumentNullException.ThrowIfNull(alert);
        _notifications.Add(alert);
        NotificationDrawerOpen = true;
        if (urgency > AttentionUrgency)
        {
            AttentionUrgency = urgency;
        }
    }

    public void DismissNotifications()
    {
        _notifications.Clear();
        NotificationDrawerOpen = false;
        AttentionUrgency = AttentionUrgency.None;
    }

    public void AddPrivateNote(string noteText)
    {
        ArgumentNullException.ThrowIfNull(noteText);
        _privateNotes.Add(noteText);
    }

    public CompartmentNode DeepClone()
    {
        var clone = new CompartmentNode(
            CompartmentId,
            Title,
            OwningPersonaId,
            OwningDomainId,
            Slot,
            AppKind,
            SurfaceWidthPx,
            SurfaceHeightPx)
        {
            RememberedSlot = RememberedSlot,
            SurfaceRevision = SurfaceRevision,
            SurfaceCommandBytes = SurfaceCommandBytes.IsEmpty ? ReadOnlyMemory<byte>.Empty : SurfaceCommandBytes.ToArray(),
            PixelSurfaceCap = PixelSurfaceCap,
            PixelSurfaceStrideBytes = PixelSurfaceStrideBytes,
            NotificationDrawerOpen = NotificationDrawerOpen,
            AttentionUrgency = AttentionUrgency,
            AttentionGlowOverrideRgba = AttentionGlowOverrideRgba,
            IsIdleGrayedOut = IsIdleGrayedOut,
            MigrationState = MigrationState,
            RemoteHostNodeId = RemoteHostNodeId,
            IsPinnedToHost = IsPinnedToHost,
            AudioInputNodeId = AudioInputNodeId,
            AudioDestinationNodeId = AudioDestinationNodeId,
            IsAudioPinned = IsAudioPinned,
            StereoBypassRequested = StereoBypassRequested,
            LastAudioMutedState = LastAudioMutedState,
            CodeBundleHash = CodeBundleHash,
            UpstreamPublisherPersonaId = UpstreamPublisherPersonaId,
            IsContentRemotePublished = IsContentRemotePublished,
            ContentCreatorPersonaId = ContentCreatorPersonaId,
            ActiveTabIndex = ActiveTabIndex,
            InteractiveControls = _interactiveControls,
        };

        for (var i = 0; i < _tabs.Count; i++)
        {
            clone._tabs.Add(_tabs[i].DeepClone());
        }

        clone._notifications.AddRange(_notifications);
        clone._privateNotes.AddRange(_privateNotes);
        return clone;
    }
}

/// <summary>
/// Layer 0 real-world AR anchor node rendered strictly behind the Gallery cylinder.
/// </summary>
public sealed class WorldAnchorNode
{
    public WorldAnchorNode(
        ulong anchorId,
        string title,
        Vec3 worldPosition,
        PrincipalId owningPersonaId,
        bool billboardMode = true,
        string noteText = "")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        AnchorId = anchorId;
        Title = title;
        WorldPosition = worldPosition;
        OwningPersonaId = owningPersonaId;
        BillboardMode = billboardMode;
        NoteText = noteText;
    }

    public ulong AnchorId { get; }

    public string Title { get; set; }

    public Vec3 WorldPosition { get; set; }

    public PrincipalId OwningPersonaId { get; set; }

    public bool BillboardMode { get; set; }

    public string NoteText { get; set; }

    public ReadOnlyMemory<byte> SurfaceCommandBytes { get; set; } = ReadOnlyMemory<byte>.Empty;

    public WorldAnchorNode DeepClone() => new(AnchorId, Title, WorldPosition, OwningPersonaId, BillboardMode, NoteText)
    {
        SurfaceCommandBytes = SurfaceCommandBytes.IsEmpty ? ReadOnlyMemory<byte>.Empty : SurfaceCommandBytes.ToArray(),
    };
}

/// <summary>
/// Layer 2 transient companion sheet (beside-docked Notes or modal Log/Code/History/ForkMerge/SystemLog).
/// Occludes neighbors without bumping Layer 1 slots.
/// </summary>
public sealed class TransientSheetNode
{
    public TransientSheetNode(
        ulong sheetId,
        CompanionSheetKind kind,
        ulong parentCompartmentId,
        string title,
        SheetDockPlacement placement,
        RectF screenBounds)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        SheetId = sheetId;
        Kind = kind;
        ParentCompartmentId = parentCompartmentId;
        Title = title;
        Placement = placement;
        ScreenBounds = screenBounds;
    }

    public ulong SheetId { get; }

    public CompanionSheetKind Kind { get; }

    public ulong ParentCompartmentId { get; }

    public string Title { get; set; }

    public SheetDockPlacement Placement { get; set; }

    public RectF ScreenBounds { get; set; }

    public bool IsVisible { get; set; } = true;

    public bool HasUncommittedCodeEdits { get; set; }

    public string BodyContent { get; set; } = string.Empty;

    public ReadOnlyMemory<byte> SurfaceCommandBytes { get; set; } = ReadOnlyMemory<byte>.Empty;

    public ulong SurfaceRevision { get; set; }

    public TransientSheetNode DeepClone() => new(SheetId, Kind, ParentCompartmentId, Title, Placement, ScreenBounds)
    {
        IsVisible = IsVisible,
        HasUncommittedCodeEdits = HasUncommittedCodeEdits,
        BodyContent = BodyContent,
        SurfaceCommandBytes = SurfaceCommandBytes.IsEmpty ? ReadOnlyMemory<byte>.Empty : SurfaceCommandBytes.ToArray(),
        SurfaceRevision = SurfaceRevision,
    };
}

/// <summary>
/// Shared canonical chrome geometry for Layer 2 <see cref="TransientSheetNode"/> windows
/// (header height, content well insets, and top-right close button hit-box).
/// </summary>
public static class TransientSheetChromeLayout
{
    public const int HeaderHeightPx = 28;
    public const float ContentInsetPx = 6f;

    public static RectF GetCloseButtonRect(RectF sheetBounds)
    {
        var w = MathF.Max(0f, sheetBounds.Width);
        return new RectF(MathF.Max(4f, w - 26f), 5f, 20f, 18f);
    }

    public static RectF GetContentWellRect(RectF sheetBounds) =>
        new(
            sheetBounds.X + ContentInsetPx,
            sheetBounds.Y + HeaderHeightPx,
            MathF.Max(0f, sheetBounds.Width - (ContentInsetPx * 2f)),
            MathF.Max(0f, sheetBounds.Height - HeaderHeightPx - ContentInsetPx));

    public static bool IsCloseButtonHit(TransientSheetNode sheet, float localU, float localV)
    {
        ArgumentNullException.ThrowIfNull(sheet);
        if (!float.IsFinite(localU) || !float.IsFinite(localV))
        {
            return false;
        }

        return GetCloseButtonRect(sheet.ScreenBounds).Contains(localU, localV);
    }
}

/// <summary>
/// Tutorial coach-mark or highlight ring placed exclusively by Guide via TransientOverlayCap.
/// Rendered strictly below CapabilityAttenuationCard and suppressed during VaultUnlock.
/// </summary>
public sealed record GuideOverlayItem(
    ulong OverlayId,
    ulong TargetCompartmentId,
    RectF ScreenBounds,
    string CalloutText,
    uint HighlightRgba);

/// <summary>
/// Complete persisted spatial workspace state for one named Gallery.
/// </summary>
public sealed class GalleryState
{
    public const int DefaultRowCount = 3;
    public const float DefaultCylinderRadiusMeters = 5.0f;
    public const float DefaultSlotAngularWidthDeg = 16f;
    public const float DefaultCameraFovDeg = 48f;
    public const float MinCameraFovDeg = 24f;
    public const float MaxCameraFovDeg = 118f;
    public const float MinCameraYOffsetMeters = -3.00f;
    public const float MaxCameraYOffsetMeters = 3.00f;

    private readonly Dictionary<ulong, CompartmentNode> _compartments = [];
    private readonly Dictionary<ulong, WorldAnchorNode> _worldAnchors = [];
    private readonly List<TransientSheetNode> _transientSheets = [];
    private readonly HashSet<PrincipalId> _disabledPersonas = [];

    private int _rowCount;
    private float _cylinderRadiusMeters;
    private float _slotAngularWidthDeg;
    private float _cameraFovDeg = DefaultCameraFovDeg;
    private float _cameraYOffsetMeters;

    public GalleryState(
        ulong galleryId,
        string name,
        int rowCount = DefaultRowCount,
        float cylinderRadiusMeters = DefaultCylinderRadiusMeters,
        float slotAngularWidthDeg = DefaultSlotAngularWidthDeg)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        GalleryId = galleryId;
        Name = name;
        RowCount = rowCount;
        CylinderRadiusMeters = cylinderRadiusMeters;
        SlotAngularWidthDeg = slotAngularWidthDeg;
    }

    public ulong GalleryId { get; }

    public string Name { get; set; }

    public int RowCount
    {
        get => _rowCount;
        set
        {
            if (value is < 3 or > 4)
            {
                throw new ArgumentOutOfRangeException(nameof(value), "Gallery row_count must be 3 or 4.");
            }

            _rowCount = value;
        }
    }

    public float CylinderRadiusMeters
    {
        get => _cylinderRadiusMeters;
        set
        {
            if (!float.IsFinite(value) || value <= 0.2f)
            {
                throw new ArgumentOutOfRangeException(nameof(value), "Cylinder radius must be positive (> 0.2 m).");
            }

            _cylinderRadiusMeters = value;
        }
    }

    public float SlotAngularWidthDeg
    {
        get => _slotAngularWidthDeg;
        set
        {
            if (!float.IsFinite(value) || value is < 10f or > 90f)
            {
                throw new ArgumentOutOfRangeException(nameof(value), "Slot angular width must be between 10 and 90 degrees.");
            }

            _slotAngularWidthDeg = value;
        }
    }

    public float YawOffsetDeg { get; set; }

    /// <summary>
    /// Vertical camera translation along the world Y axis in meters, clamped to
    /// [<see cref="MinCameraYOffsetMeters"/>, <see cref="MaxCameraYOffsetMeters"/>].
    /// </summary>
    public float CameraYOffsetMeters
    {
        get => _cameraYOffsetMeters;
        set
        {
            if (!float.IsFinite(value))
            {
                return;
            }

            _cameraYOffsetMeters = Math.Clamp(value, MinCameraYOffsetMeters, MaxCameraYOffsetMeters);
        }
    }

    /// <summary>
    /// Active horizontal camera field of view in degrees, clamped to
    /// [<see cref="MinCameraFovDeg"/>, <see cref="MaxCameraFovDeg"/>].
    /// </summary>
    public float CameraFovDeg
    {
        get => _cameraFovDeg;
        set
        {
            if (float.IsFinite(value))
            {
                _cameraFovDeg = Math.Clamp(value, MinCameraFovDeg, MaxCameraFovDeg);
            }
        }
    }

    public DeviceProfile DeviceProfile { get; set; } = DeviceProfile.Desktop;

    public CalendarDisplayKind CalendarDisplay { get; set; } = CalendarDisplayKind.ProlepticGregorianUtc;

    public bool PhoneOverviewMode { get; set; }

    public ulong? ActivePhoneCompartmentId { get; set; }

    public bool IsRemoteAttached { get; set; }

    public NodeId? RemoteHostNodeId { get; set; }

    public ulong Revision { get; set; } = 1;

    public IReadOnlyDictionary<ulong, CompartmentNode> Compartments => _compartments;

    public IReadOnlyDictionary<ulong, WorldAnchorNode> WorldAnchors => _worldAnchors;

    public IReadOnlyList<TransientSheetNode> TransientSheets => _transientSheets;

    public IReadOnlySet<PrincipalId> DisabledPersonas => _disabledPersonas;

    public bool IsPersonaEnabled(PrincipalId personaId) => !_disabledPersonas.Contains(personaId);

    public void SetPersonaEnabled(PrincipalId personaId, bool enabled)
    {
        if (enabled)
        {
            _disabledPersonas.Remove(personaId);
        }
        else
        {
            _disabledPersonas.Add(personaId);
        }

        Revision++;
    }

    public GalleryState DeepClone()
    {
        var clone = new GalleryState(GalleryId, Name, RowCount, CylinderRadiusMeters, SlotAngularWidthDeg)
        {
            YawOffsetDeg = YawOffsetDeg,
            CameraFovDeg = CameraFovDeg,
            CameraYOffsetMeters = CameraYOffsetMeters,
            DeviceProfile = DeviceProfile,
            CalendarDisplay = CalendarDisplay,
            PhoneOverviewMode = PhoneOverviewMode,
            ActivePhoneCompartmentId = ActivePhoneCompartmentId,
            IsRemoteAttached = IsRemoteAttached,
            RemoteHostNodeId = RemoteHostNodeId,
        };

        foreach (var disabled in _disabledPersonas)
        {
            clone._disabledPersonas.Add(disabled);
        }

        foreach (var kv in _compartments)
        {
            clone._compartments[kv.Key] = kv.Value.DeepClone();
        }

        foreach (var kv in _worldAnchors)
        {
            clone._worldAnchors[kv.Key] = kv.Value.DeepClone();
        }

        for (var i = 0; i < _transientSheets.Count; i++)
        {
            clone._transientSheets.Add(_transientSheets[i].DeepClone());
        }

        clone.Revision = Revision;
        return clone;
    }

    internal void AddCompartmentInternal(CompartmentNode node)
    {
        _compartments[node.CompartmentId] = node;
        Revision++;
    }

    internal bool RemoveCompartmentInternal(ulong compartmentId)
    {
        var removed = _compartments.Remove(compartmentId);
        if (removed)
        {
            _transientSheets.RemoveAll(s => s.ParentCompartmentId == compartmentId);
            if (ActivePhoneCompartmentId == compartmentId)
            {
                ActivePhoneCompartmentId = null;
            }

            Revision++;
        }

        return removed;
    }

    internal void AddWorldAnchorInternal(WorldAnchorNode anchor)
    {
        _worldAnchors[anchor.AnchorId] = anchor;
        Revision++;
    }

    internal void AddTransientSheetInternal(TransientSheetNode sheet)
    {
        _transientSheets.Add(sheet);
        Revision++;
    }

    internal bool RemoveTransientSheetInternal(ulong sheetId)
    {
        var removed = _transientSheets.RemoveAll(s => s.SheetId == sheetId) > 0;
        if (removed)
        {
            Revision++;
        }

        return removed;
    }

    internal bool BringTransientSheetToFrontInternal(ulong sheetId)
    {
        for (var i = 0; i < _transientSheets.Count; i++)
        {
            if (_transientSheets[i].SheetId == sheetId)
            {
                if (i == _transientSheets.Count - 1)
                {
                    return false;
                }

                var sheet = _transientSheets[i];
                _transientSheets.RemoveAt(i);
                _transientSheets.Add(sheet);
                Revision++;
                return true;
            }
        }

        return false;
    }
}

/// <summary>
/// Persisted multi-Gallery registry supporting multiple local switchable Galleries
/// and instant remote multi-machine Gallery attachment (SPEC-UX-SPATIAL-WORKSPACES Section 5).
/// </summary>
public sealed class GalleryRegistry
{
    private readonly Dictionary<ulong, GalleryState> _galleries = [];
    private ulong _nextGalleryId = 1;
    private ulong _nextCompartmentId = 100;

    public ulong ActiveGalleryId { get; private set; }

    public IReadOnlyDictionary<ulong, GalleryState> Galleries => _galleries;

    public GalleryState ActiveGallery =>
        _galleries.TryGetValue(ActiveGalleryId, out var gallery)
            ? gallery
            : throw new InvalidOperationException("No active Gallery exists.");

    /// <summary>
    /// Creates a new Gallery and automatically spawns the default System Status compartment
    /// (and Guide compartment when requested, e.g. on first Gallery).
    /// </summary>
    public GalleryState CreateGallery(
        string name,
        PrincipalId defaultOwnerPersona,
        PrincipalId defaultOwnerDomain,
        int rowCount = GalleryState.DefaultRowCount,
        bool spawnDefaultGuide = true,
        bool makeActive = true)
    {
        var id = _nextGalleryId++;
        var gallery = new GalleryState(id, name, rowCount);

        // Default System Status in a peripheral slot (Row 0, Col -1).
        var statusNode = new CompartmentNode(
            AllocateCompartmentId(),
            "System Status",
            defaultOwnerPersona,
            defaultOwnerDomain,
            new GallerySlot(Row: 0, ColIndex: -1, ColSpan: 1, RowSpan: 1),
            appKind: "hermjoll/utility/system-status");
        gallery.AddCompartmentInternal(statusNode);

        if (spawnDefaultGuide)
        {
            var guideNode = new CompartmentNode(
                AllocateCompartmentId(),
                "Guide",
                defaultOwnerPersona,
                defaultOwnerDomain,
                new GallerySlot(Row: 0, ColIndex: 1, ColSpan: 1, RowSpan: 1),
                appKind: "hermjoll/utility/guide");
            gallery.AddCompartmentInternal(guideNode);
        }

        _galleries[id] = gallery;
        if (makeActive || ActiveGalleryId == 0)
        {
            ActiveGalleryId = id;
        }

        return gallery;
    }

    /// <summary>
    /// Attaches to an existing live Gallery hosted on another machine over FLIP without bulk migration.
    /// Every remote compartment starts in <see cref="MigrationTransitState.RemoteNetworked"/>.
    /// </summary>
    public GalleryState AttachRemoteGallery(
        string name,
        NodeId remoteHostNodeId,
        IReadOnlyList<CompartmentNode> remoteCompartments,
        int rowCount = GalleryState.DefaultRowCount,
        bool makeActive = true)
    {
        ArgumentNullException.ThrowIfNull(remoteCompartments);
        var id = _nextGalleryId++;
        var gallery = new GalleryState(id, name, rowCount)
        {
            IsRemoteAttached = true,
            RemoteHostNodeId = remoteHostNodeId,
        };

        var seenIds = new HashSet<ulong>();
        var placedSlots = new List<GallerySlot>(remoteCompartments.Count);

        for (var i = 0; i < remoteCompartments.Count; i++)
        {
            var src = remoteCompartments[i];
            if (!seenIds.Add(src.CompartmentId))
            {
                throw new ArgumentException($"Duplicate remote compartment ID {src.CompartmentId}.", nameof(remoteCompartments));
            }

            if (!src.Slot.IsValid(rowCount))
            {
                throw new ArgumentException($"Remote compartment {src.CompartmentId} has invalid slot for rowCount={rowCount}.", nameof(remoteCompartments));
            }

            for (var j = 0; j < placedSlots.Count; j++)
            {
                if (placedSlots[j].Overlaps(src.Slot))
                {
                    throw new ArgumentException($"Remote compartment {src.CompartmentId} overlaps an existing slot.", nameof(remoteCompartments));
                }
            }

            placedSlots.Add(src.Slot);
            var clone = new CompartmentNode(
                src.CompartmentId,
                src.Title,
                src.OwningPersonaId,
                src.OwningDomainId,
                src.Slot,
                src.AppKind,
                src.SurfaceWidthPx,
                src.SurfaceHeightPx)
            {
                MigrationState = MigrationTransitState.RemoteNetworked,
                RemoteHostNodeId = remoteHostNodeId,
                IsPinnedToHost = src.IsPinnedToHost,
                SurfaceRevision = src.SurfaceRevision,
                SurfaceCommandBytes = src.SurfaceCommandBytes,
                CodeBundleHash = src.CodeBundleHash,
                UpstreamPublisherPersonaId = src.UpstreamPublisherPersonaId,
                InteractiveControls = src.InteractiveControls,
            };
            gallery.AddCompartmentInternal(clone);
        }

        _galleries[id] = gallery;
        if (makeActive || ActiveGalleryId == 0)
        {
            ActiveGalleryId = id;
        }

        return gallery;
    }

    public UxResult SwitchGallery(ulong galleryId)
    {
        if (!_galleries.ContainsKey(galleryId))
        {
            return UxResult.Fail(UxErrorCodes.NotFound, $"Gallery {galleryId} not found.");
        }

        ActiveGalleryId = galleryId;
        return UxResult.Ok();
    }

    public ulong AllocateCompartmentId() => _nextCompartmentId++;

    /// <summary>
    /// Advances the monotonic compartment ID allocator strictly past all existing IDs in
    /// <paramref name="state"/> so newly spawned compartments never collide after deserialization.
    /// </summary>
    public void SyncNextCompartmentId(GalleryState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        ulong maxId = 0;
        foreach (var id in state.Compartments.Keys)
        {
            if (id > maxId)
            {
                maxId = id;
            }
        }

        ReserveCompartmentIdsThrough(maxId);
    }

    /// <summary>
    /// Ensures subsequent <see cref="AllocateCompartmentId"/> calls return strictly greater than <paramref name="maxExistingId"/>.
    /// </summary>
    public void ReserveCompartmentIdsThrough(ulong maxExistingId)
    {
        if (maxExistingId >= _nextCompartmentId)
        {
            _nextCompartmentId = maxExistingId + 1;
        }
    }
}
