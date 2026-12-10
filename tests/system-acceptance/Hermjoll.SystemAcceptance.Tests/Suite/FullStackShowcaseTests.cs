using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Text;
using Hermjoll.Network.CacheEngine.Cache;
using Hermjoll.Network.CacheEngine.Store;
using Hermjoll.Network.CacheEngine.Transport;
using Hermjoll.OS.IdentityPayments.Identity;
using Hermjoll.OS.IdentityPayments.Payments;
using Hermjoll.OS.Microkernel.Capabilities;
using Hermjoll.OS.Microkernel.Isolation;
using Hermjoll.OS.Persistence.Checkpoints;
using Hermjoll.OS.Persistence.ChipMem;
using Hermjoll.OS.UxShell.Input;
using Hermjoll.OS.UxShell.Renderer;
using Hermjoll.OS.UxShell.Scene;
using Hermjoll.OS.UxShell.Shell;
using Hermjoll.SystemAcceptance.Tests.Showcase;
using Laeradr.Isa.Model;
using Laeradr.Peripherals.Audio.Core;
using Laeradr.Peripherals.Audio.Mixer;
using Laeradr.Peripherals.Bus;
using Laeradr.Peripherals.Input;
using Laeradr.Peripherals.Nic;
using Laeradr.Simulator.Observability;
using Laeradr.Simulator.Tile;
using Xunit;

namespace Hermjoll.SystemAcceptance.Tests.Suite;

/// <summary>
/// Full-stack V-model system acceptance showcase exercising ALL 6 architectural rings
/// (<c>R0</c>–<c>R5</c>) and all 12 production libraries together with zero mocks or fakes.
/// </summary>
public sealed class FullStackShowcaseTests
{
    [Fact]
    public void Scenario1_FirstBoot_Pre3dVaultLock_Argon2IdUnlock_AndDefaultGalleryRender()
    {
        using var cluster = new FullStackCluster(
            machineCount: 1,
            customizeMachine: (_, opts) => opts with { AutoUnlockVault = false });
        var machine = cluster[0];

        // 1. Pre-3D Vault Lock state immediately after verified 2-stage boot!
        Assert.Equal(VaultLockState.Locked, machine.Shell.VaultGate.LockState);
        Assert.False(machine.Shell.VaultGate.IsUnlocked);
        Assert.Equal(6, machine.Boot.Services.Count);

        // Render frame while Locked: strictly VaultUnlock card ONLY (zero Gallery compartments, zero Guide overlay!).
        var lockedFrame = machine.Shell.RenderFrame();
        Assert.True(lockedFrame.RenderedVaultUnlockOnly);
        Assert.Equal(0, lockedFrame.VisibleCompartmentCount);
        Assert.False(lockedFrame.RenderedGuideOverlay);
        Assert.Equal(0, machine.Shell.Compositor.CachedSurfaceCount);
        Assert.Single(lockedFrame.LayerDrawOrder, "VaultUnlockCard");

        // Dispatching Gallery shortcuts while Locked MUST fail closed (zero yaw change, zero shortcuts!).
        var yawBefore = machine.Shell.SceneGraph.State.YawOffsetDeg;
        var blockedShortcut = machine.Shell.DispatchKey(
            new KeyEvent(new InputEventHeader(1, 1_000, 0, InputEventAttributes.None, 0), 0x50, KeyAction.Down, KeyModifiers.LMeta, 0),
            nowMs: 1_000);
        Assert.False(blockedShortcut.Consumed);
        Assert.Equal(yawBefore, machine.Shell.SceneGraph.State.YawOffsetDeg);

        // Plain typing while Locked routes strictly to VaultUnlock focus target!
        var vaultTyping = machine.Shell.DispatchKey(
            new KeyEvent(new InputEventHeader(2, 1_050, 0, InputEventAttributes.None, 0), 0x04, KeyAction.Down, KeyModifiers.None, 'a'),
            nowMs: 1_050);
        Assert.True(vaultTyping.Consumed);
        Assert.Equal(FocusTargetKind.VaultUnlock, machine.Shell.Focus.FocusedTarget.Kind);

        // Wrong passphrase fails closed; correct Argon2id passphrase unlocks cleanly!
        var badUnlock = machine.Shell.VaultGate.TryUnlock("wrong-passphrase");
        Assert.False(badUnlock.Succeeded);
        Assert.Equal(VaultLockState.Locked, machine.Shell.VaultGate.LockState);

        var goodUnlock = machine.Shell.VaultGate.TryUnlock(machine.Options.VaultPassphrase);
        Assert.True(goodUnlock.Succeeded);
        Assert.Equal(VaultLockState.Unlocked, machine.Shell.VaultGate.LockState);

        // 2. Unlocked default 3D Gallery render onto real DisplayEdgeActor (RGBA8888)!
        var unlockedFrame = machine.Shell.RenderFrame();
        Assert.False(unlockedFrame.RenderedVaultUnlockOnly);
        Assert.Equal(2, unlockedFrame.VisibleCompartmentCount); // System Status + Guide
        Assert.NotEqual(lockedFrame.FramebufferSha256, unlockedFrame.FramebufferSha256);
        Assert.NotEqual(ContentHash.Zero, unlockedFrame.FramebufferSha256);
        Assert.True(machine.Display.FrameSequence >= 2);
        Assert.True(HasNonBlankDistinctRgbaPixels(machine.Display.FrontBufferSpan));

        // 3. Verify all 7 foundational native shell apps & metadata queries are live!
        Assert.Contains(machine.Shell.SceneGraph.State.Compartments.Values, static c => c.AppKind == "hermjoll/utility/system-status");
        Assert.Contains(machine.Shell.SceneGraph.State.Compartments.Values, static c => c.AppKind == "hermjoll/utility/guide");

        var logItems = machine.Shell.SystemStatus.QuerySystemLog(machine.Shell.DefaultSystemLogReadCap, new MetadataQuery(SearchText: "KernelBoot"));
        Assert.True(logItems.Succeeded);
        Assert.NotEmpty(logItems.Value!);

        var hwDevices = machine.Shell.SystemStatus.QueryItems(new MetadataQuery(SearchText: "AudioDsp"));
        Assert.NotEmpty(hwDevices);

        var badges = machine.Shell.PersonaPicker.ListAllPersonaBadges();
        Assert.Single(badges);
        Assert.Contains("0 μJ", badges[0].CompactDisplayText, StringComparison.Ordinal);

        machine.Shell.JournalAndMesh.PublishEntry("First Boot Note", "Gallery unlocked cleanly.", machine.DefaultPersonaId, machine.DefaultDomainId, ChannelAudienceScope.Domain, 100);
        Assert.Single(machine.Shell.JournalAndMesh.QueryItems(new MetadataQuery(SearchText: "First Boot")));

        machine.Shell.Contacts.UpsertContact(machine.DefaultPersonaId, machine.DefaultPersonaId, "Self");
        Assert.Single(machine.Shell.Contacts.QueryItems(new MetadataQuery(SearchText: "Self")));

        machine.Shell.Clipboard.CopyValue(DragTypeTags.Text, "Boot Note", "Welcome to Hermjoll", machine.DefaultPersonaId, 101);
        Assert.Single(machine.Shell.Clipboard.QueryItems(new MetadataQuery(SearchText: "Welcome")));

        var dirPub = machine.Shell.Directory.Publish(new DirectoryEntry(
            "builtin-guide",
            "Hermjoll Guide",
            DirectoryKinds.Utility + "guide",
            DirectoryScope.Personal,
            machine.DefaultPersonaId,
            machine.DefaultDomainId,
            machine.ServiceCodeBundleHash,
            ["guide"],
            "TransientOverlayCap",
            102));
        Assert.True(dirPub.Succeeded);
        Assert.Single(machine.Shell.Directory.QueryItems(new MetadataQuery(SearchText: "Guide")));

        // 4. Interactive Guide tutorial walk-through (TransientOverlayCap coach-mark + dismissal).
        var walkthrough = HermjollShowcaseScenarios.RunGuideTutorialWalkthrough(machine);
        Assert.Equal(3, walkthrough.ChaptersDiscovered);
        Assert.True(walkthrough.CoachMarkPlaced);
        Assert.True(walkthrough.HighlightFrame.RenderedGuideOverlay);
        Assert.False(walkthrough.DismissedFrame.RenderedGuideOverlay);
    }

