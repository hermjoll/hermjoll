using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using Hermjoll.OS.IdentityPayments.Identity;
using Hermjoll.OS.IdentityPayments.Payments;
using Hermjoll.OS.Microkernel.Capabilities;
using Hermjoll.OS.UxShell.Input;
using Hermjoll.OS.UxShell.Renderer;
using Hermjoll.OS.UxShell.Scene;
using Laeradr.Peripherals.Audio.Core;
using Laeradr.Peripherals.Audio.Mixer;
using Laeradr.Peripherals.Bus;
using Laeradr.Simulator.Observability;
using Laeradr.Simulator.Tile;

namespace Hermjoll.OS.UxShell.Shell;

/// <summary>
/// Shared UI display primitive for every Persona rendered anywhere in HermjollOS
/// (Persona Picker, Journal headers, Contacts cards, Introduction requests, Attenuation Cards).
/// Guarantees omnipresent formatted signed EnergyCredit (μJ–GJ) balances per SPEC-UX-CAPABILITY-IDENTITY Section 2.
/// </summary>
public sealed record PersonaBadgeView(
    PrincipalId PersonaId,
    PrincipalId OwningDomainId,
    string Petname,
    string DomainLabel,
    long SignedEnergyMicroJoules,
    string FormattedEnergyBalance,
    uint AccentRgba)
{
    public static PersonaBadgeView Create(
        PrincipalId personaId,
        PrincipalId owningDomainId,
        string petname,
        string domainLabel,
        long signedEnergyMicroJoules)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(petname);
        var formatted = CurrencyIds.FormatEnergyMicroJoules(signedEnergyMicroJoules, includePositiveSign: true);
        Span<byte> raw = stackalloc byte[PrincipalId.ByteLength];
        personaId.WriteTo(raw);
        var accent = 0xFF000000u
            | ((uint)(80 + (raw[2] % 140)) << 16)
            | ((uint)(80 + (raw[1] % 140)) << 8)
            | (uint)(80 + (raw[0] % 140));

        return new PersonaBadgeView(
            personaId,
            owningDomainId,
            petname,
            domainLabel ?? string.Empty,
            signedEnergyMicroJoules,
            formatted,
            accent);
    }

    public string CompactDisplayText =>
        string.IsNullOrEmpty(DomainLabel)
            ? $"{Petname} ({FormattedEnergyBalance})"
            : $"{Petname}@{DomainLabel} ({FormattedEnergyBalance})";
}

/// <summary>
/// Pre-3D local Vault Gate controller backed directly by <see cref="IdentityService"/>.
/// Guarantees zero Gallery disclosure while Locked and zeroizes keys + mutes audio on Lock.
/// </summary>
public sealed class VaultUnlockController
{
    private readonly IdentityService _identityService;
    private readonly PrincipalId _vaultOwner;

    public VaultUnlockController(IdentityService identityService, PrincipalId vaultOwner)
    {
        ArgumentNullException.ThrowIfNull(identityService);
        _identityService = identityService;
        _vaultOwner = vaultOwner;
    }

    public PrincipalId VaultOwner => _vaultOwner;

    public VaultLockState LockState => _identityService.GetVaultLockState(_vaultOwner);

    public bool IsUnlocked => LockState == VaultLockState.Unlocked;

    public UxResult TryUnlock(string passphrase)
    {
        if (string.IsNullOrEmpty(passphrase))
        {
            return UxResult.Fail(UxErrorCodes.VaultLocked, "Passphrase cannot be empty.");
        }

        var passBytes = Encoding.UTF8.GetBytes(passphrase);
        try
        {
            var res = _identityService.UnlockDeviceVault(AuthFactorKind.Passphrase, passBytes, _vaultOwner);
            return res.Succeeded
                ? UxResult.Ok()
                : UxResult.Fail(res.ErrorCode, "Invalid passphrase; vault remains strictly Locked.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(passBytes);
        }
    }

    /// <summary>
    /// Instant Lock (Super+Shift+L or idle timeout): locks &amp; zeroizes volatile keys in IdentityService,
    /// clears focus, cancels active drags, clears Guide overlays, zeroizes cached compositor surface pixels,
    /// and mutes active Audio DSP routes across ALL galleries.
    /// </summary>
    public UxResult LockNow(
        GallerySceneGraph? sceneGraph = null,
        AudioDspEdgeActor? audioDsp = null,
        GalleryRegistry? galleryRegistry = null,
        GalleryCompositor? compositor = null,
        FocusManager? focus = null,
        TypedDragAndDropBroker? dragAndDrop = null,
        TransientOverlayCap? guideOverlayCap = null)
    {
        var res = _identityService.LockDeviceVault(_vaultOwner);

        focus?.ClearFocus();
        dragAndDrop?.CancelDrag();
        guideOverlayCap?.ClearOverlays();
        compositor?.ZeroizeAndClearSurfaceCache();

        if (audioDsp is not null)
        {
            if (galleryRegistry is not null)
            {
                foreach (var gallery in galleryRegistry.Galleries.Values)
                {
                    MuteGalleryAudio(gallery, audioDsp);
                }
            }
            else if (sceneGraph is not null)
            {
                MuteGalleryAudio(sceneGraph.State, audioDsp);
            }
        }

        return res.Succeeded ? UxResult.Ok() : UxResult.Fail(res.ErrorCode);
    }

    private static void MuteGalleryAudio(GalleryState gallery, AudioDspEdgeActor audioDsp)
    {
        foreach (var comp in gallery.Compartments.Values)
        {
            if (comp.AudioInputNodeId is uint src && comp.AudioDestinationNodeId is uint dst)
            {
                var muteReq = new SetRouteRequest(
                    src, dst, 1.0f, 0.0f, AudioDspConstants.DefaultRampFrames,
                    comp.StereoBypassRequested ? SpatialMode.Direct : SpatialMode.Spatial3D,
                    Muted: true);
                audioDsp.HandleMessage(new EdgeIoRequest(audioDsp.ActorId, audioDsp.EdgeTileId, 0, 0, AudioDspCommand.SetRoute, 0, muteReq.Encode()));
                comp.LastAudioMutedState = true;
            }
        }
    }
}

/// <summary>
/// Explicit Persona ownership prompt presented when instantiating a new compartment.
/// </summary>
public sealed record PersonaCreationPrompt(
    string PendingObjectTitle,
    ImmutableArray<PersonaBadgeView> EnabledPersonas,
    PrincipalId? PreHighlightedPersonaId,
    bool RequiresExplicitChoice);

/// <summary>
/// Trusted Persona Picker acting as a live visibility, input, and audio filter across the active Gallery,
/// and enforcing explicit Persona selection when creating new compartments.
/// </summary>
public sealed class PersonaPickerController
{
    private readonly Dictionary<PrincipalId, (PrincipalId DomainId, string Petname, string DomainLabel)> _personas = [];
    private readonly AttentionRoyaltyEngine _royaltyEngine;

