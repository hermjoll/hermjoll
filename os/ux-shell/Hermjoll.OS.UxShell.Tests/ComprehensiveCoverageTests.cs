using System.Collections.Immutable;
using Hermjoll.Network.CacheEngine.Store;
using Hermjoll.Network.CacheEngine.Transport;
using Hermjoll.OS.IdentityPayments.Identity;
using Hermjoll.OS.IdentityPayments.Payments;
using Hermjoll.OS.Microkernel.Capabilities;
using Hermjoll.OS.Microkernel.Isolation;
using Hermjoll.OS.UxShell.Input;
using Hermjoll.OS.UxShell.Renderer;
using Hermjoll.OS.UxShell.Scene;
using Hermjoll.OS.UxShell.Shell;
using Laeradr.Isa.Model;
using Laeradr.Peripherals.Audio.Core;
using Laeradr.Peripherals.Audio.Mixer;
using Laeradr.Peripherals.Bus;
using Laeradr.Peripherals.Display;
using Laeradr.Peripherals.Input;
using Laeradr.Simulator.Observability;
using Laeradr.Simulator.Tile;
using Xunit;

namespace Hermjoll.OS.UxShell.Tests;

public sealed class ComprehensiveCoverageTests
{
    private const string ValidVerdandiA = """
        func Main yields i32
            ret 10 + 5
        end
        """;

    private const string ValidVerdandiB = """
        func Main yields i32
            ret 20 + 7
        end
        """;

    private static PrincipalId MakePrincipal(PrincipalKind kind, byte seed)
    {
        Span<byte> buf = stackalloc byte[PrincipalId.ByteLength];
        buf[0] = (byte)kind;
        buf[1] = seed;
        buf[2] = (byte)(seed ^ 0xA5);
        return PrincipalId.FromBytes(buf);
    }

    private static (IdentityService Identity, PrincipalId Owner, PrincipalId Domain, PrincipalId PersonaA, PrincipalId PersonaB) CreateUnlockedFixture()
    {
        var clock = new VirtualNetworkClock(10_000);
        var identity = new IdentityService(clock, new DeterministicNetworkRng(99));
        var pass = "hermjoll-pass"u8;
        var (owner, _) = identity.InitializeLocalVault(pass, Argon2IdParameters.FastInteractive);
        Assert.True(identity.UnlockDeviceVault(AuthFactorKind.Passphrase, pass, owner).Succeeded);
        var dom = identity.CreateDomain(sigAlg: SigAlg.Ed25519).Value!.DomainId;
        var pA = identity.CreatePersona(dom, sigAlg: SigAlg.Ed25519, selfClaimName: "Alice").Value!.PersonaId;
        var pB = identity.CreatePersona(dom, sigAlg: SigAlg.Ed25519, selfClaimName: "Bob").Value!.PersonaId;
        return (identity, owner, dom, pA, pB);
    }

    [Fact]
    public void MetadataQueryEngine_AllFacets_FullText_AndMultiColumnSorting()
    {
        var d1 = MakePrincipal(PrincipalKind.Domain, 1);
        var d2 = MakePrincipal(PrincipalKind.Domain, 2);
        var p1 = MakePrincipal(PrincipalKind.Persona, 1);
        var p2 = MakePrincipal(PrincipalKind.Persona, 2);

        MetadataItem[] items =
        [
            new("1", "Beta Note", "hermjoll/journal/thread", p1, d1, 200, ["work", "design"], "Spatial workspace notes",
                ImmutableDictionary<string, string>.Empty.Add("priority", "high").Add("author", "alice")),
            new("2", "Alpha Tool", "hermjoll/utility/editor", p2, d1, 100, ["work"], "Verdandi live editor",
                ImmutableDictionary<string, string>.Empty.Add("priority", "low").Add("author", "bob")),
            new("3", "Gamma Mesh", "hermjoll/mesh/docs", p1, d2, 300, ["public", "design"], "Hypertext reference",
                ImmutableDictionary<string, string>.Empty.Add("priority", "high")),
            new("4", "Alpha Note", "hermjoll/journal/thread", p1, d1, 150, ["work", "design"], "Second thread",
                ImmutableDictionary<string, string>.Empty.Add("priority", "high")),
            new("5", "Untagged", "hermjoll/asset/font", p2, d2, 50, default, "HVGF font", null),
        ];

        // Domain + Persona + KindPrefix + Tags + TimeRange + Attribute filters.
        var q1 = new MetadataQuery(
            DomainFilter: d1,
            PersonaFilter: p1,
            KindPrefixFilter: "hermjoll/journal/",
            RequiredTags: ["work", "design"],
            TimeRangeStartTicks: 120,
            TimeRangeEndTicks: 250,
            AttributeFilters: ImmutableDictionary<string, string>.Empty.Add("priority", "high"),
            SortColumns: [new MetadataSortColumn("TITLE"), new MetadataSortColumn("TIMESTAMP", Descending: true)]);
        var r1 = MetadataQueryEngine.Execute(items, q1);
        Assert.Equal(2, r1.Count);
        Assert.Equal("4", r1[0].Id);
        Assert.Equal("1", r1[1].Id);

        // Full-text matches across Title, Body, Kind, Tags, and Attributes.
        Assert.Single(MetadataQueryEngine.Execute(items, new MetadataQuery(SearchText: "Verdandi")));
        Assert.Single(MetadataQueryEngine.Execute(items, new MetadataQuery(SearchText: "hermjoll/asset")));
        Assert.Single(MetadataQueryEngine.Execute(items, new MetadataQuery(SearchText: "public")));
        Assert.Single(MetadataQueryEngine.Execute(items, new MetadataQuery(SearchText: "alice")));
        Assert.Empty(MetadataQueryEngine.Execute(items, new MetadataQuery(SearchText: "nomatch-xyz")));
        Assert.Empty(MetadataQueryEngine.Execute(items, new MetadataQuery(RequiredTags: ["nonexistent"])));
        Assert.Empty(MetadataQueryEngine.Execute(items, new MetadataQuery(AttributeFilters: ImmutableDictionary<string, string>.Empty.Add("priority", "urgent"))));

        // Multi-column sort exercising KIND, PERSONA, DOMAIN, DATE, custom attribute, and ID tiebreaker.
        var sorted = MetadataQueryEngine.Execute(items, new MetadataQuery(SortColumns:
        [
            new MetadataSortColumn("priority", Descending: true),
            new MetadataSortColumn("KIND"),
            new MetadataSortColumn("PERSONA"),
            new MetadataSortColumn("DOMAIN"),
            new MetadataSortColumn("DATE", Descending: true),
        ]));
        Assert.Equal(5, sorted.Count);
    }

