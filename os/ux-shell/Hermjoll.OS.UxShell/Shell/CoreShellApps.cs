using System.Collections.Immutable;
using System.Globalization;
using Hermjoll.OS.IdentityPayments.Identity;
using Hermjoll.OS.IdentityPayments.Payments;
using Hermjoll.OS.Microkernel.Capabilities;
using Hermjoll.OS.Microkernel.Isolation;
using Hermjoll.OS.Persistence.Checkpoints;
using Hermjoll.OS.UxShell.Input;
using Hermjoll.OS.UxShell.Scene;
using Laeradr.Isa.Model;
using Laeradr.Peripherals.Audio.Mixer;
using Laeradr.Peripherals.Bus;
using Verdandi.Compiler;
using Verdandi.Frontend;

namespace Hermjoll.OS.UxShell.Shell;

/// <summary>
/// Redacted machine-wide system log entry accessible via SystemLogReadCap.
/// </summary>
public sealed record SystemLogRecord(
    ulong RecordId,
    ulong ClockTicks,
    LogSeverity Severity,
    string Subsystem,
    string RedactedMessage);

/// <summary>
/// Machine-wide System Log service enforcing strict redaction of secrets, private keys,
/// ReadCap keys, and private compartment payloads, queried via IMetadataQueryView.
/// </summary>
public sealed class SystemLogService
{
    private static readonly string[] SecretMarkers =
    [
        "PRIVATE_KEY",
        "VAULT_SECRET",
        "READCAP_KEY",
        "SHAMIR_SHARE",
        "PASSPHRASE",
        "SECRET",
        "TOKEN",
    ];

    private readonly List<SystemLogRecord> _records = [];
    private ulong _nextRecordId = 1;
    private int _retentionLimit = 2048;

    public int RetentionLimit => _retentionLimit;

    public SystemLogRecord Append(ulong clockTicks, LogSeverity severity, string subsystem, string message)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subsystem);
        var sanitized = RedactSensitiveText(message ?? string.Empty);
        var record = new SystemLogRecord(_nextRecordId++, clockTicks, severity, subsystem, sanitized);
        _records.Add(record);
        if (_records.Count > _retentionLimit)
        {
            _records.RemoveAt(0);
        }

        return record;
    }

    public UxResult ConfigureRetention(CapabilityTable? holderTable, uint logAdminCapHandle, int newRetentionLimit, ulong clockTicks = 0)
    {
        var auth = MachineAdminCapSet.AuthorizeAdminHandle(
            holderTable,
            logAdminCapHandle,
            OsResourceKind.LogStream,
            AdminCapActorIds.SystemLogAdmin,
            clockTicks: clockTicks);
        if (!auth.Succeeded)
        {
            return auth;
        }

        if (newRetentionLimit is < 16 or > 65536)
        {
            return UxResult.Fail(UxErrorCodes.InvalidArgument, "Retention limit must be between 16 and 65536.");
        }

        _retentionLimit = newRetentionLimit;
        return UxResult.Ok();
    }

    public UxResult<IReadOnlyList<MetadataItem>> QueryLog(SystemLogReadCap readCap, MetadataQuery query)
    {
        ArgumentNullException.ThrowIfNull(readCap);
        ArgumentNullException.ThrowIfNull(query);
        if (readCap.IsRevoked)
        {
            return UxResult.Fail<IReadOnlyList<MetadataItem>>(UxErrorCodes.Revoked, "SystemLogReadCap has been revoked.");
        }

        var items = new List<MetadataItem>(_records.Count);
        for (var i = 0; i < _records.Count; i++)
        {
            var r = _records[i];
            var attrs = ImmutableDictionary<string, string>.Empty
                .Add("severity", r.Severity.ToString())
                .Add("subsystem", r.Subsystem);
            items.Add(new MetadataItem(
                r.RecordId.ToString(CultureInfo.InvariantCulture),
                $"[{r.Severity}] {r.Subsystem}",
                "hermjoll/system/log",
                PrincipalId.Zero,
                PrincipalId.Zero,
                r.ClockTicks,
                [r.Subsystem, r.Severity.ToString()],
                r.RedactedMessage,
                attrs));
        }

        return UxResult.Ok<IReadOnlyList<MetadataItem>>(MetadataQueryEngine.Execute(items, query));
    }

    public static string RedactSensitiveText(string raw)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return string.Empty;
        }

        var output = raw;
        for (var i = 0; i < SecretMarkers.Length; i++)
        {
            var marker = SecretMarkers[i];
            var searchFrom = 0;
            while (searchFrom < output.Length)
            {
                var idx = output.IndexOf(marker, searchFrom, StringComparison.OrdinalIgnoreCase);
                if (idx < 0)
                {
                    break;
                }

                // Skip over the marker name, optional ':'/'=' separator, and following spaces/tabs.
                var scan = idx + marker.Length;
                while (scan < output.Length && (output[scan] == ' ' || output[scan] == '\t'))
                {
                    scan++;
                }

                if (scan < output.Length && (output[scan] == '=' || output[scan] == ':'))
                {
                    scan++;
                    while (scan < output.Length && (output[scan] == ' ' || output[scan] == '\t'))
                    {
                        scan++;
                    }
                }

                int end;
                if (scan < output.Length && (output[scan] == '"' || output[scan] == '\''))
                {
                    var quote = output[scan];
                    var relClose = output.AsSpan(scan + 1).IndexOf(quote);
                    var close = relClose >= 0 ? scan + 1 + relClose : -1;
                    end = close >= 0 ? close + 1 : output.Length;
                }
                else
                {
                    // Redact through statement/line terminator (never leaks multi-word passphrases!).
                    end = output.IndexOfAny([';', '\r', '\n'], scan);
                    if (end < 0)
                    {
                        end = output.Length;
                    }
                }

                output = string.Concat(output.AsSpan(0, idx), "[REDACTED]", output.AsSpan(end));
                searchFrom = idx + 10;
            }
        }

        return output;
    }
}

/// <summary>
/// Built-in Core System Object #1: System Status &amp; Machine-Wide System Log (default in every new Gallery).
/// Implements IMetadataQueryView over hardware devices, FLIP peers, T0-T3 cache health, power, and Audio DSP telemetry.
/// </summary>
public sealed class SystemStatusApp : IMetadataQueryView
{
    private readonly SystemLogService _systemLog;
    private readonly List<MetadataItem> _statusItems = [];

    public SystemStatusApp(SystemLogService systemLog)
    {
        ArgumentNullException.ThrowIfNull(systemLog);
        _systemLog = systemLog;
    }

    public SystemLogService SystemLog => _systemLog;

    public int ConfiguredDpiScaleMilli { get; private set; } = 1000;

    public ulong ConfiguredIdleLockTimeoutSec { get; private set; } = 900;

    public void UpdateDeviceStatus(string deviceId, string name, DeviceKind kind, DeviceState state, ulong clockTicks)
    {
        _statusItems.RemoveAll(i => string.Equals(i.Id, $"dev:{deviceId}", StringComparison.Ordinal));
        var attrs = ImmutableDictionary<string, string>.Empty
            .Add("device_kind", kind.ToString())
            .Add("state", state.ToString());
        _statusItems.Add(new MetadataItem(
            $"dev:{deviceId}",
            name,
            $"hermjoll/hardware/{kind}",
            PrincipalId.Zero,
            PrincipalId.Zero,
            clockTicks,
            ["hardware", kind.ToString(), state.ToString()],
            $"{name} ({kind}) is {state}",
            attrs));
    }

    public void UpdateNetworkPeerStatus(string peerId, string summary, ulong clockTicks)
    {
        _statusItems.RemoveAll(i => string.Equals(i.Id, $"peer:{peerId}", StringComparison.Ordinal));
        _statusItems.Add(new MetadataItem(
            $"peer:{peerId}",
            $"FLIP Peer {peerId}",
            "hermjoll/network/peer",
            PrincipalId.Zero,
            PrincipalId.Zero,
            clockTicks,
            ["network", "flip"],
            summary));
    }