    public PersonaPickerController(AttentionRoyaltyEngine royaltyEngine)
    {
        ArgumentNullException.ThrowIfNull(royaltyEngine);
        _royaltyEngine = royaltyEngine;
    }

    public void RegisterPersona(PrincipalId personaId, PrincipalId domainId, string petname, string domainLabel)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(petname);
        _personas[personaId] = (domainId, petname, domainLabel ?? string.Empty);
    }

    public PersonaBadgeView BuildBadge(PrincipalId personaId)
    {
        var balance = _royaltyEngine.GetSignedEnergyBalance(personaId);
        if (_personas.TryGetValue(personaId, out var meta))
        {
            return PersonaBadgeView.Create(personaId, meta.DomainId, meta.Petname, meta.DomainLabel, balance);
        }

        var shortId = personaId.ToString();
        var fallbackName = shortId.Length > 8 ? $"Persona-{shortId[..8]}" : shortId;
        return PersonaBadgeView.Create(personaId, PrincipalId.Zero, fallbackName, string.Empty, balance);
    }

    public ImmutableArray<PersonaBadgeView> ListAllPersonaBadges()
    {
        var builder = ImmutableArray.CreateBuilder<PersonaBadgeView>(_personas.Count);
        foreach (var pid in _personas.Keys)
        {
            builder.Add(BuildBadge(pid));
        }

        return builder.ToImmutable();
    }

    /// <summary>
    /// Toggles a Persona On/Off in the active Gallery: fades compartments, disables input,
    /// clears focus safely if owned by that Persona, and smoothly mutes unpinned Audio DSP streams.
    /// </summary>
    public static void SetPersonaFilterEnabled(
        PrincipalId personaId,
        bool enabled,
        GallerySceneGraph sceneGraph,
        FocusManager? focusManager = null,
        AudioDspEdgeActor? audioDsp = null)
    {
        ArgumentNullException.ThrowIfNull(sceneGraph);
        sceneGraph.State.SetPersonaEnabled(personaId, enabled);

        if (!enabled)
        {
            focusManager?.OnPersonaFilteredOff(personaId, sceneGraph.State);
        }

        if (audioDsp is not null)
        {
            sceneGraph.SyncAudioDsp(audioDsp);
        }
    }

    /// <summary>
    /// Builds the explicit Persona Ownership Prompt before creating a new compartment
    /// (pre-highlights the single enabled Persona when only 1 is enabled; requires explicit choice when > 1).
    /// </summary>
    public PersonaCreationPrompt CreateOwnershipPrompt(string objectTitle, GalleryState gallery)
    {
        ArgumentNullException.ThrowIfNull(gallery);
        var enabled = ImmutableArray.CreateBuilder<PersonaBadgeView>();
        foreach (var pid in _personas.Keys)
        {
            if (gallery.IsPersonaEnabled(pid))
            {
                enabled.Add(BuildBadge(pid));
            }
        }

        var list = enabled.ToImmutable();
        PrincipalId? preHighlighted = list.Length == 1 ? list[0].PersonaId : null;
        return new PersonaCreationPrompt(
            objectTitle,
            list,
            preHighlighted,
            RequiresExplicitChoice: list.Length != 1);
    }
}

/// <summary>
/// Access mode offered in the unspoofable Capability Attenuation Card.
/// </summary>
public enum AttenuationAccessMode
{
    ReadOnly = 0,
    ReadWrite = 1,
    CommentOnly = 2,
}

/// <summary>
/// Active delegated capability share tracked for instant 1-click O(1) Membrane revocation.
/// </summary>
public sealed class ActiveCapabilityShare
{
    public ActiveCapabilityShare(
        ulong shareId,
        string sourceObjectTitle,
        string recipientLabel,
        uint recipientHandle,
        CapDescriptor descriptor,
        RevokeHandle? membraneRevokeHandle,
        RevokeHandle? sourceCaretakerRevokeHandle = null)
    {
        ShareId = shareId;
        SourceObjectTitle = sourceObjectTitle;
        RecipientLabel = recipientLabel;
        RecipientHandle = recipientHandle;
        Descriptor = descriptor;
        MembraneRevokeHandle = membraneRevokeHandle;
        SourceCaretakerRevokeHandle = sourceCaretakerRevokeHandle;
    }

    public ulong ShareId { get; }

    public string SourceObjectTitle { get; }

    public string RecipientLabel { get; }

    public uint RecipientHandle { get; }

    public CapDescriptor Descriptor { get; }

    public RevokeHandle? MembraneRevokeHandle { get; }

    public RevokeHandle? SourceCaretakerRevokeHandle { get; }

    public bool IsRevoked =>
        (MembraneRevokeHandle?.IsConsumed ?? false) ||
        (SourceCaretakerRevokeHandle?.IsConsumed ?? false);

    public bool Revoke()
    {
        var a = MembraneRevokeHandle?.Revoke() ?? false;
        var b = SourceCaretakerRevokeHandle?.Revoke() ?? false;
        return a || b;
    }
}

/// <summary>
/// Unspoofable Layer 2 Capability Attenuation Card enforcing strictly monotonic attenuation,
/// Linkable/Membrane defaults (Linkable=false, Membrane=true), and instant 1-click O(1) revocation.
/// </summary>
public sealed class CapabilityAttenuationController
{
    private readonly List<ActiveCapabilityShare> _activeShares = [];
    private ulong _nextShareId = 1;

    public IReadOnlyList<ActiveCapabilityShare> ActiveShares => _activeShares;

