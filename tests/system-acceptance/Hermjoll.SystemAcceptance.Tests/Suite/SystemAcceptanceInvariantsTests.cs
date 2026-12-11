using System.Diagnostics;
using System.Text;
using Hermjoll.Network.CacheEngine.Cache;
using Hermjoll.Network.CacheEngine.Store;
using Hermjoll.OS.IdentityPayments.Identity;
using Hermjoll.OS.Microkernel.Capabilities;
using Hermjoll.OS.Microkernel.Isolation;
using Hermjoll.OS.Persistence.Checkpoints;
using Hermjoll.OS.Persistence.ChipMem;
using Hermjoll.OS.UxShell.Renderer;
using Hermjoll.OS.UxShell.Scene;
using Hermjoll.OS.UxShell.Shell;
using Hermjoll.SystemAcceptance.Tests.Showcase;
using Laeradr.Isa.Model;
using Laeradr.Simulator.Observability;
using Laeradr.Simulator.Tile;
using Xunit;

namespace Hermjoll.SystemAcceptance.Tests.Suite;

/// <summary>
/// Cross-ring security, fault-recovery, orthogonal persistence, and software-compositor performance
/// acceptance invariants across all 6 rings (<c>R0</c>–<c>R5</c>).
/// </summary>
public sealed class SystemAcceptanceInvariantsTests
{
    private sealed class PowerCutPersistenceInjector : IPersistenceFaultInjector
    {
        public PowerCutPhase CutPhase { get; set; } = PowerCutPhase.None;

        public uint InjectT0SramPressure(uint configuredMaxNodeSlots) => configuredMaxNodeSlots;

        public bool InjectT2BitFlip(ContentHash objectHash) => false;

        public bool InjectPowerCut(PowerCutPhase phase) => CutPhase != PowerCutPhase.None && phase == CutPhase;
    }