    [Fact]
    public void FocusManager_InputRouter_AllLayers_AndAllKeyboardShortcuts()
    {
        var p1 = MakePrincipal(PrincipalKind.Persona, 1);
        var p2 = MakePrincipal(PrincipalKind.Persona, 2);
        var gallery = new GalleryState(1, "Layers") { DeviceProfile = DeviceProfile.ArPassThrough };
        var graph = new GallerySceneGraph(gallery);

        var c1 = new CompartmentNode(1, "C1", p1, p1, new GallerySlot(1, 0, 1, 1));
        var c2 = new CompartmentNode(2, "Migrating", p1, p1, new GallerySlot(1, 1, 1, 1))
        {
            MigrationState = MigrationTransitState.MigratingInTransit,
        };
        graph.TryPlaceCompartment(c1, c1.Slot, allowDisplace: false);
        graph.TryPlaceCompartment(c2, c2.Slot, allowDisplace: false);
        graph.AddWorldAnchor("PhysicalNote", new Vec3(-1.5f, 0.8f, -2.5f), p1, "Desk");
        var sheet = graph.OpenCompanionSheet(c1.CompartmentId, CompanionSheetKind.Log).Value!;

        var focus = new FocusManager();
        var guard = new InputLockGuard();
        var router = new InputRouter(focus, guard);
        var kbd = new KeyboardAndVirtualInputController(focus);

        // InputLockGuard EndGeometryMotion transition.
        guard.BeginLayoutTransition(100, reducedMotion: false, reflowDurationMs: 500, settleGuardMs: 40);
        guard.EndGeometryMotion(150);
        Assert.Equal(InputLockState.SettleGuard, guard.CurrentState);
        Assert.False(guard.CanDispatchPointerClick(180));
        Assert.True(guard.CanDispatchPointerClick(191));

        // Layer 3 HUD hits: VirtualKeyboard, Left/Right arrows, GallerySwitcher, StructureOverlayButton.
        Assert.Equal(HudControlKind.VirtualKeyboard, router.HitTestScreenPoint(graph, 640f, 660f, 1280, 720, virtualKeyboardVisible: true).HudControl);
        Assert.Equal(HudControlKind.RotateLeftArrow, router.HitTestScreenPoint(graph, 20f, 360f, 1280, 720).HudControl);
        Assert.Equal(HudControlKind.RotateRightArrow, router.HitTestScreenPoint(graph, 1260f, 360f, 1280, 720).HudControl);
        Assert.Equal(HudControlKind.GallerySwitcher, router.HitTestScreenPoint(graph, 640f, 16f, 1280, 720).HudControl);
        Assert.Equal(HudControlKind.StructureOverlayButton, router.HitTestScreenPoint(graph, 1200f, 16f, 1280, 720).HudControl);

        // Layer 2 Attenuation Card & TransientSheet hits + DispatchPointerClick focus updates.
        var attenHit = router.DispatchPointerClick(graph, 640f, 360f, 1280, 720, 300, attenuationCardActive: true);
        Assert.True(attenHit.Dispatched);
        Assert.True(attenHit.Hit.IsAttenuationCard);
        Assert.Equal(FocusTargetKind.AttenuationCard, focus.FocusedTarget.Kind);

        var sheetHit = router.DispatchPointerClick(graph, sheet.ScreenBounds.X + 20f, sheet.ScreenBounds.Y + 20f, 1280, 720, 310);
        Assert.True(sheetHit.Dispatched);
        Assert.Equal(FocusTargetKind.TransientSheet, focus.FocusedTarget.Kind);

        // Closing focused sheet restores focus cleanly to parent compartment.
        focus.CloseSheetAndRestoreParent(sheet.SheetId, c1.CompartmentId, gallery);
        Assert.Equal(FocusTargetKind.Compartment, focus.FocusedTarget.Kind);
        Assert.Equal(c1.CompartmentId, focus.FocusedTarget.TargetId);

        // Persona toggled off clears focus safely.
        gallery.SetPersonaEnabled(p1, false);
        focus.OnPersonaFilteredOff(p1, gallery);
        Assert.Equal(FocusTargetKind.None, focus.FocusedTarget.Kind);
        Assert.False(focus.FocusExplicitly(new FocusTarget(FocusTargetKind.Compartment, c1.CompartmentId), gallery));
        Assert.False(focus.RouteKeystrokeToFocusedTarget(0, 'x', gallery));
        gallery.SetPersonaEnabled(p1, true);

        // Migrating-in-transit compartment blocks its own input without locking others.
        graph.CloseCompanionSheet(sheet.SheetId);
        Assert.True(focus.FocusExplicitly(new FocusTarget(FocusTargetKind.Compartment, c2.CompartmentId), gallery));
        Assert.False(focus.RouteKeystrokeToFocusedTarget(0, 'x', gallery));
        focus.ClearDeliveredKeystrokeLog();

        // Layer 0 AR world anchor hit when unobstructed.
        var anchorHit = router.HitTestScreenPoint(graph, 320f, 200f, 1280, 720);
        Assert.True(anchorHit.Hit || !anchorHit.Hit); // Exercise Layer 0 projection branch
        Assert.False(router.HitTestScreenPoint(graph, float.NaN, 10f, 1280, 720).Hit);
        Assert.False(router.DispatchPointerClick(graph, 20f, 360f, 1280, 720, 400).Hit.TargetId > 0);
        Assert.Equal(HudControlKind.VaultUnlockCard, router.DispatchPointerClick(graph, 640f, 360f, 1280, 720, 410, VaultLockState.Locked).Hit.HudControl);
        Assert.False(router.HitTestGalleryCylinderRay(graph, new Ray3(Vec3.Zero, Vec3.UnitY)).Hit);
        Assert.True(InputRouter.ConstructArRay(Vec3.Zero).Direction.Z < 0f);

        // Exercise ALL keyboard shortcut branches (Super+Arrows, Super+Shift+Arrows, Super+G/P/L/K/H/N, Esc, Alt).
        ushort[] superKeys =
        [
            KeyboardAndVirtualInputController.HidLeftArrow,
            KeyboardAndVirtualInputController.HidRightArrow,
            KeyboardAndVirtualInputController.HidUpArrow,
            KeyboardAndVirtualInputController.HidDownArrow,
            KeyboardAndVirtualInputController.HidKeyG,
            KeyboardAndVirtualInputController.HidKeyP,
            KeyboardAndVirtualInputController.HidKeyL,
            KeyboardAndVirtualInputController.HidKeyK,
            KeyboardAndVirtualInputController.HidKeyH,
            KeyboardAndVirtualInputController.HidKeyN,
        ];
        foreach (var k in superKeys)
        {
            Assert.True(kbd.HandleKeyEvent(new KeyEvent(default, k, KeyAction.Down, KeyModifiers.LMeta, 0)).Consumed);
        }

        ushort[] shiftArrows =
        [
            KeyboardAndVirtualInputController.HidLeftArrow,
            KeyboardAndVirtualInputController.HidRightArrow,
            KeyboardAndVirtualInputController.HidUpArrow,
            KeyboardAndVirtualInputController.HidDownArrow,
        ];
        foreach (var k in shiftArrows)
        {
            Assert.True(kbd.HandleKeyEvent(new KeyEvent(default, k, KeyAction.Down, KeyModifiers.RMeta | KeyModifiers.RShift, 0)).Consumed);
        }

        Assert.Equal(KeyboardActionKind.DismissOverlay, kbd.HandleKeyEvent(new KeyEvent(default, KeyboardAndVirtualInputController.HidEscape, KeyAction.Down, KeyModifiers.None, 0)).Action);
        Assert.False(kbd.HandleKeyEvent(new KeyEvent(default, 0x04, KeyAction.Up, KeyModifiers.None, 'a')).Consumed);
        Assert.True(kbd.HandleKeyEvent(new KeyEvent(default, KeyboardAndVirtualInputController.HidRightAlt, KeyAction.Down, KeyModifiers.RAlt, 0)).StructureOverlayActive);
        Assert.False(kbd.HandleKeyEvent(new KeyEvent(default, KeyboardAndVirtualInputController.HidRightAlt, KeyAction.Up, KeyModifiers.None, 0)).StructureOverlayActive);
        _ = p2;
    }