    [Fact]
    public void Scenario2_VerdandiAppLifecycle_CompileDiffVerify_DirectoryPublish_Execute1x1And4x4_BitIdenticalRender()
    {
        // Boot two independent full-stack machines: one 1x1 Laeradr chip, one 4x4 tiled Laeradr chip,
        // sharing the same Identity/Persona so rendered compartment pixels can be compared bit-for-bit!
        using var cluster = new FullStackCluster(
            machineCount: 2,
            shareIdentityService: true,
            customizeMachine: (idx, opts) => idx == 0
                ? opts with { MeshWidth = 1, MeshHeight = 1, Name = "Chip1x1" }
                : opts with { MeshWidth = 4, MeshHeight = 4, Name = "Chip4x4" });
        var m1x1 = cluster[0];
        var m4x4 = cluster[1];

        // 1. Compile real Verdandi apps, run differential check against Verdandi.Interpreter,
        //    and execute validated .lbc on BOTH 1x1 and 4x4 ChipSimulator tile grids!
        var calcReport = m1x1.CompileVerifyAndExecuteVerdandiApp(HermjollShowcaseScenarios.VerdandiFinancialCalculatorSource);
        Assert.True(calcReport.InterpreterMatches1x1);
        Assert.True(calcReport.Grid1x1Matches4x4);
        Assert.Equal(285, calcReport.DecodedIntegerValue);
        Assert.True(calcReport.LbcByteLength > 0);
        Assert.True(calcReport.Sim1x1Result.ReachedNormalForm);
        Assert.True(calcReport.Sim4x4Result.ReachedNormalForm);

        var diagramReport = m4x4.CompileVerifyAndExecuteVerdandiApp(HermjollShowcaseScenarios.VerdandiDiagramWidgetSource);
        Assert.True(diagramReport.InterpreterMatches1x1);
        Assert.True(diagramReport.Grid1x1Matches4x4);
        Assert.Equal(72, diagramReport.DecodedIntegerValue);

        // 2. Publish verified Verdandi app into Directory (DirectoryKinds.Utility) & discover via query.
        var entry = new DirectoryEntry(
            "verdandi-energy-calc",
            "Energy Ledger Calculator",
            DirectoryKinds.Utility + "energy-calculator",
            DirectoryScope.Personal,
            m1x1.DefaultPersonaId,
            m1x1.DefaultDomainId,
            calcReport.BundleHash,
            ["verdandi", "calculator", "energy"],
            "SurfaceCap",
            TimestampTicks: 500);
        Assert.True(m1x1.Shell.Directory.Publish(entry).Succeeded);
        var found = m1x1.Shell.Directory.QueryByScope(DirectoryScope.Personal, new MetadataQuery(SearchText: "Calculator"));
        Assert.Single(found);

        // 3. Spawn compiled Verdandi app inside real HermjollOS microkernel compartments on BOTH 1x1 and 4x4 chips!
        var (bundle4x4Hash, entry4x4Idx, _) = m4x4.CompileAndStoreVerdandi(HermjollShowcaseScenarios.VerdandiFinancialCalculatorSource);
        Assert.Equal(calcReport.BundleHash, bundle4x4Hash);

        var budget = new BudgetSlice(40_000, 8_192, 512 * 1024, 8, 32, PriorityClass.Interactive, TilePlacement.AutoSpread);
        var sp1 = m1x1.Microkernel.SpawnCompartment(new SpawnRequest(
            CompartmentManager.RootCompartmentId, calcReport.BundleHash, calcReport.EntryTemplateIndex, budget, RestartPolicy.OneForOne, [], "EnergyCalc1x1")).Value!;
        var sp4 = m4x4.Microkernel.SpawnCompartment(new SpawnRequest(
            CompartmentManager.RootCompartmentId, bundle4x4Hash, entry4x4Idx, budget, RestartPolicy.OneForOne, [], "EnergyCalc4x4")).Value!;

        Assert.True(m1x1.Microkernel.TryGetCompartment(sp1.CompartmentId, out var comp1));
        Assert.True(m4x4.Microkernel.TryGetCompartment(sp4.CompartmentId, out var comp4));

        for (var e = 0; e < 32 && (comp1!.HasRunnableWork || comp4!.HasRunnableWork); e++)
        {
            if (comp1.HasRunnableWork)
            {
                m1x1.Microkernel.RunSchedulingEpoch();
            }

            if (comp4.HasRunnableWork)
            {
                m4x4.Microkernel.RunSchedulingEpoch();
            }
        }

        Assert.Equal(285, comp1!.LastNormalForm!.AsI32());
        Assert.Equal(285, comp4!.LastNormalForm!.AsI32());

        // 4. Mount the Verdandi app in identical Gallery slots with identical owning Persona & SurfaceCommandList
        //    and verify BIT-IDENTICAL RGBA8888 DisplayEdgeActor framebuffer SHA-256 hashes across 1x1 & 4x4!
        var sharedPersona = m1x1.DefaultPersonaId;
        var sharedDomain = m1x1.DefaultDomainId;
        var surfaceCmds = HermjollShowcaseScenarios.BuildVerdandiAppSurfaceCommands(
            "Energy Ledger Calculator",
            "Computed Total (uJ)",
            comp1.LastNormalForm.AsI32(),
            m1x1.Shell.Font);

        var galleryA = new GalleryState(900, "BitIdenticalShowcase");
        var galleryB = new GalleryState(900, "BitIdenticalShowcase");
        var slot = new GallerySlot(Row: 1, ColIndex: 0, ColSpan: 1, RowSpan: 1);

        var nodeA = new CompartmentNode(500, "Energy Ledger Calculator", sharedPersona, sharedDomain, slot, DirectoryKinds.Utility + "energy-calculator")
        {
            CodeBundleHash = calcReport.BundleHash,
            SurfaceCommandBytes = surfaceCmds,
            SurfaceRevision = 1,
        };
        var nodeB = new CompartmentNode(500, "Energy Ledger Calculator", sharedPersona, sharedDomain, slot, DirectoryKinds.Utility + "energy-calculator")
        {
            CodeBundleHash = bundle4x4Hash,
            SurfaceCommandBytes = surfaceCmds,
            SurfaceRevision = 1,
        };

        m1x1.Shell.SceneGraph.BindState(galleryA);
        m4x4.Shell.SceneGraph.BindState(galleryB);
        Assert.True(m1x1.Shell.SceneGraph.TryPlaceCompartment(nodeA, slot).Succeeded);
        Assert.True(m4x4.Shell.SceneGraph.TryPlaceCompartment(nodeB, slot).Succeeded);

        var frame1x1 = m1x1.Shell.RenderFrame();
        var frame4x4 = m4x4.Shell.RenderFrame();

        Assert.Equal(1, frame1x1.VisibleCompartmentCount);
        Assert.Equal(frame1x1.FramebufferSha256, frame4x4.FramebufferSha256);
        Assert.Equal(m1x1.Display.ComputeFrontBufferSha256(), m4x4.Display.ComputeFrontBufferSha256());
        Assert.True(HasNonBlankDistinctRgbaPixels(m1x1.Display.FrontBufferSpan));
    }