    public void UpdateCacheTierTelemetry(string summary, ulong clockTicks)
    {
        _statusItems.RemoveAll(static i => string.Equals(i.Id, "cache:tiers", StringComparison.Ordinal));
        _statusItems.Add(new MetadataItem(
            "cache:tiers",
            "T0-T3 Cache Health",
            "hermjoll/storage/cache",
            PrincipalId.Zero,
            PrincipalId.Zero,
            clockTicks,
            ["storage", "persistence"],
            summary));
    }

    /// <summary>
    /// Updates machine-level configuration strictly gated by MachineConfigCap (no ambient root!).
    /// </summary>
    public UxResult UpdateMachineConfig(
        CapabilityTable? holderTable,
        uint machineConfigCapHandle,
        int dpiScaleMilli,
        ulong idleLockTimeoutSec,
        ulong clockTicks = 0)
    {
        var auth = MachineAdminCapSet.AuthorizeAdminHandle(
            holderTable,
            machineConfigCapHandle,
            OsResourceKind.Device,
            AdminCapActorIds.MachineConfig,
            clockTicks: clockTicks);
        if (!auth.Succeeded)
        {
            return auth;
        }

        if (dpiScaleMilli is < 500 or > 4000)
        {
            return UxResult.Fail(UxErrorCodes.InvalidArgument, "DPI scale out of bounds.");
        }

        ConfiguredDpiScaleMilli = dpiScaleMilli;
        ConfiguredIdleLockTimeoutSec = idleLockTimeoutSec;
        _systemLog.Append(clockTicks, LogSeverity.Info, "MachineConfig", $"Updated DPI={dpiScaleMilli} IdleLock={idleLockTimeoutSec}s");
        return UxResult.Ok();
    }

    public UxResult<IReadOnlyList<MetadataItem>> QuerySystemLog(SystemLogReadCap readCap, MetadataQuery query) =>
        _systemLog.QueryLog(readCap, query);

    public IReadOnlyList<MetadataItem> QueryItems(MetadataQuery query) =>
        MetadataQueryEngine.Execute(_statusItems, query);
}

/// <summary>
/// Built-in Core System Object #2: Guide — System Documentation &amp; Interactive Tutorial
/// holding the exclusive attenuated TransientOverlayCap.
/// </summary>
public sealed class GuideApp : IMetadataQueryView
{
    private readonly List<MetadataItem> _chapters = [];

    public GuideApp(ulong guideCompartmentId, TransientOverlayCap overlayCap)
    {
        ArgumentNullException.ThrowIfNull(overlayCap);
        GuideCompartmentId = guideCompartmentId;
        OverlayCap = overlayCap;

        AddChapter("getting-started", "Welcome to the Curved Gallery", "Arrange compartments in sparse slots without clumping.");
        AddChapter("capabilities", "Capabilities & Attenuation Cards", "Drag items across compartments safely with monotonic attenuation.");
        AddChapter("live-coding", "Inspect & Fork Live Verdandi Code", "Open Code on any compartment to preview, commit, or rollback.");
    }

    public ulong GuideCompartmentId { get; }

    public TransientOverlayCap OverlayCap { get; }

    public void AddChapter(string id, string title, string body)
    {
        _chapters.Add(new MetadataItem(
            id,
            title,
            "hermjoll/guide/chapter",
            PrincipalId.Zero,
            PrincipalId.Zero,
            (ulong)_chapters.Count + 1,
            ["guide", "tutorial"],
            body));
    }

    public UxResult<GuideOverlayItem> ShowCoachMark(ulong targetCompartmentId, RectF bounds, string calloutText) =>
        OverlayCap.PlaceOverlay(GuideCompartmentId, targetCompartmentId, bounds, calloutText);

    public IReadOnlyList<MetadataItem> QueryItems(MetadataQuery query) =>
        MetadataQueryEngine.Execute(_chapters, query);
}

/// <summary>
/// Deterministic display &amp; interaction row for one registered Persona inside the
/// interactive Persona Picker compartment.
/// </summary>
public sealed record PersonaPickerRow(
    PrincipalId PersonaId,
    string Petname,
    string DomainLabel,
    long BalanceMicroJoules,
    string FormattedBalance,
    bool IsVisibleInGallery,
    bool IsActiveCreationTarget,
    int CompartmentCount);

/// <summary>
/// Built-in Core System Object #3: Interactive Persona Picker compartment state exposing
/// deterministic ordered Persona rows (with live compartment counts and formatted μJ/mJ/J EnergyCredit balances),
/// active creation-target Persona tracking, and live Gallery visibility/input/audio filtering.
/// </summary>
public sealed class PersonaPickerApp : IMetadataQueryView
{
    private readonly PersonaPickerController _controller;
    private readonly FocusManager? _focusManager;
    private PrincipalId _activeCreationPersonaId;

    public PersonaPickerApp(
        PersonaPickerController controller,
        PrincipalId? initialActiveCreationPersonaId = null,
        FocusManager? focusManager = null)
    {
        ArgumentNullException.ThrowIfNull(controller);
        _controller = controller;
        _focusManager = focusManager;

        if (initialActiveCreationPersonaId is PrincipalId initial && !initial.IsZero)
        {
            _activeCreationPersonaId = initial;
        }
        else
        {
            var badges = controller.ListAllPersonaBadges();
            if (badges.Length > 0)
            {
                var best = badges[0];
                for (var i = 1; i < badges.Length; i++)
                {
                    if (CompareRowOrder(badges[i].Petname, badges[i].DomainLabel, badges[i].PersonaId, best.Petname, best.DomainLabel, best.PersonaId) < 0)
                    {
                        best = badges[i];
                    }
                }

                _activeCreationPersonaId = best.PersonaId;
            }
        }
    }

    public PersonaPickerController Controller => _controller;

    public PrincipalId ActiveCreationPersonaId => _activeCreationPersonaId;

    /// <summary>
    /// Tracks which Persona newly created compartments belong to.
    /// </summary>
    public void SetActiveCreationPersona(PrincipalId personaId)
    {
        if (personaId.IsZero)
        {
            throw new ArgumentException("Active creation PersonaId cannot be zero.", nameof(personaId));
        }

        _activeCreationPersonaId = personaId;
    }

    /// <summary>
    /// Builds deterministic ordered rows for every registered Persona, including live compartment counts
    /// and formatted signed EnergyCredit (<c>μJ</c>/<c>mJ</c>/<c>J</c>) balances.
    /// </summary>
    public ImmutableArray<PersonaPickerRow> BuildRows(
        GalleryState galleryState,
        Func<PrincipalId, long>? balanceLookup = null)
    {
        ArgumentNullException.ThrowIfNull(galleryState);

        var compartmentCounts = new Dictionary<PrincipalId, int>();
        foreach (var comp in galleryState.Compartments.Values)
        {
            compartmentCounts.TryGetValue(comp.OwningPersonaId, out var count);
            compartmentCounts[comp.OwningPersonaId] = count + 1;
        }

        var badges = _controller.ListAllPersonaBadges();
        var seen = new HashSet<PrincipalId>(badges.Length + compartmentCounts.Count);
        var rows = new List<PersonaPickerRow>(badges.Length + compartmentCounts.Count);
        for (var i = 0; i < badges.Length; i++)
        {
            var badge = badges[i];
            if (!seen.Add(badge.PersonaId))
            {
                continue;
            }

            var balance = balanceLookup is not null ? balanceLookup(badge.PersonaId) : badge.SignedEnergyMicroJoules;
            var formatted = CurrencyIds.FormatEnergyMicroJoules(balance, includePositiveSign: true);
            rows.Add(new PersonaPickerRow(
                PersonaId: badge.PersonaId,
                Petname: badge.Petname,
                DomainLabel: badge.DomainLabel,
                BalanceMicroJoules: balance,
                FormattedBalance: formatted,
                IsVisibleInGallery: galleryState.IsPersonaEnabled(badge.PersonaId),
                IsActiveCreationTarget: !_activeCreationPersonaId.IsZero && badge.PersonaId == _activeCreationPersonaId,
                CompartmentCount: compartmentCounts.GetValueOrDefault(badge.PersonaId)));
        }

        // Also include any unregistered compartment-owning Persona (e.g., from HGAL restore or remote attach)
        // via fallback badge so its compartments can always be inspected and filtered.
        foreach (var (ownerId, count) in compartmentCounts)
        {
            if (ownerId.IsZero || !seen.Add(ownerId))
            {
                continue;
            }

            var fallback = _controller.BuildBadge(ownerId);
            var balance = balanceLookup is not null ? balanceLookup(ownerId) : fallback.SignedEnergyMicroJoules;
            var formatted = CurrencyIds.FormatEnergyMicroJoules(balance, includePositiveSign: true);
            rows.Add(new PersonaPickerRow(
                PersonaId: ownerId,
                Petname: fallback.Petname,
                DomainLabel: fallback.DomainLabel,
                BalanceMicroJoules: balance,
                FormattedBalance: formatted,
                IsVisibleInGallery: galleryState.IsPersonaEnabled(ownerId),
                IsActiveCreationTarget: !_activeCreationPersonaId.IsZero && ownerId == _activeCreationPersonaId,
                CompartmentCount: count));
        }

        rows.Sort(static (a, b) => CompareRowOrder(a.Petname, a.DomainLabel, a.PersonaId, b.Petname, b.DomainLabel, b.PersonaId));

        return [.. rows];
    }

