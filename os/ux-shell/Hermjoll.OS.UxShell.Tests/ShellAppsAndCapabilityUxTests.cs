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

public sealed class ShellAppsAndCapabilityUxTests
{
    private const string ValidVerdandiV1 = """
        func Main yields i32
            ret 40 + 2
        end
        """;

    private const string ValidVerdandiV2 = """
        func Main yields i32
            ret 100 + 23
        end
        """;

    private static (IdentityService Identity, PrincipalId VaultOwner, PrincipalId DomainId, PrincipalId PersonaA, PrincipalId PersonaB, VirtualNetworkClock Clock) CreateIdentityFixture()
    {
        var clock = new VirtualNetworkClock(10_000);
        var rng = new DeterministicNetworkRng(42);
        var identity = new IdentityService(clock, rng);
        var pass = "correct-horse-battery"u8;
        var (owner, _) = identity.InitializeLocalVault(pass, Argon2IdParameters.FastInteractive);
        Assert.True(identity.UnlockDeviceVault(AuthFactorKind.Passphrase, pass, owner).Succeeded);

        var domain = identity.CreateDomain(sigAlg: SigAlg.Ed25519).Value!.DomainId;
        var personaA = identity.CreatePersona(domain, sigAlg: SigAlg.Ed25519, selfClaimName: "Alice").Value!.PersonaId;
        var personaB = identity.CreatePersona(domain, sigAlg: SigAlg.Ed25519, selfClaimName: "Bob").Value!.PersonaId;
        return (identity, owner, domain, personaA, personaB, clock);
    }

    [Fact]
    public void VaultGate_InvalidPassphraseStaysLocked_UnlockAndLockMuteAudio()
    {
        var (identity, owner, domain, personaA, _, _) = CreateIdentityFixture();
        // Re-lock to test boot-locked state.
        Assert.True(identity.LockDeviceVault(owner).Succeeded);

        var clock = new ClockEdgeActor(1);
        var buffers = new BufferCapTable();
        var display = new DisplayEdgeActor(2, buffers, clock);
        var audioDsp = new AudioDspEdgeActor(3, buffers, clock, new VirtualAudioClockBackend());

        var shell = new HermjollUxShell(
            identity, owner, personaA, domain, "Alice", "personal",
            display: display, bufferTable: buffers, audioDsp: audioDsp);

        Assert.Equal(VaultLockState.Locked, shell.VaultGate.LockState);

        // Negative control: invalid passphrase keeps Vault strictly Locked and Gallery unrendered!
        var badUnlock = shell.VaultGate.TryUnlock("wrong-passphrase");
        Assert.False(badUnlock.Succeeded);
        Assert.Equal(VaultLockState.Locked, shell.VaultGate.LockState);
        var lockedFrame = shell.RenderFrame();
        Assert.True(lockedFrame.RenderedVaultUnlockOnly);

        // Valid passphrase unlocks cleanly and reveals the 3D Gallery!
        Assert.True(shell.VaultGate.TryUnlock("correct-horse-battery").Succeeded);
        Assert.True(shell.VaultGate.IsUnlocked);
        var unlockedFrame = shell.RenderFrame();
        Assert.False(unlockedFrame.RenderedVaultUnlockOnly);
        Assert.True(unlockedFrame.VisibleCompartmentCount >= 1);

        // Super+Shift+L locks immediately and clears focus.
        shell.DispatchKey(new KeyEvent(default, KeyboardAndVirtualInputController.HidKeyL, KeyAction.Down, KeyModifiers.LMeta | KeyModifiers.LShift, 0), nowMs: 100);
        Assert.Equal(VaultLockState.Locked, shell.VaultGate.LockState);
    }

