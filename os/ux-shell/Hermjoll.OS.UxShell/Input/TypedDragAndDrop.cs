using System.Collections.Immutable;
using Hermjoll.OS.Microkernel.Capabilities;
using Hermjoll.OS.UxShell.Scene;
using Laeradr.Simulator.Tile;

namespace Hermjoll.OS.UxShell.Input;

/// <summary>
/// Standardized extensible DragTypeTag ontology (SPEC-UX-INTERACTION-GRAMMAR Section 6.2).
/// </summary>
public static class DragTypeTags
{
    public const string CapRef = "hermjoll/cap-ref";
    public const string PersonaCard = "hermjoll/persona-card";
    public const string PhysicalAddress = "hermjoll/physical-address";
    public const string GeoCoord = "hermjoll/geo-coord";
    public const string PhoneNumber = "hermjoll/phone-number";
    public const string CalendarEvent = "hermjoll/calendar-event";
    public const string TimeRange = "hermjoll/time-range";
    public const string Text = "hermjoll/text";
    public const string DocFragment = "hermjoll/doc-fragment";
    public const string StyleToken = "hermjoll/style-token";
    public const string CodePatch = "hermjoll/code-patch";
    public const string AstRef = "hermjoll/ast-ref";
    public const string QueryFilter = "hermjoll/query-filter";
    public const string Image = "hermjoll/image";
    public const string MediaClip = "hermjoll/media-clip";
    public const string AudioStream = "hermjoll/audio-stream";
    public const string PaymentQuote = "hermjoll/payment-quote";
    public const string BudgetCap = "hermjoll/budget-cap";

    public static bool IsCapabilityBearingTag(string typeTag) =>
        typeTag is CapRef or AudioStream or BudgetCap;
}

/// <summary>
/// Phase 1 metadata-only DragOffer sent to intermediate hovered targets.
/// STRICTLY NEVER contains capability handles, CapabilityTable references, or private payloads!
/// </summary>
public sealed record DragOffer(
    string TypeTag,
    string PreviewLabel,
    string IconHint,
    bool IsCapabilityTransfer);

/// <summary>
/// Target reply to a Phase 1 metadata-only hover probe.
/// </summary>
public readonly record struct DropProbeResult(
    bool Accepted,
    string ActionLabel,
    string TargetKind = "");

/// <summary>
/// Source-provided drag payload held exclusively inside the trusted compositor broker during drag.
/// </summary>
public sealed record DragPayload(
    ulong SourceCompartmentId,
    string TypeTag,
    string PreviewLabel,
    string IconHint = "object",
    string? PlainValue = null,
    CapabilityTable? SourceCapTable = null,
    uint SourceCapHandle = 0,
    bool RequireCapabilityAttenuation = false);

/// <summary>
/// Completed drop delivery delivered to an accepting target ONLY in Phase 2 (after Attenuation confirmation for caps).
/// </summary>
public sealed record DropDelivery(
    string TypeTag,
    string PreviewLabel,
    string ActionLabel,
    string? PlainValue,
    uint? GrantedCapHandle,
    RevokeHandle? MembraneRevokeHandle,
    CapDescriptor? GrantedDescriptor,
    RevokeHandle? SourceCaretakerRevokeHandle = null)
{
    public bool RevokeAll()
    {
        var a = MembraneRevokeHandle?.Revoke() ?? false;
        var b = SourceCaretakerRevokeHandle?.Revoke() ?? false;
        return a || b;
    }
}

/// <summary>
/// Pending Attenuation Card confirmation minted between Phase 2 drop release and actual OsCap transfer.
/// </summary>
public sealed record PendingDropAttenuation(
    ulong SourceCompartmentId,
    ulong TargetCompartmentId,
    string TypeTag,
    string PreviewLabel,
    string ActionLabel,
    CapDescriptor SourceDescriptor,
    CapabilityTable SourceCapTable,
    uint SourceCapHandle,
    CapabilityTable TargetCapTable,
    IDropTarget Target);

/// <summary>
/// Contract implemented by compartments accepting typed drag-and-drop items.
/// </summary>
public interface IDropTarget
{
    ulong CompartmentId { get; }

    string TargetKind { get; }

    CapabilityTable? TargetCapTable { get; }

    DropProbeResult ProbeHover(DragOffer offer);

    void ReceiveDrop(DropDelivery delivery);
}

/// <summary>
/// Compositor-brokered two-phase typed drag-and-drop coordinator (SPEC-UX-INTERACTION-GRAMMAR Section 6).
/// Guarantees:
/// 1. Non-Linkable (non-Attenuate) capabilities are rejected upfront before emitting any DragOffer.
/// 2. Phase 1 Hover transmits ONLY DragOffer metadata (zero capability leakage to intermediate hover targets).
/// 3. Phase 2 Capability drops ALWAYS pause at the Capability Attenuation Card before transferring any OsCap.
/// 4. Cancelling the drag or Attenuation Card transfers ZERO capabilities.
/// </summary>
public sealed class TypedDragAndDropBroker
{
    private DragPayload? _activePayload;
    private DragOffer? _activeOffer;
    private PendingDropAttenuation? _pendingAttenuation;