    private static int CompareRowOrder(
        string petA, string domA, PrincipalId idA,
        string petB, string domB, PrincipalId idB)
    {
        var nameCmp = string.Compare(petA, petB, StringComparison.OrdinalIgnoreCase);
        if (nameCmp != 0)
        {
            return nameCmp;
        }

        nameCmp = string.Compare(petA, petB, StringComparison.Ordinal);
        if (nameCmp != 0)
        {
            return nameCmp;
        }

        var domainCmp = string.Compare(domA, domB, StringComparison.OrdinalIgnoreCase);
        if (domainCmp != 0)
        {
            return domainCmp;
        }

        domainCmp = string.Compare(domA, domB, StringComparison.Ordinal);
        if (domainCmp != 0)
        {
            return domainCmp;
        }

        return string.Compare(idA.ToString(), idB.ToString(), StringComparison.Ordinal);
    }

    /// <summary>
    /// Toggles a Persona's live Gallery visibility On/Off via <see cref="GallerySceneGraph.SetPersonaVisibility"/>,
    /// fading/blocking compartments, safely clearing focus when hidden, and muting/unmuting spatial Audio DSP routes.
    /// Returns the new visibility state (<c>true</c> = visible, <c>false</c> = filtered off).
    /// </summary>
    public bool TogglePersonaVisibility(
        PrincipalId personaId,
        GallerySceneGraph sceneGraph,
        AudioDspEdgeActor? audioDsp = null,
        FocusManager? focusManager = null)
    {
        ArgumentNullException.ThrowIfNull(sceneGraph);
        if (personaId.IsZero)
        {
            throw new ArgumentException("PersonaId cannot be zero.", nameof(personaId));
        }

        var nextVisible = !sceneGraph.State.IsPersonaEnabled(personaId);
        sceneGraph.SetPersonaVisibility(personaId, nextVisible, audioDsp);
        if (!nextVisible)
        {
            (focusManager ?? _focusManager)?.OnPersonaFilteredOff(personaId, sceneGraph.State);
        }

        return nextVisible;
    }

    public IReadOnlyList<MetadataItem> QueryItems(MetadataQuery query)
    {
        var badges = _controller.ListAllPersonaBadges();
        var items = new List<MetadataItem>(badges.Length);
        for (var i = 0; i < badges.Length; i++)
        {
            var b = badges[i];
            var isActiveTarget = !_activeCreationPersonaId.IsZero && b.PersonaId == _activeCreationPersonaId;
            var attrs = ImmutableDictionary<string, string>.Empty
                .Add("energy_balance", b.FormattedEnergyBalance)
                .Add("domain_label", b.DomainLabel)
                .Add("active_creation_target", isActiveTarget ? "true" : "false");
            items.Add(new MetadataItem(
                b.PersonaId.ToString(),
                b.CompactDisplayText,
                "hermjoll/identity/persona",
                b.PersonaId,
                b.OwningDomainId,
                0,
                string.IsNullOrEmpty(b.DomainLabel) ? ["persona"] : ["persona", b.DomainLabel],
                b.CompactDisplayText,
                attrs));
        }

        return MetadataQueryEngine.Execute(items, query);
    }
}

/// <summary>
/// Audience scope for a Journal Channel entry.
/// </summary>
public enum ChannelAudienceScope
{
    World = 0,
    Domain = 1,
    ExplicitPersonas = 2,
}

/// <summary>
/// Link opening mode for browser-style Hypertext Mesh navigation.
/// </summary>
public enum LinkOpenMode
{
    InPlace = 0,
    NewTab = 1,
    NewCompartment = 2,
}

/// <summary>
/// Private-by-default annotation attached to a Journal entry (visible to others ONLY when granted CommentCap).
/// </summary>
public sealed record JournalAnnotation(
    ulong AnnotationId,
    PrincipalId AuthorPersona,
    string Body,
    ulong TimestampTicks,
    bool SharedWithCommentCap);

/// <summary>
/// Threaded entry in a Journal / Channel / Hypertext Mesh.
/// </summary>
public sealed class JournalEntry
{
    private readonly List<JournalAnnotation> _annotations = [];
    private readonly List<ContentHash> _outboundLinks = [];

    public JournalEntry(
        ulong entryId,
        ulong? parentEntryId,
        string subject,
        string body,
        PrincipalId authorPersona,
        PrincipalId domainId,
        ChannelAudienceScope audience,
        ImmutableArray<PrincipalId> explicitRecipients,
        ulong timestampTicks,
        bool isPrivateEmail = false)
    {
        EntryId = entryId;
        ParentEntryId = parentEntryId;
        Subject = subject;
        Body = body;
        AuthorPersona = authorPersona;
        DomainId = domainId;
        Audience = audience;
        ExplicitRecipients = explicitRecipients.IsDefault ? [] : explicitRecipients;
        TimestampTicks = timestampTicks;
        IsPrivateEmail = isPrivateEmail;
        ContentHash = ContentHash.ComputeSha256(System.Text.Encoding.UTF8.GetBytes($"{entryId}:{subject}:{body}"));
    }

    public ulong EntryId { get; }

    public ulong? ParentEntryId { get; }

    public string Subject { get; }

    public string Body { get; }

    public PrincipalId AuthorPersona { get; }

    public PrincipalId DomainId { get; }

    public ChannelAudienceScope Audience { get; }

    public ImmutableArray<PrincipalId> ExplicitRecipients { get; }

    public ulong TimestampTicks { get; }

    public bool IsPrivateEmail { get; }

    public bool IsUnread { get; set; } = true;

    public ContentHash ContentHash { get; }

    public IReadOnlyList<JournalAnnotation> Annotations => _annotations;

    public IReadOnlyList<ContentHash> OutboundLinks => _outboundLinks;

    public void AddOutboundLink(ContentHash targetHash) => _outboundLinks.Add(targetHash);

    public JournalAnnotation AddAnnotation(ulong id, PrincipalId author, string body, ulong timestampTicks, bool hasCommentCap)
    {
        var ann = new JournalAnnotation(id, author, body, timestampTicks, hasCommentCap);
        _annotations.Add(ann);
        return ann;
    }

    public IReadOnlyList<JournalAnnotation> GetVisibleAnnotationsFor(PrincipalId viewerPersona)
    {
        var list = new List<JournalAnnotation>();
        for (var i = 0; i < _annotations.Count; i++)
        {
            var a = _annotations[i];
            if (a.AuthorPersona == viewerPersona || a.SharedWithCommentCap)
            {
                list.Add(a);
            }
        }

        return list;
    }
}

/// <summary>
/// Built-in Core System Object #4: Netscape Navigator 3–inspired threaded Journal / Channels /
/// Private "Email" (reciprocal CommentCap) / Hypertext Mesh viewer with browser-style tabs.
/// </summary>
public sealed class JournalAndMeshApp : IMetadataQueryView
{
    private readonly List<JournalEntry> _entries = [];
    private ulong _nextEntryId = 1;
    private ulong _nextAnnotationId = 1;
    private ulong _nextTabId = 1;

    public IReadOnlyList<JournalEntry> Entries => _entries;