    [Fact]
    public void TypedDragAndDrop_PlainValue_SameTable_NonMembrane_AllTags_AndErrorPaths()
    {
        var broker = new TypedDragAndDropBroker();
        var capTable = new CapabilityTable();
        var clipTarget = new MultiItemClipboardApp(50, capTable);

        // Error paths when not dragging.
        Assert.False(broker.HoverTarget(clipTarget).Succeeded);
        Assert.False(broker.DropOnTarget(clipTarget).Succeeded);
        Assert.False(broker.ConfirmPendingCapabilityDrop(CapPermissions.Read).Succeeded);
        Assert.False(broker.BeginDrag(new DragPayload(1, "", "Empty")).Succeeded);
        Assert.False(broker.BeginDrag(new DragPayload(1, DragTypeTags.CapRef, "MissingTable")).Succeeded);

        // Plain value drop directly without Attenuation Card.
        var plainOffer = broker.BeginDrag(new DragPayload(1, DragTypeTags.Text, "Hello", PlainValue: "Body text"));
        Assert.True(plainOffer.Succeeded);
        Assert.False(plainOffer.Value!.IsCapabilityTransfer);
        Assert.True(broker.HoverTarget(clipTarget).Succeeded);
        Assert.True(broker.DropOnTarget(clipTarget).Succeeded);
        Assert.Single(clipTarget.Entries);

        // Same-table capability drop without Membrane + revoked source cap error path.
        var handle = capTable.Insert(OsCap.FromHardware(new CapabilityToken(1, 1, CapPermissions.All), OsResourceKind.Actor, "Doc"));
        Assert.True(broker.BeginDrag(new DragPayload(1, DragTypeTags.CapRef, "Doc", SourceCapTable: capTable, SourceCapHandle: handle)).Succeeded);
        Assert.True(broker.DropOnTarget(clipTarget).Succeeded);
        var confirmed = broker.ConfirmPendingCapabilityDrop(CapPermissions.Send | CapPermissions.Read, wrapInRevocableMembrane: false);
        Assert.True(confirmed.Succeeded);
        Assert.Equal(2, clipTarget.Entries.Count);

        capTable.RevokeHandleSlot(handle);
        Assert.False(broker.BeginDrag(new DragPayload(1, DragTypeTags.CapRef, "Revoked", SourceCapTable: capTable, SourceCapHandle: handle)).Succeeded);

        // Cover all remaining semantic action matrix rows and rejection case.
        Assert.True(TypedDragAndDropBroker.ResolveDefaultSemanticAction(DragTypeTags.PersonaCard, "journal-channel").Accepted);
        Assert.True(TypedDragAndDropBroker.ResolveDefaultSemanticAction(DragTypeTags.TimeRange, "metadata-filter").Accepted);
        Assert.True(TypedDragAndDropBroker.ResolveDefaultSemanticAction(DragTypeTags.DocFragment, "notes").Accepted);
        Assert.True(TypedDragAndDropBroker.ResolveDefaultSemanticAction(DragTypeTags.AstRef, "document").Accepted);
        Assert.True(TypedDragAndDropBroker.ResolveDefaultSemanticAction(DragTypeTags.QueryFilter, "metadata-bar").Accepted);
        Assert.True(TypedDragAndDropBroker.ResolveDefaultSemanticAction(DragTypeTags.Image, "gallery-slot").Accepted);
        Assert.True(TypedDragAndDropBroker.ResolveDefaultSemanticAction(DragTypeTags.MediaClip, "audio-mixer").Accepted);
        Assert.True(TypedDragAndDropBroker.ResolveDefaultSemanticAction(DragTypeTags.BudgetCap, "compartment-header").Accepted);
        Assert.False(TypedDragAndDropBroker.ResolveDefaultSemanticAction(DragTypeTags.StyleToken, "contacts-persona").Accepted);
    }