    /// <summary>
    /// Computes the monotonic permission mask from interactive Attenuation Card choices,
    /// returning PermissionDenied if the caller tries to request rights absent from the source OsCap!
    /// </summary>
    public static UxResult<CapPermissions> ComputeMonotonicPermissions(
        CapPermissions sourceEffectivePerms,
        AttenuationAccessMode accessMode,
        bool allowLinkable = false,
        CapPermissions? explicitRawMask = null)
    {
        CapPermissions requested;
        if (explicitRawMask is CapPermissions raw)
        {
            requested = raw;
        }
        else
        {
            requested = accessMode switch
            {
                AttenuationAccessMode.ReadOnly => CapPermissions.Send | CapPermissions.Read,
                AttenuationAccessMode.ReadWrite => CapPermissions.Send | CapPermissions.Read | CapPermissions.Write,
                AttenuationAccessMode.CommentOnly => CapPermissions.Send | CapPermissions.Write,
                _ => CapPermissions.Send | CapPermissions.Read,
            };

            if (allowLinkable)
            {
                requested |= CapPermissions.Attenuate;
            }
        }

        // Monotonicity check: NEVER allow amplification beyond sourceEffectivePerms!
        if ((requested & ~sourceEffectivePerms) != 0)
        {
            return UxResult.Fail<CapPermissions>(
                UxErrorCodes.PermissionDenied,
                "Monotonic attenuation violation: requested permissions exceed source OsCap.");
        }

        return UxResult.Ok(requested);
    }

    /// <summary>
    /// Grants a monotonically attenuated capability through CapabilityTable.Attenuate + revocable Membrane
    /// and registers it in ActiveShares for 1-click O(1) revocation.
    /// </summary>
    public UxResult<ActiveCapabilityShare> GrantAttenuatedShare(
        CapabilityTable sourceTable,
        uint sourceHandle,
        string sourceObjectTitle,
        string recipientLabel,
        AttenuationAccessMode accessMode = AttenuationAccessMode.ReadOnly,
        bool allowLinkable = false,
        bool wrapInRevocableMembrane = true,
        ulong? expiryTicks = null,
        ulong? maxUses = null,
        (uint CurrencyId, ulong BudgetMicrounits)? budgetCap = null,
        CapPermissions? explicitRawMask = null)
    {
        ArgumentNullException.ThrowIfNull(sourceTable);
        var inspect = sourceTable.InspectCap(sourceHandle);
        if (!inspect.Succeeded)
        {
            return UxResult.Fail<ActiveCapabilityShare>(inspect.ErrorCode, "Source capability is invalid or revoked.");
        }

        var maskRes = ComputeMonotonicPermissions(inspect.Value!.EffectivePerms, accessMode, allowLinkable, explicitRawMask);
        if (!maskRes.Succeeded)
        {
            return UxResult.Fail<ActiveCapabilityShare>(maskRes.ErrorCode, maskRes.Message);
        }

        var caveats = ImmutableArray.CreateBuilder<Caveat>();
        if (expiryTicks is ulong exp)
        {
            caveats.Add(Caveat.CreateNotAfter(exp));
        }

        if (maxUses is ulong uses)
        {
            caveats.Add(Caveat.CreateMaxUses(uses));
        }

        if (budgetCap is var (curId, maxBudget))
        {
            caveats.Add(Caveat.CreateBudgetCap(curId, maxBudget));
        }

        var atten = sourceTable.Attenuate(
            sourceHandle,
            maskRes.Value,
            caveats.ToImmutable(),
            createCaretakerRevokeHandle: wrapInRevocableMembrane,
            overrideLabel: $"{sourceObjectTitle} ({accessMode})");

        if (!atten.Succeeded)
        {
            return UxResult.Fail<ActiveCapabilityShare>(atten.ErrorCode, "CapabilityTable.Attenuate failed.");
        }

        var (attenuatedHandle, revokeHandle) = atten.Value;
        var desc = sourceTable.InspectCap(attenuatedHandle).Value!;
        var share = new ActiveCapabilityShare(
            _nextShareId++,
            sourceObjectTitle,
            recipientLabel,
            attenuatedHandle,
            desc,
            revokeHandle);
        _activeShares.Add(share);
        return UxResult.Ok(share);
    }

    public bool RevokeShare(ulong shareId)
    {
        for (var i = 0; i < _activeShares.Count; i++)
        {
            if (_activeShares[i].ShareId == shareId)
            {
                return _activeShares[i].Revoke();
            }
        }

        return false;
    }
}

/// <summary>
/// Approval decision for a creator's signed "HQUO" quote exceeding the automatic system baseline rate.
/// </summary>
public enum PremiumRateApprovalKind
{
    Pending = 0,
    ApprovedOnce = 1,
    ApprovedRateUpToCap = 2,
    Denied = 3,
    Revoked = 4,
}

/// <summary>
/// Per-compartment attention-metered notional EnergyCredit royalty session state.
/// </summary>
public sealed class ContentMeteringSession
{
    public ContentMeteringSession(
        ulong compartmentId,
        PrincipalId viewerPersona,
        PrincipalId creatorPersona,
        ulong openedAtSec)
    {
        CompartmentId = compartmentId;
        ViewerPersona = viewerPersona;
        CreatorPersona = creatorPersona;
        OpenedAtSec = openedAtSec;
        LastFocusedAtSec = openedAtSec;
    }

    public ulong CompartmentId { get; }

    public PrincipalId ViewerPersona { get; }

    public PrincipalId CreatorPersona { get; }

    public ulong OpenedAtSec { get; }

    public ulong CumulativeViewedSec { get; set; }

    public ulong LastFocusedAtSec { get; set; }

    public ulong TotalBaselineChargedMicroJoules { get; set; }

    public ulong TotalPremiumChargedMicroJoules { get; set; }

    public PriceQuote? PendingCreatorQuote { get; set; }

    public ulong CreatorRateMicroJoulesPerSec { get; set; }

    public PremiumRateApprovalKind PremiumApproval { get; set; } = PremiumRateApprovalKind.Pending;

    public ulong ApprovedPremiumCapMicroJoules { get; set; }

    public bool IsIdleGrayedOut { get; set; }
}

/// <summary>
/// Fraud-proof / dispute status card surfaced cleanly in the Notification Drawer.
/// </summary>
public sealed record DisputeStatusCard(
    ChannelId ChannelId,
    PrincipalId Payee,
    ulong EscrowedMicroJoules,
    ulong RefundedMicroJoules,
    bool FraudProofVerified,
    string Summary);