    public JournalEntry PublishEntry(
        string subject,
        string body,
        PrincipalId authorPersona,
        PrincipalId domainId,
        ChannelAudienceScope audience,
        ulong timestampTicks,
        ulong? parentEntryId = null,
        ImmutableArray<PrincipalId> explicitRecipients = default)
    {
        var entry = new JournalEntry(
            _nextEntryId++,
            parentEntryId,
            subject,
            body,
            authorPersona,
            domainId,
            audience,
            explicitRecipients,
            timestampTicks,
            isPrivateEmail: false);
        _entries.Add(entry);
        return entry;
    }

    /// <summary>
    /// Private "Email" is simply a private Channel entry granting reciprocal CommentCaps to recipients.
    /// </summary>
    public JournalEntry SendPrivateEmail(
        string subject,
        string body,
        PrincipalId senderPersona,
        PrincipalId domainId,
        ImmutableArray<PrincipalId> recipientPersonas,
        ulong timestampTicks,
        ContentHash? attachedCapHash = null)
    {
        var entry = new JournalEntry(
            _nextEntryId++,
            parentEntryId: null,
            subject,
            body,
            senderPersona,
            domainId,
            ChannelAudienceScope.ExplicitPersonas,
            recipientPersonas,
            timestampTicks,
            isPrivateEmail: true);
        if (attachedCapHash is ContentHash h)
        {
            entry.AddOutboundLink(h);
        }

        _entries.Add(entry);
        return entry;
    }

    public JournalAnnotation AnnotateEntry(ulong entryId, PrincipalId authorPersona, string text, ulong timestampTicks, bool holdsCommentCap)
    {
        var entry = _entries.First(e => e.EntryId == entryId);
        return entry.AddAnnotation(_nextAnnotationId++, authorPersona, text, timestampTicks, holdsCommentCap);
    }

    /// <summary>
    /// Activates a Hypertext Mesh CapLink in-place, in a new tab, or in a new adjacent Gallery compartment.
    /// </summary>
    public UxResult<CompartmentNode> OpenHypertextLink(
        CompartmentNode currentViewer,
        string targetTitle,
        ContentHash targetHash,
        LinkOpenMode mode,
        GallerySceneGraph? sceneGraph = null,
        GalleryRegistry? registry = null)
    {
        ArgumentNullException.ThrowIfNull(currentViewer);
        if (currentViewer.Tabs.Count == 0)
        {
            currentViewer.AddTab(_nextTabId++, currentViewer.Title, ContentHash.Zero);
        }

        switch (mode)
        {
            case LinkOpenMode.InPlace:
                currentViewer.Tabs[currentViewer.ActiveTabIndex].NavigateInPlace(targetTitle, targetHash);
                return UxResult.Ok(currentViewer);

            case LinkOpenMode.NewTab:
                currentViewer.AddTab(_nextTabId++, targetTitle, targetHash, activate: true);
                return UxResult.Ok(currentViewer);

            case LinkOpenMode.NewCompartment:
                {
                    if (sceneGraph is null || registry is null)
                    {
                        return UxResult.Fail<CompartmentNode>(UxErrorCodes.InvalidArgument, "SceneGraph and GalleryRegistry required for NewCompartment.");
                    }

                    var newSlot = new GallerySlot(currentViewer.Slot.Row, currentViewer.Slot.ColEndExclusive, 1, 1);
                    var spawned = new CompartmentNode(
                        registry.AllocateCompartmentId(),
                        targetTitle,
                        currentViewer.OwningPersonaId,
                        currentViewer.OwningDomainId,
                        newSlot,
                        appKind: "hermjoll/mesh/viewer");
                    spawned.AddTab(_nextTabId++, targetTitle, targetHash);
                    var placeRes = sceneGraph.TryPlaceCompartment(spawned, newSlot, allowDisplace: true);
                    return placeRes.Succeeded
                        ? UxResult.Ok(spawned)
                        : UxResult.Fail<CompartmentNode>(placeRes.ErrorCode, placeRes.Message);
                }

            default:
                return UxResult.Fail<CompartmentNode>(UxErrorCodes.InvalidArgument, "Unknown LinkOpenMode.");
        }
    }

    public IReadOnlyList<MetadataItem> QueryItems(MetadataQuery query)
    {
        var items = new List<MetadataItem>(_entries.Count);
        for (var i = 0; i < _entries.Count; i++)
        {
            var e = _entries[i];
            var attrs = ImmutableDictionary<string, string>.Empty
                .Add("subject", e.Subject)
                .Add("annotations", e.Annotations.Count.ToString(CultureInfo.InvariantCulture))
                .Add("unread", e.IsUnread ? "true" : "false")
                .Add("audience", e.Audience.ToString());
            items.Add(new MetadataItem(
                e.EntryId.ToString(CultureInfo.InvariantCulture),
                e.Subject,
                e.IsPrivateEmail ? "hermjoll/journal/private-email" : "hermjoll/journal/thread",
                e.AuthorPersona,
                e.DomainId,
                e.TimestampTicks,
                [e.Audience.ToString(), e.IsPrivateEmail ? "email" : "channel"],
                e.Body,
                attrs));
        }

        return MetadataQueryEngine.Execute(items, query);
    }
}

/// <summary>
/// Trusted Contact card backed by Zooko-safe PetnameBook and PersonaBadgeView.
/// </summary>
public sealed class ContactCard
{
    public ContactCard(PrincipalId personaId, PersonaBadgeView badge, bool isIntroduced)
    {
        PersonaId = personaId;
        Badge = badge;
        IsIntroduced = isIntroduced;
    }

    public PrincipalId PersonaId { get; }

    public PersonaBadgeView Badge { get; set; }

    public bool IsIntroduced { get; set; }

    public string? PostalAddress { get; set; }

    public string? PhoneNumber { get; set; }
}

/// <summary>
/// Built-in Core System Object #5: Contacts (Zooko-safe PetnameBook + Persona EnergyCredit cards +
/// online/offline Introductions + typed drop target).
/// </summary>
public sealed class ContactsApp : IMetadataQueryView, IDropTarget
{
    private readonly IdentityService _identityService;
    private readonly PersonaPickerController _personaPicker;
    private readonly OfflineIntroductionManager _offlineIntros;
    private readonly JournalAndMeshApp _journal;
    private readonly Dictionary<PrincipalId, ContactCard> _cards = [];
    private readonly List<DropDelivery> _receivedDrops = [];

    public ContactsApp(
        ulong compartmentId,
        IdentityService identityService,
        PersonaPickerController personaPicker,
        OfflineIntroductionManager offlineIntros,
        JournalAndMeshApp journal,
        CapabilityTable targetCapTable)
    {
        ArgumentNullException.ThrowIfNull(identityService);
        ArgumentNullException.ThrowIfNull(personaPicker);
        ArgumentNullException.ThrowIfNull(offlineIntros);
        ArgumentNullException.ThrowIfNull(journal);
        ArgumentNullException.ThrowIfNull(targetCapTable);

        CompartmentId = compartmentId;
        _identityService = identityService;
        _personaPicker = personaPicker;
        _offlineIntros = offlineIntros;
        _journal = journal;
        TargetCapTable = targetCapTable;
    }

    public ulong CompartmentId { get; }

    public string TargetKind => "contacts-persona";

    public CapabilityTable? TargetCapTable { get; }

    public PrincipalId ActiveDropRecipientPersona { get; set; }

    public PrincipalId ActiveViewerPersona { get; set; }

    public IReadOnlyDictionary<PrincipalId, ContactCard> Cards => _cards;

    public IReadOnlyList<DropDelivery> ReceivedDrops => _receivedDrops;

    public ContactCard UpsertContact(PrincipalId viewerPersona, PrincipalId contactPersona, string petname, bool isIntroduced = true)
    {
        _identityService.SetPetname(viewerPersona, contactPersona, petname);
        var badge = _personaPicker.BuildBadge(contactPersona) with { Petname = petname };
        var card = new ContactCard(contactPersona, badge, isIntroduced);
        _cards[contactPersona] = card;
        return card;
    }

    public OfflineIntroToken CreateOfflineIntroduction(PrincipalId issuerPersona, IntroductionCapKind caps, ulong nowTicks, ulong ttlTicks = 86_400_000UL) =>
        _offlineIntros.CreateOfflineIntroduction(issuerPersona, caps, nowTicks, ttlTicks);