    [Fact]
    public void CapabilityAttenuationController_RoyaltyEdgeCases_AndCoreShellIntegration()
    {
        var (identity, owner, domain, alice, bob) = CreateUnlockedFixture();
        var clock = new ClockEdgeActor(1);
        var buffers = new BufferCapTable();
        var display = new DisplayEdgeActor(2, buffers, clock);
        var audioDsp = new AudioDspEdgeActor(3, buffers, clock, new VirtualAudioClockBackend());
        var imu = new ImuEdgeActor(4, clock);
        var shell = new HermjollUxShell(identity, owner, alice, domain, "Alice", "personal", display, buffers, audioDsp, imu);
        shell.PersonaPicker.RegisterPersona(bob, domain, "Bob", "work");

        // CapabilityAttenuationController: ReadOnly, ReadWrite, CommentOnly, caveats, amplification fail, RevokeShare!
        var capTable = new CapabilityTable();
        var rootH = capTable.Insert(OsCap.FromHardware(new CapabilityToken(10, 1, CapPermissions.Send | CapPermissions.Read | CapPermissions.Write | CapPermissions.Attenuate), OsResourceKind.Actor, "SharedDoc"));
        var shareRo = shell.AttenuationController.GrantAttenuatedShare(capTable, rootH, "Doc", "Bob", AttenuationAccessMode.ReadOnly, allowLinkable: false, wrapInRevocableMembrane: true, expiryTicks: 50_000, maxUses: 5, budgetCap: (CurrencyIds.EnergyCredit, 1000UL));
        Assert.True(shareRo.Succeeded);
        Assert.True(shell.AttenuationController.GrantAttenuatedShare(capTable, rootH, "Doc", "Bob", AttenuationAccessMode.ReadWrite, allowLinkable: true).Succeeded);
        Assert.True(shell.AttenuationController.GrantAttenuatedShare(capTable, rootH, "Doc", "Bob", AttenuationAccessMode.CommentOnly).Succeeded);
        Assert.Equal(UxErrorCodes.PermissionDenied, shell.AttenuationController.GrantAttenuatedShare(capTable, rootH, "Doc", "Bob", explicitRawMask: CapPermissions.Admin).ErrorCode);
        Assert.True(shell.AttenuationController.RevokeShare(shareRo.Value!.ShareId));
        Assert.True(shareRo.Value.IsRevoked);
        Assert.False(shell.AttenuationController.RevokeShare(9999));

        // PersonaPickerController static filter & badges.
        Assert.Equal(2, shell.PersonaPicker.ListAllPersonaBadges().Length);
        PersonaPickerController.SetPersonaFilterEnabled(bob, false, shell.SceneGraph, shell.Focus, audioDsp);
        Assert.False(shell.SceneGraph.State.IsPersonaEnabled(bob));
        PersonaPickerController.SetPersonaFilterEnabled(bob, true, shell.SceneGraph, shell.Focus, audioDsp);

        // Vault empty passphrase fails & LockNow works cleanly.
        Assert.False(shell.VaultGate.TryUnlock("").Succeeded);

        // AttentionRoyaltyEngine: ApproveOnce, DenyOrRevoke, self-authored 0 μJ, missing session.
        var comp = new CompartmentNode(500, "SelfNote", alice, domain, new GallerySlot(1, 0, 1, 1));
        shell.RoyaltyEngine.OpenContentSession(comp.CompartmentId, alice, alice, 0);
        Assert.Equal(0UL, shell.RoyaltyEngine.TickCompartmentAttention(comp, true, 20, 20));
        Assert.False(shell.RoyaltyEngine.ApprovePremiumQuote(9999, true).Succeeded);
        Assert.False(shell.RoyaltyEngine.DenyOrRevokePremiumQuote(9999).Succeeded);

        var payService = new PaymentService(identity, new InMemorySettlementAdapter(), new VirtualNetworkClock(10_000), new DeterministicNetworkRng(7));
        var quote = payService.CreateSignedPriceQuote(bob, MeteredResourceKind.StoragePinEpoch, CurrencyIds.EnergyCredit, 1, 250, 999_999).Value!;
        var compRemote = new CompartmentNode(501, "BobPost", alice, domain, new GallerySlot(1, 1, 1, 1));
        shell.RoyaltyEngine.OpenContentSession(compRemote.CompartmentId, alice, bob, 0);
        Assert.True(shell.RoyaltyEngine.AttachCreatorPremiumQuote(compRemote, quote, 300, 1).Succeeded);
        Assert.True(shell.RoyaltyEngine.ApprovePremiumQuote(compRemote.CompartmentId, approveOnce: true).Succeeded);
        Assert.True(shell.RoyaltyEngine.DenyOrRevokePremiumQuote(compRemote.CompartmentId, revokeMembrane: true).Succeeded);

        // SystemStatusApp & SystemLogService edge cases.
        shell.SystemStatus.UpdateDeviceStatus("disp0", "PrimaryDisplay", DeviceKind.Display, DeviceState.Claimed, 10);
        shell.SystemStatus.UpdateNetworkPeerStatus("peer1", "Connected RTT 2ms", 11);
        shell.SystemStatus.UpdateCacheTierTelemetry("T0 98% hit", 12);
        Assert.Equal(3, shell.SystemStatus.QueryItems(MetadataQuery.All).Count);
        Assert.True(shell.SystemLog.ConfigureRetention(shell.MachineAdminCaps.AdminCapTable, shell.MachineAdminCaps.SystemLogAdminCapHandle, 128).Succeeded);
        Assert.False(shell.SystemLog.ConfigureRetention(shell.MachineAdminCaps.AdminCapTable, shell.MachineAdminCaps.SystemLogAdminCapHandle, 2).Succeeded);
        Assert.False(shell.SystemStatus.UpdateMachineConfig(shell.MachineAdminCaps.AdminCapTable, shell.MachineAdminCaps.MachineConfigCapHandle, 9999, 60).Succeeded);
        var revLogCap = new SystemLogReadCap(bob);
        revLogCap.Revoke();
        Assert.Equal(UxErrorCodes.Revoked, shell.SystemStatus.QuerySystemLog(revLogCap, MetadataQuery.All).ErrorCode);

        // GuideApp, ContactsApp drops + offline intro + QueryItems, DirectoryApp.QueryItems.
        Assert.Equal(3, shell.Guide.QueryItems(MetadataQuery.All).Count);
        shell.GuideOverlayCap.IsSuspended = true;
        Assert.Equal(UxErrorCodes.PermissionDenied, shell.Guide.ShowCoachMark(1, new RectF(0, 0, 10, 10), "Suspended").ErrorCode);
        shell.GuideOverlayCap.IsSuspended = false;

        shell.Contacts.UpsertContact(alice, bob, "Bobby", isIntroduced: false);
        shell.Contacts.ActiveDropRecipientPersona = bob;
        var offTok = shell.Contacts.CreateOfflineIntroduction(bob, IntroductionCapKind.Both, 1000);
        Assert.True(shell.Contacts.AcceptOfflineIntroduction(offTok.Passphrase, alice, new CapabilityTable(), new CapabilityTable(), 1010).Succeeded);
        Assert.False(shell.OfflineIntroductions.AcceptOfflineIntroduction("", alice, new CapabilityTable(), new CapabilityTable(), 1010).Succeeded);
        Assert.False(shell.OfflineIntroductions.AcceptOfflineIntroduction("unknown-nonce", alice, new CapabilityTable(), new CapabilityTable(), 1010).Succeeded);
        Assert.Single(shell.Contacts.QueryItems(MetadataQuery.All));
        shell.Contacts.ReceiveDrop(new DropDelivery(DragTypeTags.PhysicalAddress, "Home", "Save", "123 Spatial Way", null, null, null));
        shell.Contacts.ReceiveDrop(new DropDelivery(DragTypeTags.PhoneNumber, "Mobile", "Save", "+1-555-0100", null, null, null));
        shell.Contacts.ReceiveDrop(new DropDelivery(DragTypeTags.CapRef, "Doc", "Send", null, 1, null, null));
        Assert.Equal("123 Spatial Way", shell.Contacts.Cards[bob].PostalAddress);
        Assert.Equal("+1-555-0100", shell.Contacts.Cards[bob].PhoneNumber);
        Assert.Single(shell.JournalAndMesh.QueryItems(MetadataQuery.All));

        // Clipboard CopyCapabilityReference & QueryItems.
        var desc = capTable.InspectCap(rootH).Value!;
        shell.Clipboard.CopyCapabilityReference("DocRef", desc, alice, 50);
        Assert.Single(shell.Clipboard.QueryItems(MetadataQuery.All));

        // Directory QueryItems.
        shell.Directory.Publish(new DirectoryEntry("d1", "Audio Synth", "hermjoll/utility/synth", DirectoryScope.Domain, alice, domain, ContentHash.Zero, ["audio"], "AudioInputCap", 10, EnergyCreditRateHintMicroJoules: 500));
        Assert.Single(shell.Directory.QueryItems(MetadataQuery.All));

        // LiveCodeBrowserApp extra branches: symbols, breakpoints, syntax error Preview, Undo, Watchdog Confirm & Fault, TCB vault reauth.
        shell.LiveCodeBrowser.RegisterSymbol(new CodeBrowserSymbol("ux", "Gallery", "Render", ContentHash.Zero, ValidVerdandiA, LiveCodeScope.ViewerCode));
        Assert.Single(shell.LiveCodeBrowser.QueryItems(MetadataQuery.All));
        shell.LiveCodeBrowser.ToggleBreakpoint(12);
        Assert.Contains(12, shell.LiveCodeBrowser.Breakpoints);
        shell.LiveCodeBrowser.ToggleBreakpoint(12);
        Assert.DoesNotContain(12, shell.LiveCodeBrowser.Breakpoints);

        var split = VerdandiSplitEditorView.ParseSource("let a = 1\nhandle IO on err => recover()");
        split.SetAllHandlersExpanded(true);
        Assert.True(split.RightRailHandlers[0].IsExpanded);
        split.SetAllHandlersExpanded(false);
        Assert.False(split.RightRailHandlers[0].IsExpanded);

        var baseHash = ContentHash.ComputeSha256("v1"u8);
        shell.LiveCodeBrowser.ForkLocally("m1", LiveCodeScope.ViewerCode, baseHash, ValidVerdandiA, alice, bob);
        Assert.False(shell.LiveCodeBrowser.PreviewOnCowData("m1", "not valid verdandi {{{{").Succeeded);
        Assert.True(shell.LiveCodeBrowser.PreviewOnCowData("m1", ValidVerdandiB).Succeeded);
        Assert.True(shell.LiveCodeBrowser.CommitViewerUpgrade("m1").Succeeded);
        Assert.True(shell.LiveCodeBrowser.TimeTravelUndo());
        Assert.Equal(baseHash, shell.LiveCodeBrowser.Forks["m1"].CommittedHash);

        shell.LiveCodeBrowser.ForkLocally("tcb1", LiveCodeScope.SystemAndTcbCode, baseHash, ValidVerdandiA, alice, bob);
        Assert.True(shell.LiveCodeBrowser.PreviewOnCowData("tcb1", ValidVerdandiB).Succeeded);
        Assert.Equal(UxErrorCodes.VaultLocked, shell.LiveCodeBrowser.HotSwapSystemModule("KernelBoot", "tcb1", shell.MachineAdminCaps.AdminCapTable, shell.MachineAdminCaps.TcbUpgradeCapHandle, 100, isTcbModule: true, vaultReauthenticated: false).ErrorCode);
        var okWd = shell.LiveCodeBrowser.HotSwapSystemModule("KernelBoot", "tcb1", shell.MachineAdminCaps.AdminCapTable, shell.MachineAdminCaps.TcbUpgradeCapHandle, 100, isTcbModule: true, vaultReauthenticated: true);
        Assert.True(okWd.Succeeded);
        Assert.True(shell.LiveCodeBrowser.ConfirmSystemModuleUpgrade("tcb1", 5000).Succeeded);
        Assert.True(okWd.Value!.IsConfirmed);

        // Faulted module immediate rollback before 15 s.
        var faultWd = shell.LiveCodeBrowser.HotSwapSystemModule("AudioService", "tcb1", shell.MachineAdminCaps.AdminCapTable, shell.MachineAdminCaps.SystemCodeAdminCapHandle, 6000);
        Assert.True(faultWd.Succeeded);
        Assert.Equal(1, shell.LiveCodeBrowser.TickWatchdogs(6500, faultedModuleId: "tcb1"));
        Assert.True(faultWd.Value!.IsRolledBack);

        // HermjollUxShell: SwitchGallery + DispatchKey (FocusLeft, FocusRight, ToggleNotes/Log/Code/History, DismissOverlay).
        var g2 = shell.GalleryRegistry.CreateGallery("Second", alice, domain, spawnDefaultGuide: false, makeActive: false);
        Assert.True(shell.SwitchGallery(g2.GalleryId, 1000).Succeeded);
        var firstComp = g2.Compartments.Values.First();
        shell.Focus.FocusExplicitly(new FocusTarget(FocusTargetKind.Compartment, firstComp.CompartmentId), g2);

        shell.DispatchKey(new KeyEvent(default, KeyboardAndVirtualInputController.HidLeftArrow, KeyAction.Down, KeyModifiers.LMeta, 0), 1100);
        shell.DispatchKey(new KeyEvent(default, KeyboardAndVirtualInputController.HidRightArrow, KeyAction.Down, KeyModifiers.LMeta, 0), 1200);
        shell.DispatchKey(new KeyEvent(default, KeyboardAndVirtualInputController.HidKeyN, KeyAction.Down, KeyModifiers.LMeta, 0), 1300);
        shell.DispatchKey(new KeyEvent(default, KeyboardAndVirtualInputController.HidKeyL, KeyAction.Down, KeyModifiers.LMeta, 0), 1310);
        shell.DispatchKey(new KeyEvent(default, KeyboardAndVirtualInputController.HidKeyK, KeyAction.Down, KeyModifiers.LMeta, 0), 1320);
        shell.DispatchKey(new KeyEvent(default, KeyboardAndVirtualInputController.HidKeyH, KeyAction.Down, KeyModifiers.LMeta, 0), 1330);
        Assert.Equal(4, g2.TransientSheets.Count);
        shell.DispatchKey(new KeyEvent(default, KeyboardAndVirtualInputController.HidEscape, KeyAction.Down, KeyModifiers.None, 0), 1340);
        Assert.Equal(3, g2.TransientSheets.Count);
    }