    [Fact]
    public async Task Scenario3_TwoMachine_RemoteGalleryAttachment_AndLazyCompartmentMigration_OverFlipVirtualSwitch()
    {
        using var cluster = new FullStackCluster(machineCount: 2, shareIdentityService: true);
        var sessions = await cluster.ConnectFullMeshAsync();
        var machineA = cluster[0];
        var machineB = cluster[1];

        // 1. Place live Verdandi calculator compartment in Machine A's Gallery & register durable persistence state.
        var calcReport = machineA.CompileVerifyAndExecuteVerdandiApp(HermjollShowcaseScenarios.VerdandiFinancialCalculatorSource);
        var compUiId = machineA.Shell.GalleryRegistry.AllocateCompartmentId();
        var compNode = new CompartmentNode(
            compUiId,
            "Verdandi Energy Calc",
            machineA.DefaultPersonaId,
            machineA.DefaultDomainId,
            new GallerySlot(1, 0, 1, 1),
            DirectoryKinds.Utility + "energy-calculator")
        {
            CodeBundleHash = calcReport.BundleHash,
            SurfaceCommandBytes = HermjollShowcaseScenarios.BuildVerdandiAppSurfaceCommands(
                "Verdandi Energy Calc",
                "Total",
                calcReport.DecodedIntegerValue,
                machineA.Shell.Font),
            SurfaceRevision = 1,
        };
        Assert.True(machineA.Shell.SceneGraph.TryPlaceCompartment(compNode, compNode.Slot).Succeeded);

        const ulong persistentId = 77;
        const uint nsTag = 0x5235_0077u;
        var storageKey = new byte[ReadCap.KeyByteLength];
        storageKey[0] = 0x42;
        storageKey[31] = 0x99;

        machineA.Persistence.RegisterCompartment(new PersistentCompartmentConfig(
            CompartmentId: persistentId,
            CodeBundleHash: machineA.ServiceCodeBundleHash,
            MaxNodeSlots: 2_048,
            StorageKey: storageKey,
            Signer: machineA.FlipIdentity,
            NamespaceTag: nsTag,
            EncryptRegions: true));

        var regionImg = HermjollShowcaseScenarios.CreateDeterministicRegionImage(regionId: 0, seed: 4242, slotCount: 6);
        Assert.True(machineA.Pager.RegisterRegion(
            persistentId, 0, 0, 6, PinClass.HotChip, isResidentT0: true, isDirty: true, liveImage: regionImg).Succeeded);

        // Append an HDLT delta record on Machine A alongside the region state.
        Assert.True(machineA.DeltaJournal.AppendMergeChoice(
            persistentId,
            new MergeChoice(10, 1, 1, ContentHash.ComputeSha256("mig-delta-1"u8))).Succeeded);

        // 2. Run remote attachment -> MigratingInTransit dimming -> FLIP HCHK handoff -> local resume on Machine B!
        var report = await HermjollShowcaseScenarios.RunRemoteGalleryAndLazyMigrationAsync(
            cluster,
            sessions,
            hostIndex: 0,
            clientIndex: 1,
            hostCompartmentId: compUiId,
            persistentCompartmentId: persistentId,
            sharedStorageKey: storageKey,
            sharedNamespaceTag: nsTag);

        Assert.True(machineB.Shell.SceneGraph.State.IsRemoteAttached);
        Assert.Equal(machineA.FlipNodeId, machineB.Shell.SceneGraph.State.RemoteHostNodeId);
        Assert.Equal(3, report.RemoteAttachedFrame.VisibleCompartmentCount);
        Assert.NotEqual(report.RemoteAttachedFrame.FramebufferSha256, report.MigratingDimmedFrame.FramebufferSha256);
        Assert.NotEqual(report.MigratingDimmedFrame.FramebufferSha256, report.MigratedLocalFrame.FramebufferSha256);
        Assert.Equal(MigrationTransitState.Local, machineB.Shell.SceneGraph.State.Compartments[compUiId].MigrationState);
        Assert.Equal(4242UL, report.RestoredRegionInteractions);
        Assert.True(machineB.T2Store.Contains(report.TransferredCheckpointHash));
        Assert.True(machineA.Underlay.TxFramesSent > 0 && machineB.Underlay.RxFramesDelivered > 0);
    }