    public UxResult<OfflineIntroReceipt> AcceptOfflineIntroduction(
        string passphrase,
        PrincipalId acceptorPersona,
        CapabilityTable issuerCapTable,
        CapabilityTable acceptorCapTable,
        ulong nowTicks)
    {
        var res = _offlineIntros.AcceptOfflineIntroduction(passphrase, acceptorPersona, issuerCapTable, acceptorCapTable, nowTicks);
        if (res.Succeeded)
        {
            var r = res.Value!;
            if (_cards.TryGetValue(r.IssuerPersonaId, out var c))
            {
                c.IsIntroduced = true;
            }
            else
            {
                _cards[r.IssuerPersonaId] = new ContactCard(r.IssuerPersonaId, _personaPicker.BuildBadge(r.IssuerPersonaId), isIntroduced: true);
            }
        }

        return res;
    }

    public DropProbeResult ProbeHover(DragOffer offer)
    {
        ArgumentNullException.ThrowIfNull(offer);
        return TypedDragAndDropBroker.ResolveDefaultSemanticAction(offer.TypeTag, TargetKind);
    }

    public void ReceiveDrop(DropDelivery delivery)
    {
        ArgumentNullException.ThrowIfNull(delivery);
        _receivedDrops.Add(delivery);

        if (delivery.TypeTag == DragTypeTags.CapRef && !ActiveDropRecipientPersona.IsZero)
        {
            _journal.SendPrivateEmail(
                $"Shared: {delivery.PreviewLabel}",
                $"Attached capability: {delivery.GrantedDescriptor?.DisplayLabel ?? delivery.PreviewLabel}",
                ActiveViewerPersona,
                PrincipalId.Zero,
                [ActiveDropRecipientPersona],
                timestampTicks: (ulong)_receivedDrops.Count);
        }
        else if (delivery.TypeTag == DragTypeTags.PhysicalAddress &&
                 _cards.TryGetValue(ActiveDropRecipientPersona, out var addrCard))
        {
            addrCard.PostalAddress = delivery.PlainValue;
        }
        else if (delivery.TypeTag == DragTypeTags.PhoneNumber &&
                 _cards.TryGetValue(ActiveDropRecipientPersona, out var phoneCard))
        {
            phoneCard.PhoneNumber = delivery.PlainValue;
        }
    }

    public IReadOnlyList<MetadataItem> QueryItems(MetadataQuery query)
    {
        var items = new List<MetadataItem>(_cards.Count);
        foreach (var card in _cards.Values)
        {
            var refreshedBadge = _personaPicker.BuildBadge(card.PersonaId) with { Petname = card.Badge.Petname };
            card.Badge = refreshedBadge;
            var attrs = ImmutableDictionary<string, string>.Empty
                .Add("energy_balance", refreshedBadge.FormattedEnergyBalance)
                .Add("introduced", card.IsIntroduced ? "true" : "false");
            items.Add(new MetadataItem(
                card.PersonaId.ToString(),
                refreshedBadge.CompactDisplayText,
                "hermjoll/contacts/persona",
                card.PersonaId,
                refreshedBadge.OwningDomainId,
                0,
                ["contact", card.IsIntroduced ? "introduced" : "pending"],
                card.PostalAddress ?? string.Empty,
                attrs));
        }

        return MetadataQueryEngine.Execute(items, query);
    }
}

/// <summary>
/// Entry stored inside the persistent, searchable Multi-Item Clipboard.
/// </summary>
public sealed record ClipboardEntry(
    ulong ClipId,
    string TypeTag,
    string Label,
    string? PlainValue,
    CapDescriptor? CapDescriptor,
    PrincipalId OwningPersona,
    ulong TimestampTicks);

/// <summary>
/// Built-in Core System Object #6: Persistent, metadata-searchable Multi-Item Clipboard.
/// </summary>
public sealed class MultiItemClipboardApp : IMetadataQueryView, IDropTarget
{
    private readonly List<ClipboardEntry> _entries = [];
    private ulong _nextClipId = 1;

    public MultiItemClipboardApp(ulong compartmentId, CapabilityTable targetCapTable)
    {
        ArgumentNullException.ThrowIfNull(targetCapTable);
        CompartmentId = compartmentId;
        TargetCapTable = targetCapTable;
    }

    public ulong CompartmentId { get; }

    public string TargetKind => "clipboard";

    public CapabilityTable? TargetCapTable { get; }

    public IReadOnlyList<ClipboardEntry> Entries => _entries;

    public ClipboardEntry CopyValue(string typeTag, string label, string value, PrincipalId owningPersona, ulong timestampTicks)
    {
        var entry = new ClipboardEntry(_nextClipId++, typeTag, label, value, null, owningPersona, timestampTicks);
        _entries.Add(entry);
        return entry;
    }

    public ClipboardEntry CopyCapabilityReference(string label, CapDescriptor descriptor, PrincipalId owningPersona, ulong timestampTicks)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        var entry = new ClipboardEntry(_nextClipId++, DragTypeTags.CapRef, label, null, descriptor, owningPersona, timestampTicks);
        _entries.Add(entry);
        return entry;
    }

    public DropProbeResult ProbeHover(DragOffer offer)
    {
        ArgumentNullException.ThrowIfNull(offer);
        return TypedDragAndDropBroker.ResolveDefaultSemanticAction(offer.TypeTag, TargetKind);
    }

    public void ReceiveDrop(DropDelivery delivery)
    {
        ArgumentNullException.ThrowIfNull(delivery);
        _entries.Add(new ClipboardEntry(
            _nextClipId++,
            delivery.TypeTag,
            delivery.PreviewLabel,
            delivery.PlainValue,
            delivery.GrantedDescriptor,
            PrincipalId.Zero,
            (ulong)_entries.Count + 1));
    }

    public IReadOnlyList<MetadataItem> QueryItems(MetadataQuery query)
    {
        var items = new List<MetadataItem>(_entries.Count);
        for (var i = 0; i < _entries.Count; i++)
        {
            var e = _entries[i];
            items.Add(new MetadataItem(
                e.ClipId.ToString(CultureInfo.InvariantCulture),
                e.Label,
                e.TypeTag,
                e.OwningPersona,
                PrincipalId.Zero,
                e.TimestampTicks,
                ["clipboard", e.TypeTag],
                e.PlainValue ?? e.CapDescriptor?.DisplayLabel ?? string.Empty));
        }

        return MetadataQueryEngine.Execute(items, query);
    }
}

/// <summary>
/// Discovery scope for the unified Hermjoll Directory.
/// </summary>
public enum DirectoryScope
{
    Personal = 0,
    Domain = 1,
    Global = 2,
}

/// <summary>
/// Standardized 7-category DirectoryKind URI prefixes (SPEC-UX-PRINCIPLES Section 4.7).
/// </summary>
public static class DirectoryKinds
{
    public const string Utility = "hermjoll/utility/";
    public const string Journal = "hermjoll/journal/";
    public const string Mesh = "hermjoll/mesh/";
    public const string Media = "hermjoll/media/";
    public const string Asset = "hermjoll/asset/";
    public const string Service = "hermjoll/service/";
    public const string Community = "hermjoll/community/";

    public static readonly ImmutableArray<string> AllTopLevelPrefixes =
    [
        Utility,
        Journal,
        Mesh,
        Media,
        Asset,
        Service,
        Community,
    ];

    public static bool IsValidKind(string kindId)
    {
        if (string.IsNullOrWhiteSpace(kindId))
        {
            return false;
        }

        for (var i = 0; i < AllTopLevelPrefixes.Length; i++)
        {
            if (kindId.StartsWith(AllTopLevelPrefixes[i], StringComparison.Ordinal))
            {
                return kindId.Length > AllTopLevelPrefixes[i].Length;
            }
        }

        return false;
    }
}

/// <summary>
/// Published entry in the unified Hermjoll Directory.
/// </summary>
public sealed record DirectoryEntry(
    string EntryId,
    string Title,
    string DirectoryKind,
    DirectoryScope Scope,
    PrincipalId PublisherPersonaId,
    PrincipalId OwningDomainId,
    ContentHash ContentHash,
    ImmutableArray<string> Tags,
    string RequiredCapsSummary,
    ulong TimestampTicks,
    ulong? EnergyCreditRateHintMicroJoules = null,
    bool HasVerifiedSignature = true);