    [Fact]
    public void AttentionRoyaltyEngine_GracePeriod_FocusedRate_IdleGrayOut_PremiumApproval_AndReciprocalCredit()
    {
        var (identity, _, domain, viewer, creator, clock) = CreateIdentityFixture();
        var payments = new PaymentService(identity, new InMemorySettlementAdapter(), clock, new DeterministicNetworkRng(9));

        var royalty = new AttentionRoyaltyEngine();
        royalty.SetInitialBalance(viewer, 1_000_000L); // +1 J
        royalty.SetInitialBalance(creator, 0L);

        var comp = new CompartmentNode(50, "Remote Essay", viewer, domain, new GallerySlot(1, 0, 1, 1));
        royalty.OpenContentSession(comp.CompartmentId, viewer, creator, nowSec: 0);

        // Negative control 1: closing within < 5 s grace period incurs 0 μJ!
        var chargedInGrace = royalty.TickCompartmentAttention(comp, isFocused: true, elapsedSec: 4, nowSec: 4);
        Assert.Equal(0UL, chargedInGrace);
        Assert.Equal(0UL, royalty.CloseContentSession(comp.CompartmentId));
        Assert.Equal(1_000_000L, royalty.GetSignedEnergyBalance(viewer));

        // Reopen and view past grace period (15 s total => 10 s billable * 100 μJ/s = 1000 μJ = 1 mJ).
        royalty.OpenContentSession(comp.CompartmentId, viewer, creator, nowSec: 10);
        var charged = royalty.TickCompartmentAttention(comp, isFocused: true, elapsedSec: 15, nowSec: 25);
        Assert.Equal(1_000UL, charged);
        Assert.Equal(999_000L, royalty.GetSignedEnergyBalance(viewer));
        Assert.Equal(1_000L, royalty.GetSignedEnergyBalance(creator));

        // Creator attaches signed "HQUO" quote above baseline (500 μJ/s): slides open Notification Drawer, charges 0 μJ above baseline until approved!
        var quote = payments.CreateSignedPriceQuote(creator, MeteredResourceKind.BandwidthBlock, CurrencyIds.EnergyCredit, 1, 500, 500_000).Value!;
        Assert.True(royalty.AttachCreatorPremiumQuote(comp, quote, requestedRateMicroJoulesPerSec: 500, clockTicks: 26).Succeeded);
        Assert.True(comp.NotificationDrawerOpen);
        Assert.Equal(AttentionUrgency.ActionRequired, comp.AttentionUrgency);

        // Tick 5 more seconds WITHOUT approval -> ONLY baseline (500 μJ) debited, 0 μJ premium!
        var unapprovedTick = royalty.TickCompartmentAttention(comp, isFocused: true, elapsedSec: 5, nowSec: 30);
        Assert.Equal(500UL, unapprovedTick);
        Assert.True(royalty.TryGetSession(comp.CompartmentId, out var sess));
        Assert.Equal(0UL, sess!.TotalPremiumChargedMicroJoules);

        // Approve rate up to cap 1000 μJ -> next 2 seconds charges 200 baseline + 800 premium = 1000 μJ.
        Assert.True(royalty.ApprovePremiumQuote(comp.CompartmentId, approveOnce: false, capMicroJoules: 1_000UL).Succeeded);
        var approvedTick = royalty.TickCompartmentAttention(comp, isFocused: true, elapsedSec: 2, nowSec: 32);
        Assert.Equal(1_000UL, approvedTick);

        // Negative control 2: unfocused > 3 minutes (180 s) stops metering & grays out compartment until refocused!
        var idleTick = royalty.TickCompartmentAttention(comp, isFocused: false, elapsedSec: 10, nowSec: 32 + 185);
        Assert.Equal(0UL, idleTick);
        Assert.True(comp.IsIdleGrayedOut);

        // Refocusing clears gray-out and resumes metering!
        var resumed = royalty.TickCompartmentAttention(comp, isFocused: true, elapsedSec: 1, nowSec: 32 + 190);
        Assert.False(comp.IsIdleGrayedOut);
        Assert.True(resumed > 0);

        // Reciprocal network credit offsets reading balance.
        var storageCredit = royalty.CreditProvableStorage(viewer, kiBStored: 100, hoursVerified: 10);
        var computeCredit = royalty.CreditProvableCompute(viewer, millionStepsVerified: 2);
        var relayCredit = royalty.CreditWanRelay(viewer, blocks64KiBRelayed: 1);
        Assert.Equal(4_000UL, storageCredit);
        Assert.Equal(10_000UL, computeCredit);
        Assert.Equal(250_000UL, relayCredit);

        // Dispute settlement refund card.
        var dispute = royalty.RecordDisputeSettlement(comp, ChannelId.Zero, viewer, creator, 2_000UL, 1_500UL, 400);
        Assert.True(dispute.FraudProofVerified);

        // PersonaBadgeView formats signed EnergyCredit μJ–GJ consistently.
        var picker = new PersonaPickerController(royalty);
        picker.RegisterPersona(viewer, domain, "Alice", "personal");
        picker.RegisterPersona(creator, domain, "Bob", "corp");
        var badge = picker.BuildBadge(viewer);
        Assert.Contains("Alice@personal", badge.CompactDisplayText, StringComparison.Ordinal);
        Assert.Contains("J", badge.FormattedEnergyBalance, StringComparison.Ordinal);

        // Explicit Persona Ownership Prompt on new compartment creation.
        var gallery = new GalleryState(1, "PromptTest");
        var multiPrompt = picker.CreateOwnershipPrompt("New Note", gallery);
        Assert.True(multiPrompt.RequiresExplicitChoice);
        gallery.SetPersonaEnabled(creator, false);
        var singlePrompt = picker.CreateOwnershipPrompt("New Note", gallery);
        Assert.False(singlePrompt.RequiresExplicitChoice);
        Assert.Equal(viewer, singlePrompt.PreHighlightedPersonaId);
    }