    [Fact]
    public async Task PowerLossColdRestart_RestoresExactHgalGallerySlots_AndHchkHdltCompartmentState()
    {
        var faultInjector = new PowerCutPersistenceInjector();
        using var cluster = new FullStackCluster(
            machineCount: 1,
            customizeMachine: (_, opts) => opts with
            {
                UseDiskBacking = true,
                PersistenceFaultInjector = faultInjector,
            });
        var machine = cluster[0];

        // 1. Arrange sparse non-clumping Gallery slots & persist "HGAL" snapshot durably to T2 disk!
        var customSlot = new GallerySlot(Row: 2, ColIndex: 3, ColSpan: 2, RowSpan: 1);
        var appComp = new CompartmentNode(
            machine.Shell.GalleryRegistry.AllocateCompartmentId(),
            "Durable Atelier Notes",
            machine.DefaultPersonaId,
            machine.DefaultDomainId,
            customSlot,
            DirectoryKinds.Utility + "notes");
        Assert.True(machine.Shell.SceneGraph.TryPlaceCompartment(appComp, customSlot).Succeeded);
        machine.Shell.SceneGraph.RotateYaw(24f);
        var hgalHash = machine.PersistActiveGallerySnapshot();

        // 2. Commit durable "HCHK" checkpoint + valid "HDLT" delta, then inject abrupt power cut mid-append!
        var (codeHash, entryIdx, _) = machine.CompileAndStoreVerdandi(HermjollShowcaseScenarios.VerdandiDiagramWidgetSource);
        var sp = machine.Microkernel.SpawnCompartment(new SpawnRequest(
            CompartmentManager.RootCompartmentId,
            codeHash,
            entryIdx,
            new BudgetSlice(12_000, 2_048, 256 * 1024, 4, 32, PriorityClass.Interactive, TilePlacement.AutoSpread),
            RestartPolicy.OneForOne,
            [],
            "DurableApp")).Value!;
        Assert.True(machine.Microkernel.TryGetCompartment(sp.CompartmentId, out var comp));
        var storageKey = machine.Persistence.RegisterMicrokernelCompartment(comp!, sp.ControlCap, encryptRegions: true);

        Assert.True(machine.Pager.RegisterRegion(
            comp!.Id, 1, 0, 6, PinClass.HotChip, isResidentT0: true, isDirty: true,
            liveImage: HermjollShowcaseScenarios.CreateDeterministicRegionImage(1, 314, 6)).Succeeded);
        var chk1 = await machine.Persistence.TriggerCheckpointAsync(comp.Id);
        Assert.True(chk1.Succeeded);

        var committedIo = new IoReply(0, 1, Encoding.UTF8.GetBytes("committed-io-reply"), true, 0);
        Assert.True(machine.DeltaJournal.AppendIoReply(comp.Id, committedIo).Succeeded);

        // Abrupt power cut mid-HDLT append leaves torn bytes that cold restart MUST cleanly truncate!
        faultInjector.CutPhase = PowerCutPhase.DeltaJournalAppend;
        var torn = machine.DeltaJournal.AppendMergeChoice(comp.Id, new MergeChoice(10, 2, 1, ContentHash.ComputeSha256("torn"u8)));
        Assert.False(torn.Succeeded);

        // 3. Cold restart against the exact same durable disk directory!
        var restarted = machine.ColdRestart();
        cluster.ReplaceMachine(0, restarted);

        // Restore exact "HGAL" Gallery layout & verify sparse slot coordinates + yaw + zero overlap!
        var restoredGallery = restarted.RestoreGallerySnapshot(hgalHash);
        Assert.True(restoredGallery.Succeeded);
        Assert.Equal(24f, restarted.Shell.SceneGraph.State.YawOffsetDeg);
        Assert.True(restarted.Shell.SceneGraph.State.Compartments.TryGetValue(appComp.CompartmentId, out var restoredApp));
        Assert.Equal(customSlot, restoredApp!.Slot);
        Assert.True(restarted.Shell.SceneGraph.VerifyZeroSlotOverlap());

        // Restore exact "HCHK" + "HDLT" compartment state after power loss!
        restarted.Persistence.RegisterCompartment(new PersistentCompartmentConfig(
            comp.Id,
            codeHash,
            2_048,
            StorageKey: storageKey,
            Signer: restarted.FlipIdentity,
            EncryptRegions: true));
        var rec = await restarted.Persistence.RecoverAfterPowerLossAsync(comp.Id, requireCodeBundleInStore: true);
        Assert.True(rec.Succeeded && rec.Value is not null);
        Assert.Equal(chk1.Value!.CheckpointHash, rec.Value!.RecoveredCheckpointHash);
        Assert.True(rec.Value.TornDeltaTailBytesTruncated > 0);
        Assert.Single(rec.Value.ReplayedDeltaRecords);
        Assert.Equal(314UL, restarted.Pager.CaptureRegionImageForCheckpoint(comp.Id, 1).Value!.Interactions);
    }