/// <summary>
/// Built-in Core System Object #7: Unified Object Catalog &amp; Standardized Ontology Directory.
/// </summary>
public sealed class DirectoryApp : IMetadataQueryView
{
    private readonly PersonaPickerController _personaPicker;
    private readonly List<DirectoryEntry> _entries = [];

    public DirectoryApp(PersonaPickerController personaPicker)
    {
        ArgumentNullException.ThrowIfNull(personaPicker);
        _personaPicker = personaPicker;
    }

    public IReadOnlyList<DirectoryEntry> Entries => _entries;

    public UxResult Publish(DirectoryEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (!DirectoryKinds.IsValidKind(entry.DirectoryKind))
        {
            return UxResult.Fail(UxErrorCodes.InvalidArgument, $"DirectoryKind '{entry.DirectoryKind}' does not match any standardized top-level ontology category.");
        }

        _entries.Add(entry);
        return UxResult.Ok();
    }

    public IReadOnlyList<MetadataItem> QueryByScope(DirectoryScope scope, MetadataQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        var filtered = new List<MetadataItem>();
        for (var i = 0; i < _entries.Count; i++)
        {
            if (_entries[i].Scope == scope)
            {
                filtered.Add(ToMetadataItem(_entries[i]));
            }
        }

        return MetadataQueryEngine.Execute(filtered, query);
    }

    public IReadOnlyList<MetadataItem> QueryItems(MetadataQuery query)
    {
        var items = new List<MetadataItem>(_entries.Count);
        for (var i = 0; i < _entries.Count; i++)
        {
            items.Add(ToMetadataItem(_entries[i]));
        }

        return MetadataQueryEngine.Execute(items, query);
    }

    private MetadataItem ToMetadataItem(DirectoryEntry e)
    {
        var pubBadge = _personaPicker.BuildBadge(e.PublisherPersonaId);
        var attrs = ImmutableDictionary<string, string>.Empty
            .Add("scope", e.Scope.ToString())
            .Add("publisher", pubBadge.CompactDisplayText)
            .Add("required_caps", e.RequiredCapsSummary)
            .Add("verified", e.HasVerifiedSignature ? "true" : "false");
        if (e.EnergyCreditRateHintMicroJoules is ulong rate)
        {
            attrs = attrs.Add("rate_hint", CurrencyIds.FormatEnergyMicroJoules(rate));
        }

        return new MetadataItem(
            e.EntryId,
            e.Title,
            e.DirectoryKind,
            e.PublisherPersonaId,
            e.OwningDomainId,
            e.TimestampTicks,
            e.Tags,
            e.RequiredCapsSummary,
            attrs);
    }
}

/// <summary>
/// Three strictly isolated Live Code Browser scopes (SPEC-UX-LIVE-CODING Section 1).
/// </summary>
public enum LiveCodeScope
{
    ViewerCode = 0,
    DocumentCode = 1,
    SystemAndTcbCode = 2,
}

/// <summary>
/// Foldable right-rail Verdandi effect/error handler section anchored to a happy-path line.
/// </summary>
public sealed class RightRailHandlerSection
{
    public RightRailHandlerSection(int anchorHappyPathLine, string pillLabel, string handlerBody)
    {
        AnchorHappyPathLine = anchorHappyPathLine;
        PillLabel = pillLabel;
        HandlerBody = handlerBody;
    }

    public int AnchorHappyPathLine { get; }

    public string PillLabel { get; }

    public string HandlerBody { get; set; }

    public bool IsExpanded { get; set; }
}

/// <summary>
/// Split editor presentation separating contiguous Happy-Path lines on the left (ZERO vertical gaps!)
/// from individually foldable Right-Rail Handler pills on the right.
/// </summary>
public sealed class VerdandiSplitEditorView
{
    private readonly List<string> _happyPathLines = [];
    private readonly List<RightRailHandlerSection> _rightRailHandlers = [];

    public IReadOnlyList<string> HappyPathLines => _happyPathLines;

    public IReadOnlyList<RightRailHandlerSection> RightRailHandlers => _rightRailHandlers;

    public static VerdandiSplitEditorView ParseSource(string verdandiSource)
    {
        ArgumentNullException.ThrowIfNull(verdandiSource);
        var view = new VerdandiSplitEditorView();
        var rawLines = verdandiSource.Split('\n');
        for (var i = 0; i < rawLines.Length; i++)
        {
            var line = rawLines[i].TrimEnd('\r');
            var trimmed = line.TrimStart();
            if ((trimmed.Length > 0 && trimmed[0] == '\\') ||
                trimmed.StartsWith("handle ", StringComparison.Ordinal) ||
                trimmed.StartsWith("errdefer ", StringComparison.Ordinal))
            {
                var anchor = Math.Max(0, view._happyPathLines.Count - 1);
                var pill = trimmed.Length > 28 ? trimmed[..28] + " ▸" : trimmed + " ▸";
                view._rightRailHandlers.Add(new RightRailHandlerSection(anchor, pill, trimmed));
            }
            else if (!string.IsNullOrWhiteSpace(trimmed))
            {
                // Happy path remains strictly contiguous with ZERO vertical whitespace gaps!
                view._happyPathLines.Add(line);
            }
        }

        return view;
    }

    public void SetAllHandlersExpanded(bool expanded)
    {
        for (var i = 0; i < _rightRailHandlers.Count; i++)
        {
            _rightRailHandlers[i].IsExpanded = expanded;
        }
    }

    public void AutoUnfoldOnDebugEffect(int happyPathLine)
    {
        for (var i = 0; i < _rightRailHandlers.Count; i++)
        {
            if (_rightRailHandlers[i].AnchorHappyPathLine == happyPathLine)
            {
                _rightRailHandlers[i].IsExpanded = true;
            }
        }
    }
}

/// <summary>
/// Smalltalk-style Structural Code Browser item (Package -> Type/Actor/Struct -> Function/Handler).
/// </summary>
public sealed record CodeBrowserSymbol(
    string PackageName,
    string TypeName,
    string MemberName,
    ContentHash AstHash,
    string SourceCode,
    LiveCodeScope Scope);

/// <summary>
/// Local personal fork of a Directory-sourced CodeBundle with CoW Preview &amp; Commit/Rollback tracking.
/// </summary>
public sealed class LocalCodeFork
{
    private string _workingSource;

    public LocalCodeFork(
        string moduleId,
        LiveCodeScope scope,
        ContentHash baseHash,
        string baseSource,
        PrincipalId forkOwnerPersona,
        PrincipalId upstreamMaintainerPersona)
    {
        ModuleId = moduleId;
        Scope = scope;
        BaseHash = baseHash;
        CommittedSource = baseSource;
        CommittedHash = baseHash;
        _workingSource = baseSource;
        ForkOwnerPersona = forkOwnerPersona;
        UpstreamMaintainerPersona = upstreamMaintainerPersona;
    }

    public string ModuleId { get; }

    public LiveCodeScope Scope { get; }

    public ContentHash BaseHash { get; }

    public ContentHash CommittedHash { get; internal set; }

    public string CommittedSource { get; internal set; }

    public ContentHash? RollbackHash { get; internal set; }

    public string? RollbackSource { get; internal set; }

    public string WorkingSource
    {
        get => _workingSource;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            if (!string.Equals(_workingSource, value, StringComparison.Ordinal))
            {
                _workingSource = value;
                PreviewVerified = false;
                PreviewCompiledHash = null;
            }
        }
    }

    public ContentHash? PreviewCompiledHash { get; internal set; }

    public bool PreviewVerified { get; internal set; }

    public PrincipalId ForkOwnerPersona { get; }

    public PrincipalId UpstreamMaintainerPersona { get; }
}

/// <summary>
/// Active 15-second Dead-Man's-Switch Watchdog guarding a hot-swapped system module against self-lockout
/// (SPEC-UX-LIVE-CODING Section 6).
/// </summary>
public sealed class SystemModuleWatchdog
{
    public const ulong DefaultTimeoutMs = 15_000UL;