/// <summary>
/// Notional Attention-Metered Content Royalty, Creator Quote Approval, &amp; Reciprocal Network Credit engine
/// (SPEC-UX-CAPABILITY-IDENTITY Section 4, backed by CurrencyIds.EnergyCredit 1 microunit = 1 μJ).
/// </summary>
public sealed class AttentionRoyaltyEngine
{
    public const ulong DefaultBaselineRateMicroJoulesPerSec = 100UL;   // 100 μJ/s (~360 mJ/hr)
    public const ulong DefaultGracePeriodSec = 5UL;                    // 5 s grace (< 5 s => 0 μJ)
    public const ulong DefaultUnfocusedIdleTimeoutSec = 180UL;         // 3 min unfocused => stop & gray out

    // System-set reciprocal credit rates (SPEC-HERMJOLLOS-MICROPAYMENTS Section 1):
    public const ulong StorageCreditMicroJoulesPerKiBHour = 4UL;       // 4 μJ / KiB·hour
    public const ulong ComputeCreditMicroJoulesPerMillionSteps = 5_000UL; // 5 mJ / 1M steps
    public const ulong WanRelayCreditMicroJoulesPer64KiB = 250_000UL;  // 250 mJ / 64 KiB

    private readonly Dictionary<PrincipalId, long> _signedBalances = [];
    private readonly Dictionary<ulong, ContentMeteringSession> _sessions = [];
    private readonly List<DisputeStatusCard> _disputes = [];

    public IReadOnlyList<DisputeStatusCard> Disputes => _disputes;

    public long GetSignedEnergyBalance(PrincipalId personaId) =>
        _signedBalances.GetValueOrDefault(personaId);

    public void SetInitialBalance(PrincipalId personaId, long signedMicroJoules) =>
        _signedBalances[personaId] = signedMicroJoules;

    public ContentMeteringSession OpenContentSession(
        ulong compartmentId,
        PrincipalId viewerPersona,
        PrincipalId creatorPersona,
        ulong nowSec)
    {
        var session = new ContentMeteringSession(compartmentId, viewerPersona, creatorPersona, nowSec);
        _sessions[compartmentId] = session;
        return session;
    }

    public bool TryGetSession(ulong compartmentId, out ContentMeteringSession? session) =>
        _sessions.TryGetValue(compartmentId, out session);

    /// <summary>
    /// Closes a content compartment session cleanly (if closed within the 5 s grace period, total charge is 0 μJ).
    /// </summary>
    public ulong CloseContentSession(ulong compartmentId)
    {
        if (!_sessions.Remove(compartmentId, out var session))
        {
            return 0UL;
        }

        return session.TotalBaselineChargedMicroJoules + session.TotalPremiumChargedMicroJoules;
    }

    /// <summary>
    /// Attaches a creator-specified signed "HQUO" quote exceeding the automatic baseline rate.
    /// Slides open ONLY that compartment's Notification Drawer + attention glow (zero focus stealing!)
    /// and charges 0 μJ above baseline until explicitly approved.
    /// </summary>
    public UxResult AttachCreatorPremiumQuote(
        CompartmentNode compartment,
        PriceQuote quote,
        ulong requestedRateMicroJoulesPerSec,
        ulong clockTicks)
    {
        ArgumentNullException.ThrowIfNull(compartment);
        ArgumentNullException.ThrowIfNull(quote);

        if (!_sessions.TryGetValue(compartment.CompartmentId, out var session))
        {
            return UxResult.Fail(UxErrorCodes.NotFound, "Content metering session not open.");
        }

        if (quote.ProviderPrincipalId != session.CreatorPersona)
        {
            return UxResult.Fail(UxErrorCodes.InvalidArgument, "PriceQuote provider does not match content creator Persona.");
        }

        if (quote.CurrencyId != CurrencyIds.EnergyCredit)
        {
            return UxResult.Fail(UxErrorCodes.InvalidArgument, "Content royalty quote must be denominated in EnergyCredit.");
        }

        session.PendingCreatorQuote = quote;
        session.CreatorRateMicroJoulesPerSec = requestedRateMicroJoulesPerSec;
        session.PremiumApproval = PremiumRateApprovalKind.Pending;

        var rateFormatted = CurrencyIds.FormatEnergyMicroJoules(requestedRateMicroJoulesPerSec);
        var baseFormatted = CurrencyIds.FormatEnergyMicroJoules(DefaultBaselineRateMicroJoulesPerSec);
        compartment.PushNotification(
            new NotificationAlert(
                AlertId: clockTicks + compartment.CompartmentId,
                Kind: "PremiumQuoteApproval",
                Title: "Creator Rate Approval Requested",
                Message: $"Creator requests {rateFormatted}/s (baseline: {baseFormatted}/s). Approve Once, Approve Rate up to Cap, or Deny.",
                CreatedAtTicks: clockTicks,
                RequiresAction: true,
                PendingQuote: quote),
            AttentionUrgency.ActionRequired);

        return UxResult.Ok();
    }

    public UxResult ApprovePremiumQuote(ulong compartmentId, bool approveOnce, ulong capMicroJoules = 0)
    {
        if (!_sessions.TryGetValue(compartmentId, out var session) || session.PendingCreatorQuote is null)
        {
            return UxResult.Fail(UxErrorCodes.NotFound, "No pending creator quote.");
        }

        if (session.PremiumApproval != PremiumRateApprovalKind.Pending)
        {
            return UxResult.Fail(UxErrorCodes.ContractViolation, "Creator quote was already processed (cannot double-charge).");
        }

        if (approveOnce)
        {
            session.PremiumApproval = PremiumRateApprovalKind.ApprovedOnce;
            var fee = session.PendingCreatorQuote.PricePerUnitMicrounits;
            TransferEnergy(session.ViewerPersona, session.CreatorPersona, fee);
            session.TotalPremiumChargedMicroJoules = SaturatingAdd(session.TotalPremiumChargedMicroJoules, fee);
        }
        else
        {
            session.PremiumApproval = PremiumRateApprovalKind.ApprovedRateUpToCap;
            session.ApprovedPremiumCapMicroJoules = capMicroJoules;
        }

        return UxResult.Ok();
    }

    public UxResult DenyOrRevokePremiumQuote(ulong compartmentId, bool revokeMembrane = false)
    {
        if (!_sessions.TryGetValue(compartmentId, out var session))
        {
            return UxResult.Fail(UxErrorCodes.NotFound, "Session not found.");
        }

        session.PremiumApproval = revokeMembrane ? PremiumRateApprovalKind.Revoked : PremiumRateApprovalKind.Denied;
        return UxResult.Ok();
    }

