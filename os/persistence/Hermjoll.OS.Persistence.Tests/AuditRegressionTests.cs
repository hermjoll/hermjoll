using System.Text;
using Hermjoll.Network.CacheEngine.Cache;
using Hermjoll.Network.CacheEngine.Store;
using Hermjoll.Network.CacheEngine.Transport;
using Hermjoll.OS.Microkernel.Capabilities;
using Hermjoll.OS.Persistence.Checkpoints;
using Hermjoll.OS.Persistence.ChipMem;
using Hermjoll.OS.Persistence.DiskNet;
using Laeradr.Isa.Model;
using Laeradr.Simulator.Memory;
using Laeradr.Simulator.Observability;
using Laeradr.Simulator.Tile;
using Xunit;

namespace Hermjoll.OS.Persistence.Tests;

/// <summary>
/// Dedicated regression tests closing every Pass-1 audit finding (Defects 1..9).
/// </summary>
public sealed class AuditRegressionTests
{
    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"hermjoll-audit-reg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDeleteDir(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best-effort temp cleanup.
        }
    }

    [Fact]
    public async Task Defect1_SpilledDirtyRegion_DoesNotRevertOnNextCheckpoint_And_FailedSinkNeverOrphans()
    {
        var memStore = new InMemoryContentStore();
        var store = new TieredRegionStore(memStore);
        var pager = new ChipMemPager();
        var mgr = new PersistenceManager(pager, store, new DeltaJournal());

        const ulong compId = 1;
        var storageKey = mgr.RegisterCompartment(new PersistentCompartmentConfig(compId, ContentHash.Zero, MaxNodeSlots: 8, EncryptRegions: true));

        var r0v1 = ChipMemPagingTests.CreateTestRegionImage(0, slotCount: 4, chunkText: "r0-v1");
        var r1v1 = ChipMemPagingTests.CreateTestRegionImage(1, slotCount: 4, chunkText: "r1-v1");
        pager.RegisterRegion(compId, 0, 0, 4, PinClass.WarmRam, isResidentT0: true, isDirty: true, liveImage: r0v1);
        pager.RegisterRegion(compId, 1, 0, 4, PinClass.WarmRam, isResidentT0: true, isDirty: true, liveImage: r1v1);

        var s1 = await mgr.TriggerCheckpointAsync(compId).ConfigureAwait(true);
        Assert.True(s1.Succeeded);
        Assert.True(pager.TryGetEntry(compId, 0, out var r0AfterS1));
        var h1 = r0AfterS1.LastCommittedHash;

        // Mutate region 0 to V2 (dirty!), then fault in region 2 under T0 SRAM pressure (8 slots) -> spills dirty region 0 to T2 (H2)!
        var r0v2 = ChipMemPagingTests.CreateTestRegionImage(0, slotCount: 4, chunkText: "r0-v2-spilled");
        Assert.True(pager.MarkDirty(compId, 0, r0v2));
        Assert.True(pager.TouchRegion(compId, 1)); // make region 0 coldest victim

        var r2 = ChipMemPagingTests.CreateTestRegionImage(2, slotCount: 4, chunkText: "r2-incoming");
        var r2Write = store.WriteRegionImage(compId, r2, encrypt: true);
        Assert.True(r2Write.Succeeded);

        var fault2 = await mgr.HandleRegionFaultAsync(compId, 2, r2Write.Value.Hash, r2Write.Value.ReadCap).ConfigureAwait(true);
        Assert.True(fault2.Succeeded);

        // Verify region 0 was spilled to T2 with H2 != H1 and STILL remains checkpoint-dirty!
        Assert.True(pager.TryGetEntry(compId, 0, out var r0Spilled));
        Assert.False(r0Spilled.IsResidentT0);
        Assert.True(r0Spilled.IsDirty);
        Assert.True(r0Spilled.HasSpilledHashReady);
        Assert.NotEqual(h1, r0Spilled.LastCommittedHash);
        var h2 = r0Spilled.LastCommittedHash;

        // Commit S2 -> MUST include H2 (NEVER silently reverting to stale H1!), and GC MUST retain H2!
        var s2 = await mgr.TriggerCheckpointAsync(compId).ConfigureAwait(true);
        Assert.True(s2.Succeeded);
        Assert.True(mgr.RunGarbageCollect().Succeeded);
        Assert.True(memStore.Contains(h2));

        // Verify reboot recovery reads exact "r0-v2-spilled" from S2!
        var mgrReboot = new PersistenceManager(new ChipMemPager(), store, new DeltaJournal(), mgr.DefaultSigner);
        mgrReboot.RegisterCompartment(new PersistentCompartmentConfig(compId, ContentHash.Zero, MaxNodeSlots: 16, StorageKey: storageKey, Signer: mgr.DefaultSigner));
        var rec = await mgrReboot.RecoverAfterPowerLossAsync(compId).ConfigureAwait(true);
        Assert.True(rec.Succeeded);
        Assert.True(mgrReboot.Pager.TryGetEntry(compId, 0, out var r0Rec));
        var loadedR0 = await mgrReboot.HandleRegionFaultAsync(compId, 0, r0Rec.LastCommittedHash, r0Rec.ReadCap).ConfigureAwait(true);
        Assert.True(loadedR0.Succeeded);
        Assert.Equal("r0-v2-spilled", Encoding.UTF8.GetString(loadedR0.Value!.ChunkPayloads[0].Data));

        // Part B: Dirty spill with spillSink == null MUST NOT poison T1 alias for committed H1!
        var pager2 = new ChipMemPager();
        pager2.RegisterCompartment(2, null, maxNodeSlots: 16);
        var cleanObj = RegionImageCodec.EncodeObject(r0v1);
        pager2.RegisterRegion(2, 0, 0, 4, PinClass.WarmRam, cleanObj.Hash, isResidentT0: true, isDirty: false, liveImage: r0v1);
        pager2.MarkCleanCommitted(2, 0, cleanObj.Hash, null, cleanObj);
        pager2.MarkDirty(2, 0, r0v2);
        Assert.True(pager2.SpillRegionFromT0(2, 0, spillSink: null).Succeeded);

        // Fetching committed cleanObj.Hash from T1 MUST still return r0v1, NEVER uncommitted r0v2!
        var fetchedClean = await pager2.HandleRegionFaultAsync(
            2,
            0,
            cleanObj.Hash,
            null,
            lowerTierResolver: (_, _, _, _, _) => Task.FromResult(PersistenceResult.Fail<RegionImage>(PersistenceErrorCodes.RegionFaultFailed))).ConfigureAwait(true);
        Assert.True(fetchedClean.Succeeded);
        Assert.Equal("r0-v1", Encoding.UTF8.GetString(fetchedClean.Value!.ChunkPayloads[0].Data));
    }

    [Fact]
    public async Task Defect2_WrongReadCapNeverDeletesT2_CacheOnlyHonored_And_SelfHealPreservesPinsAndQuotas()
    {
        var tempDir = CreateTempDir();
        try
        {
            var diskLocal = new DiskContentStore(Path.Combine(tempDir, "local"));
            var diskPeer = new DiskContentStore(Path.Combine(tempDir, "peer"));
            var t3Calls = 0;

            var store = new TieredRegionStore(
                diskLocal,
                pinSet: new PinSet(Path.Combine(tempDir, "pins.journal")),
                customT3Fetcher: (hash, _) =>
                {
                    t3Calls++;
                    return Task.FromResult(diskPeer.TryGet(hash, out var obj) ? obj : null);
                });

            store.SetCompartmentQuota(1, 65536UL);
            var img = ChipMemPagingTests.CreateTestRegionImage(0, slotCount: 4, chunkText: "pinned-secret");
            var write = store.WriteRegionImage(1, img, encrypt: true);
            Assert.True(write.Succeeded);
            var hash = write.Value.Hash;
            var cap = write.Value.ReadCap!.Value;

            // Pin the encrypted block in T2 and replicate to peer!
            Assert.True(store.TryPinRoot(1, new PinRecord(hash, PinKind.LocalPersistent)).Succeeded);
            Assert.True(diskLocal.TryGet(hash, out var rawBlock));
            diskPeer.Put(rawBlock);
            var usageBefore = store.GetCompartmentUsageBytes(1);
            Assert.True(usageBefore > 0);

            // Wrong ReadCap & missing ReadCap MUST NOT delete the intact T2 block or call T3!
            var wrongCap = cap with { Key3 = cap.Key3 ^ 0x55 };
            Assert.False((await store.ReadVerifiedObjectAsync(hash, wrongCap, FreshnessMode.StaleWhileRevalidate).ConfigureAwait(true)).Succeeded);
            Assert.False((await store.ReadVerifiedObjectAsync(hash, null, FreshnessMode.StaleWhileRevalidate).ConfigureAwait(true)).Succeeded);
            Assert.True(diskLocal.Contains(hash));
            Assert.Equal(0, t3Calls);
            Assert.Equal(0L, store.T2CorruptionDetectedCount);

            // Corrupt local T2 file physically -> CacheOnly MUST NOT call T3!
            var filePath = diskLocal.GetObjectPath(hash);
            var bytes = await File.ReadAllBytesAsync(filePath).ConfigureAwait(true);
            bytes[^1] ^= 0x01;
            await File.WriteAllBytesAsync(filePath, bytes).ConfigureAwait(true);

            var cacheOnlyFail = await store.ReadVerifiedObjectAsync(hash, cap, FreshnessMode.CacheOnly).ConfigureAwait(true);
            Assert.False(cacheOnlyFail.Succeeded);
            Assert.Equal(0, t3Calls);

            // Re-write corrupt bytes to simulate fresh disk corruption and read with StaleWhileRevalidate -> heals from T3!
            await File.WriteAllBytesAsync(filePath, bytes).ConfigureAwait(true);
            var diskLocal2 = new DiskContentStore(Path.Combine(tempDir, "local"));
            var store2 = new TieredRegionStore(
                diskLocal2,
                pinSet: new PinSet(Path.Combine(tempDir, "pins.journal")),
                customT3Fetcher: (h, _) =>
                {
                    t3Calls++;
                    return Task.FromResult(diskPeer.TryGet(h, out var o) ? o : null);
                });
            store2.SetCompartmentQuota(1, 65536UL);
            // Register quota & tracker pin before corruption hits.
            Assert.True(store2.TryPinRoot(1, new PinRecord(hash, PinKind.LocalPersistent)).Succeeded);
            var healed = await store2.ReadRegionImageAsync(hash, cap, FreshnessMode.StaleWhileRevalidate).ConfigureAwait(true);
            Assert.True(healed.Succeeded);
            Assert.Equal(1L, store2.T2SelfHealCount);
            Assert.True(store2.CacheEngine.T2UnpinnedTracker.IsPinned(hash));
            Assert.Equal(1, t3Calls);

            // Multi-peer fallback: peer 0 fails/lacks block, peer 1 has valid replica!
            var net = new SimulatedFlipNetwork();
            var uLocal = net.AttachNode(new UnderlayEndpoint("10.0.5.1", 9501, IsL2: false));
            var uPeer1 = net.AttachNode(new UnderlayEndpoint("10.0.5.2", 9502, IsL2: false));
            var uPeer2 = net.AttachNode(new UnderlayEndpoint("10.0.5.3", 9503, IsL2: false));
            var sLocal = new InMemoryContentStore();
            var sPeer1 = new InMemoryContentStore(); // empty peer 1
            var sPeer2 = new InMemoryContentStore();
            sPeer2.Put(rawBlock);

            using var nLocal = new FlipPeerNode(uLocal, SigningKeyPair.Generate(SigAlg.Ed25519), sLocal, clock: net.Clock);
            using var nPeer1 = new FlipPeerNode(uPeer1, SigningKeyPair.Generate(SigAlg.Ed25519), sPeer1, clock: net.Clock);
            using var nPeer2 = new FlipPeerNode(uPeer2, SigningKeyPair.Generate(SigAlg.Ed25519), sPeer2, clock: net.Clock);

            var c1 = nLocal.ConnectAsync(uPeer1.LocalEndpoint);
            var c2 = nLocal.ConnectAsync(uPeer2.LocalEndpoint);
            for (var i = 0; i < 200 && (!c1.IsCompleted || !c2.IsCompleted); i++)
            {
                net.DrainAll();
                await Task.Delay(1).ConfigureAwait(true);
            }

            await c1.ConfigureAwait(true);
            await c2.ConfigureAwait(true);

            var multiPeerStore = new TieredRegionStore(sLocal, networkNode: nLocal, clock: net.Clock);
            var fetchTask = multiPeerStore.ReadRegionImageAsync(hash, cap, FreshnessMode.StaleWhileRevalidate);
            for (var i = 0; i < 200 && !fetchTask.IsCompleted; i++)
            {
                net.DrainAll();
                await Task.Delay(1).ConfigureAwait(true);
            }

            var multiRes = await fetchTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(true);
            Assert.True(multiRes.Succeeded);
            Assert.Equal("pinned-secret", Encoding.UTF8.GetString(multiRes.Value!.ChunkPayloads[0].Data));
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task Defect3_DeltaJournal_PreservesSequenceFloor_AcrossTruncationAndReboot()
    {
        var tempDir = CreateTempDir();
        try
        {
            var objectsDir = Path.Combine(tempDir, "objs");
            var pinJournal = Path.Combine(tempDir, "pins.journal");
            var rootJournal = Path.Combine(tempDir, "roots.journal");
            var deltaPath = Path.Combine(tempDir, "delta.hdlt");

            var signer = SigningKeyPair.Generate(SigAlg.Ed25519);
            var store1 = new TieredRegionStore(new DiskContentStore(objectsDir), new PinSet(pinJournal), signedRootJournalPath: rootJournal);
            var delta1 = new DeltaJournal(deltaPath);
            var mgr1 = new PersistenceManager(new ChipMemPager(), store1, delta1, signer);

            var key = mgr1.RegisterCompartment(new PersistentCompartmentConfig(1, ContentHash.Zero, 64, Signer: signer));
            mgr1.Pager.RegisterRegion(1, 0, 0, 4, PinClass.HotChip, isResidentT0: true, isDirty: true, liveImage: ChipMemPagingTests.CreateTestRegionImage(0, slotCount: 4, chunkText: "v1"));

            // Append 5 delta records (seq 1..5), then checkpoint S1 (anchor = 5, truncating delta journal to empty!).
            for (var i = 1; i <= 5; i++)
            {
                var seq = delta1.AppendIoReply(1, new IoReply(0, (ulong)i, Encoding.UTF8.GetBytes($"pre-{i}")));
                Assert.True(seq.Succeeded && seq.Value == (ulong)i);
            }

            var s1 = await mgr1.TriggerCheckpointAsync(1).ConfigureAwait(true);
            Assert.True(s1.Succeeded);
            Assert.Equal(5UL, s1.Value!.DeltaLogAnchorSeq);
            Assert.Equal(0L, delta1.CurrentBytes);

            // Simulate reboot #1: fresh DeltaJournal opens empty file, RecoverAfterPowerLossAsync MUST seed floor = 5!
            var store2 = new TieredRegionStore(new DiskContentStore(objectsDir), new PinSet(pinJournal), signedRootJournalPath: rootJournal);
            var delta2 = new DeltaJournal(deltaPath);
            var mgr2 = new PersistenceManager(new ChipMemPager(), store2, delta2, signer);
            mgr2.RegisterCompartment(new PersistentCompartmentConfig(1, ContentHash.Zero, 64, StorageKey: key, Signer: signer));

            var rec1 = await mgr2.RecoverAfterPowerLossAsync(1).ConfigureAwait(true);
            Assert.True(rec1.Succeeded);
            Assert.Equal(5UL, delta2.GetLastSequence(1));

            // Append new post-reboot user action -> MUST get seq 6 (NEVER resetting to 1..5)!
            var postSeq = delta2.AppendIoReply(1, new IoReply(0, 6, Encoding.UTF8.GetBytes("post-reboot-keystroke")));
            Assert.True(postSeq.Succeeded);
            Assert.Equal(6UL, postSeq.Value);

            // Simulate reboot #2 (without another checkpoint): fresh DeltaJournal hydrates floor = 6 on open AND recovers seq 6!
            var delta3 = new DeltaJournal(deltaPath);
            Assert.Equal(6UL, delta3.GetLastSequence(1));

            var store3 = new TieredRegionStore(new DiskContentStore(objectsDir), new PinSet(pinJournal), signedRootJournalPath: rootJournal);
            var mgr3 = new PersistenceManager(new ChipMemPager(), store3, delta3, signer);
            mgr3.RegisterCompartment(new PersistentCompartmentConfig(1, ContentHash.Zero, 64, StorageKey: key, Signer: signer));
            var rec2 = await mgr3.RecoverAfterPowerLossAsync(1).ConfigureAwait(true);
            Assert.True(rec2.Succeeded);
            Assert.Single(rec2.Value!.ReplayedDeltaRecords);
            Assert.Equal(6UL, rec2.Value.ReplayedDeltaRecords[0].LogSeq);
            Assert.True(rec2.Value.ReplayPlayer.TryGetIoReply(0, 6, out var replayed));
            Assert.Equal("post-reboot-keystroke", Encoding.UTF8.GetString(replayed.PayloadBytes.Span));
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task Defect4_PinFirstCommit_InvalidRootDoesNotPolluteStore_And_RecoveryRepins()
    {
        var memStore = new InMemoryContentStore();
        var store = new TieredRegionStore(memStore);

        // Unverified / wrong-epoch SignedRoot MUST NOT pollute T2Store!
        var signer = SigningKeyPair.Generate(SigAlg.Ed25519);
        var zeroEpochRoot = HermjollObject.CreateSignedRoot(ContentHash.ComputeSha256("t"u8), [], seqEpoch: 0, clockTicks: 1, signer);
        var badCommit = store.CommitSignedRoot(1, zeroEpochRoot);
        Assert.False(badCommit.Succeeded);
        Assert.Equal(PersistenceErrorCodes.CheckpointCorrupted, badCommit.ErrorCode);
        Assert.False(memStore.Contains(zeroEpochRoot.Hash));

        // Commit valid checkpoint, manually unpin from PinSet (simulating crash between commit & pin),
        // then RecoverAfterPowerLossAsync MUST idempotently re-pin both checkpoint DAG and SignedRoot!
        var mgr = new PersistenceManager(new ChipMemPager(), store, new DeltaJournal(), signer);
        var key = mgr.RegisterCompartment(new PersistentCompartmentConfig(1, ContentHash.Zero, 64, Signer: signer));
        mgr.Pager.RegisterRegion(1, 0, 0, 4, PinClass.HotChip, isResidentT0: true, isDirty: true, liveImage: ChipMemPagingTests.CreateTestRegionImage(0, slotCount: 4));
        var s1 = await mgr.TriggerCheckpointAsync(1).ConfigureAwait(true);
        Assert.True(s1.Succeeded);

        store.UnpinRootDeferredGc(s1.Value!.CheckpointHash);
        store.UnpinRootDeferredGc(s1.Value.SignedRootHash);
        Assert.False(store.PinSet.TryGetPin(s1.Value.CheckpointHash, out _));

        var rec = await mgr.RecoverAfterPowerLossAsync(1).ConfigureAwait(true);
        Assert.True(rec.Succeeded);
        Assert.True(store.PinSet.TryGetPin(s1.Value.CheckpointHash, out _));
        Assert.True(store.PinSet.TryGetPin(s1.Value.SignedRootHash, out _));
        Assert.True(mgr.RunGarbageCollect().Succeeded);
        Assert.True(memStore.Contains(s1.Value.CheckpointHash));
    }

    [Fact]
    public async Task Defect5_PersistenceManager_EnforcesCapabilities_OnAllAbiOpcodes_0x0300_To_0x0306()
    {
        var store = new TieredRegionStore(new InMemoryContentStore());
        var pager = new ChipMemPager();
        var mgr = new PersistenceManager(pager, store, new DeltaJournal());

        mgr.RegisterCompartment(new PersistentCompartmentConfig(1, ContentHash.Zero, 64));
        mgr.RegisterCompartment(new PersistentCompartmentConfig(2, ContentHash.Zero, 64));
        pager.RegisterRegion(1, 0, 0, 4, PinClass.HotChip, isResidentT0: true, isDirty: true, liveImage: ChipMemPagingTests.CreateTestRegionImage(0, slotCount: 4, chunkText: "cap-v1"));

        var comp1Full = mgr.MintCompartmentCapability(1);
        var comp1ReadOnly = mgr.AttenuateCapability(comp1Full, CapPermissions.Read).Value;
        var comp1WriteOnly = mgr.AttenuateCapability(comp1Full, CapPermissions.Write).Value;
        var comp2Cap = mgr.MintCompartmentCapability(2);
        var wsCap = mgr.MintWorkspaceCapability(500);
        var adminCap = mgr.MintAdminCapability();

        // 0x0300 TriggerCheckpoint: requires Write on persist_cap!
        Assert.Equal(CapErrorCodes.PermissionDenied, (await mgr.DispatchAbiCommandAsync(comp1ReadOnly, new PersistenceAbiRequest(PersistenceCommandIds.TriggerCheckpoint, CompartmentId: 1)).ConfigureAwait(true)).ErrorCode);
        Assert.Equal(CapErrorCodes.ScopeViolation, (await mgr.DispatchAbiCommandAsync(comp2Cap, new PersistenceAbiRequest(PersistenceCommandIds.TriggerCheckpoint, CompartmentId: 1)).ConfigureAwait(true)).ErrorCode);
        var chkOk = await mgr.DispatchAbiCommandAsync(comp1WriteOnly, new PersistenceAbiRequest(PersistenceCommandIds.TriggerCheckpoint, CompartmentId: 1)).ConfigureAwait(true);
        Assert.True(chkOk.Succeeded && chkOk.Value!.Checkpoint is not null);

        // 0x0301 CreateWorkspaceBarrier: requires Write on workspace_persist_cap!
        Assert.Equal(CapErrorCodes.PermissionDenied, (await mgr.DispatchAbiCommandAsync(comp1Full, new PersistenceAbiRequest(PersistenceCommandIds.CreateWorkspaceBarrier, WorkspaceId: 500, WorkspaceCompartmentIds: [1])).ConfigureAwait(true)).ErrorCode);
        Assert.Equal(CapErrorCodes.ScopeViolation, (await mgr.DispatchAbiCommandAsync(wsCap, new PersistenceAbiRequest(PersistenceCommandIds.CreateWorkspaceBarrier, WorkspaceId: 501, WorkspaceCompartmentIds: [1])).ConfigureAwait(true)).ErrorCode);
        var wsOk = await mgr.DispatchAbiCommandAsync(wsCap, new PersistenceAbiRequest(PersistenceCommandIds.CreateWorkspaceBarrier, WorkspaceId: 500, WorkspaceCompartmentIds: [1])).ConfigureAwait(true);
        Assert.True(wsOk.Succeeded && wsOk.Value!.WorkspaceBarrier is not null);

        // 0x0302 ListCheckpointHistory: requires Read on persist_cap!
        Assert.Equal(CapErrorCodes.PermissionDenied, (await mgr.DispatchAbiCommandAsync(comp1WriteOnly, new PersistenceAbiRequest(PersistenceCommandIds.ListCheckpointHistory, CompartmentId: 1)).ConfigureAwait(true)).ErrorCode);
        var histOk = await mgr.DispatchAbiCommandAsync(comp1ReadOnly, new PersistenceAbiRequest(PersistenceCommandIds.ListCheckpointHistory, CompartmentId: 1)).ConfigureAwait(true);
        Assert.True(histOk.Succeeded && histOk.Value!.History!.Count >= 1);

        // 0x0303 RestoreCheckpoint: requires Admin on persist_cap!
        Assert.Equal(CapErrorCodes.PermissionDenied, (await mgr.DispatchAbiCommandAsync(comp1WriteOnly, new PersistenceAbiRequest(PersistenceCommandIds.RestoreCheckpoint, CompartmentId: 1, TargetCheckpointHash: chkOk.Value.Checkpoint!.CheckpointHash)).ConfigureAwait(true)).ErrorCode);
        var restoreOk = await mgr.DispatchAbiCommandAsync(comp1Full, new PersistenceAbiRequest(PersistenceCommandIds.RestoreCheckpoint, CompartmentId: 1, TargetCheckpointHash: chkOk.Value.Checkpoint.CheckpointHash)).ConfigureAwait(true);
        Assert.True(restoreOk.Succeeded);

        // 0x0304 SetPinClass: requires Write on persist_cap!
        Assert.Equal(CapErrorCodes.PermissionDenied, (await mgr.DispatchAbiCommandAsync(comp1ReadOnly, new PersistenceAbiRequest(PersistenceCommandIds.SetPinClass, CompartmentId: 1, RegionId: 0, PinClass: PinClass.DurableDisk)).ConfigureAwait(true)).ErrorCode);
        Assert.True((await mgr.DispatchAbiCommandAsync(comp1WriteOnly, new PersistenceAbiRequest(PersistenceCommandIds.SetPinClass, CompartmentId: 1, RegionId: 0, PinClass: PinClass.DurableDisk)).ConfigureAwait(true)).Succeeded);

        // 0x0305 QueryTierStats: Read on persist_cap for compartment, Admin for global!
        Assert.Equal(CapErrorCodes.PermissionDenied, (await mgr.DispatchAbiCommandAsync(comp1WriteOnly, new PersistenceAbiRequest(PersistenceCommandIds.QueryTierStats, CompartmentId: 1)).ConfigureAwait(true)).ErrorCode);
        Assert.Equal(CapErrorCodes.PermissionDenied, (await mgr.DispatchAbiCommandAsync(comp1ReadOnly, new PersistenceAbiRequest(PersistenceCommandIds.QueryTierStats, CompartmentId: 0)).ConfigureAwait(true)).ErrorCode);
        Assert.True((await mgr.DispatchAbiCommandAsync(comp1ReadOnly, new PersistenceAbiRequest(PersistenceCommandIds.QueryTierStats, CompartmentId: 1)).ConfigureAwait(true)).Succeeded);
        Assert.True((await mgr.DispatchAbiCommandAsync(adminCap, new PersistenceAbiRequest(PersistenceCommandIds.QueryTierStats, CompartmentId: 0)).ConfigureAwait(true)).Succeeded);

        // 0x0306 RunGarbageCollect: requires Admin on persist_admin_cap!
        Assert.Equal(CapErrorCodes.PermissionDenied, (await mgr.DispatchAbiCommandAsync(comp1Full, new PersistenceAbiRequest(PersistenceCommandIds.RunGarbageCollect)).ConfigureAwait(true)).ErrorCode);
        Assert.True((await mgr.DispatchAbiCommandAsync(adminCap, new PersistenceAbiRequest(PersistenceCommandIds.RunGarbageCollect)).ConfigureAwait(true)).Succeeded);

        // Revocation & non-delegatable attenuation checks!
        Assert.Equal(CapErrorCodes.NonDelegatable, mgr.AttenuateCapability(comp1ReadOnly, CapPermissions.Read).ErrorCode);
        Assert.True(mgr.RevokeCapability(comp1ReadOnly.CapId));
        Assert.False(mgr.RevokeCapability(comp1ReadOnly.CapId));
        Assert.Equal(CapErrorCodes.Revoked, (await mgr.DispatchAbiCommandAsync(comp1ReadOnly, new PersistenceAbiRequest(PersistenceCommandIds.ListCheckpointHistory, CompartmentId: 1)).ConfigureAwait(true)).ErrorCode);
    }

    [Fact]
    public async Task Defect6_SignerBinding_DurableRemoteForkAcrossReboot_RecoveryOrdering_And_VerifiedMerge()
    {
        var tempDir = CreateTempDir();
        try
        {
            var objectsDir = Path.Combine(tempDir, "objs");
            var pinJournal = Path.Combine(tempDir, "pins.journal");
            var rootJournal = Path.Combine(tempDir, "roots.journal");
            var deltaPath = Path.Combine(tempDir, "delta.hdlt");

            var signerA = SigningKeyPair.Generate(SigAlg.Ed25519);
            var attackerSigner = SigningKeyPair.Generate(SigAlg.Ed25519);
            var sharedKey = new byte[ReadCap.KeyByteLength];
            sharedKey[0] = 0x99;

            var storeA = new TieredRegionStore(new DiskContentStore(objectsDir), new PinSet(pinJournal), signedRootJournalPath: rootJournal);
            var mgrA = new PersistenceManager(new ChipMemPager(), storeA, new DeltaJournal(deltaPath), signerA);
            mgrA.RegisterCompartment(new PersistentCompartmentConfig(10, ContentHash.Zero, 64, StorageKey: sharedKey, Signer: signerA, NamespaceTag: 10));
            mgrA.Pager.RegisterRegion(10, 0, 0, 4, PinClass.HotChip, isResidentT0: true, isDirty: true, liveImage: ChipMemPagingTests.CreateTestRegionImage(0, slotCount: 4, chunkText: "base"));
            var s1 = await mgrA.TriggerCheckpointAsync(10).ConfigureAwait(true);
            Assert.True(s1.Succeeded);

            // Unauthorized signer attempting to inject a foreign SignedRoot MUST fail ERR(CheckpointCorrupted)!
            var foreignRoot = HermjollObject.CreateSignedRoot(s1.Value!.CheckpointHash, [s1.Value.SignedRootHash], seqEpoch: 2, clockTicks: 99, attackerSigner, namespaceTag: 10);
            Assert.Equal(PersistenceErrorCodes.CheckpointCorrupted, mgrA.IngestRemoteSignedRoot(10, foreignRoot).ErrorCode);
            // Wrong namespace tag with same signer MUST also fail ERR(CheckpointCorrupted)!
            var wrongNsRoot = HermjollObject.CreateSignedRoot(s1.Value.CheckpointHash, [s1.Value.SignedRootHash], seqEpoch: 2, clockTicks: 99, signerA, namespaceTag: 999);
            Assert.Equal(PersistenceErrorCodes.CheckpointCorrupted, mgrA.IngestRemoteSignedRoot(10, wrongNsRoot).ErrorCode);

            // Create genuine remote fork S2b on Node B, commit S2a on Node A, ingest S2b on Node A!
            var storeB = new TieredRegionStore(new InMemoryContentStore());
            foreach (var h in storeA.T2Store.EnumerateHashes())
            {
                storeB.T2Store.Put(storeA.T2Store.GetRequired(h));
            }

            var mgrB = new PersistenceManager(new ChipMemPager(), storeB, new DeltaJournal(), signerA);
            mgrB.RegisterCompartment(new PersistentCompartmentConfig(10, ContentHash.Zero, 64, StorageKey: sharedKey, Signer: signerA, NamespaceTag: 10));
            Assert.True(mgrB.IngestRemoteSignedRoot(10, storeA.T2Store.GetRequired(s1.Value.SignedRootHash)).Succeeded);
            mgrB.Pager.RegisterRegion(10, 0, 0, 4, PinClass.HotChip, isResidentT0: true, isDirty: true, liveImage: ChipMemPagingTests.CreateTestRegionImage(0, slotCount: 4, chunkText: "branch-B"));
            var s2b = await mgrB.TriggerCheckpointAsync(10).ConfigureAwait(true);
            Assert.True(s2b.Succeeded);

            mgrA.Pager.MarkDirty(10, 0, ChipMemPagingTests.CreateTestRegionImage(0, slotCount: 4, chunkText: "branch-A"));
            var s2a = await mgrA.TriggerCheckpointAsync(10).ConfigureAwait(true);
            Assert.True(s2a.Succeeded);

            foreach (var h in storeB.T2Store.EnumerateHashes())
            {
                storeA.T2Store.Put(storeB.T2Store.GetRequired(h));
            }

            Assert.Equal(PersistenceErrorCodes.ForkConflict, mgrA.IngestRemoteSignedRoot(10, storeB.T2Store.GetRequired(s2b.Value!.SignedRootHash)).ErrorCode);

            // Simulate COMPLETE REBOOT: remote fork head S2b MUST survive in "HSRJ" + PinSet and reboot MUST report ForkConflict!
            var storeReboot = new TieredRegionStore(new DiskContentStore(objectsDir), new PinSet(pinJournal), signedRootJournalPath: rootJournal);
            var mgrReboot = new PersistenceManager(new ChipMemPager(), storeReboot, new DeltaJournal(deltaPath), signerA);
            mgrReboot.RegisterCompartment(new PersistentCompartmentConfig(10, ContentHash.Zero, 64, StorageKey: sharedKey, Signer: signerA, NamespaceTag: 10));

            var rebootFork = await mgrReboot.RecoverAfterPowerLossAsync(10).ConfigureAwait(true);
            Assert.False(rebootFork.Succeeded);
            Assert.Equal(PersistenceErrorCodes.ForkConflict, rebootFork.ErrorCode);

            // ResolveForkMergeAsync picking S2b MUST synchronize live pager state with "branch-B" AND collapse fork!
            var merged = await mgrReboot.ResolveForkMergeAsync(10, s2b.Value.CheckpointHash).ConfigureAwait(true);
            Assert.True(merged.Succeeded);
            var captured = mgrReboot.Pager.CaptureRegionImageForCheckpoint(10, 0);
            Assert.True(captured.Succeeded);
            Assert.Equal("branch-B", Encoding.UTF8.GetString(captured.Value!.ChunkPayloads[0].Data));
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task Defect7_CanceledFaultWaiter_NeverLeaksStalledCount_Or_DeadlocksRegion()
    {
        var pager = new ChipMemPager();
        pager.RegisterCompartment(1, null, maxNodeSlots: 64);

        var img0 = ChipMemPagingTests.CreateTestRegionImage(0, slotCount: 4, chunkText: "r0");
        var hash0 = RegionImageCodec.EncodeObject(img0).Hash;

        var firstGate = new TaskCompletionSource<PersistenceResult<RegionImage>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstTask = pager.HandleRegionFaultAsync(1, 0, hash0, null, (_, _, _, _, _) => firstGate.Task);

        // Queue waiter #2 with a CancellationToken and cancel it while waiter #1 still holds region 0!
        using var cts = new CancellationTokenSource();
        var canceledWaiterTask = pager.HandleRegionFaultAsync(
            1,
            0,
            hash0,
            null,
            (_, _, _, _, _) => Task.FromResult(PersistenceResult.Ok(img0)),
            cancellationToken: cts.Token);

        await cts.CancelAsync().ConfigureAwait(true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceledWaiterTask).ConfigureAwait(true);

        // Release waiter #1!
        firstGate.SetResult(PersistenceResult.Ok(img0));
        Assert.True((await firstTask.ConfigureAwait(true)).Succeeded);

        // ActiveStalledFaults MUST return cleanly to 0 AND subsequent fault on region 0 MUST NOT deadlock!
        Assert.Equal(0, pager.QueryStats().ActiveStalledFaults);
        var afterCancel = await pager.HandleRegionFaultAsync(
            1,
            0,
            hash0,
            null,
            (_, _, _, _, _) => Task.FromResult(PersistenceResult.Ok(img0)))
            .WaitAsync(TimeSpan.FromSeconds(5))
            .ConfigureAwait(true);
        Assert.True(afterCancel.Succeeded);
        Assert.Equal(0, pager.QueryStats().ActiveStalledFaults);
    }

    [Fact]
    public async Task Defect8_And_Defect9_EncryptedWorkspaceBarrierMessages_And_OverflowSafeQuota()
    {
        var tempDir = CreateTempDir();
        try
        {
            const string secretIpcPayload = "CONFIDENTIAL_CROSS_COMPARTMENT_MESSAGE_777777";
            var secretBytes = Encoding.UTF8.GetBytes(secretIpcPayload);

            var disk = new DiskContentStore(Path.Combine(tempDir, "objs"));
            var store = new TieredRegionStore(disk, new PinSet(Path.Combine(tempDir, "pins.journal")));
            var pager = new ChipMemPager();
            var mgr = new PersistenceManager(pager, store, new DeltaJournal());

            mgr.RegisterCompartment(new PersistentCompartmentConfig(1, ContentHash.Zero, 64, EncryptRegions: true));
            mgr.RegisterCompartment(new PersistentCompartmentConfig(2, ContentHash.Zero, 64, EncryptRegions: true));
            pager.RegisterRegion(1, 0, 0, 4, PinClass.HotChip, isResidentT0: true, isDirty: true, liveImage: ChipMemPagingTests.CreateTestRegionImage(0, slotCount: 4));
            pager.RegisterRegion(2, 0, 0, 4, PinClass.HotChip, isResidentT0: true, isDirty: true, liveImage: ChipMemPagingTests.CreateTestRegionImage(0, slotCount: 4));

            var wsKey = mgr.GetOrCreateWorkspaceStorageKey(808);
            var barrier = mgr.CreateWorkspaceBarrier(
                808,
                [1, 2],
                [new InFlightMessageRecord(1, 2, 0x55, 1234, secretBytes)]);

            Assert.True(barrier.Succeeded);
            Assert.True(barrier.Value!.AreMessagesEncrypted);

            // Inspect EVERY file on T2 disk: ZERO plaintext InFlightMessages bytes!
            foreach (var file in Directory.GetFiles(disk.RootDirectory, "*.hjob", SearchOption.AllDirectories))
            {
                var raw = await File.ReadAllBytesAsync(file).ConfigureAwait(true);
                Assert.Equal(-1, raw.AsSpan().IndexOf(secretBytes));
            }

            // Authenticated decryption recovers exact InFlightMessages; wrong key fails closed!
            var decrypted = await mgr.ReadWorkspaceInFlightMessagesAsync(barrier.Value.WorkspaceSnapshotHash, wsKey).ConfigureAwait(true);
            Assert.True(decrypted.Succeeded);
            Assert.Single(decrypted.Value);
            Assert.Equal(secretIpcPayload, Encoding.UTF8.GetString(decrypted.Value[0].Payload.Span));

            var wrongKey = (byte[])wsKey.Clone();
            wrongKey[0] ^= 0xFF;
            var wrongDec = await mgr.ReadWorkspaceInFlightMessagesAsync(barrier.Value.WorkspaceSnapshotHash, wrongKey).ConfigureAwait(true);
            Assert.False(wrongDec.Succeeded);
            Assert.Equal(PersistenceErrorCodes.CheckpointCorrupted, wrongDec.ErrorCode);

            // Defect 9c: UInt128 overflow guard in SetPinClass rejects huge slotCount * 16 * targetRf with StorageQuotaExceeded!
            store.SetCompartmentQuota(1, ulong.MaxValue - 1);
            pager.RegisterRegion(1, 5, 0, slotCount: uint.MaxValue, PinClass.WarmRam, isResidentT0: false, isDirty: false);
            var overflowPin = mgr.SetPinClass(1, 5, PinClass.ReplicatedNet, targetReplicationFactor: int.MaxValue);
            Assert.False(overflowPin.Succeeded);
            Assert.Equal(PersistenceErrorCodes.StorageQuotaExceeded, overflowPin.ErrorCode);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }
}