    public SystemModuleWatchdog(
        string moduleName,
        ContentHash previousGoodHash,
        string previousGoodSource,
        ContentHash candidateHash,
        ulong armedAtMs,
        ulong timeoutMs = DefaultTimeoutMs)
    {
        ModuleName = moduleName;
        PreviousGoodHash = previousGoodHash;
        PreviousGoodSource = previousGoodSource;
        CandidateHash = candidateHash;
        ArmedAtMs = armedAtMs;
        DeadlineMs = armedAtMs + timeoutMs;
    }

    public string ModuleName { get; }

    public ContentHash PreviousGoodHash { get; }

    public string PreviousGoodSource { get; }

    public ContentHash CandidateHash { get; }

    public ulong ArmedAtMs { get; }

    public ulong DeadlineMs { get; }

    public bool IsConfirmed { get; internal set; }

    public bool IsRolledBack { get; internal set; }

    public bool IsPending => !IsConfirmed && !IsRolledBack;
}

/// <summary>
/// Built-in Live Code Browser, Local Forking, CoW Preview, Upstream Pull Request,
/// FreezeForDebug + Time-Travel Undo, and 15-second Watchdog Hot-Swap Controller
/// (SPEC-UX-LIVE-CODING).
/// </summary>
public sealed class LiveCodeBrowserApp : IMetadataQueryView
{
    private readonly List<CodeBrowserSymbol> _symbols = [];
    private readonly Dictionary<string, LocalCodeFork> _forks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SystemModuleWatchdog> _activeWatchdogs = new(StringComparer.Ordinal);
    private readonly Stack<(string ModuleId, string PreviousSource, ContentHash PreviousHash)> _undoHistory = new();
    private readonly HashSet<int> _breakpoints = [];

    public LiveCodeScope ActiveScope { get; private set; } = LiveCodeScope.ViewerCode;

    public bool IsFrozenForDebug { get; private set; }

    public string? ActiveDebugDiagnostic { get; private set; }

    public IReadOnlyList<CodeBrowserSymbol> Symbols => _symbols;

    public IReadOnlyDictionary<string, LocalCodeFork> Forks => _forks;

    public IReadOnlyDictionary<string, SystemModuleWatchdog> ActiveWatchdogs => _activeWatchdogs;

    public IReadOnlySet<int> Breakpoints => _breakpoints;

    public void RegisterSymbol(CodeBrowserSymbol symbol)
    {
        ArgumentNullException.ThrowIfNull(symbol);
        _symbols.Add(symbol);
    }

    public void ToggleBreakpoint(int lineNumber)
    {
        if (!_breakpoints.Add(lineNumber))
        {
            _breakpoints.Remove(lineNumber);
        }
    }

    /// <summary>
    /// Switches active code scope. Selecting SystemAndTcbCode requires a live SystemCodeAdminCap or TcbUpgradeCap!
    /// </summary>
    public UxResult SwitchScope(LiveCodeScope scope, CapabilityTable? holderTable = null, uint adminCapHandle = 0, ulong clockTicks = 0)
    {
        if (scope == LiveCodeScope.SystemAndTcbCode)
        {
            var auth = MachineAdminCapSet.AuthorizeAdminHandle(
                holderTable,
                adminCapHandle,
                OsResourceKind.CodeUpgrade,
                AdminCapActorIds.SystemCodeAdmin,
                alternateActorId: AdminCapActorIds.TcbUpgrade,
                clockTicks: clockTicks);
            if (!auth.Succeeded)
            {
                return auth;
            }
        }

        ActiveScope = scope;
        return UxResult.Ok();
    }

    /// <summary>
    /// Creates an instant personal fork of a Directory-sourced compartment/module without modifying upstream.
    /// </summary>
    public LocalCodeFork ForkLocally(
        string moduleId,
        LiveCodeScope scope,
        ContentHash baseHash,
        string baseSource,
        PrincipalId ownerPersona,
        PrincipalId upstreamMaintainerPersona)
    {
        var fork = new LocalCodeFork(moduleId, scope, baseHash, baseSource, ownerPersona, upstreamMaintainerPersona);
        _forks[moduleId] = fork;
        return fork;
    }

    /// <summary>
    /// Compiles the working Verdandi edit in an isolated Copy-on-Write Preview sandbox via VerdandiCompiler.
    /// Live committed state &amp; persistence roots remain 100% untouched even if Preview fails or traps!
    /// </summary>
    public UxResult<CompileResult> PreviewOnCowData(string moduleId, string editedVerdandiSource)
    {
        if (!_forks.TryGetValue(moduleId, out var fork))
        {
            return UxResult.Fail<CompileResult>(UxErrorCodes.NotFound, "Local fork not found.");
        }

        fork.WorkingSource = editedVerdandiSource;
        var compiled = VerdandiCompiler.Compile(editedVerdandiSource);
        if (compiled.HasErrors || compiled.Container is null)
        {
            fork.PreviewVerified = false;
            fork.PreviewCompiledHash = null;
            return UxResult.Fail<CompileResult>(UxErrorCodes.InvalidArgument, "Verdandi Preview compilation failed; live state untouched.");
        }

        fork.PreviewVerified = true;
        fork.PreviewCompiledHash = compiled.ContainerHash;
        return UxResult.Ok(compiled);
    }

    /// <summary>
    /// Atomically commits a verified Viewer Code upgrade (with optional live fault simulation -> FreezeForDebug + 1-click Rollback).
    /// </summary>
    public UxResult CommitViewerUpgrade(
        string moduleId,
        CompartmentNode? targetCompartment = null,
        bool simulateImmediateTrap = false,
        ulong clockTicks = 0)
    {
        if (!_forks.TryGetValue(moduleId, out var fork) || fork.Scope != LiveCodeScope.ViewerCode)
        {
            return UxResult.Fail(UxErrorCodes.NotFound, "Viewer code fork not found.");
        }

        if (!fork.PreviewVerified || fork.PreviewCompiledHash is not ContentHash newHash)
        {
            return UxResult.Fail(UxErrorCodes.ContractViolation, "Must pass CoW Preview before committing.");
        }

        _undoHistory.Push((moduleId, fork.CommittedSource, fork.CommittedHash));
        fork.RollbackHash = fork.CommittedHash;
        fork.RollbackSource = fork.CommittedSource;
        fork.CommittedHash = newHash;
        fork.CommittedSource = fork.WorkingSource;

        if (targetCompartment is not null)
        {
            targetCompartment.CodeBundleHash = newHash;
        }

        if (simulateImmediateTrap)
        {
            IsFrozenForDebug = true;
            ActiveDebugDiagnostic = $"Upgraded revision trapped immediately in module '{moduleId}'; 1-click Rollback available.";
            targetCompartment?.PushNotification(
                new NotificationAlert(clockTicks, "ViewerTrapRollback", "Upgrade Trapped (FreezeForDebug)", ActiveDebugDiagnostic, clockTicks, RequiresAction: true),
                AttentionUrgency.ActionRequired);
            return UxResult.Fail(UxErrorCodes.ContractViolation, ActiveDebugDiagnostic);
        }

        return UxResult.Ok();
    }

    /// <summary>
    /// 1-click Rollback restoring the prior working revision with zero data loss.
    /// </summary>
    public UxResult RollbackUpgrade(string moduleId, CompartmentNode? targetCompartment = null)
    {
        if (!_forks.TryGetValue(moduleId, out var fork) ||
            fork.RollbackHash is not ContentHash prevHash ||
            fork.RollbackSource is null)
        {
            return UxResult.Fail(UxErrorCodes.NotFound, "No rollback revision available.");
        }

        fork.CommittedHash = prevHash;
        fork.CommittedSource = fork.RollbackSource;
        fork.WorkingSource = fork.RollbackSource;
        IsFrozenForDebug = false;
        ActiveDebugDiagnostic = null;

        if (targetCompartment is not null)
        {
            targetCompartment.CodeBundleHash = prevHash;
        }

        return UxResult.Ok();
    }