    /// <summary>
    /// Advances attention metering by <paramref name="elapsedSec"/> seconds for a compartment.
    /// Enforces:
    /// - 5 s initial grace period (0 μJ during first 5 seconds)
    /// - 100 μJ/s automatic baseline rate while focused (or within 3 min unfocused idle window)
    /// - Automatic stop + IsIdleGrayedOut = true after 3 minutes unfocused (resumes cleanly on refocus!)
    /// - Zero above-baseline debit unless explicitly approved!
    /// </summary>
    public ulong TickCompartmentAttention(
        CompartmentNode compartment,
        bool isFocused,
        ulong elapsedSec,
        ulong nowSec)
    {
        ArgumentNullException.ThrowIfNull(compartment);
        if (elapsedSec == 0 || !_sessions.TryGetValue(compartment.CompartmentId, out var session))
        {
            return 0UL;
        }

        // Self-authored content incurs 0 μJ.
        if (session.ViewerPersona == session.CreatorPersona)
        {
            return 0UL;
        }

        // Fail closed if already grayed out while unfocused (prevents stale/backwards clock bypass!).
        if (!isFocused && session.IsIdleGrayedOut)
        {
            return 0UL;
        }

        if (isFocused)
        {
            session.LastFocusedAtSec = nowSec;
            if (session.IsIdleGrayedOut)
            {
                session.IsIdleGrayedOut = false;
                compartment.IsIdleGrayedOut = false;
            }
        }
        else
        {
            // Check 3-minute (180 s) unfocused idle buffer.
            var unfocusedDuration = nowSec >= session.LastFocusedAtSec
                ? nowSec - session.LastFocusedAtSec
                : 0UL;
            if (unfocusedDuration > DefaultUnfocusedIdleTimeoutSec)
            {
                session.IsIdleGrayedOut = true;
                compartment.IsIdleGrayedOut = true;
                return 0UL;
            }
        }

        // Calculate billable seconds strictly AFTER the 5-second initial grace period.
        var prevCum = session.CumulativeViewedSec;
        var nextCum = SaturatingAdd(prevCum, elapsedSec);
        session.CumulativeViewedSec = nextCum;

        if (nextCum <= DefaultGracePeriodSec)
        {
            return 0UL;
        }

        var billableSec = prevCum < DefaultGracePeriodSec
            ? nextCum - DefaultGracePeriodSec
            : elapsedSec;

        var baselineDebit = SaturatingMul(billableSec, DefaultBaselineRateMicroJoulesPerSec);
        TransferEnergy(session.ViewerPersona, session.CreatorPersona, baselineDebit);
        session.TotalBaselineChargedMicroJoules = SaturatingAdd(session.TotalBaselineChargedMicroJoules, baselineDebit);

        ulong premiumDebit = 0;
        if (session.PremiumApproval == PremiumRateApprovalKind.ApprovedRateUpToCap &&
            session.CreatorRateMicroJoulesPerSec > DefaultBaselineRateMicroJoulesPerSec)
        {
            var extraPerSec = session.CreatorRateMicroJoulesPerSec - DefaultBaselineRateMicroJoulesPerSec;
            var desiredExtra = SaturatingMul(billableSec, extraPerSec);
            var remainingCap = session.ApprovedPremiumCapMicroJoules > session.TotalPremiumChargedMicroJoules
                ? session.ApprovedPremiumCapMicroJoules - session.TotalPremiumChargedMicroJoules
                : 0UL;
            premiumDebit = Math.Min(desiredExtra, remainingCap);
            if (premiumDebit > 0)
            {
                TransferEnergy(session.ViewerPersona, session.CreatorPersona, premiumDebit);
                session.TotalPremiumChargedMicroJoules = SaturatingAdd(session.TotalPremiumChargedMicroJoules, premiumDebit);
            }
        }

        return SaturatingAdd(baselineDebit, premiumDebit);
    }

    /// <summary>
    /// Credits a Persona's EnergyCredit balance for provable storage contribution (4 μJ / KiB·hour).
    /// </summary>
    public ulong CreditProvableStorage(PrincipalId hostPersona, ulong kiBStored, ulong hoursVerified)
    {
        var credit = checked(kiBStored * hoursVerified * StorageCreditMicroJoulesPerKiBHour);
        AddBalance(hostPersona, (long)credit);
        return credit;
    }

    /// <summary>
    /// Credits a Persona's EnergyCredit balance for provable Laeradr compute steps (5 mJ / 1M steps).
    /// </summary>
    public ulong CreditProvableCompute(PrincipalId hostPersona, ulong millionStepsVerified)
    {
        var credit = checked(millionStepsVerified * ComputeCreditMicroJoulesPerMillionSteps);
        AddBalance(hostPersona, (long)credit);
        return credit;
    }

    /// <summary>
    /// Credits a Persona's EnergyCredit balance for verified WAN relay blocks (250 mJ / 64 KiB).
    /// </summary>
    public ulong CreditWanRelay(PrincipalId relayPersona, ulong blocks64KiBRelayed)
    {
        var credit = checked(blocks64KiBRelayed * WanRelayCreditMicroJoulesPer64KiB);
        AddBalance(relayPersona, (long)credit);
        return credit;
    }

    /// <summary>
    /// Records a fraud-proof DisputeChannel settlement refund and surfaces a Notification Drawer status card.
    /// </summary>
    public DisputeStatusCard RecordDisputeSettlement(
        CompartmentNode targetCompartment,
        ChannelId channelId,
        PrincipalId payerPersona,
        PrincipalId payeePersona,
        ulong escrowedMicroJoules,
        ulong refundedMicroJoules,
        ulong clockTicks)
    {
        ArgumentNullException.ThrowIfNull(targetCompartment);
        AddBalance(payerPersona, (long)refundedMicroJoules);
        var card = new DisputeStatusCard(
            channelId,
            payeePersona,
            escrowedMicroJoules,
            refundedMicroJoules,
            FraudProofVerified: true,
            Summary: $"Dispute settled: fraud proof verified, refunded {CurrencyIds.FormatEnergyMicroJoules(refundedMicroJoules)}.");
        _disputes.Add(card);

        targetCompartment.PushNotification(
            new NotificationAlert(
                clockTicks,
                "DisputeSettled",
                "Payment Dispute Settled",
                card.Summary,
                clockTicks,
                RequiresAction: false),
            AttentionUrgency.Ambient);
        return card;
    }