    [Fact]
    public void Scenario4_OfflineNonceIntro_TwoPhaseTypedDragDrop_AndBidiArabicZeroReflowDocument()
    {
        using var cluster = new FullStackCluster(machineCount: 1);
        var machine = cluster[0];
        var alice = machine.DefaultPersonaId;

        // Create second Persona ("Bob") for offline introduction & typed capability sharing!
        var bobRes = machine.Identity.CreatePersona(
            machine.DefaultDomainId,
            ContactPolicy.AllowDirectAndSharedDomain,
            SigAlg.Ed25519,
            selfClaimName: "Bob",
            vaultOwner: machine.VaultOwner);
        Assert.True(bobRes.Succeeded && bobRes.Value is not null);
        var bob = bobRes.Value!.PersonaId;
        machine.Shell.PersonaPicker.RegisterPersona(bob, machine.DefaultDomainId, "Bob", "atelier");

        // 1. Offline single-use 128-bit nonce-passphrase Introduction + replay burn verification!
        var aliceCapTable = new CapabilityTable();
        var bobCapTable = new CapabilityTable();
        var introToken = machine.Shell.Contacts.CreateOfflineIntroduction(
            alice,
            IntroductionCapKind.ContactCap | IntroductionCapKind.CommentCap,
            nowTicks: 10_000UL);
        Assert.False(introToken.IsBurned);

        var acceptRes = machine.Shell.Contacts.AcceptOfflineIntroduction(
            introToken.Passphrase,
            bob,
            aliceCapTable,
            bobCapTable,
            nowTicks: 10_500UL);
        Assert.True(acceptRes.Succeeded);
        Assert.True(introToken.IsBurned);

        // Immediate replay MUST fail closed with NonceReplayedOrExpired!
        var replayRes = machine.Shell.Contacts.AcceptOfflineIntroduction(
            introToken.Passphrase,
            bob,
            aliceCapTable,
            bobCapTable,
            nowTicks: 10_600UL);
        Assert.False(replayRes.Succeeded);
        Assert.Equal(UxErrorCodes.NonceReplayedOrExpired, replayRes.ErrorCode);

        // 2. Bilingual Document (Latin diacritics + Arabic RTL with Lam-Alef ligature) in FrameMaker Master-Page flow
        //    with exact ZERO-REFLOW StructureOverlay glyph coordinate guarantee!
        var doc = machine.Shell.DocumentEngine;
        doc.AddNode(DocumentNodeKind.Heading, "Caf\u00E9 na\u00EFve r\u00E9sum\u00E9", "Heading1");
        doc.AddNode(
            DocumentNodeKind.Paragraph,
            "\u0633\u0644\u0627\u0645 \u0627\u0644\u0639\u0627\u0644\u0645 Hermjoll",
            "Body",
            baseDirection: BidiDirection.RightToLeft);
        for (var i = 0; i < 12; i++)
        {
            doc.AddNode(DocumentNodeKind.Paragraph, $"FrameMaker flow paragraph {i}: linked multi-column semantic typography.", "Body");
        }

        // Verify Arabic Lam-Alef ligature shaping & RTL glyph layout directly in HVGF engine!
        var bidiOrder = HvgfTextLayoutEngine.ComputeBidiVisualOrder("\u0633\u0644\u0627\u0645", BidiDirection.RightToLeft);
        Assert.NotEmpty(bidiOrder);
        Assert.Contains(bidiOrder, static b => (b.Level & 1) == 1);
        var shapedArabic = HvgfTextLayoutEngine.ShapeRunLogical(machine.Shell.Font, "\u0633\u0644\u0627\u0645");
        Assert.Equal(3, shapedArabic.Length); // 4 chars (Seen + Lam + Alef + Meem) -> 3 glyphs via Lam-Alef ligature!

        var layoutOverlayOff = doc.Layout(machine.Shell.Font, DocumentLayoutMode.MasterPageFrameFlow, structureOverlayActive: false);
        var layoutOverlayOn = doc.Layout(machine.Shell.Font, DocumentLayoutMode.MasterPageFrameFlow, structureOverlayActive: true);

        Assert.True(layoutOverlayOff.TotalGlyphCount > 40);
        Assert.True(layoutOverlayOff.TotalStructureBoxCount >= 14);
        Assert.Equal(layoutOverlayOff.Pages.Length, layoutOverlayOn.Pages.Length);
        Assert.True(layoutOverlayOff.Pages[0].FlowFrames.Length == 2); // Linked col-left -> col-right MasterPage!

        // ZERO-REFLOW INVARIANT: every single glyph (x, y) MUST be bit-identical with StructureOverlay ON vs OFF!
        for (var p = 0; p < layoutOverlayOff.Pages.Length; p++)
        {
            var gOff = layoutOverlayOff.Pages[p].Glyphs;
            var gOn = layoutOverlayOn.Pages[p].Glyphs;
            Assert.Equal(gOff.Length, gOn.Length);
            for (var g = 0; g < gOff.Length; g++)
            {
                Assert.Equal(gOff[g].X, gOn[g].X);
                Assert.Equal(gOff[g].Y, gOn[g].Y);
                Assert.Equal(gOff[g].GlyphId, gOn[g].GlyphId);
            }
        }

        // 3. Publish Journal entry & execute Two-Phase Typed Drag-and-Drop of hermjoll/cap-ref onto Bob in Contacts!
        var journalEntry = machine.Shell.JournalAndMesh.PublishEntry(
            "Bilingual Architecture Note",
            "Caf\u00E9 \u0633\u0644\u0627\u0645",
            alice,
            machine.DefaultDomainId,
            ChannelAudienceScope.Domain,
            timestampTicks: 11_000UL);

        var sourceDocHandle = aliceCapTable.Insert(OsCap.FromHardware(
            new CapabilityToken(8200, 1, CapPermissions.Send | CapPermissions.Read | CapPermissions.Write | CapPermissions.Attenuate),
            OsResourceKind.StorageScope,
            $"JournalEntry:{journalEntry.EntryId}"));

        machine.Shell.Contacts.UpsertContact(alice, bob, "Bob", isIntroduced: true);
        machine.Shell.Contacts.ActiveViewerPersona = alice;
        machine.Shell.Contacts.ActiveDropRecipientPersona = bob;

        // Phase 1: BeginDrag + Hover -> strictly metadata-only DragOffer (zero capability delivered yet!).
        var beginDrag = machine.Shell.DragAndDrop.BeginDrag(new DragPayload(
            SourceCompartmentId: 100,
            TypeTag: DragTypeTags.CapRef,
            PreviewLabel: journalEntry.Subject,
            SourceCapTable: aliceCapTable,
            SourceCapHandle: sourceDocHandle,
            RequireCapabilityAttenuation: true));
        Assert.True(beginDrag.Succeeded);

        var hover = machine.Shell.DragAndDrop.HoverTarget(machine.Shell.Contacts);
        Assert.True(hover.Succeeded && hover.Value.Accepted);
        Assert.Empty(machine.Shell.Contacts.ReceivedDrops);

        // Phase 2: Drop pauses at Attenuation Card -> confirm monotonic ReadOnly + revocable Membrane!
        var drop = machine.Shell.DragAndDrop.DropOnTarget(machine.Shell.Contacts);
        Assert.True(drop.Succeeded);
        Assert.NotNull(machine.Shell.DragAndDrop.PendingAttenuation);
        Assert.Empty(machine.Shell.Contacts.ReceivedDrops);

        // Render frame while Attenuation Card is active -> Layer 2 Attenuation Card rendered at top!
        var attenFrame = machine.Shell.RenderFrame();
        Assert.True(attenFrame.RenderedAttenuationCard);
        Assert.Contains("L2:CapabilityAttenuationCard", attenFrame.LayerDrawOrder);

        var confirmed = machine.Shell.DragAndDrop.ConfirmPendingCapabilityDrop(
            CapPermissions.Send | CapPermissions.Read,
            wrapInRevocableMembrane: true);
        Assert.True(confirmed.Succeeded && confirmed.Value is not null);
        Assert.Single(machine.Shell.Contacts.ReceivedDrops);

        // Verify Bob received private Journal message + Membrane-wrapped capability, and 1-click Revoke kills it!
        var bobHandle = confirmed.Value!.GrantedCapHandle!.Value;
        Assert.True(machine.Shell.Contacts.TargetCapTable!.InspectCap(bobHandle).Succeeded);
        Assert.Contains(machine.Shell.JournalAndMesh.Entries, e => e.IsPrivateEmail && e.ExplicitRecipients.Contains(bob));

        Assert.True(confirmed.Value.RevokeAll());
        Assert.False(machine.Shell.Contacts.TargetCapTable.InspectCap(bobHandle).Succeeded);
    }