    /// <summary>
    /// Time-Travel Undo inside the live debugger restoring the prior committed snapshot non-destructively.
    /// </summary>
    public bool TimeTravelUndo()
    {
        if (_undoHistory.Count == 0)
        {
            return false;
        }

        var (moduleId, prevSource, prevHash) = _undoHistory.Pop();
        if (_forks.TryGetValue(moduleId, out var fork))
        {
            fork.CommittedSource = prevSource;
            fork.CommittedHash = prevHash;
            fork.WorkingSource = prevSource;
            IsFrozenForDebug = false;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Proposes a local fork upstream as a threaded Journal Pull Request, strictly gated by ContactCap / Introduction status!
    /// If unintroduced, fails closed with IntroductionRequired so it routes through the Introduction Protocol.
    /// </summary>
    public UxResult<JournalEntry> ProposeUpstreamPullRequest(
        string moduleId,
        string rationale,
        JournalAndMeshApp journal,
        ContactsApp contacts,
        ulong clockTicks)
    {
        ArgumentNullException.ThrowIfNull(journal);
        ArgumentNullException.ThrowIfNull(contacts);

        if (!_forks.TryGetValue(moduleId, out var fork))
        {
            return UxResult.Fail<JournalEntry>(UxErrorCodes.NotFound, "Fork not found.");
        }

        var hasContact = contacts.Cards.TryGetValue(fork.UpstreamMaintainerPersona, out var card) && card.IsIntroduced;
        if (!hasContact)
        {
            return UxResult.Fail<JournalEntry>(
                UxErrorCodes.IntroductionRequired,
                "Cannot send unsolicited PR to unintroduced maintainer; route through Introduction Protocol first.");
        }

        var proposedHash = fork.PreviewCompiledHash ?? fork.CommittedHash;
        var body = $"PR base={fork.BaseHash} -> proposed={proposedHash}\nVerification: {(fork.PreviewVerified ? "PASSED" : "PENDING")}\nRationale: {rationale}";
        var prEntry = journal.SendPrivateEmail(
            $"[PR] {moduleId}",
            body,
            fork.ForkOwnerPersona,
            PrincipalId.Zero,
            [fork.UpstreamMaintainerPersona],
            clockTicks,
            attachedCapHash: proposedHash);

        return UxResult.Ok(prEntry);
    }

    private static bool IsKnownTcbModule(string moduleName) =>
        string.Equals(moduleName, "CapabilityTable", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(moduleName, "CompartmentManager", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(moduleName, "KernelBoot", StringComparison.OrdinalIgnoreCase);

    private static bool IsValidModuleName(string moduleName)
    {
        if (string.IsNullOrWhiteSpace(moduleName) ||
            moduleName.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        for (var i = 0; i < moduleName.Length; i++)
        {
            var c = moduleName[i];
            if (c is '/' or '\\' || char.IsWhiteSpace(c))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Hot-swaps a user-space system module (e.g. GalleryCompositor, InputRouter, AudioService) or TCB module
    /// strictly gated by SystemCodeAdminCap / TcbUpgradeCap (enforcing canonical actor IDs, Membrane revocation,
    /// namespace caveats, verified CoW Preview, and Vault re-authentication for TCB) and arms the 15-second
    /// Dead-Man's-Switch Watchdog Auto-Rollback timer!
    /// </summary>
    public UxResult<SystemModuleWatchdog> HotSwapSystemModule(
        string moduleName,
        string moduleId,
        CapabilityTable? holderTable,
        uint systemCodeAdminCapHandle,
        ulong nowMs,
        bool isTcbModule = false,
        bool vaultReauthenticated = false,
        VaultUnlockController? vaultGate = null)
    {
        if (!IsValidModuleName(moduleName))
        {
            return UxResult.Fail<SystemModuleWatchdog>(UxErrorCodes.InvalidArgument, "Invalid system module name.");
        }

        var effectiveIsTcb = isTcbModule || IsKnownTcbModule(moduleName);
        var expectedActorId = effectiveIsTcb ? AdminCapActorIds.TcbUpgrade : AdminCapActorIds.SystemCodeAdmin;
        var subsystemPath = effectiveIsTcb ? $"/tcb/{moduleName}" : $"/system/{moduleName}";

        var auth = MachineAdminCapSet.AuthorizeAdminHandle(
            holderTable,
            systemCodeAdminCapHandle,
            OsResourceKind.CodeUpgrade,
            expectedActorId,
            requiredSubsystemNamespace: subsystemPath,
            clockTicks: nowMs);
        if (!auth.Succeeded)
        {
            return UxResult.Fail<SystemModuleWatchdog>(auth.ErrorCode, auth.Message);
        }

        if (effectiveIsTcb && (!vaultReauthenticated || (vaultGate is not null && !vaultGate.IsUnlocked)))
        {
            return UxResult.Fail<SystemModuleWatchdog>(UxErrorCodes.VaultLocked, "TCB upgrade commits require local Vault re-authentication.");
        }

        if (!_forks.TryGetValue(moduleId, out var fork) ||
            fork.Scope != LiveCodeScope.SystemAndTcbCode ||
            !fork.PreviewVerified ||
            fork.PreviewCompiledHash is not ContentHash candidateHash)
        {
            return UxResult.Fail<SystemModuleWatchdog>(UxErrorCodes.ContractViolation, "Verified SystemAndTcbCode CoW Preview required before system module hot-swap.");
        }

        var watchdog = new SystemModuleWatchdog(
            moduleName,
            fork.CommittedHash,
            fork.CommittedSource,
            candidateHash,
            nowMs,
            SystemModuleWatchdog.DefaultTimeoutMs);

        fork.RollbackHash = fork.CommittedHash;
        fork.RollbackSource = fork.CommittedSource;
        fork.CommittedHash = candidateHash;
        fork.CommittedSource = fork.WorkingSource;
        _activeWatchdogs[moduleId] = watchdog;

        return UxResult.Ok(watchdog);
    }

    /// <summary>
    /// Confirms a live system-module upgrade within the 15-second watchdog window.
    /// </summary>
    public UxResult ConfirmSystemModuleUpgrade(string moduleId, ulong nowMs)
    {
        if (!_activeWatchdogs.TryGetValue(moduleId, out var wd) || !wd.IsPending)
        {
            return UxResult.Fail(UxErrorCodes.NotFound, "No pending watchdog for module.");
        }

        if (nowMs >= wd.DeadlineMs)
        {
            TickWatchdogs(nowMs);
            return UxResult.Fail(UxErrorCodes.ContractViolation, "Watchdog already expired and auto-rolled back.");
        }

        wd.IsConfirmed = true;
        return UxResult.Ok();
    }

    /// <summary>
    /// Evaluates active 15-second Dead-Man's-Switch Watchdogs. Any unconfirmed upgrade past its 15 s deadline
    /// (or immediately upon fault) automatically restores the prior known-good revision with zero data loss!
    /// </summary>
    public int TickWatchdogs(ulong nowMs, string? faultedModuleId = null)
    {
        var rolledBackCount = 0;
        foreach (var kv in _activeWatchdogs)
        {
            var wd = kv.Value;
            if (!wd.IsPending)
            {
                continue;
            }

            var faulted = faultedModuleId is not null && string.Equals(kv.Key, faultedModuleId, StringComparison.Ordinal);
            if (faulted || nowMs >= wd.DeadlineMs)
            {
                wd.IsRolledBack = true;
                if (_forks.TryGetValue(kv.Key, out var fork))
                {
                    fork.CommittedHash = wd.PreviousGoodHash;
                    fork.CommittedSource = wd.PreviousGoodSource;
                    fork.WorkingSource = wd.PreviousGoodSource;
                }

                rolledBackCount++;
            }
        }

        return rolledBackCount;
    }

    public IReadOnlyList<MetadataItem> QueryItems(MetadataQuery query)
    {
        var items = new List<MetadataItem>(_symbols.Count);
        for (var i = 0; i < _symbols.Count; i++)
        {
            var s = _symbols[i];
            var attrs = ImmutableDictionary<string, string>.Empty
                .Add("package", s.PackageName)
                .Add("type", s.TypeName)
                .Add("scope", s.Scope.ToString())
                .Add("hash", s.AstHash.ToHexString());
            items.Add(new MetadataItem(
                $"{s.PackageName}.{s.TypeName}.{s.MemberName}",
                $"{s.TypeName}.{s.MemberName}",
                $"hermjoll/code/{s.Scope}",
                PrincipalId.Zero,
                PrincipalId.Zero,
                (ulong)i + 1,
                [s.PackageName, s.TypeName, s.Scope.ToString()],
                s.SourceCode,
                attrs));
        }

        return MetadataQueryEngine.Execute(items, query);
    }
}