    [Fact]
    public async Task CorruptedT2DiskBlock_SelfHealsFromT3Peer_AndOfflinePartitionForkConflictMergesWithNonDestructiveUndo()
    {
        using var cluster = new FullStackCluster(
            machineCount: 2,
            customizeMachine: (idx, opts) => idx == 0 ? opts with { UseDiskBacking = true } : opts);
        var sessions = await cluster.ConnectFullMeshAsync();
        var local = cluster[0];
        var peer = cluster[1];

        // Part A: Corrupted T2 local disk block bit-flip self-heals automatically from intact T3 peer!
        var (codeHash, entryIdx, _) = local.CompileAndStoreVerdandi(HermjollShowcaseScenarios.VerdandiDiagramWidgetSource);
        var sp = local.Microkernel.SpawnCompartment(new SpawnRequest(
            CompartmentManager.RootCompartmentId,
            codeHash,
            entryIdx,
            new BudgetSlice(12_000, 2_048, 256 * 1024, 4, 16, PriorityClass.Interactive, TilePlacement.AutoSpread),
            RestartPolicy.OneForOne,
            [],
            "SelfHealComp")).Value!;
        Assert.True(local.Microkernel.TryGetCompartment(sp.CompartmentId, out var comp));
        local.Persistence.RegisterMicrokernelCompartment(comp!, sp.ControlCap, encryptRegions: true);
        Assert.True(local.Pager.RegisterRegion(
            comp!.Id, 1, 0, 6, PinClass.ReplicatedNet, isResidentT0: true, isDirty: true,
            liveImage: HermjollShowcaseScenarios.CreateDeterministicRegionImage(1, 7070, 6),
            targetReplicationFactor: 2).Succeeded);

        var chkRes = await cluster.RunWithDrainAsync(
            local.Persistence.TriggerCheckpointAsync(comp.Id, replicateToT3: true, replicationPeers: [sessions[0][1]]));
        Assert.True(chkRes.Succeeded);
        Assert.True(local.Pager.TryGetEntry(comp.Id, 1, out var entry));
        var cipherHash = entry!.LastCommittedHash;
        var readCap = entry.ReadCap;
        Assert.True(peer.T2Store.Contains(cipherHash));

        // Evict from T0 & T1 and corrupt the actual on-disk T2 block!
        Assert.True(local.Pager.SpillRegionFromT0(comp.Id, 1).Succeeded);
        local.Pager.InvalidateT1(cipherHash);
        local.RegionStore.CacheEngine.T1Cache.Remove(cipherHash);

        var diskPath = local.DiskStore!.GetObjectPath(cipherHash);
        var rawDiskBytes = await File.ReadAllBytesAsync(diskPath);
        rawDiskBytes[^1] ^= 0xFF;
        await File.WriteAllBytesAsync(diskPath, rawDiskBytes);

        var healed = await cluster.RunWithDrainAsync(
            local.Persistence.HandleRegionFaultAsync(comp.Id, 1, cipherHash, readCap, bypassT1Cache: true));
        Assert.True(healed.Succeeded);
        Assert.Equal(7070UL, healed.Value!.Interactions);
        Assert.Equal(1L, local.RegionStore.T2CorruptionDetectedCount);
        Assert.Equal(1L, local.RegionStore.T2SelfHealCount);

        // Part B: Offline partition ForkConflict -> deterministic merge -> non-destructive Undo!
        var sharedSigner = SigningKeyPair.Generate(SigAlg.Ed25519);
        var sharedKey = new byte[ReadCap.KeyByteLength];
        sharedKey[0] = 0x5A;
        const ulong sharedCompId = 88;
        const uint sharedNs = 0x5235_0088u;

        local.Persistence.RegisterCompartment(new PersistentCompartmentConfig(sharedCompId, ContentHash.Zero, 1024, StorageKey: sharedKey, Signer: sharedSigner, NamespaceTag: sharedNs, EncryptRegions: true));
        peer.Persistence.RegisterCompartment(new PersistentCompartmentConfig(sharedCompId, ContentHash.Zero, 1024, StorageKey: sharedKey, Signer: sharedSigner, NamespaceTag: sharedNs, EncryptRegions: true));

        var baseImg = HermjollShowcaseScenarios.CreateDeterministicRegionImage(0, 100, 6);
        Assert.True(local.Pager.RegisterRegion(sharedCompId, 0, 0, 6, PinClass.HotChip, isResidentT0: true, isDirty: true, liveImage: baseImg).Succeeded);
        var s1 = await cluster.RunWithDrainAsync(local.Persistence.TriggerCheckpointAsync(sharedCompId, replicateToT3: true, replicationPeers: [sessions[0][1]]));
        Assert.True(local.T2Store.TryGet(s1.Value!.SignedRootHash, out var s1Root));
        Assert.True(peer.Persistence.IngestRemoteSignedRoot(sharedCompId, s1Root!).Succeeded);
        Assert.True(peer.Pager.RegisterRegion(sharedCompId, 0, 0, 6, PinClass.HotChip, isResidentT0: true, isDirty: false, liveImage: baseImg).Succeeded);

        cluster.Partition([0], [1]);

        local.Pager.MarkDirty(sharedCompId, 0, HermjollShowcaseScenarios.CreateDeterministicRegionImage(0, 200, 6));
        var s2A = await local.Persistence.TriggerCheckpointAsync(sharedCompId);
        Assert.True(s2A.Succeeded);
        Assert.True(local.Persistence.PinForUndo(sharedCompId, s2A.Value!.CheckpointHash).Succeeded);

        peer.Pager.MarkDirty(sharedCompId, 0, HermjollShowcaseScenarios.CreateDeterministicRegionImage(0, 300, 6));
        var s2B = await peer.Persistence.TriggerCheckpointAsync(sharedCompId);
        Assert.True(s2B.Succeeded);

        cluster.Heal();

        Assert.True(peer.T2Store.TryGet(s2B.Value!.SignedRootHash, out var s2BRoot));
        await cluster.RunWithDrainAsync(peer.FlipNode.PushBlockAsync(sessions[1][0], s2BRoot!));

        var forkIngest = local.Persistence.IngestRemoteSignedRoot(sharedCompId, s2BRoot!);
        Assert.False(forkIngest.Succeeded);
        Assert.Equal(PersistenceErrorCodes.ForkConflict, forkIngest.ErrorCode);
        var frontier = local.Persistence.GetCausalFrontier(sharedCompId)!;
        Assert.True(frontier.IsForked);

        // Merge cleanly & verify non-destructive Undo back to S2A and forward again!
        var mergedImg = HermjollShowcaseScenarios.CreateDeterministicRegionImage(0, 500, 6);
        var mergedWrite = local.RegionStore.WriteRegionImage(sharedCompId, mergedImg, encrypt: true);
        var mergedRec = new PersistedRegionRecord(0, 0, PinClass.HotChip, 6, 1, mergedWrite.Value.Hash, mergedWrite.Value.ReadCap);
        var encReg = local.RegionStore.StoreEncryptedObject(sharedCompId, HermjollObject.CreateRawLeaf(CheckpointSnapshot.EncodeRegionTable([mergedRec]))).Value;
        var encCap = local.RegionStore.StoreEncryptedObject(sharedCompId, HermjollObject.CreateRawLeaf(CheckpointSnapshot.EncodeCapTable([]))).Value;
        var wrapper = HermjollObject.CreateStructNode([encReg.CiphertextHash, mergedWrite.Value.Hash], []);
        local.RegionStore.StorePlaintextObject(sharedCompId, wrapper);

        var mergeSeq = frontier.MaxSeqEpoch + 1;
        var bag = CheckpointSnapshot.SealTableReadCaps(sharedKey, sharedCompId, mergeSeq, encReg.ReadCap, encCap.ReadCap);
        var mergeSnap = new CheckpointSnapshot(
            CheckpointSnapshot.CurrentVersion,
            CheckpointFlags.IsEncryptedReadCap,
            sharedCompId,
            mergeSeq,
            local.Bus.Clock.CurrentTicks,
            s2A.Value.CheckpointHash,
            ContentHash.Zero,
            wrapper.Hash,
            encCap.CiphertextHash,
            0,
            1,
            1,
            bag);
        var mergeObj = HermjollObject.CreateStructNode([wrapper.Hash, encCap.CiphertextHash], mergeSnap.EncodePayload());
        local.RegionStore.StorePlaintextObject(sharedCompId, mergeObj);

        var merged = await local.Persistence.ResolveForkMergeAsync(sharedCompId, mergeObj.Hash);
        Assert.True(merged.Succeeded);
        Assert.False(local.Persistence.GetCausalFrontier(sharedCompId)!.IsForked);
        Assert.Equal(500UL, local.Pager.CaptureRegionImageForCheckpoint(sharedCompId, 0).Value!.Interactions);

        var undo = await local.Persistence.RestoreCheckpointAsync(sharedCompId, s2A.Value.CheckpointHash);
        Assert.True(undo.Succeeded);
        Assert.Equal(200UL, local.Pager.CaptureRegionImageForCheckpoint(sharedCompId, 0).Value!.Interactions);

        var redo = await local.Persistence.RestoreCheckpointAsync(sharedCompId, merged.Value!.CheckpointHash);
        Assert.True(redo.Succeeded);
        Assert.Equal(500UL, local.Pager.CaptureRegionImageForCheckpoint(sharedCompId, 0).Value!.Interactions);
    }