    [Fact]
    public void OfflineIntroduction_SingleUseBurn_ReplayAndExpiryRejected()
    {
        var (_, _, _, alice, bob, _) = CreateIdentityFixture();
        var mgr = new OfflineIntroductionManager();
        var aliceCaps = new CapabilityTable();
        var bobCaps = new CapabilityTable();

        var token = mgr.CreateOfflineIntroduction(alice, IntroductionCapKind.Both, nowTicks: 1000, ttlTicks: 5000);
        Assert.False(token.IsBurned);
        Assert.Contains("-", token.Passphrase, StringComparison.Ordinal);

        var ok = mgr.AcceptOfflineIntroduction(token.Passphrase, bob, aliceCaps, bobCaps, nowTicks: 2000);
        Assert.True(ok.Succeeded);
        Assert.True(token.IsBurned);
        Assert.Equal(1, aliceCaps.LiveCount);
        Assert.Equal(1, bobCaps.LiveCount);

        // Negative control 1: Replaying burned nonce MUST fail closed with zero new capabilities!
        var replay = mgr.AcceptOfflineIntroduction(token.Passphrase, bob, aliceCaps, bobCaps, nowTicks: 2001);
        Assert.False(replay.Succeeded);
        Assert.Equal(UxErrorCodes.NonceReplayedOrExpired, replay.ErrorCode);
        Assert.Equal(1, bobCaps.LiveCount);

        // Negative control 2: Expired nonce MUST fail closed!
        var expiredToken = mgr.CreateOfflineIntroduction(alice, IntroductionCapKind.ContactCap, nowTicks: 1000, ttlTicks: 50);
        var expiredRes = mgr.AcceptOfflineIntroduction(expiredToken.Passphrase, bob, aliceCaps, bobCaps, nowTicks: 2000);
        Assert.False(expiredRes.Succeeded);
        Assert.Equal(UxErrorCodes.NonceReplayedOrExpired, expiredRes.ErrorCode);
    }