    [Fact]
    public async Task Scenario5_NotionalAttentionRoyalty_PaidStorageComputeCredit_DisputeRefund_AndAudioDspSpatialization()
    {
        var settlementAdapter = new InMemorySettlementAdapter(50_000, 400);
        PriceQuote? storageQuote = null;

        using var cluster = new FullStackCluster(
            machineCount: 2,
            nicMtu: NicConstants.MaxJumboMtu,
            shareIdentityService: true,
            sharedSettlementAdapter: settlementAdapter,
            customizeMachine: (idx, opts) => idx == 1
                ? opts with
                {
                    QuotaPolicyFactory = (identity, payments, _, personaId, _) =>
                    {
                        storageQuote = payments.CreateSignedPriceQuote(
                            personaId,
                            MeteredResourceKind.StoragePinEpoch,
                            CurrencyIds.EnergyCredit,
                            unitSize: 256,
                            pricePerUnitMicrounits: 40,
                            validUntilTicks: 500_000_000).Value!;
                        return new MicropaymentStorageQuotaPolicy(personaId, identity, payments, storageQuote);
                    },
                }
                : opts);

        var sessions = await cluster.ConnectFullMeshAsync();
        var viewerMachine = cluster[0];
        var creatorMachine = cluster[1];
        var viewer = viewerMachine.DefaultPersonaId;
        var creator = creatorMachine.DefaultPersonaId;

        viewerMachine.Shell.PersonaPicker.RegisterPersona(creator, creatorMachine.DefaultDomainId, "Creator", "atelier");
        viewerMachine.Shell.RoyaltyEngine.SetInitialBalance(viewer, 10_000L);
        viewerMachine.Shell.RoyaltyEngine.SetInitialBalance(creator, 0L);

        // 1. Notional Attention Royalty: 5 s grace (0 uJ), focused 100 uJ/s debit/credit,
        //    3 min unfocused auto-stop & gray-out, and creator "HQUO" premium approval (zero focus stealing!).
        var contentSlot = new GallerySlot(1, 0, 1, 1);
        var contentComp = new CompartmentNode(
            viewerMachine.Shell.GalleryRegistry.AllocateCompartmentId(),
            "Creator Spatial Essay",
            viewer,
            viewerMachine.DefaultDomainId,
            contentSlot,
            DirectoryKinds.Journal + "essay")
        {
            IsContentRemotePublished = true,
            ContentCreatorPersonaId = creator,
        };
        Assert.True(viewerMachine.Shell.SceneGraph.TryPlaceCompartment(contentComp, contentSlot).Succeeded);

        // Focus another compartment so we can prove creator quote Notification Drawer NEVER steals focus!
        var systemStatusComp = viewerMachine.Shell.SceneGraph.State.Compartments.Values.First(static c => c.AppKind == "hermjoll/utility/system-status");
        viewerMachine.Shell.Focus.FocusExplicitly(new FocusTarget(FocusTargetKind.Compartment, systemStatusComp.CompartmentId));

        viewerMachine.Shell.RoyaltyEngine.OpenContentSession(contentComp.CompartmentId, viewer, creator, nowSec: 0);

        // Within 5 s grace -> 0 uJ!
        Assert.Equal(0UL, viewerMachine.Shell.RoyaltyEngine.TickCompartmentAttention(contentComp, isFocused: true, elapsedSec: 5, nowSec: 5));
        Assert.Equal(10_000L, viewerMachine.Shell.RoyaltyEngine.GetSignedEnergyBalance(viewer));

        // 10 focused seconds after grace -> 10 * 100 uJ/s = 1,000 uJ transferred!
        Assert.Equal(1_000UL, viewerMachine.Shell.RoyaltyEngine.TickCompartmentAttention(contentComp, isFocused: true, elapsedSec: 10, nowSec: 15));
        Assert.Equal(9_000L, viewerMachine.Shell.RoyaltyEngine.GetSignedEnergyBalance(viewer));
        Assert.Equal(1_000L, viewerMachine.Shell.RoyaltyEngine.GetSignedEnergyBalance(creator));

        // Creator attaches signed "HQUO" premium quote (300 uJ/s) -> slides open Notification Drawer with ZERO focus stealing!
        var creatorQuote = creatorMachine.Payments.CreateSignedPriceQuote(
            creator,
            MeteredResourceKind.ComputeSteps,
            CurrencyIds.EnergyCredit,
            unitSize: 1,
            pricePerUnitMicrounits: 300,
            validUntilTicks: 500_000_000).Value!;
        var attachRes = viewerMachine.Shell.RoyaltyEngine.AttachCreatorPremiumQuote(contentComp, creatorQuote, 300UL, clockTicks: 20_000);
        Assert.True(attachRes.Succeeded);
        Assert.True(contentComp.NotificationDrawerOpen);
        Assert.Equal(systemStatusComp.CompartmentId, viewerMachine.Shell.Focus.FocusedTarget.TargetId); // Zero focus steal!

        Assert.True(viewerMachine.Shell.RoyaltyEngine.ApprovePremiumQuote(contentComp.CompartmentId, approveOnce: false, capMicroJoules: 2_000UL).Succeeded);
        // 5 focused seconds at 300 uJ/s (100 baseline + 200 premium) = 1,500 uJ!
        Assert.Equal(1_500UL, viewerMachine.Shell.RoyaltyEngine.TickCompartmentAttention(contentComp, isFocused: true, elapsedSec: 5, nowSec: 20));

        // > 180 s (3 min) unfocused -> auto-stop & gray out!
        Assert.Equal(0UL, viewerMachine.Shell.RoyaltyEngine.TickCompartmentAttention(contentComp, isFocused: false, elapsedSec: 10, nowSec: 205));
        Assert.True(contentComp.IsIdleGrayedOut);

        // 2. Reciprocal T3 paid storage replication over FLIP + EnergyCredit compute/storage credit + DisputeChannel fraud proof!
        Assert.True(settlementAdapter.FundAccount(viewer, CurrencyIds.EnergyCredit, 20_000UL).Succeeded);
        var chan = viewerMachine.Payments.OpenChannel(viewer, creator, CurrencyIds.EnergyCredit, 8_000UL, 500_000_000).Value!;
        var (budgetCap, _) = viewerMachine.Payments.MintPaymentCap(viewer, CurrencyIds.EnergyCredit, 6_000UL).Value;

        var rawObj = HermjollObject.CreateRawLeaf(new byte[300]);
        viewerMachine.T2Store.Put(rawObj);
        var unpaidPush = await cluster.RunWithDrainAsync(viewerMachine.FlipNode.PushBlockAsync(sessions[0][1], rawObj));
        Assert.Equal(QuotaDecisionKind.PaymentRequired, unpaidPush.Decision);

        var units = (ulong)(((rawObj.EnvelopeByteLength - 1) / (int)storageQuote!.UnitSize) + 1);
        var v1 = viewerMachine.Payments.AuthorizeSpend(budgetCap, chan.ChannelId, storageQuote, units, rawObj.Hash).Value!;
        var paidPush = await cluster.RunWithDrainAsync(viewerMachine.FlipNode.PushBlockAsync(sessions[0][1], rawObj, paymentToken: v1.Encode()));
        Assert.Equal(QuotaDecisionKind.Allow, paidPush.Decision);
        Assert.True(creatorMachine.T2Store.Contains(rawObj.Hash));

        // Credit reciprocal storage & compute earnings on viewer Persona.
        var storageEarned = viewerMachine.Shell.RoyaltyEngine.CreditProvableStorage(viewer, kiBStored: 64, hoursVerified: 2);
        var computeEarned = viewerMachine.Shell.RoyaltyEngine.CreditProvableCompute(viewer, millionStepsVerified: 1);
        Assert.Equal(512UL, storageEarned);
        Assert.Equal(5_000UL, computeEarned);

        // Fraud-proof DisputeChannel settlement: newer voucher supersedes stale close & surfaces Notification Drawer card!
        var v2 = viewerMachine.Payments.AuthorizeSpend(budgetCap, chan.ChannelId, storageQuote, units + 2, ContentHash.ComputeSha256("obj2"u8)).Value!;
        Assert.True(creatorMachine.Payments.AcceptVoucher(v2, storageQuote, (units + 2) * storageQuote.PricePerUnitMicrounits).Succeeded);
        Assert.True(viewerMachine.Payments.SettleChannel(chan.ChannelId, v1).Succeeded); // Stale close attempt!
        var dispute = creatorMachine.Payments.DisputeChannel(chan.ChannelId, v2);
        Assert.True(dispute.Succeeded && dispute.Value!.WasDisputeResolution);
        Assert.Equal(400UL, dispute.Value.SlashPenaltyMicrounits);
        var conservation = settlementAdapter.GetConservationSnapshot(CurrencyIds.EnergyCredit);
        Assert.Equal(20_000UL, conservation.GrandTotalMicrounits);
        Assert.Equal(0UL, conservation.TotalChannelLockedMicrounits);

        var disputeCard = viewerMachine.Shell.RoyaltyEngine.RecordDisputeSettlement(
            contentComp,
            chan.ChannelId,
            viewer,
            creator,
            escrowedMicroJoules: 8_000UL,
            refundedMicroJoules: dispute.Value.RefundedToPayerMicrounits,
            clockTicks: 30_000UL);
        Assert.True(disputeCard.FraudProofVerified);

        // 3. Audio DSP 3D spatialization following Gallery yaw + AudioTapCap metering + Persona-filter mute!
        var audioAdminCap = viewerMachine.EnsureAudioDspAdminCap();
        var outResp = viewerMachine.Bus.Send(
            audioAdminCap,
            AudioDspCommand.CreateNode,
            payload: new CreateNodeRequest(AudioNodeKind.OutputBus, 2, SampleFormat.Float32Planar, VirtualAudioClockBackend.DefaultOutputEndpointId).Encode());
        Assert.True(outResp.Succeeded);
        Assert.True(AudioNodeInfo.TryDecode(outResp.PayloadBytes.Span, out var outInfo));

        var inResp = viewerMachine.Bus.Send(
            audioAdminCap,
            AudioDspCommand.CreateNode,
            payload: new CreateNodeRequest(AudioNodeKind.InputStream, 2, SampleFormat.Float32Planar).Encode());
        Assert.True(inResp.Succeeded);
        Assert.True(AudioNodeInfo.TryDecode(inResp.PayloadBytes.Span, out var inInfo));

        var tapResp = viewerMachine.Bus.Send(
            audioAdminCap,
            AudioDspCommand.CreateNode,
            payload: new CreateNodeRequest(AudioNodeKind.TapNode, 2, SampleFormat.Float32Planar, outInfo.NodeId, TapPoint.PostLimiter).Encode());
        Assert.True(tapResp.Succeeded);
        Assert.True(AudioNodeInfo.TryDecode(tapResp.PayloadBytes.Span, out var tapInfo));

        Assert.True(viewerMachine.Bus.Send(
            audioAdminCap,
            AudioDspCommand.SetRoute,
            payload: new SetRouteRequest(inInfo.NodeId, outInfo.NodeId, 0.8f, 0.0f, 0, SpatialMode.Spatial3D, Muted: false).Encode()).Succeeded);

        var inputCap = new AudioInputCap(viewerMachine.Bus, viewerMachine.AudioDsp, audioAdminCap, inInfo.NodeId, inInfo.Generation);
        var tapCap = new AudioTapCap(viewerMachine.Bus, viewerMachine.AudioDsp, audioAdminCap, tapInfo.NodeId, tapInfo.Generation, allowRawBuffers: true);

        contentComp.AudioInputNodeId = inInfo.NodeId;
        contentComp.AudioDestinationNodeId = outInfo.NodeId;

        // Rotate Gallery yaw -> RenderFrame automatically synchronizes 3D spatial coordinates to AudioDspEdgeActor!
        viewerMachine.Shell.SceneGraph.RotateYaw(36f);
        viewerMachine.Shell.RenderFrame();
        Assert.False(contentComp.LastAudioMutedState);

        // Pump real planar audio frames through Spatial3D mixer and verify tap buffer delivery!
        const uint frames = AudioDspConstants.DefaultQuantumFrames;
        Assert.True(BufferCap.TryReadFrom(inputCap.AllocAudioBuffer(frames, 2, SampleFormat.Float32Planar).PayloadBytes.Span, out var inBuf));
        Assert.True(BufferCap.TryReadFrom(tapCap.AllocAudioBuffer(frames, 2, SampleFormat.Float32Planar).PayloadBytes.Span, out var tapBuf));
        FillPlanarSine(viewerMachine.Bus, inBuf, channels: 2, (int)frames, 440f, 0.5f);
        Assert.True(inputCap.SubmitInputBuffer(inBuf, frames, 2, SampleFormat.Float32Planar).Succeeded);
        var tapSub = tapCap.PostTapBuffer(tapBuf, frames, 2, SampleFormat.Float32Planar);
        Assert.True(tapSub.Succeeded);
        Assert.True(viewerMachine.AudioDsp.TryGetBufferPromise(tapSub.ScalarResult, out var tapPromise));
        viewerMachine.StepAudioQuantum();
        Assert.True(tapPromise!.IsCompleted && tapPromise.Succeeded);
        Assert.True(viewerMachine.AudioDsp.TryComputeNodePlanarSha256(outInfo.NodeId, out var spatialOutHash));
        Assert.NotEqual(ContentHash.Zero, spatialOutHash);

        // Toggle Persona filter OFF -> Audio DSP route MUST automatically mute!
        PersonaPickerController.SetPersonaFilterEnabled(
            viewer,
            enabled: false,
            viewerMachine.Shell.SceneGraph,
            viewerMachine.Shell.Focus,
            viewerMachine.AudioDsp);
        Assert.True(contentComp.LastAudioMutedState);
    }