    public bool IsDragging => _activePayload is not null;

    public DragOffer? ActiveOffer => _activeOffer;

    public PendingDropAttenuation? PendingAttenuation => _pendingAttenuation;

    /// <summary>
    /// Resolves the normative default semantic action from SPEC-UX-INTERACTION-GRAMMAR Section 6.2.
    /// </summary>
    public static DropProbeResult ResolveDefaultSemanticAction(string typeTag, string targetKind) => (typeTag, targetKind) switch
    {
        (DragTypeTags.CapRef, "contacts-persona") => new(true, "Send Message with Attached Link", targetKind),
        (DragTypeTags.CapRef, "journal" or "notes" or "clipboard" or "gallery-slot") => new(true, "Attach CapLink / Open Viewer", targetKind),
        (DragTypeTags.PersonaCard, "journal-channel" or "compartment-header") => new(true, "Invite Persona / Share Capability", targetKind),
        (DragTypeTags.PhysicalAddress, "map" or "ar-anchor" or "contacts-persona" or "calendar") => new(true, "Pin Location / Save Address", targetKind),
        (DragTypeTags.GeoCoord, "map" or "ar-anchor" or "contacts-persona") => new(true, "Pin AR Spatial Note / Meet Here", targetKind),
        (DragTypeTags.PhoneNumber, "telephony-bridge" or "contacts-persona" or "journal" or "notes") => new(true, "Call / Save Phone Number", targetKind),
        (DragTypeTags.CalendarEvent or DragTypeTags.TimeRange, "calendar" or "contacts-persona" or "metadata-filter") => new(true, "Schedule / Filter Time Range", targetKind),
        (DragTypeTags.Text or DragTypeTags.DocFragment, "document" or "notes" or "journal" or "metadata-search" or "clipboard") => new(true, "Insert Content / Populate Search", targetKind),
        (DragTypeTags.StyleToken, "document" or "structure-box" or "master-page") => new(true, "Apply Named Style", targetKind),
        (DragTypeTags.CodePatch or DragTypeTags.AstRef, "code-browser" or "contacts-persona" or "document") => new(true, "Import / Propose PR / Embed LiveCodeBlock", targetKind),
        (DragTypeTags.QueryFilter, "metadata-bar" or "gallery-slot") => new(true, "Apply Filter / Spawn Dynamic Query", targetKind),
        (DragTypeTags.Image or DragTypeTags.MediaClip, "document" or "journal" or "audio-mixer" or "gallery-slot") => new(true, "Embed Media / Open Viewer", targetKind),
        (DragTypeTags.AudioStream, "system-status" or "audio-visualizer" or "daw") => new(true, "Request AudioTapCap Stream", targetKind),
        (DragTypeTags.PaymentQuote or DragTypeTags.BudgetCap, "contacts-persona" or "compartment-header") => new(true, "Send EnergyCredit Payment / Fund Budget", targetKind),
        _ => new(false, string.Empty, targetKind),
    };

    /// <summary>
    /// Starts a drag session. Rejects non-Linkable (non-Attenuate) capabilities BEFORE emitting any DragOffer!
    /// </summary>
    public UxResult<DragOffer> BeginDrag(DragPayload payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (string.IsNullOrWhiteSpace(payload.TypeTag))
        {
            return UxResult.Fail<DragOffer>(UxErrorCodes.InvalidArgument, "DragTypeTag cannot be empty.");
        }

        var isCapDrag = payload.RequireCapabilityAttenuation ||
            DragTypeTags.IsCapabilityBearingTag(payload.TypeTag) ||
            (payload.SourceCapTable is not null && payload.SourceCapHandle != 0);

        if (isCapDrag)
        {
            if (payload.SourceCapTable is null || payload.SourceCapHandle == 0)
            {
                return UxResult.Fail<DragOffer>(UxErrorCodes.InvalidArgument, "Capability drag requires a valid source capability handle.");
            }

            var inspect = payload.SourceCapTable.InspectCap(payload.SourceCapHandle);
            if (!inspect.Succeeded)
            {
                return UxResult.Fail<DragOffer>(inspect.ErrorCode, "Source capability is invalid or revoked.");
            }

            // Normative Negative Control: non-Linkable (non-Attenuate) capabilities MUST be rejected before drag!
            if ((inspect.Value!.EffectivePerms & CapPermissions.Attenuate) == 0)
            {
                return UxResult.Fail<DragOffer>(
                    UxErrorCodes.NonDelegatable,
                    $"Capability '{inspect.Value.DisplayLabel}' is non-Linkable (missing Attenuate permission) and cannot be dragged or attached.");
            }
        }

        _pendingAttenuation = null;
        _activePayload = payload;
        _activeOffer = new DragOffer(payload.TypeTag, payload.PreviewLabel, payload.IconHint, isCapDrag);
        return UxResult.Ok(_activeOffer);
    }