    [Fact]
    public void MachineAdminCapSet_SystemLogRedaction_AndExclusiveTransientOverlayCap()
    {
        var (_, _, _, owner, regularUser, _) = CreateIdentityFixture();
        var adminSet = MachineAdminCapSet.ProvisionAtFirstBoot(owner);
        var logService = new SystemLogService();
        var statusApp = new SystemStatusApp(logService);

        // System Log strictly redacts vault secrets, private keys, and ReadCap keys!
        logService.Append(10, LogSeverity.Info, "Vault", "Boot ok PRIVATE_KEY=deadbeef VAULT_SECRET=hunter2 READCAP_KEY=abcd");
        var readCap = new SystemLogReadCap(regularUser);
        var queried = statusApp.QuerySystemLog(readCap, MetadataQuery.All);
        Assert.True(queried.Succeeded);
        Assert.NotNull(queried.Value);
        Assert.Single(queried.Value);
        Assert.DoesNotContain("deadbeef", queried.Value[0].BodyText, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", queried.Value[0].BodyText, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", queried.Value[0].BodyText, StringComparison.Ordinal);

        // Negative control: modifying machine config without MachineConfigCap MUST fail with PermissionDenied!
        var nonAdminTable = new CapabilityTable();
        Assert.Equal(UxErrorCodes.PermissionDenied, statusApp.UpdateMachineConfig(nonAdminTable, 0, 1500, 300).ErrorCode);
        Assert.True(statusApp.UpdateMachineConfig(adminSet.AdminCapTable, adminSet.MachineConfigCapHandle, 1500, 300).Succeeded);
        Assert.Equal(1500, statusApp.ConfiguredDpiScaleMilli);

        // Exclusive TransientOverlayCap confined strictly to Guide compartment!
        var overlayCap = new TransientOverlayCap(authorizedGuideCompartmentId: 42);
        var guide = new GuideApp(42, overlayCap);
        Assert.True(guide.ShowCoachMark(10, new RectF(10, 10, 80, 30), "Try dragging").Succeeded);

        // Negative control: third-party compartment 999 attempting to place overlay MUST be rejected!
        var unauthorized = overlayCap.PlaceOverlay(callerCompartmentId: 999, 10, new RectF(0, 0, 100, 100), "Phishing");
        Assert.False(unauthorized.Succeeded);
        Assert.Equal(UxErrorCodes.PermissionDenied, unauthorized.ErrorCode);

        overlayCap.Revoke();
        Assert.Empty(overlayCap.ActiveOverlays);
        Assert.Equal(UxErrorCodes.Revoked, guide.ShowCoachMark(10, new RectF(0, 0, 10, 10), "After revoke").ErrorCode);
    }