    [Fact]
    public async Task Scenario6_LiveCodingFork_CowPreview_UpstreamPr_15sWatchdog_AndNestedTcbPreviewSandboxAbUpgradeRollback()
    {
        using var cluster = new FullStackCluster(machineCount: 1);
        var machine = cluster[0];
        var owner = machine.DefaultPersonaId;

        var maintainerRes = machine.Identity.CreatePersona(
            machine.DefaultDomainId,
            ContactPolicy.AllowDirectAndSharedDomain,
            SigAlg.Ed25519,
            selfClaimName: "UpstreamMaintainer",
            vaultOwner: machine.VaultOwner);
        var maintainer = maintainerRes.Value!.PersonaId;

        // 1. Live Coding Fork -> Foldable Right-Rail -> CoW Preview -> Trapped Commit -> Rollback -> Clean Commit -> Upstream PR!
        var baseReport = machine.CompileVerifyAndExecuteVerdandiApp(HermjollShowcaseScenarios.VerdandiFinancialCalculatorSource);
        var targetComp = machine.Shell.SceneGraph.State.Compartments.Values.First();
        targetComp.CodeBundleHash = baseReport.BundleHash;

        const string rightRailSample = """
            func SafeLoad yields i32
                let x = 40 + 2
                \ Error[IoError] => ret 0
                ret x
            end
            """;
        var splitView = VerdandiSplitEditorView.ParseSource(rightRailSample);
        Assert.Equal(4, splitView.HappyPathLines.Count);
        Assert.Single(splitView.RightRailHandlers);
        Assert.False(splitView.RightRailHandlers[0].IsExpanded);
        splitView.AutoUnfoldOnDebugEffect(splitView.RightRailHandlers[0].AnchorHappyPathLine);
        Assert.True(splitView.RightRailHandlers[0].IsExpanded);

        var live = machine.Shell.LiveCodeBrowser;
        live.ForkLocally("energy-calc", LiveCodeScope.ViewerCode, baseReport.BundleHash, HermjollShowcaseScenarios.VerdandiFinancialCalculatorSource, owner, maintainer);

        var previewRes = live.PreviewOnCowData("energy-calc", HermjollShowcaseScenarios.VerdandiLiveForkV2Source);
        Assert.True(previewRes.Succeeded);
        Assert.Equal(baseReport.BundleHash, targetComp.CodeBundleHash); // Live untouched during Preview!

        // Commit with simulated trap -> FreezeForDebug + 1-click Rollback restores prior hash!
        var trapCommit = live.CommitViewerUpgrade("energy-calc", targetComp, simulateImmediateTrap: true, clockTicks: 100);
        Assert.False(trapCommit.Succeeded);
        Assert.True(live.IsFrozenForDebug);
        Assert.True(live.RollbackUpgrade("energy-calc", targetComp).Succeeded);
        Assert.Equal(baseReport.BundleHash, targetComp.CodeBundleHash);
        Assert.False(live.IsFrozenForDebug);

        // Clean commit & Upstream PR (blocked before Introduction, succeeds after Introduction!).
        Assert.True(live.PreviewOnCowData("energy-calc", HermjollShowcaseScenarios.VerdandiLiveForkV2Source).Succeeded);
        Assert.True(live.CommitViewerUpgrade("energy-calc", targetComp, simulateImmediateTrap: false, clockTicks: 200).Succeeded);
        var blockedPr = live.ProposeUpstreamPullRequest("energy-calc", "Add epoch bonus", machine.Shell.JournalAndMesh, machine.Shell.Contacts, 210);
        Assert.False(blockedPr.Succeeded);
        Assert.Equal(UxErrorCodes.IntroductionRequired, blockedPr.ErrorCode);

        machine.Shell.Contacts.UpsertContact(owner, maintainer, "Maintainer", isIntroduced: true);
        var sentPr = live.ProposeUpstreamPullRequest("energy-calc", "Add epoch bonus", machine.Shell.JournalAndMesh, machine.Shell.Contacts, 220);
        Assert.True(sentPr.Succeeded && sentPr.Value is not null);
        Assert.Contains("[PR] energy-calc", sentPr.Value!.Subject, StringComparison.Ordinal);

        // 2. User-space System Module Hot-Swap + 15-second Dead-Man's-Switch Watchdog Auto-Rollback!
        var adminCaps = machine.Shell.MachineAdminCaps;
        Assert.True(live.SwitchScope(LiveCodeScope.SystemAndTcbCode, adminCaps.AdminCapTable, adminCaps.SystemCodeAdminCapHandle, 300).Succeeded);
        live.ForkLocally("sys-compositor", LiveCodeScope.SystemAndTcbCode, machine.ServiceCodeBundleHash, FullStackHermjollMachine.DefaultKernelServiceVerdandiSource, owner, maintainer);
        Assert.True(live.PreviewOnCowData("sys-compositor", HermjollShowcaseScenarios.VerdandiTcbCandidateSource).Succeeded);

        var wdRes = live.HotSwapSystemModule("GalleryCompositor", "sys-compositor", adminCaps.AdminCapTable, adminCaps.SystemCodeAdminCapHandle, nowMs: 1_000UL);
        Assert.True(wdRes.Succeeded && wdRes.Value!.IsPending);
        Assert.Equal(1, live.TickWatchdogs(nowMs: 1_000UL + SystemModuleWatchdog.DefaultTimeoutMs));
        Assert.True(wdRes.Value.IsRolledBack);
        Assert.Equal(machine.ServiceCodeBundleHash, live.Forks["sys-compositor"].CommittedHash);

        // 3. Nested Virtual-Chip TcbPreviewSandbox (CoW snapshot -> nested 2x2 chip -> PixelSurfaceCap in host Gallery)!
        var previewSlot = new GallerySlot(Row: 1, ColIndex: 0, ColSpan: 1, RowSpan: 1);
        var tcbPreview = TcbPreviewSandbox.RunNestedVirtualChipPreview(
            machine,
            adminCaps.AdminCapTable,
            adminCaps.TcbUpgradeCapHandle,
            HermjollShowcaseScenarios.VerdandiTcbCandidateSource,
            previewSlot,
            clockTicks: 2_000UL);

        Assert.True(tcbPreview.Succeeded);
        Assert.False(tcbPreview.HostPersistenceMutated); // Zero mutation to host T2Store / persistence!
        Assert.Equal(6, tcbPreview.NestedBootServiceCount);
        Assert.NotEqual(ContentHash.Zero, tcbPreview.NestedFramebufferSha256);
        Assert.True(tcbPreview.HostPreviewSurfaceCap.HasValue);

        // Host 3D Gallery composites the nested virtual chip's live PixelSurfaceCap preview cleanly!
        var hostFrameWithNestedPreview = machine.Shell.RenderFrame();
        Assert.Equal(3, hostFrameWithNestedPreview.VisibleCompartmentCount);
        Assert.True(machine.Shell.SceneGraph.State.Compartments.ContainsKey(tcbPreview.HostPreviewCompartmentId));

        // 4. Vault-Authenticated A/B Warm-Quiesce TCB Upgrade + Hardware Watchdog Rollback!
        const ulong quiesceCompId = 55;
        machine.Persistence.RegisterCompartment(new PersistentCompartmentConfig(
            quiesceCompId,
            machine.ServiceCodeBundleHash,
            1024,
            Signer: machine.FlipIdentity,
            EncryptRegions: true));
        Assert.True(machine.Pager.RegisterRegion(
            quiesceCompId, 0, 0, 4, PinClass.HotChip, isResidentT0: true, isDirty: true,
            liveImage: HermjollShowcaseScenarios.CreateDeterministicRegionImage(0, 888, 4)).Succeeded);

        // (a) Health-check failure -> immediate hardware watchdog auto-rollback back to Slot A!
        var failedAb = await machine.TcbUpgradeController.BeginAbWarmQuiesceUpgradeAsync(
            adminCaps.AdminCapTable,
            adminCaps.TcbUpgradeCapHandle,
            machine.Options.VaultPassphrase,
            tcbPreview,
            HermjollShowcaseScenarios.VerdandiTcbCandidateSource,
            nowMs: 5_000UL,
            persistentCompartmentIdToQuiesce: quiesceCompId,
            simulateHealthCheckFailure: true);
        Assert.False(failedAb.Succeeded);
        Assert.Equal(BootSlot.SlotA, machine.TcbUpgradeController.ActiveSlot);
        Assert.True(machine.TcbUpgradeController.CurrentSession!.IsRolledBack);

        // (b) Healthy A/B upgrade Slot A -> Slot B + explicit ConfirmUpgrade within 15 s!
        var okAb = await machine.TcbUpgradeController.BeginAbWarmQuiesceUpgradeAsync(
            adminCaps.AdminCapTable,
            adminCaps.TcbUpgradeCapHandle,
            machine.Options.VaultPassphrase,
            tcbPreview,
            HermjollShowcaseScenarios.VerdandiTcbCandidateSource,
            nowMs: 6_000UL,
            persistentCompartmentIdToQuiesce: quiesceCompId,
            simulateHealthCheckFailure: false);
        Assert.True(okAb.Succeeded);
        Assert.Equal(BootSlot.SlotB, machine.TcbUpgradeController.ActiveSlot);
        Assert.NotNull(okAb.Value!.WarmQuiesceCheckpointHash);
        Assert.True(machine.TcbUpgradeController.ConfirmUpgrade(nowMs: 10_000UL).Succeeded);
        Assert.True(okAb.Value.IsConfirmed);

        // (c) Unconfirmed Slot B -> Slot A upgrade past 15 s watchdog deadline -> automatic rollback to Slot B!
        var timeoutAb = await machine.TcbUpgradeController.BeginAbWarmQuiesceUpgradeAsync(
            adminCaps.AdminCapTable,
            adminCaps.TcbUpgradeCapHandle,
            machine.Options.VaultPassphrase,
            tcbPreview,
            HermjollShowcaseScenarios.VerdandiTcbCandidateSource,
            nowMs: 30_000UL,
            persistentCompartmentIdToQuiesce: quiesceCompId,
            simulateHealthCheckFailure: false);
        Assert.True(timeoutAb.Succeeded);
        Assert.Equal(BootSlot.SlotA, machine.TcbUpgradeController.ActiveSlot);
        Assert.False(machine.TcbUpgradeController.ConfirmUpgrade(nowMs: 50_000UL).Succeeded);
        Assert.Equal(BootSlot.SlotB, machine.TcbUpgradeController.ActiveSlot);
    }