    /// <summary>
    /// Phase 1 Hover: sends STRICTLY metadata-only DragOffer to target. Zero capability tokens ever cross!
    /// </summary>
    public UxResult<DropProbeResult> HoverTarget(IDropTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (_activeOffer is null)
        {
            return UxResult.Fail<DropProbeResult>(UxErrorCodes.ContractViolation, "No active drag session.");
        }

        var probe = target.ProbeHover(_activeOffer);
        return UxResult.Ok(probe);
    }

    /// <summary>
    /// Phase 2 Drop: delivers plain value drops immediately, or pauses capability drops at the
    /// unspoofable Capability Attenuation Card (requiring explicit user confirmation before minting).
    /// </summary>
    public UxResult<DropProbeResult> DropOnTarget(IDropTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (_activePayload is null || _activeOffer is null)
        {
            return UxResult.Fail<DropProbeResult>(UxErrorCodes.ContractViolation, "No active drag session.");
        }

        var probe = target.ProbeHover(_activeOffer);
        if (!probe.Accepted)
        {
            return UxResult.Fail<DropProbeResult>(UxErrorCodes.InvalidArgument, "Drop target rejected offer.");
        }

        if (!_activeOffer.IsCapabilityTransfer)
        {
            var delivery = new DropDelivery(
                _activePayload.TypeTag,
                _activePayload.PreviewLabel,
                probe.ActionLabel,
                _activePayload.PlainValue,
                GrantedCapHandle: null,
                MembraneRevokeHandle: null,
                GrantedDescriptor: null);
            target.ReceiveDrop(delivery);
            ClearSession();
            return UxResult.Ok(probe);
        }

        // Capability transfer: MUST pass through Attenuation Card confirmation!
        if (target.TargetCapTable is null)
        {
            return UxResult.Fail<DropProbeResult>(UxErrorCodes.ContractViolation, "Capability drop target lacks a target CapabilityTable.");
        }

        var inspect = _activePayload.SourceCapTable!.InspectCap(_activePayload.SourceCapHandle);
        if (!inspect.Succeeded)
        {
            ClearSession();
            return UxResult.Fail<DropProbeResult>(inspect.ErrorCode, "Source capability is no longer live.");
        }

        _pendingAttenuation = new PendingDropAttenuation(
            _activePayload.SourceCompartmentId,
            target.CompartmentId,
            _activePayload.TypeTag,
            _activePayload.PreviewLabel,
            probe.ActionLabel,
            inspect.Value!,
            _activePayload.SourceCapTable,
            _activePayload.SourceCapHandle,
            target.TargetCapTable,
            target);

        return UxResult.Ok(probe);
    }

    /// <summary>
    /// Confirms the Attenuation Card for a pending capability drop, monotonically narrowing rights
    /// via <see cref="CapabilityTable.Attenuate"/> (and wrapping in a revocable Membrane when requested),
    /// then delivering the attenuated handle to the target compartment.
    /// </summary>
    public UxResult<DropDelivery> ConfirmPendingCapabilityDrop(
        CapPermissions narrowedMask,
        ImmutableArray<Caveat> additionalCaveats = default,
        bool wrapInRevocableMembrane = true)
    {
        if (_pendingAttenuation is null)
        {
            return UxResult.Fail<DropDelivery>(UxErrorCodes.ContractViolation, "No pending capability drop to confirm.");
        }

        var pending = _pendingAttenuation;
        // Reject amplification attempts explicitly (monotonic attenuation only!).
        if ((narrowedMask & ~pending.SourceDescriptor.EffectivePerms) != 0)
        {
            return UxResult.Fail<DropDelivery>(UxErrorCodes.PermissionDenied, "Cannot amplify permissions beyond source capability.");
        }

        var transferred = pending.SourceCapTable.TransferAttenuatedTo(
            pending.SourceCapHandle,
            pending.TargetCapTable,
            narrowedMask,
            additionalCaveats,
            createRevocableMembrane: wrapInRevocableMembrane);

        if (!transferred.Succeeded)
        {
            return UxResult.Fail<DropDelivery>(transferred.ErrorCode, "Capability attenuation and transfer failed.");
        }

        var (targetHandle, revokeHandle, descriptor) = transferred.Value;

        var delivery = new DropDelivery(
            pending.TypeTag,
            pending.PreviewLabel,
            pending.ActionLabel,
            PlainValue: null,
            GrantedCapHandle: targetHandle,
            MembraneRevokeHandle: revokeHandle,
            GrantedDescriptor: descriptor);

        pending.Target.ReceiveDrop(delivery);
        ClearSession();
        return UxResult.Ok(delivery);
    }

    /// <summary>
    /// Cancels an active drag or pending Attenuation Card, transferring ZERO capabilities.
    /// </summary>
    public void CancelDrag() => ClearSession();

    private void ClearSession()
    {
        _activePayload = null;
        _activeOffer = null;
        _pendingAttenuation = null;
    }
}