    private void TransferEnergy(PrincipalId from, PrincipalId to, ulong microJoules)
    {
        if (microJoules == 0)
        {
            return;
        }

        var clamped = microJoules > (ulong)long.MaxValue ? long.MaxValue : (long)microJoules;
        AddBalance(from, -clamped);
        AddBalance(to, clamped);
    }

    private void AddBalance(PrincipalId persona, long delta)
    {
        var cur = _signedBalances.GetValueOrDefault(persona);
        if (delta > 0 && cur > long.MaxValue - delta)
        {
            _signedBalances[persona] = long.MaxValue;
        }
        else if (delta < 0 && cur < long.MinValue - delta)
        {
            _signedBalances[persona] = long.MinValue;
        }
        else
        {
            _signedBalances[persona] = cur + delta;
        }
    }

    private static ulong SaturatingAdd(ulong a, ulong b) =>
        ulong.MaxValue - a < b ? ulong.MaxValue : a + b;

    private static ulong SaturatingMul(ulong a, ulong b) =>
        a != 0 && b > ulong.MaxValue / a ? ulong.MaxValue : a * b;
}

/// <summary>
/// Single-use, time-bounded offline introduction token backed by a 128-bit cryptographic nonce
/// encoded as a 5-word human-pronounceable passphrase (SPEC-UX-CAPABILITY-IDENTITY Section 5.1).
/// </summary>
public sealed class OfflineIntroToken
{
    public OfflineIntroToken(
        PrincipalId issuerPersonaId,
        string passphrase,
        byte[] commitmentHash,
        IntroductionCapKind offeredCaps,
        ulong createdAtTicks,
        ulong expiresAtTicks)
    {
        IssuerPersonaId = issuerPersonaId;
        Passphrase = passphrase;
        CommitmentHash = commitmentHash;
        OfferedCaps = offeredCaps;
        CreatedAtTicks = createdAtTicks;
        ExpiresAtTicks = expiresAtTicks;
    }

    public PrincipalId IssuerPersonaId { get; }

    public string Passphrase { get; }

    public ReadOnlyMemory<byte> CommitmentHash { get; }

    public IntroductionCapKind OfferedCaps { get; }

    public ulong CreatedAtTicks { get; }

    public ulong ExpiresAtTicks { get; }

    public bool IsBurned { get; internal set; }

    public PrincipalId? RedeemedByPersonaId { get; internal set; }
}

/// <summary>
/// Reciprocal capabilities minted after authenticating an offline nonce-passphrase introduction.
/// </summary>
public sealed record OfflineIntroReceipt(
    PrincipalId IssuerPersonaId,
    PrincipalId AcceptorPersonaId,
    IntroductionCapKind GrantedCaps,
    uint IssuerContactCapHandle,
    uint AcceptorContactCapHandle,
    RevokeHandle IssuerRevokeHandle,
    RevokeHandle AcceptorRevokeHandle);

/// <summary>
/// Manages out-of-band offline single-use nonce-passphrase Introductions with immediate burn &amp; replay rejection.
/// </summary>
public sealed class OfflineIntroductionManager
{
    private static readonly string[] WordList =
    [
        "amber", "birch", "cedar", "delta", "ember", "fjord", "grove", "haven",
        "ivory", "jasper", "kelp", "larch", "maple", "north", "ochre", "pine",
        "quartz", "river", "slate", "timber", "umber", "vale", "willow", "zephyr",
        "alder", "brook", "cliff", "dune", "fern", "glade", "heath", "inlet",
    ];

    private readonly List<OfflineIntroToken> _tokens = [];

    /// <summary>
    /// Creates a single-use, time-bounded 5-word pronounceable nonce passphrase backed by all 128 bits of entropy.
    /// </summary>
    public OfflineIntroToken CreateOfflineIntroduction(
        PrincipalId issuerPersonaId,
        IntroductionCapKind offeredCaps,
        ulong nowTicks,
        ulong ttlTicks = 86_400_000UL)
    {
        Span<byte> nonce = stackalloc byte[16];
        RandomNumberGenerator.Fill(nonce);

        // Encode 5 human-pronounceable words + full 16-byte (128-bit) hex nonce losslessly.
        var words = new string[5];
        for (var i = 0; i < 5; i++)
        {
            words[i] = WordList[nonce[i] % WordList.Length];
        }

        var fullHex = Convert.ToHexString(nonce);
        var passphrase = $"{string.Join('-', words)}-{fullHex}";
        var commitment = ComputeCommitment(passphrase);

        var effectiveTtl = Math.Max(1UL, ttlTicks);
        var expiresAt = ulong.MaxValue - nowTicks < effectiveTtl
            ? ulong.MaxValue
            : nowTicks + effectiveTtl;

        var token = new OfflineIntroToken(
            issuerPersonaId,
            passphrase,
            commitment,
            offeredCaps,
            nowTicks,
            expiresAt);

        _tokens.Add(token);
        return token;
    }