    private static bool HasNonBlankDistinctRgbaPixels(ReadOnlySpan<byte> rgba)
    {
        if (rgba.Length < 8)
        {
            return false;
        }

        var first = BinaryPrimitives.ReadUInt32LittleEndian(rgba[..4]);
        for (var i = 4; i + 4 <= rgba.Length; i += 64)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(rgba.Slice(i, 4)) != first)
            {
                return true;
            }
        }

        return false;
    }

    private static void FillPlanarSine(PeripheralBus bus, BufferCap buffer, int channels, int frames, float frequencyHz, float amplitude)
    {
        Assert.True(AudioSampleConverter.TryComputeBufferLayout((uint)frames, (ushort)channels, SampleFormat.Float32Planar, out var strideUlong, out _));
        var strideBytes = (int)strideUlong;
        var raw = new byte[strideBytes * channels];
        for (var f = 0; f < frames; f++)
        {
            var sample = MathF.Sin(2.0f * MathF.PI * frequencyHz * f / AudioDspConstants.DefaultSampleRateHz) * amplitude;
            for (var ch = 0; ch < channels; ch++)
            {
                BinaryPrimitives.WriteSingleLittleEndian(raw.AsSpan((ch * strideBytes) + (f * 4), 4), sample);
            }
        }

        Assert.True(bus.Buffers.TryWriteComputeBytes(buffer, 0, raw, out _));
    }
}