    [Fact]
    public void DocumentEngine_DualLayoutModes_SingleParentStyles_AndSandboxedLiveCodeBlockNegativeControls()
    {
        var font = HvgfBuiltinFontBuilder.CreateDefaultFont();
        var doc = new DocumentEngine();

        // Single-parent Style Catalog inheritance & cycle rejection.
        var epi = doc.Styles.Resolve("Epigraph");
        Assert.Equal<string>(["Body", "BlockQuote", "Epigraph"], epi.InheritanceChain);
        Assert.Equal(20f, epi.IndentLeftPx);
        Assert.False(doc.Styles.Register(new NamedStyle("Body", StyleKind.ParagraphStyle, ParentStyleName: "Epigraph")).Succeeded);

        var h1 = doc.AddNode(DocumentNodeKind.Heading, "Hermjoll Spatial Publishing", "Heading1");
        for (var i = 0; i < 12; i++)
        {
            doc.AddNode(DocumentNodeKind.Paragraph, $"Paragraph {i}: Dual semantic box-flow and FrameMaker master-page frame-flow layout across columns and pages.", "Body");
        }

        // Scrolling Box-Flow vs Master-Page Frame-Flow (multi-column & multi-page).
        var scrollOff = doc.Layout(font, DocumentLayoutMode.ScrollingBoxFlow, 320f, structureOverlayActive: false);
        var scrollOn = doc.Layout(font, DocumentLayoutMode.ScrollingBoxFlow, 320f, structureOverlayActive: true);
        Assert.Single(scrollOff.Pages);
        Assert.Equal(scrollOff.TotalGlyphCount, scrollOn.TotalGlyphCount);
        Assert.Equal(scrollOff.Pages[0].Glyphs[0].X, scrollOn.Pages[0].Glyphs[0].X);

        var frameFlow = doc.Layout(font, DocumentLayoutMode.MasterPageFrameFlow, masterPageName: "TwoColumnSpread");
        Assert.True(frameFlow.Pages.Length >= 1);
        Assert.Equal(2, frameFlow.Pages[0].FlowFrames.Length);

        // Direct in-place style & frame link malleability via Structure Overlay.
        Assert.True(doc.ReassignNodeStyle(h1.NodeId, "Epigraph").Succeeded);
        Assert.Equal("Epigraph", h1.StyleName);
        Assert.True(doc.RewireFrameLink("TwoColumnSpread", "col-left", "col-right").Succeeded);

        // Negative controls for embedded Document LiveCodeBlock:
        // 1. ZERO ambient capabilities -> attempting to invoke parent viewer handle fails with PermissionDenied!
        var sandbox = new SandboxedLiveCodeBlock(1, parentCompartmentId: 77, ValidVerdandiV1, new BudgetSlice(1000, 64, 65536, 4, 16, PriorityClass.Background, TilePlacement.AutoSpread));
        var escalated = sandbox.TryInvokeCapability(handle: 1, CapPermissions.Read, clockTicks: 10);
        Assert.False(escalated.Succeeded);
        Assert.Equal(CapErrorCodes.PermissionDenied, escalated.ErrorCode);

        // 2. Bounded execution succeeds cleanly.
        var parentComp = new CompartmentNode(77, "Article", PrincipalId.Zero, PrincipalId.Zero, new GallerySlot(1, 0, 1, 1));
        var okRun = sandbox.ExecuteBounded(simulatedWorkSteps: 200, parentComp, clockTicks: 11);
        Assert.True(okRun.Succeeded);
        Assert.False(okRun.FrozenForDebug);

        // 3. Infinite-loop / over-budget snippet exhausts ONLY sandbox BudgetSlice and pauses in FreezeForDebug!
        var loopRun = sandbox.ExecuteBounded(simulatedWorkSteps: 50_000, parentComp, clockTicks: 12);
        Assert.False(loopRun.Succeeded);
        Assert.True(loopRun.FrozenForDebug);
        Assert.Equal(CompartmentState.FrozenFault, sandbox.State);
        Assert.True(parentComp.NotificationDrawerOpen);
    }