    /// <summary>
    /// Redeems an offline introduction passphrase using constant-time commitment comparison,
    /// verifies non-expiry and single-use status, mints reciprocal attenuated ContactCap/CommentCap handles,
    /// and IMMEDIATELY burns the nonce! Any replay or expired token fails closed with zero capabilities minted.
    /// </summary>
    public UxResult<OfflineIntroReceipt> AcceptOfflineIntroduction(
        string passphrase,
        PrincipalId acceptorPersonaId,
        CapabilityTable issuerCapTable,
        CapabilityTable acceptorCapTable,
        ulong nowTicks)
    {
        ArgumentNullException.ThrowIfNull(issuerCapTable);
        ArgumentNullException.ThrowIfNull(acceptorCapTable);

        if (string.IsNullOrWhiteSpace(passphrase))
        {
            return UxResult.Fail<OfflineIntroReceipt>(UxErrorCodes.NonceReplayedOrExpired, "Empty introduction passphrase.");
        }

        var candidateCommitment = ComputeCommitment(passphrase.Trim());
        OfflineIntroToken? token = null;
        for (var i = 0; i < _tokens.Count; i++)
        {
            if (CryptographicOperations.FixedTimeEquals(_tokens[i].CommitmentHash.Span, candidateCommitment))
            {
                token = _tokens[i];
            }
        }

        if (token is null)
        {
            return UxResult.Fail<OfflineIntroReceipt>(UxErrorCodes.NonceReplayedOrExpired, "Unknown offline introduction nonce.");
        }

        if (token.IsBurned)
        {
            return UxResult.Fail<OfflineIntroReceipt>(UxErrorCodes.NonceReplayedOrExpired, "Offline introduction nonce was already redeemed and burned.");
        }

        if (nowTicks > token.ExpiresAtTicks)
        {
            token.IsBurned = true;
            return UxResult.Fail<OfflineIntroReceipt>(UxErrorCodes.NonceReplayedOrExpired, "Offline introduction nonce has expired.");
        }

        if (token.IssuerPersonaId == acceptorPersonaId)
        {
            return UxResult.Fail<OfflineIntroReceipt>(UxErrorCodes.InvalidArgument, "Cannot redeem own introduction token.");
        }

        // Immediately burn the single-use nonce BEFORE minting capabilities!
        token.IsBurned = true;
        token.RedeemedByPersonaId = acceptorPersonaId;

        var perms = CapPermissions.Send | CapPermissions.Read;
        if ((token.OfferedCaps & IntroductionCapKind.CommentCap) != 0)
        {
            perms |= CapPermissions.Write;
        }

        var issuerRaw = issuerCapTable.Insert(OsCap.FromHardware(
            new CapabilityToken(9001, 1, perms),
            OsResourceKind.Actor,
            $"Contact:{acceptorPersonaId}"));
        var acceptorRaw = acceptorCapTable.Insert(OsCap.FromHardware(
            new CapabilityToken(9002, 1, perms),
            OsResourceKind.Actor,
            $"Contact:{token.IssuerPersonaId}"));

        var issuerWrapRes = issuerCapTable.WrapInMembrane([issuerRaw]);
        issuerCapTable.RevokeHandleSlot(issuerRaw);
        if (!issuerWrapRes.Succeeded)
        {
            acceptorCapTable.RevokeHandleSlot(acceptorRaw);
            return UxResult.Fail<OfflineIntroReceipt>(issuerWrapRes.ErrorCode, "Failed to wrap issuer contact capability in Membrane.");
        }

        var acceptorWrapRes = acceptorCapTable.WrapInMembrane([acceptorRaw]);
        acceptorCapTable.RevokeHandleSlot(acceptorRaw);
        if (!acceptorWrapRes.Succeeded)
        {
            issuerWrapRes.Value.RevokeHandle.Revoke();
            issuerCapTable.RevokeHandleSlot(issuerWrapRes.Value.WrappedHandles[0]);
            return UxResult.Fail<OfflineIntroReceipt>(acceptorWrapRes.ErrorCode, "Failed to wrap acceptor contact capability in Membrane.");
        }

        return UxResult.Ok(new OfflineIntroReceipt(
            token.IssuerPersonaId,
            acceptorPersonaId,
            token.OfferedCaps,
            issuerWrapRes.Value.WrappedHandles[0],
            acceptorWrapRes.Value.WrappedHandles[0],
            issuerWrapRes.Value.RevokeHandle,
            acceptorWrapRes.Value.RevokeHandle));
    }

    private static byte[] ComputeCommitment(string passphrase)
    {
        var input = Encoding.UTF8.GetBytes($"hermjoll:offline-intro:v1\0{passphrase}");
        return SHA256.HashData(input);
    }
}

/// <summary>
/// Canonical kernel-reserved actor IDs for MachineAdminCapSet capabilities (prevents spoofing by arbitrary user caps).
/// </summary>
public static class AdminCapActorIds
{
    public const uint MachineConfig = 7001;
    public const uint SystemCodeAdmin = 7002;
    public const uint TcbUpgrade = 7003;
    public const uint SystemLogAdmin = 7004;
}

/// <summary>
/// Capability-scoped Machine Administrator capabilities minted at first boot for the machine-owner Persona
/// (no ambient root user! SPEC-UX-CAPABILITY-IDENTITY Section 6).
/// </summary>
public sealed class MachineAdminCapSet
{
    public MachineAdminCapSet(
        PrincipalId machineOwnerPersonaId,
        CapabilityTable adminCapTable,
        uint machineConfigCapHandle,
        uint systemCodeAdminCapHandle,
        uint tcbUpgradeCapHandle,
        uint systemLogAdminCapHandle)
    {
        ArgumentNullException.ThrowIfNull(adminCapTable);
        MachineOwnerPersonaId = machineOwnerPersonaId;
        AdminCapTable = adminCapTable;
        MachineConfigCapHandle = machineConfigCapHandle;
        SystemCodeAdminCapHandle = systemCodeAdminCapHandle;
        TcbUpgradeCapHandle = tcbUpgradeCapHandle;
        SystemLogAdminCapHandle = systemLogAdminCapHandle;
    }

    public PrincipalId MachineOwnerPersonaId { get; }

    public CapabilityTable AdminCapTable { get; }

    public uint MachineConfigCapHandle { get; }

    public uint SystemCodeAdminCapHandle { get; }

    public uint TcbUpgradeCapHandle { get; }

    public uint SystemLogAdminCapHandle { get; }

    /// <summary>
    /// Provisioning factory run by KernelBoot at first boot, minting the composable MachineAdminCapSet
    /// strictly to the initial machine-owner Persona.
    /// </summary>
    public static MachineAdminCapSet ProvisionAtFirstBoot(PrincipalId machineOwnerPersonaId)
    {
        var table = new CapabilityTable();
        const CapPermissions fullAdmin = CapPermissions.Send | CapPermissions.Read | CapPermissions.Write | CapPermissions.Admin | CapPermissions.Attenuate;

        var configH = table.Insert(OsCap.FromHardware(new CapabilityToken(AdminCapActorIds.MachineConfig, 1, fullAdmin), OsResourceKind.Device, "MachineConfigCap"));
        var sysCodeH = table.Insert(OsCap.FromHardware(new CapabilityToken(AdminCapActorIds.SystemCodeAdmin, 1, fullAdmin), OsResourceKind.CodeUpgrade, "SystemCodeAdminCap"));
        var tcbH = table.Insert(OsCap.FromHardware(new CapabilityToken(AdminCapActorIds.TcbUpgrade, 1, fullAdmin), OsResourceKind.CodeUpgrade, "TcbUpgradeCap"));
        var logAdminH = table.Insert(OsCap.FromHardware(new CapabilityToken(AdminCapActorIds.SystemLogAdmin, 1, fullAdmin), OsResourceKind.LogStream, "SystemLogAdminCap"));

        return new MachineAdminCapSet(machineOwnerPersonaId, table, configH, sysCodeH, tcbH, logAdminH);
    }