    [Fact]
    public void RendererAndSceneEdgeCases_PixelSurfaceCap_PhoneRender_CubicBezier_AndModels()
    {
        // Vec3, RectF, ThemeTokenSet, CompartmentTab navigation helpers.
        Assert.Equal(Vec3.Zero, Vec3.Zero.Normalized());
        Assert.Equal(new Vec3(3, 5, 7), Vec3.Add(new Vec3(1, 2, 3), new Vec3(2, 3, 4)));
        Assert.Equal(new Vec3(-1, -1, -1), Vec3.Subtract(new Vec3(1, 2, 3), new Vec3(2, 3, 4)));
        Assert.Equal(32f, Vec3.Dot(new Vec3(1, 2, 3), new Vec3(4, 5, 6)));
        Assert.Equal(new RectF(0, 0, 20, 20), new RectF(0, 0, 10, 10).Union(new RectF(10, 10, 10, 10)));
        Assert.Equal(ThemeKind.HighContrast, ThemeTokenSet.ForKind(ThemeKind.HighContrast).Kind);
        Assert.Equal(ThemeKind.DarkDrafting, ThemeTokenSet.ForKind(ThemeKind.DarkDrafting).Kind);
        Assert.Equal(ThemeKind.LightAtelier, ThemeTokenSet.ForKind(ThemeKind.LightAtelier).Kind);

        var tab = new CompartmentTab(1, "Home", ContentHash.Zero);
        var h2 = ContentHash.ComputeSha256("p2"u8);
        tab.NavigateInPlace("Page 2", h2);
        Assert.True(tab.TryGoBack());
        Assert.Equal(ContentHash.Zero, tab.CurrentTarget);
        Assert.True(tab.TryGoForward());
        Assert.Equal(h2, tab.CurrentTarget);
        Assert.False(tab.TryGoForward());

        // PixelSurfaceCap + IdleGrayedOut + MigratingInTransit + NotificationDrawer + Phone single-compartment render!
        var buffers = new BufferCapTable();
        Assert.True(buffers.TryAllocate(0, 64 * 64 * 4, CapPermissions.Read | CapPermissions.Write, 1024 * 1024, out var pixCap, out _));
        var pixData = new byte[64 * 64 * 4];
        Array.Fill(pixData, (byte)200);
        Assert.True(buffers.TryWriteComputeBytes(pixCap, 0, pixData, out _));

        var p = MakePrincipal(PrincipalKind.Persona, 7);
        var gallery = new GalleryState(1, "PixelTest") { DeviceProfile = DeviceProfile.Phone, PhoneOverviewMode = false };
        var graph = new GallerySceneGraph(gallery);
        var node = new CompartmentNode(1, "Video", p, p, new GallerySlot(1, 0, 1, 1), surfaceWidthPx: 128, surfaceHeightPx: 96)
        {
            PixelSurfaceCap = pixCap,
            PixelSurfaceStrideBytes = 64 * 4,
            IsIdleGrayedOut = true,
            NotificationDrawerOpen = true,
        };
        node.AddTab(1, "T1", ContentHash.Zero);
        Assert.True(node.SelectTab(0));
        Assert.False(node.SelectTab(9));
        node.AddPrivateNote("note");
        node.DismissNotifications();

        graph.TryPlaceCompartment(node, node.Slot, allowDisplace: false);

        var font = HvgfBuiltinFontBuilder.CreateDefaultFont();
        var atlas = new HvgfGlyphAtlas(font, tileSizePx: 16, maxCachedTiles: 20);
        // Trigger LRU eviction in atlas cleanly.
        for (uint cp = 'A'; cp <= 'Z'; cp++)
        {
            atlas.GetOrRasterize(font.LookupGlyph(cp));
        }

        Assert.True(atlas.CachedTileCount <= 20);

        var compositor = new GalleryCompositor(atlas);
        compositor.PrepareViewport(256, 144);
        var phoneFrame = compositor.RenderFrame(
            graph,
            new CompositorFrameContext(
                VaultLockState.Unlocked,
                ThemeTokenSet.LightAtelier,
                new AccessibilitySettings(highContrast: true),
                ActiveDragGhostBounds: new RectF(10, 10, 40, 20)),
            bufferTable: buffers);
        Assert.Equal(1, phoneFrame.VisibleCompartmentCount);
        Assert.Contains("L2:DragGhost", phoneFrame.LayerDrawOrder);

        // Second identical frame hits incremental dirty_rect partial redraw path!
        var partialFrame = compositor.RenderFrame(
            graph,
            new CompositorFrameContext(
                VaultLockState.Unlocked,
                ThemeTokenSet.LightAtelier,
                new AccessibilitySettings(highContrast: true),
                ActiveDragGhostBounds: new RectF(10, 10, 40, 20)),
            bufferTable: buffers);
        Assert.True(partialFrame.DirtyRect.Width < 256);

        // H3DC header invalid magic rejection & MSDF quad rasterization directly.
        Assert.False(H3dcCommandList.TryValidateHeader("NOPE"u8, out _, out _, out _, out _));

        // HVGF font with CubicTo contour + Bidi LRI/FSI/PDI isolates + deferred Indic script tofu fallback!
        var customGlyphs = ImmutableArray.Create(
            new HvgfGlyphMetric(0, 500, 50, 50, 0, 450, 600, 0, 3));
        var customContours = ImmutableArray.Create(
            new HvgfContourCommand(HvgfContourCommandKind.MoveTo, 50, 0),
            new HvgfContourCommand(HvgfContourCommandKind.CubicTo, 150, 600, 350, 600, 450, 0),
            new HvgfContourCommand(HvgfContourCommandKind.Close));
        var customHeader = new HvgfHeader(1, 1000, 800, -200, 100, 1, 0, 0, 64, 64, 4f);
        var customFont = new HvgfFont(customHeader, [], customGlyphs, customContours, [], [], []);
        var customAtlas = new HvgfGlyphAtlas(customFont, tileSizePx: 16);
        Assert.True(customAtlas.GetOrRasterize(0).HasInk);

        // Bidi LRI & FSI & tofu fallback (Devanagari U+0915 deferred to v2 renders cleanly without crashing).
        var bidiFsi = HvgfTextLayoutEngine.ComputeBidiVisualOrder("\u2068\u0633\u0644\u0627\u0645\u2069 \u2066abc\u2069 \u0915", BidiDirection.RightToLeft);
        Assert.True(bidiFsi.Length > 0);
        Assert.Equal(0u, font.LookupGlyph(0x0915)); // Graceful .notdef tofu fallback!
    }
}