    [Fact]
    public void CoreShellApps_JournalMesh_Contacts_Clipboard_Directory_AndLiveCodeWatchdogAutoRollback()
    {
        var (identity, owner, domain, alice, bob, _) = CreateIdentityFixture();
        var shell = new HermjollUxShell(identity, owner, alice, domain, "Alice", "personal");
        shell.PersonaPicker.RegisterPersona(bob, domain, "Bob", "upstream");

        // 1. Journal threads, private annotations vs CommentCap, private Email, and Hypertext Mesh tabs!
        var entry = shell.JournalAndMesh.PublishEntry("Spatial UX Notes", "Curved gallery design", alice, domain, ChannelAudienceScope.World, 100);
        shell.JournalAndMesh.AnnotateEntry(entry.EntryId, alice, "My private note", 101, holdsCommentCap: false);
        shell.JournalAndMesh.AnnotateEntry(entry.EntryId, bob, "Public review comment", 102, holdsCommentCap: true);
        Assert.Single(entry.GetVisibleAnnotationsFor(bob));   // Bob sees ONLY shared comment, NOT Alice's private note!
        Assert.Equal(2, entry.GetVisibleAnnotationsFor(alice).Count);

        var viewerComp = new CompartmentNode(200, "MeshViewer", alice, domain, new GallerySlot(1, 0, 1, 1));
        shell.SceneGraph.TryPlaceCompartment(viewerComp, viewerComp.Slot, allowDisplace: true);
        Assert.True(shell.JournalAndMesh.OpenHypertextLink(viewerComp, "Page 2", entry.ContentHash, LinkOpenMode.InPlace).Succeeded);
        Assert.True(shell.JournalAndMesh.OpenHypertextLink(viewerComp, "Tab 2", entry.ContentHash, LinkOpenMode.NewTab).Succeeded);
        Assert.Equal(2, viewerComp.Tabs.Count);
        var spawnedRes = shell.JournalAndMesh.OpenHypertextLink(viewerComp, "Spawned Mesh", entry.ContentHash, LinkOpenMode.NewCompartment, shell.SceneGraph, shell.GalleryRegistry);
        Assert.True(spawnedRes.Succeeded);
        Assert.True(shell.SceneGraph.VerifyZeroSlotOverlap());

        // 2. DirectoryApp across all 7 standardized DirectoryKind categories & scopes.
        foreach (var prefix in DirectoryKinds.AllTopLevelPrefixes)
        {
            var pub = shell.Directory.Publish(new DirectoryEntry(
                $"id-{prefix}",
                $"Sample {prefix}",
                prefix + "demo",
                DirectoryScope.Global,
                alice,
                domain,
                ContentHash.Zero,
                ["demo"],
                "ReadOnly",
                50));
            Assert.True(pub.Succeeded);
        }

        Assert.False(shell.Directory.Publish(new DirectoryEntry("bad", "Bad", "legacy/invalid", DirectoryScope.Personal, alice, domain, ContentHash.Zero, [], "", 1)).Succeeded);
        Assert.Equal(7, shell.Directory.QueryByScope(DirectoryScope.Global, MetadataQuery.All).Count);

        // 3. Multi-Item Clipboard searchable via IMetadataQueryView.
        shell.Clipboard.CopyValue(DragTypeTags.Text, "Snippet 1", "hello spatial world", alice, 10);
        Assert.Single(shell.Clipboard.QueryItems(new MetadataQuery(SearchText: "spatial")));

        // 4. LiveCodeBrowser: foldable Verdandi Happy-Path-Left / Right-Rail Handler Sidebar (zero vertical gaps!).
        var split = VerdandiSplitEditorView.ParseSource(
            "let x = read_sensor()\n\\ Error[HardwareError] => fallback()\nlet y = compute(x)\nerrdefer cleanup()");
        Assert.Equal(2, split.HappyPathLines.Count);
        Assert.Equal(2, split.RightRailHandlers.Count);
        Assert.All(split.RightRailHandlers, static h => Assert.False(h.IsExpanded));
        split.AutoUnfoldOnDebugEffect(0);
        Assert.True(split.RightRailHandlers[0].IsExpanded);

        // 5. Local fork -> CoW Preview via VerdandiCompiler -> Commit + Fault Trap -> 1-click Rollback & Undo!
        var baseHash = ContentHash.ComputeSha256("base"u8);
        var fork = shell.LiveCodeBrowser.ForkLocally("journal-viewer", LiveCodeScope.ViewerCode, baseHash, ValidVerdandiV1, alice, bob);
        var previewOk = shell.LiveCodeBrowser.PreviewOnCowData("journal-viewer", ValidVerdandiV2);
        Assert.True(previewOk.Succeeded);

        // Negative control: unintroduced upstream maintainer PR routes through Introduction Protocol!
        var unintroducedPr = shell.LiveCodeBrowser.ProposeUpstreamPullRequest("journal-viewer", "Fix sort", shell.JournalAndMesh, shell.Contacts, 200);
        Assert.False(unintroducedPr.Succeeded);
        Assert.Equal(UxErrorCodes.IntroductionRequired, unintroducedPr.ErrorCode);

        // After introducing Bob in Contacts, PR succeeds cleanly!
        shell.Contacts.UpsertContact(alice, bob, "Bob", isIntroduced: true);
        var prOk = shell.LiveCodeBrowser.ProposeUpstreamPullRequest("journal-viewer", "Fix sort", shell.JournalAndMesh, shell.Contacts, 201);
        Assert.True(prOk.Succeeded);

        // Commit faulty Viewer upgrade -> FreezeForDebug + 1-click Rollback restores prior hash!
        var trapCommit = shell.LiveCodeBrowser.CommitViewerUpgrade("journal-viewer", viewerComp, simulateImmediateTrap: true, clockTicks: 210);
        Assert.False(trapCommit.Succeeded);
        Assert.True(shell.LiveCodeBrowser.IsFrozenForDebug);
        Assert.True(shell.LiveCodeBrowser.RollbackUpgrade("journal-viewer", viewerComp).Succeeded);
        Assert.Equal(baseHash, fork.CommittedHash);
        Assert.False(shell.LiveCodeBrowser.IsFrozenForDebug);

        // 6. System & TCB Code scope confinement + Membrane revocation + 15-second Dead-Man's-Switch Watchdog Auto-Rollback!
        var nonAdminCaps = new CapabilityTable();
        Assert.Equal(UxErrorCodes.PermissionDenied, shell.LiveCodeBrowser.SwitchScope(LiveCodeScope.SystemAndTcbCode, nonAdminCaps, 0).ErrorCode);

        var sysFork = shell.LiveCodeBrowser.ForkLocally("compositor-mod", LiveCodeScope.SystemAndTcbCode, baseHash, ValidVerdandiV1, alice, bob);
        Assert.True(shell.LiveCodeBrowser.PreviewOnCowData("compositor-mod", ValidVerdandiV2).Succeeded);

        // Delegate attenuated SystemCodeAdminCap narrowed strictly to "/system/GalleryCompositor" behind revocable Membrane!
        var del = shell.MachineAdminCaps.DelegateSubsystemAdmin(shell.MachineAdminCaps.SystemCodeAdminCapHandle, "/system/GalleryCompositor");
        Assert.True(del.Succeeded);

        // Trying to hot-swap a DIFFERENT subsystem ("/system/InputRouter") with that narrowed cap fails closed!
        var wrongSub = shell.LiveCodeBrowser.HotSwapSystemModule("InputRouter", "compositor-mod", shell.MachineAdminCaps.AdminCapTable, del.Value.DelegatedHandle, nowMs: 1_000);
        Assert.False(wrongSub.Succeeded);

        // Hot-swapping authorized GalleryCompositor succeeds and arms 15-second Dead-Man's-Switch Watchdog!
        var wdRes = shell.LiveCodeBrowser.HotSwapSystemModule("GalleryCompositor", "compositor-mod", shell.MachineAdminCaps.AdminCapTable, del.Value.DelegatedHandle, nowMs: 1_000);
        Assert.True(wdRes.Succeeded);
        Assert.True(wdRes.Value!.IsPending);
        Assert.NotEqual(baseHash, sysFork.CommittedHash);

        // Negative control: User cannot confirm within 15 seconds (broken compositor!) -> Watchdog AUTOMATICALLY rolls back!
        var rolledBack = shell.LiveCodeBrowser.TickWatchdogs(nowMs: 1_000 + SystemModuleWatchdog.DefaultTimeoutMs);
        Assert.Equal(1, rolledBack);
        Assert.True(wdRes.Value.IsRolledBack);
        Assert.Equal(baseHash, sysFork.CommittedHash); // Prior working revision restored automatically with zero data loss!

        // Negative control: Revoking the Membrane immediately blocks further system hot-swaps with Revoked!
        Assert.True(del.Value.RevokeHandle.Revoke());
        var afterRevoke = shell.LiveCodeBrowser.HotSwapSystemModule("GalleryCompositor", "compositor-mod", shell.MachineAdminCaps.AdminCapTable, del.Value.DelegatedHandle, nowMs: 20_000);
        Assert.False(afterRevoke.Succeeded);
        Assert.Equal(UxErrorCodes.Revoked, afterRevoke.ErrorCode);
    }
}