    /// <summary>
    /// Verifies that a holder's table + handle possesses live Hardware Admin authority targeting the exact
    /// canonical admin actor ID (preventing spoofing across admin classes or by arbitrary user caps).
    /// </summary>
    public static UxResult AuthorizeAdminHandle(
        CapabilityTable? holderTable,
        uint handle,
        OsResourceKind expectedKind,
        uint expectedActorId,
        uint? alternateActorId = null,
        string? requiredSubsystemNamespace = null,
        ulong clockTicks = 0)
    {
        if (holderTable is null || handle == 0)
        {
            return UxResult.Fail(UxErrorCodes.PermissionDenied, "Missing required machine admin capability.");
        }

        var inspect = holderTable.InspectCap(handle);
        if (!inspect.Succeeded)
        {
            return UxResult.Fail(inspect.ErrorCode, "Admin capability is invalid or revoked.");
        }

        if (inspect.Value!.ResourceKind != expectedKind || (inspect.Value.EffectivePerms & CapPermissions.Admin) == 0)
        {
            return UxResult.Fail(UxErrorCodes.PermissionDenied, "Capability lacks required Admin scope.");
        }

        var ctx = new CaveatEvaluationContext(clockTicks, NamespacePath: requiredSubsystemNamespace);
        var inv = holderTable.AuthorizeAndInvoke(
            handle,
            CapPermissions.Send | CapPermissions.Admin,
            ctx,
            localHandler: cap =>
            {
                if (cap.Layer != OsCapLayer.Hardware)
                {
                    return CapResult.Fail<CapInvocationResponse>(CapErrorCodes.PermissionDenied);
                }

                var actorId = cap.HardwareCap.TargetActorId;
                var matches = actorId == expectedActorId ||
                    (alternateActorId is uint alt && actorId == alt);
                return matches
                    ? CapResult.Ok(new CapInvocationResponse(ReadOnlyMemory<byte>.Empty))
                    : CapResult.Fail<CapInvocationResponse>(CapErrorCodes.PermissionDenied);
            });

        return inv.Succeeded ? UxResult.Ok() : UxResult.Fail(inv.ErrorCode, "Admin capability target or caveat check failed.");
    }

    /// <summary>
    /// Delegates an attenuated, revocable subset of MachineAdminCapSet (e.g., SystemCodeAdminCap narrowed
    /// to a single subsystem such as "/system/AudioService") wrapped behind a revocable Membrane.
    /// </summary>
    public UxResult<(uint DelegatedHandle, RevokeHandle RevokeHandle)> DelegateSubsystemAdmin(
        uint sourceAdminHandle,
        string subsystemNamespacePrefix,
        bool allowFurtherDelegation = false)
    {
        var perms = CapPermissions.Send | CapPermissions.Read | CapPermissions.Write | CapPermissions.Admin;
        if (allowFurtherDelegation)
        {
            perms |= CapPermissions.Attenuate;
        }

        var caveat = Caveat.CreateNamespacePrefix(subsystemNamespacePrefix);
        var res = AdminCapTable.Attenuate(
            sourceAdminHandle,
            perms,
            [caveat],
            createCaretakerRevokeHandle: true,
            overrideLabel: $"Delegated:{subsystemNamespacePrefix}");

        return res.Succeeded
            ? UxResult.Ok((res.Value.AttenuatedHandle, res.Value.RevokeHandle!))
            : UxResult.Fail<(uint, RevokeHandle)>(res.ErrorCode, "Failed to delegate subsystem admin capability.");
    }
}

/// <summary>
/// Read-only capability granted to local authenticated users to query the redacted machine-wide System Log.
/// </summary>
public sealed class SystemLogReadCap
{
    private bool _revoked;

    public SystemLogReadCap(PrincipalId holderPersonaId)
    {
        HolderPersonaId = holderPersonaId;
    }

    public PrincipalId HolderPersonaId { get; }

    public bool IsRevoked => _revoked;

    public void Revoke() => _revoked = true;
}

/// <summary>
/// Exclusive attenuated capability granted ONLY to the built-in Guide compartment authorizing non-focus-stealing
/// coach-marks and highlight rings on TransientSheetLayer (SPEC-UX-CAPABILITY-IDENTITY Section 6.3).
/// </summary>
public sealed class TransientOverlayCap
{
    private readonly List<GuideOverlayItem> _activeOverlays = [];
    private ulong _nextOverlayId = 1;
    private bool _revoked;
    private bool _suspended;

    public TransientOverlayCap(ulong authorizedGuideCompartmentId)
    {
        AuthorizedGuideCompartmentId = authorizedGuideCompartmentId;
    }

    public ulong AuthorizedGuideCompartmentId { get; }

    public bool IsRevoked => _revoked;

    public bool IsSuspended
    {
        get => _suspended;
        set
        {
            _suspended = value;
            if (value)
            {
                _activeOverlays.Clear();
            }
        }
    }

    public IReadOnlyList<GuideOverlayItem> ActiveOverlays =>
        (_revoked || _suspended) ? [] : _activeOverlays;

    public UxResult<GuideOverlayItem> PlaceOverlay(
        ulong callerCompartmentId,
        ulong targetCompartmentId,
        RectF bounds,
        string calloutText,
        uint highlightRgba = 0xCC2B6CB0)
    {
        if (_revoked)
        {
            return UxResult.Fail<GuideOverlayItem>(UxErrorCodes.Revoked, "TransientOverlayCap has been revoked.");
        }

        if (_suspended)
        {
            return UxResult.Fail<GuideOverlayItem>(UxErrorCodes.PermissionDenied, "TransientOverlayCap is suspended.");
        }

        if (callerCompartmentId != AuthorizedGuideCompartmentId)
        {
            return UxResult.Fail<GuideOverlayItem>(
                UxErrorCodes.PermissionDenied,
                "Only the authorized Guide compartment may place TransientSheetLayer coach-mark overlays.");
        }

        var item = new GuideOverlayItem(_nextOverlayId++, targetCompartmentId, bounds, calloutText ?? string.Empty, highlightRgba);
        _activeOverlays.Add(item);
        return UxResult.Ok(item);
    }

    public void ClearOverlays() => _activeOverlays.Clear();

    public void Revoke()
    {
        _revoked = true;
        _activeOverlays.Clear();
    }
}