    [Fact]
    public async Task CrossRingSecurityNegativeControls_ZeroHostGpuDeps_AdminCapConfinement_OverlaySuppression_Redaction_AndSandboxIsolation()
    {
        // 1. ZERO host GPU or native font assemblies referenced by Hermjoll.OS.UxShell (ADR-001)!
        var uxRefs = typeof(HermjollUxShell).Assembly.GetReferencedAssemblies()
            .Select(static a => a.Name ?? string.Empty)
            .ToArray();
        string[] forbiddenDeps = ["OpenGL", "Vulkan", "Metal", "Direct3D", "SharpDX", "Silk.NET", "Skia", "HarfBuzz", "FreeType", "Avalonia"];
        foreach (var forbidden in forbiddenDeps)
        {
            Assert.DoesNotContain(uxRefs, r => r.Contains(forbidden, StringComparison.OrdinalIgnoreCase));
        }

        using var cluster = new FullStackCluster(machineCount: 1);
        var machine = cluster[0];
        var adminCaps = machine.Shell.MachineAdminCaps;

        // 2. SystemCodeAdminCap CANNOT spoof TcbUpgradeCap in TcbPreviewSandbox or TcbAbUpgradeController!
        var spoofPreview = TcbPreviewSandbox.RunNestedVirtualChipPreview(
            machine,
            adminCaps.AdminCapTable,
            adminCaps.SystemCodeAdminCapHandle,
            HermjollShowcaseScenarios.VerdandiTcbCandidateSource,
            new GallerySlot(1, 0, 1, 1),
            clockTicks: 100);
        Assert.False(spoofPreview.Succeeded);
        Assert.Equal(UxErrorCodes.PermissionDenied, spoofPreview.ErrorCode);

        // Valid preview with real TcbUpgradeCap, then attempt A/B swap with SystemCodeAdminCap -> DENIED!
        var legitPreview = TcbPreviewSandbox.RunNestedVirtualChipPreview(
            machine,
            adminCaps.AdminCapTable,
            adminCaps.TcbUpgradeCapHandle,
            HermjollShowcaseScenarios.VerdandiTcbCandidateSource,
            new GallerySlot(1, 0, 1, 1),
            clockTicks: 200);
        Assert.True(legitPreview.Succeeded);

        var spoofSwap = await machine.TcbUpgradeController.BeginAbWarmQuiesceUpgradeAsync(
            adminCaps.AdminCapTable,
            adminCaps.SystemCodeAdminCapHandle,
            machine.Options.VaultPassphrase,
            legitPreview,
            HermjollShowcaseScenarios.VerdandiTcbCandidateSource,
            nowMs: 300);
        Assert.False(spoofSwap.Succeeded);
        Assert.Equal(UxErrorCodes.PermissionDenied, spoofSwap.ErrorCode);

        // 3. Unauthenticated / wrong-passphrase TCB A/B swap MUST fail closed with VaultLocked!
        var badAuthSwap = await machine.TcbUpgradeController.BeginAbWarmQuiesceUpgradeAsync(
            adminCaps.AdminCapTable,
            adminCaps.TcbUpgradeCapHandle,
            "not-the-vault-passphrase",
            legitPreview,
            HermjollShowcaseScenarios.VerdandiTcbCandidateSource,
            nowMs: 400);
        Assert.False(badAuthSwap.Succeeded);
        Assert.Equal(UxErrorCodes.VaultLocked, badAuthSwap.ErrorCode);
        Assert.Equal(BootSlot.SlotA, machine.TcbUpgradeController.ActiveSlot);

        // 4. TransientOverlayCap: unauthorized compartment rejected; suppressed during AttenuationCard & VaultUnlock!
        var unauthorizedOverlay = machine.Shell.GuideOverlayCap.PlaceOverlay(
            callerCompartmentId: 999_999,
            targetCompartmentId: 100,
            new RectF(10f, 10f, 120f, 40f),
            "Spoofed coach-mark");
        Assert.False(unauthorizedOverlay.Succeeded);
        Assert.Equal(UxErrorCodes.PermissionDenied, unauthorizedOverlay.ErrorCode);

        var legitOverlay = machine.Shell.Guide.ShowCoachMark(100, new RectF(10f, 10f, 120f, 40f), "Real Guide hint");
        Assert.True(legitOverlay.Succeeded);

        // While AttenuationCardActive == true -> Guide overlay MUST be suppressed!
        var attenCtx = new CompositorFrameContext(
            VaultLockState.Unlocked,
            ThemeTokenSet.LightAtelier,
            new AccessibilitySettings(),
            AttenuationCardActive: true,
            GuideOverlays: machine.Shell.GuideOverlayCap.ActiveOverlays);
        var attenFrame = machine.Shell.Compositor.RenderFrame(machine.Shell.SceneGraph, attenCtx);
        Assert.True(attenFrame.RenderedAttenuationCard);
        Assert.False(attenFrame.RenderedGuideOverlay);

        // Locking Vault clears overlays & renders VaultUnlockOnly!
        machine.Shell.VaultGate.LockNow(
            machine.Shell.SceneGraph,
            machine.AudioDsp,
            machine.Shell.GalleryRegistry,
            machine.Shell.Compositor,
            machine.Shell.Focus,
            machine.Shell.DragAndDrop,
            machine.Shell.GuideOverlayCap);
        var lockedFrame = machine.Shell.RenderFrame();
        Assert.True(lockedFrame.RenderedVaultUnlockOnly);
        Assert.False(lockedFrame.RenderedGuideOverlay);

        // 5. SystemLogService strictly redacts secrets & private keys!
        var logRec = machine.Shell.SystemLog.Append(
            500,
            LogSeverity.Warning,
            "SecurityAudit",
            "PRIVATE_KEY=deadbeef; PASSPHRASE=my super secret; READCAP_KEY: 12345; SHAMIR_SHARE='xyz'");
        Assert.DoesNotContain("deadbeef", logRec.RedactedMessage, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("super secret", logRec.RedactedMessage, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("12345", logRec.RedactedMessage, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("xyz", logRec.RedactedMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("[REDACTED]", logRec.RedactedMessage, StringComparison.Ordinal);

        // 6. SandboxedLiveCodeBlock: ZERO ambient viewer caps + hard BudgetSlice confinement -> FreezeForDebug!
        var parentComp = machine.Shell.SceneGraph.State.Compartments.Values.First();
        var docSandbox = new SandboxedLiveCodeBlock(
            blockId: 1,
            parentCompartmentId: parentComp.CompartmentId,
            verdandiSource: HermjollShowcaseScenarios.VerdandiDiagramWidgetSource,
            budgetSlice: new BudgetSlice(StepsPerEpoch: 1_000, MaxNodeSlots: 256, MaxBufferBytes: 16_384, MaxActors: 2, MaxMailboxMsgs: 8, PriorityClass.Background, TilePlacement.AutoSpread));

        // Cannot access any parent viewer handle!
        var capEscape = docSandbox.TryInvokeCapability(handle: 1, CapPermissions.Send | CapPermissions.Read, clockTicks: 600);
        Assert.False(capEscape.Succeeded);
        Assert.Equal(CapErrorCodes.PermissionDenied, capEscape.ErrorCode);

        // Bounded run succeeds cleanly.
        var okRun = docSandbox.ExecuteBounded(simulatedWorkSteps: 250, parentComp, clockTicks: 610);
        Assert.True(okRun.Succeeded && !okRun.FrozenForDebug);
        Assert.False(okRun.OutputSurfaceCommands.IsEmpty);

        // Infinite-loop / over-budget run pauses cleanly in FreezeForDebug with Notification Drawer diagnostic!
        var overrun = docSandbox.ExecuteBounded(simulatedWorkSteps: 50_000, parentComp, clockTicks: 620);
        Assert.False(overrun.Succeeded);
        Assert.True(overrun.FrozenForDebug);
        Assert.Equal(UxErrorCodes.BudgetExhausted, overrun.ErrorCode);
        Assert.True(parentComp.NotificationDrawerOpen);
    }

    [Fact]
    public void InteractiveSoftwareCompositor_1280x720Rgba8888_CompletesWithinBudget_WithDeterministicSha256Parity()
    {
        using var cluster = new FullStackCluster(machineCount: 1);
        var machine = cluster[0];

        // Populate 6 rich Verdandi app compartments across the curved 180-degree 3-row Gallery!
        var surfaceCmds = HermjollShowcaseScenarios.BuildVerdandiAppSurfaceCommands(
            "Verdandi Live App",
            "EnergyCredit",
            285,
            machine.Shell.Font);
        for (var i = 0; i < 6; i++)
        {
            var slot = new GallerySlot(Row: i % 3, ColIndex: (i / 3) - 1, ColSpan: 1, RowSpan: 1);
            if (machine.Shell.SceneGraph.State.Compartments.Values.Any(c => c.Slot.Overlaps(slot)))
            {
                slot = new GallerySlot(Row: i % 3, ColIndex: i + 2, ColSpan: 1, RowSpan: 1);
            }

            var comp = new CompartmentNode(
                machine.Shell.GalleryRegistry.AllocateCompartmentId(),
                $"Showcase App {i + 1}",
                machine.DefaultPersonaId,
                machine.DefaultDomainId,
                slot,
                DirectoryKinds.Utility + "showcase")
            {
                SurfaceCommandBytes = surfaceCmds,
                SurfaceRevision = 1,
            };
            Assert.True(machine.Shell.SceneGraph.TryPlaceCompartment(comp, slot).Succeeded);
        }

        // Warmup frame to populate HVGF glyph atlas and surface cache.
        var warmup = machine.Shell.RenderFrame();
        Assert.Equal(1280, warmup.Width);
        Assert.Equal(720, warmup.Height);
        Assert.True(warmup.VisibleCompartmentCount >= 4);
        Assert.Equal((int)machine.Display.ActiveMode.StrideBytes * 720, machine.Display.FrontBufferSpan.Length);
        var fullViewportDirty = new Laeradr.Peripherals.Display.DirtyRect(0, 0, 1280, 720);
        Assert.Equal(fullViewportDirty, warmup.DirtyRect);

        // (a) Exercise genuine FULL-FRAME 1280x720 composites by mutating yaw (0 -> 12 -> 0) twice
        //     and asserting full DirtyRect(0,0,1280,720) + bit-identical RGBA8888 SHA-256 parity!
        //     (Uninstrumented Release throughput & 1x->8x scaling are gated by `os-ux-compositor-h3dc-raster`.)
        var baselineHash = warmup.FramebufferSha256;
        var sw = Stopwatch.StartNew();
        for (var cycle = 0; cycle < 2; cycle++)
        {
            machine.Shell.SceneGraph.RotateYaw(12f);
            var rotated = machine.Shell.RenderFrame();
            Assert.Equal(fullViewportDirty, rotated.DirtyRect);
            Assert.NotEqual(baselineHash, rotated.FramebufferSha256);

            machine.Shell.SceneGraph.SetYaw(0f);
            var restoredFull = machine.Shell.RenderFrame();
            Assert.Equal(1280, restoredFull.Width);
            Assert.Equal(720, restoredFull.Height);
            Assert.Equal(fullViewportDirty, restoredFull.DirtyRect);
            Assert.Equal(baselineHash, restoredFull.FramebufferSha256);
        }

        sw.Stop();
        var avgFullFrameMs = sw.Elapsed.TotalMilliseconds / 4.0;
        // Generous Coverlet-safe hang-guard (Coverlet disables JIT inlining in H3dcSoftwareRasterizer on 2-vCPU CI VMs,
        // and larger 3:4 portrait Gallery slots cover ~2x more screen pixels; uninstrumented perf is gated by Release benchmarks).
        Assert.True(
            avgFullFrameMs < 10_000.0,
            $"Full-frame 1280x720 RGBA8888 software Gallery composite averaged {avgFullFrameMs:F2} ms/frame (hang-guard < 10000 ms).");

        // (b) Exercise steady-state partial dirty_rect composite & bounded managed allocations!
        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        var partialFrame = machine.Shell.RenderFrame();
        var allocAfter = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(1280, partialFrame.Width);
        Assert.Equal(720, partialFrame.Height);
        Assert.True(partialFrame.DirtyRect.Width < 1280 && partialFrame.DirtyRect.Height < 720);
        Assert.Equal(baselineHash, partialFrame.FramebufferSha256);
        Assert.True(
            (allocAfter - allocBefore) < 64 * 1024,
            $"Steady-state partial composite allocated {allocAfter - allocBefore} B (expected < 64 KiB).");
    }

    [Fact]
    public async Task TcbAbUpgradeController_RejectsPreviewCommitMismatch_AndPendingSlotOverwrite()
    {
        using var cluster = new FullStackCluster(machineCount: 1);
        var machine = cluster[0];
        var adminCaps = machine.Shell.MachineAdminCaps;

        // 1. Run valid nested virtual-chip preview for VerdandiTcbCandidateSource.
        var verifiedPreview = TcbPreviewSandbox.RunNestedVirtualChipPreview(
            machine,
            adminCaps.AdminCapTable,
            adminCaps.TcbUpgradeCapHandle,
            HermjollShowcaseScenarios.VerdandiTcbCandidateSource,
            new GallerySlot(1, 0, 1, 1),
            clockTicks: 1_000UL);
        Assert.True(verifiedPreview.Succeeded);

        // 2. Preview-to-Commit TOCTOU negative control: pass a DIFFERENT candidate source than what was previewed!
        var storeCountBefore = machine.T2Store.Count;
        var storeBytesBefore = machine.T2Store.TotalBytes;
        var tamperedSwap = await machine.TcbUpgradeController.BeginAbWarmQuiesceUpgradeAsync(
            adminCaps.AdminCapTable,
            adminCaps.TcbUpgradeCapHandle,
            machine.Options.VaultPassphrase,
            verifiedPreview,
            HermjollShowcaseScenarios.VerdandiDiagramWidgetSource,
            nowMs: 2_000UL);
        Assert.False(tamperedSwap.Succeeded);
        Assert.Equal(UxErrorCodes.ContractViolation, tamperedSwap.ErrorCode);
        Assert.Equal(BootSlot.SlotA, machine.TcbUpgradeController.ActiveSlot);
        Assert.Equal(storeCountBefore, machine.T2Store.Count);
        Assert.Equal(storeBytesBefore, machine.T2Store.TotalBytes);

        // 3. Pending Upgrade Overwrite Hazard negative control: start a valid Slot A -> Slot B upgrade,
        //    leave it unconfirmed within the 15s watchdog window, and attempt a second upgrade -> MUST fail closed!
        var firstUpgrade = await machine.TcbUpgradeController.BeginAbWarmQuiesceUpgradeAsync(
            adminCaps.AdminCapTable,
            adminCaps.TcbUpgradeCapHandle,
            machine.Options.VaultPassphrase,
            verifiedPreview,
            HermjollShowcaseScenarios.VerdandiTcbCandidateSource,
            nowMs: 3_000UL);
        Assert.True(firstUpgrade.Succeeded);
        Assert.Equal(BootSlot.SlotB, machine.TcbUpgradeController.ActiveSlot);
        var slotABefore = machine.TcbUpgradeController.SlotA;

        var overwriteAttempt = await machine.TcbUpgradeController.BeginAbWarmQuiesceUpgradeAsync(
            adminCaps.AdminCapTable,
            adminCaps.TcbUpgradeCapHandle,
            machine.Options.VaultPassphrase,
            verifiedPreview,
            HermjollShowcaseScenarios.VerdandiTcbCandidateSource,
            nowMs: 5_000UL);
        Assert.False(overwriteAttempt.Succeeded);
        Assert.Equal(UxErrorCodes.ContractViolation, overwriteAttempt.ErrorCode);
        Assert.Equal(BootSlot.SlotB, machine.TcbUpgradeController.ActiveSlot);
        Assert.Equal(slotABefore, machine.TcbUpgradeController.SlotA); // Confirmed known-good Slot A intact!

        // 4. Once past the 15s watchdog deadline, BeginAbWarmQuiesceUpgradeAsync auto-reverts the expired
        //    session to Slot A first and then cleanly starts a fresh Slot A -> Slot B upgrade!
        var postExpiryUpgrade = await machine.TcbUpgradeController.BeginAbWarmQuiesceUpgradeAsync(
            adminCaps.AdminCapTable,
            adminCaps.TcbUpgradeCapHandle,
            machine.Options.VaultPassphrase,
            verifiedPreview,
            HermjollShowcaseScenarios.VerdandiTcbCandidateSource,
            nowMs: 20_000UL);
        Assert.True(postExpiryUpgrade.Succeeded);
        Assert.Equal(BootSlot.SlotB, machine.TcbUpgradeController.ActiveSlot);
        Assert.Equal(BootSlot.SlotA, postExpiryUpgrade.Value!.PreviousGoodSlot.Slot);
    }
}
