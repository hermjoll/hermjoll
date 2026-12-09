using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Text;
using Hermjoll.Network.CacheEngine.Store;
using Hermjoll.Network.CacheEngine.Transport;
using Hermjoll.OS.Microkernel.Capabilities;
using Hermjoll.OS.Microkernel.Isolation;
using Hermjoll.OS.Persistence.Checkpoints;
using Hermjoll.OS.Persistence.ChipMem;
using Hermjoll.OS.Persistence.DiskNet;
using Laeradr.Isa.Model;
using Laeradr.Simulator;
using Laeradr.Simulator.Tile;
using Verdandi.Compiler;
using Xunit;

namespace Hermjoll.OS.Persistence.Tests;

public sealed class CheckpointUndoAndForkTests
{
    private const string VerdandiSampleProgram = """
        func Main yields i32
            ret 19 + 23
        end
        """;

    private static (ContentHash Hash, uint EntryTemplateIndex) CompileAndStoreVerdandi(InMemoryContentStore store, string source)
    {
        var compiled = VerdandiCompiler.Compile(source);
        Assert.False(compiled.HasErrors, string.Join("; ", compiled.Diagnostics.Select(static d => d.Message)));
        var bundle = HermjollObject.CreateCodeBundle([], compiled.LbcBytes.Span);
        store.Put(bundle);
        return (bundle.Hash, compiled.Container!.EntryTemplateIndex ?? 0u);
    }

    [Fact]
    public void CheckpointSnapshot_HCHK_BinaryCodec_And_NegativeControls()
    {
        var prevHash = ContentHash.ComputeSha256("prev-chk"u8);
        var codeHash = ContentHash.ComputeSha256("code-lbc"u8);
        var regRoot = ContentHash.ComputeSha256("region-root"u8);
        var capRoot = ContentHash.ComputeSha256("cap-root"u8);

        // Exact 176-byte canonical header round-trip when no extension sections exist.
        var headerOnly = new CheckpointSnapshot(
            CheckpointSnapshot.CurrentVersion,
            CheckpointFlags.IsEncryptedReadCap,
            CompartmentId: 77,
            CheckpointSeq: 3,
            ClockTicks: 123_456,
            prevHash,
            codeHash,
            regRoot,
            capRoot,
            DeltaLogAnchorSeq: 99,
            RegionCount: 16,
            DirtyRegionCount: 2);

        var bytes = headerOnly.EncodePayload();
        Assert.Equal(CheckpointSnapshot.HeaderByteLength, bytes.Length);
        Assert.True(CheckpointSnapshot.TryDecodePayload(bytes, out var decoded, out var err));
        Assert.Equal(PersistenceErrorCodes.None, err);
        Assert.Equal(headerOnly.CompartmentId, decoded!.CompartmentId);
        Assert.Equal(headerOnly.CheckpointSeq, decoded.CheckpointSeq);
        Assert.Equal(headerOnly.ClockTicks, decoded.ClockTicks);
        Assert.Equal(prevHash, decoded.PrevCheckpointHash);
        Assert.Equal(codeHash, decoded.CodeBundleHash);
        Assert.Equal(regRoot, decoded.RegionTableRoot);
        Assert.Equal(capRoot, decoded.CapTableRoot);
        Assert.Equal(99UL, decoded.DeltaLogAnchorSeq);
        Assert.Equal(16u, decoded.RegionCount);
        Assert.Equal(2u, decoded.DirtyRegionCount);
        Assert.True(decoded.IsEncryptedReadCap);
        Assert.False(decoded.IsCausalBarrier);

        // Negative control: unknown flags bit MUST fail closed with ERR(CheckpointCorrupted)!
        var unknownFlags = (byte[])bytes.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(unknownFlags.AsSpan(6, 2), 0x0004);
        Assert.False(CheckpointSnapshot.TryDecodePayload(unknownFlags, out _, out var flagErr));
        Assert.Equal(PersistenceErrorCodes.CheckpointCorrupted, flagErr);

        var highFlags = (byte[])bytes.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(highFlags.AsSpan(6, 2), 0x8000);
        Assert.False(CheckpointSnapshot.TryDecodePayload(highFlags, out _, out _));

        // Negative controls: bad magic, bad version, seq == 0, dirty > total, truncated.
        var badMagic = (byte[])bytes.Clone();
        badMagic[0] = (byte)'Z';
        Assert.False(CheckpointSnapshot.TryDecodePayload(badMagic, out _, out _));

        var badVer = (byte[])bytes.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(badVer.AsSpan(4, 2), 2);
        Assert.False(CheckpointSnapshot.TryDecodePayload(badVer, out _, out _));

        var zeroSeq = (byte[])bytes.Clone();
        BinaryPrimitives.WriteUInt64LittleEndian(zeroSeq.AsSpan(16, 8), 0);
        Assert.False(CheckpointSnapshot.TryDecodePayload(zeroSeq, out _, out _));

        var dirtyGtTotal = (byte[])bytes.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(dirtyGtTotal.AsSpan(172, 4), 17);
        Assert.False(CheckpointSnapshot.TryDecodePayload(dirtyGtTotal, out _, out _));

        Assert.False(CheckpointSnapshot.TryDecodePayload(bytes.AsSpan(0, 100), out _, out _));

        // Extension round-trip (sealed key-bag + workspace barrier members + in-flight messages).
        var key = new byte[ReadCap.KeyByteLength];
        key[0] = 0x5A;
        var cap1 = ReadCap.FromKeyBytes(regRoot, key, CipherId.ChaCha20Poly1305, KeyMode.Random);
        var cap2 = ReadCap.FromKeyBytes(capRoot, key, CipherId.ChaCha20Poly1305, KeyMode.Random);
        var sealedBag = CheckpointSnapshot.SealTableReadCaps(key, 77, 3, cap1, cap2);

        Assert.True(CheckpointSnapshot.TryUnsealTableReadCaps(key, 77, 3, sealedBag, out var u1, out var u2));
        Assert.Equal(cap1, u1);
        Assert.Equal(cap2, u2);
        // Wrong seq AAD or wrong key fails AEAD authentication!
        Assert.False(CheckpointSnapshot.TryUnsealTableReadCaps(key, 77, 4, sealedBag, out _, out _));
        var wrongKey = (byte[])key.Clone();
        wrongKey[0] ^= 0x01;
        Assert.False(CheckpointSnapshot.TryUnsealTableReadCaps(wrongKey, 77, 3, sealedBag, out _, out _));

        var withExt = headerOnly with
        {
            Flags = CheckpointFlags.IsCausalBarrier | CheckpointFlags.IsEncryptedReadCap,
            SealedKeyBag = sealedBag,
            BarrierMembers = [new WorkspaceBarrierMember(1, prevHash, codeHash)],
            InFlightMessages = [new InFlightMessageRecord(1, 2, 0x10, 500, Encoding.UTF8.GetBytes("msg"))],
        };
        var extBytes = withExt.EncodePayload();
        Assert.True(CheckpointSnapshot.TryDecodePayload(extBytes, out var extDecoded, out _));
        Assert.Single(extDecoded!.BarrierMembers);
        Assert.Single(extDecoded.InFlightMessages);
        Assert.Equal("msg", Encoding.UTF8.GetString(extDecoded.InFlightMessages[0].Payload.Span));
        Assert.False(CheckpointSnapshot.TryDecodePayload(extBytes.AsSpan(0, extBytes.Length - 2), out _, out _));

        // Region table & Cap table negative controls.
        Assert.False(CheckpointSnapshot.TryDecodeRegionTable([1, 2, 3], out _));
        Assert.False(CheckpointSnapshot.TryDecodeCapTable([1, 2, 3], out _));
    }

    [Fact]
    public void IncrementalCheckpoint_O_Dirty_SerializesOnlyDirtyRegion_And_ReusesCleanHashes()
    {
        var memStore = new InMemoryContentStore();
        var store = new TieredRegionStore(memStore);
        var pager = new ChipMemPager();
        var delta = new DeltaJournal();
        var manager = new PersistenceManager(pager, store, delta);

        const ulong compId = 1;
        const int totalRegions = 16;
        manager.RegisterCompartment(new PersistentCompartmentConfig(compId, ContentHash.Zero, MaxNodeSlots: 1024));

        for (byte r = 0; r < totalRegions; r++)
        {
            var img = ChipMemPagingTests.CreateTestRegionImage(r, slotCount: 4, chunkText: $"region-v1-{r}");
            pager.RegisterRegion(compId, r, 0, 4, PinClass.WarmRam, isResidentT0: true, isDirty: true, liveImage: img);
        }

        // Initial checkpoint S1 writes all 16 regions.
        var s1 = manager.TriggerCheckpoint(compId);
        Assert.True(s1.Succeeded);
        Assert.Equal((uint)totalRegions, s1.Value!.RegionCount);
        Assert.Equal((uint)totalRegions, s1.Value.DirtyRegionCount);
        Assert.Equal(0, pager.GetDirtyRegionCount(compId));

        var hashesAfterS1 = new Dictionary<byte, ContentHash>();
        for (byte r = 0; r < totalRegions; r++)
        {
            Assert.True(pager.TryGetEntry(compId, r, out var e));
            hashesAfterS1[r] = e.LastCommittedHash;
        }

        // Mutate ONLY 1 region (region 5) out of 16!
        var updatedImg5 = ChipMemPagingTests.CreateTestRegionImage(5, slotCount: 4, chunkText: "region-v2-modified-5");
        Assert.True(pager.MarkDirty(compId, 5, updatedImg5));
        Assert.Equal(1, pager.GetDirtyRegionCount(compId));

        var objectCountBeforeS2 = memStore.Count;
        var s2 = manager.TriggerCheckpoint(compId);
        Assert.True(s2.Succeeded);
        Assert.Equal(2UL, s2.Value!.CheckpointSeq);
        Assert.Equal((uint)totalRegions, s2.Value.RegionCount);
        Assert.Equal(1u, s2.Value.DirtyRegionCount);

        // Verify region 5 got a NEW ContentHash, while all 15 clean regions reused their EXACT S1 ContentHashes!
        for (byte r = 0; r < totalRegions; r++)
        {
            Assert.True(pager.TryGetEntry(compId, r, out var e));
            if (r == 5)
            {
                Assert.NotEqual(hashesAfterS1[r], e.LastCommittedHash);
            }
            else
            {
                Assert.Equal(hashesAfterS1[r], e.LastCommittedHash);
            }
        }

        // Only 1 new RegionImage + table/snapshot/root metadata blocks were created (far fewer than 16 new RegionImages).
        var addedBlocks = memStore.Count - objectCountBeforeS2;
        Assert.True(addedBlocks <= 6, $"Expected <= 6 new blocks for 1 dirty region, got {addedBlocks}.");
    }

    [Fact]
    public async Task TimeTravelUndo_NonDestructive_S1_S2_S3_RestoreS1_S4_And_UndoTheUndo_S5()
    {
        var store = new TieredRegionStore(new InMemoryContentStore());
        var pager = new ChipMemPager();
        var manager = new PersistenceManager(pager, store, new DeltaJournal());

        const ulong compId = 20;
        manager.RegisterCompartment(new PersistentCompartmentConfig(compId, ContentHash.Zero, MaxNodeSlots: 256));

        var imgV1 = ChipMemPagingTests.CreateTestRegionImage(0, slotCount: 4, chunkText: "state-v1");
        pager.RegisterRegion(compId, 0, 0, 4, PinClass.HotChip, isResidentT0: true, isDirty: true, liveImage: imgV1);
        var s1 = await manager.TriggerCheckpointAsync(compId).ConfigureAwait(true);
        Assert.True(s1.Succeeded);

        var imgV2 = ChipMemPagingTests.CreateTestRegionImage(0, slotCount: 4, chunkText: "state-v2");
        pager.MarkDirty(compId, 0, imgV2);
        var s2 = await manager.TriggerCheckpointAsync(compId).ConfigureAwait(true);
        Assert.True(s2.Succeeded);

        var imgV3 = ChipMemPagingTests.CreateTestRegionImage(0, slotCount: 4, chunkText: "state-v3");
        pager.MarkDirty(compId, 0, imgV3);
        var s3 = await manager.TriggerCheckpointAsync(compId).ConfigureAwait(true);
        Assert.True(s3.Succeeded);

        // Pin S1 explicitly for Undo retention, then Restore(S1) -> produces NEW causal revision S4!
        Assert.True(manager.PinForUndo(compId, s1.Value!.CheckpointHash).Succeeded);
        var s4 = await manager.RestoreCheckpointAsync(compId, s1.Value.CheckpointHash).ConfigureAwait(true);
        Assert.True(s4.Succeeded);
        Assert.Equal(4UL, s4.Value!.CheckpointSeq);
        Assert.Equal(s3.Value!.CheckpointHash, s4.Value.Snapshot.PrevCheckpointHash);
        Assert.Equal(s1.Value.Snapshot.RegionTableRoot, s4.Value.Snapshot.RegionTableRoot);

        // Verify restored live region content matches V1!
        var capV1 = pager.CaptureRegionImageForCheckpoint(compId, 0);
        Assert.True(capV1.Succeeded);
        Assert.Equal("state-v1", Encoding.UTF8.GetString(capV1.Value!.ChunkPayloads[0].Data));

        // Undo the Undo: Restore(S3) -> produces S5 without having lost S2 or S3!
        var s5 = await manager.RestoreCheckpointAsync(compId, s3.Value.CheckpointHash).ConfigureAwait(true);
        Assert.True(s5.Succeeded);
        Assert.Equal(5UL, s5.Value!.CheckpointSeq);
        var capV3 = pager.CaptureRegionImageForCheckpoint(compId, 0);
        Assert.Equal("state-v3", Encoding.UTF8.GetString(capV3.Value!.ChunkPayloads[0].Data));

        // ListCheckpointHistory (0x0302) shows complete 5-revision immutable lineage S5 -> S4 -> S3 -> S2 -> S1!
        var history = manager.ListCheckpointHistory(compId, limit: 10);
        Assert.True(history.Succeeded);
        Assert.Equal(5, history.Value!.Count);
        Assert.Equal(5UL, history.Value[0].CheckpointSeq);
        Assert.Equal(4UL, history.Value[1].CheckpointSeq);
        Assert.Equal(3UL, history.Value[2].CheckpointSeq);
        Assert.Equal(2UL, history.Value[3].CheckpointSeq);
        Assert.Equal(1UL, history.Value[4].CheckpointSeq);

        // Negative control: Restore unknown checkpoint hash -> ERR(UnknownCheckpoint)!
        var unknown = await manager.RestoreCheckpointAsync(compId, ContentHash.ComputeSha256("missing-checkpoint"u8)).ConfigureAwait(true);
        Assert.False(unknown.Succeeded);
        Assert.Equal(PersistenceErrorCodes.UnknownCheckpoint, unknown.ErrorCode);
    }

    [Fact]
    public async Task ConcurrentOfflineEdits_PreserveForkHeads_And_MergeCleanly()
    {
        var sharedSigner = SigningKeyPair.Generate(SigAlg.Ed25519);
        var sharedKey = new byte[ReadCap.KeyByteLength];
        sharedKey[0] = 0x42;

        // Node A and Node B both start from common genesis checkpoint S1.
        var storeA = new TieredRegionStore(new InMemoryContentStore());
        var mgrA = new PersistenceManager(new ChipMemPager(), storeA, new DeltaJournal(), sharedSigner);
        mgrA.RegisterCompartment(new PersistentCompartmentConfig(10, ContentHash.Zero, 128, StorageKey: sharedKey, Signer: sharedSigner, NamespaceTag: 10));
        mgrA.Pager.RegisterRegion(10, 0, 0, 4, PinClass.HotChip, isResidentT0: true, isDirty: true, liveImage: ChipMemPagingTests.CreateTestRegionImage(0, slotCount: 4, chunkText: "base-v1"));
        var s1 = await mgrA.TriggerCheckpointAsync(10).ConfigureAwait(true);
        Assert.True(s1.Succeeded);

        // Sync S1 to Node B's store.
        var storeB = new TieredRegionStore(new InMemoryContentStore());
        foreach (var h in storeA.T2Store.EnumerateHashes())
        {
            storeB.T2Store.Put(storeA.T2Store.GetRequired(h));
        }

        Assert.True(storeA.T2Store.TryGet(s1.Value!.SignedRootHash, out var s1RootObj));
        var mgrB = new PersistenceManager(new ChipMemPager(), storeB, new DeltaJournal(), sharedSigner);
        mgrB.RegisterCompartment(new PersistentCompartmentConfig(10, ContentHash.Zero, 128, StorageKey: sharedKey, Signer: sharedSigner, NamespaceTag: 10));
        var syncB = mgrB.IngestRemoteSignedRoot(10, s1RootObj);
        Assert.True(syncB.Succeeded);
        mgrB.Pager.RegisterRegion(10, 0, 0, 4, PinClass.HotChip, isResidentT0: true, isDirty: false, liveImage: ChipMemPagingTests.CreateTestRegionImage(0, slotCount: 4, chunkText: "base-v1"));

        // Partitioned offline edits: Node A commits S2a, Node B commits S2b!
        mgrA.Pager.MarkDirty(10, 0, ChipMemPagingTests.CreateTestRegionImage(0, slotCount: 4, chunkText: "device-A-edit"));
        var s2a = await mgrA.TriggerCheckpointAsync(10).ConfigureAwait(true);
        Assert.True(s2a.Succeeded);

        mgrB.Pager.MarkDirty(10, 0, ChipMemPagingTests.CreateTestRegionImage(0, slotCount: 4, chunkText: "device-B-edit"));
        var s2b = await mgrB.TriggerCheckpointAsync(10).ConfigureAwait(true);
        Assert.True(s2b.Succeeded);
        Assert.NotEqual(s2a.Value!.SignedRootHash, s2b.Value!.SignedRootHash);

        // Reconnect: replicate Node B's blocks + S2b SignedRoot into Node A -> MUST preserve BOTH heads & return ERR(ForkConflict)!
        foreach (var h in storeB.T2Store.EnumerateHashes())
        {
            storeA.T2Store.Put(storeB.T2Store.GetRequired(h));
        }

        var s2bRootObj = storeB.T2Store.GetRequired(s2b.Value.SignedRootHash);
        var forkRes = mgrA.IngestRemoteSignedRoot(10, s2bRootObj);
        Assert.False(forkRes.Succeeded);
        Assert.Equal(PersistenceErrorCodes.ForkConflict, forkRes.ErrorCode);

        var frontier = mgrA.GetCausalFrontier(10);
        Assert.NotNull(frontier);
        Assert.True(frontier.IsForked);
        Assert.Equal(2, frontier.Heads.Count);

        // Neither TriggerCheckpoint nor RestoreCheckpoint silently overwrites a forked compartment!
        var blockedChk = await mgrA.TriggerCheckpointAsync(10).ConfigureAwait(true);
        Assert.False(blockedChk.Succeeded);
        Assert.Equal(PersistenceErrorCodes.ForkConflict, blockedChk.ErrorCode);

        var blockedUndo = await mgrA.RestoreCheckpointAsync(10, s1.Value.CheckpointHash).ConfigureAwait(true);
        Assert.False(blockedUndo.Succeeded);
        Assert.Equal(PersistenceErrorCodes.ForkConflict, blockedUndo.ErrorCode);

        // Resolve fork via explicit multi-parent merge SignedRoot -> collapses ForkSet cleanly back to 1 head!
        var merged = await mgrA.ResolveForkMergeAsync(10, s2a.Value.CheckpointHash).ConfigureAwait(true);
        Assert.True(merged.Succeeded);
        Assert.Equal(3UL, merged.Value!.CheckpointSeq);

        var resolvedFrontier = mgrA.GetCausalFrontier(10);
        Assert.NotNull(resolvedFrontier);
        Assert.False(resolvedFrontier.IsForked);
        Assert.Single(resolvedFrontier.Heads);
    }

    [Fact]
    public async Task RealVerdandiCompartment_WorkspaceBarrier_FreezeResume_And_Recovery()
    {
        var contentStore = new InMemoryContentStore();
        var (codeHash, entryIdx) = CompileAndStoreVerdandi(contentStore, VerdandiSampleProgram);

        var rootBudget = new BudgetSlice(100_000, 16384, 4 * 1024 * 1024, 64, 64, PriorityClass.RealtimeUi, TilePlacement.AutoSpread);
        var compManager = new CompartmentManager(rootBudget, contentStore, chipTileCount: 4);

        var childBudget = new BudgetSlice(10_000, 2048, 256 * 1024, 4, 32, PriorityClass.Interactive, TilePlacement.AutoSpread);
        var spawn1 = compManager.SpawnCompartment(new SpawnRequest(0, codeHash, entryIdx, childBudget, RestartPolicy.OneForOne, [], "VerdandiAppA", LoadIntoSimulator: true));
        var spawn2 = compManager.SpawnCompartment(new SpawnRequest(0, codeHash, entryIdx, childBudget, RestartPolicy.OneForOne, [], "VerdandiAppB", LoadIntoSimulator: true));
        Assert.True(spawn1.Succeeded);
        Assert.True(spawn2.Succeeded);

        Assert.True(compManager.TryGetCompartment(spawn1.Value!.CompartmentId, out var comp1));
        Assert.True(compManager.TryGetCompartment(spawn2.Value!.CompartmentId, out var comp2));

        var store = new TieredRegionStore(contentStore);
        var pager = new ChipMemPager();
        var delta = new DeltaJournal();
        var persistMgr = new PersistenceManager(pager, store, delta, compartmentManager: compManager);

        var key1 = persistMgr.RegisterMicrokernelCompartment(comp1, spawn1.Value.ControlCap);
        _ = persistMgr.RegisterMicrokernelCompartment(comp2, spawn2.Value.ControlCap);

        // Track live region 0 on both Verdandi compartments.
        pager.RegisterRegion(comp1.Id, 0, 0, (uint)comp1.Simulator!.GetTile(0).LiveSlotCount, PinClass.HotChip, isResidentT0: true, isDirty: true);
        pager.RegisterRegion(comp2.Id, 0, 0, (uint)comp2.Simulator!.GetTile(0).LiveSlotCount, PinClass.HotChip, isResidentT0: true, isDirty: true);

        // Cross-compartment causal workspace barrier (0x0301) freezes BOTH compartments, captures snapshots + in-flight msg, and resumes!
        var inFlight = new InFlightMessageRecord(comp1.Id, comp2.Id, 0x42, 777, Encoding.UTF8.GetBytes("hello-peer"));
        var barrier = persistMgr.CreateWorkspaceBarrier(workspaceId: 900, [comp1.Id, comp2.Id], [inFlight]);
        Assert.True(barrier.Succeeded);
        Assert.Equal(2, barrier.Value!.Members.Length);
        Assert.Single(barrier.Value.InFlightMessages);

        // Both compartments are cleanly Running again after barrier!
        Assert.Equal(CompartmentState.Running, comp1.State);
        Assert.Equal(CompartmentState.Running, comp2.State);

        // Recover comp1 onto a fresh simulator verifying CodeBundle IsaValidator re-validation & normal-form execution!
        var freshSim = new ChipSimulator(comp1.Container, new SimulatorConfig(MeshWidth: 1, MeshHeight: 1, ValidateContainer: true, EnableSpilling: false));
        freshSim.LoadEntry(tileId: 0, regionId: 0);
        // Evict all live SRAM slots (simulating cold tile after reboot while root port binding remains at slot 0).
        Assert.NotNull(freshSim.GetTile(0).SpillRegion(0));
        Assert.Equal(0, freshSim.GetTile(0).LiveSlotCount);

        var pager2 = new ChipMemPager();
        var recoverMgr = new PersistenceManager(pager2, store, delta, defaultSigner: persistMgr.DefaultSigner);
        recoverMgr.RegisterCompartment(new PersistentCompartmentConfig(
            comp1.Id,
            codeHash,
            MaxNodeSlots: 2048,
            Simulator: freshSim,
            StorageKey: key1));

        var recovery = await recoverMgr.RecoverAfterPowerLossAsync(comp1.Id, requireCodeBundleInStore: true).ConfigureAwait(true);
        Assert.True(recovery.Succeeded);
        Assert.Equal(1, recovery.Value!.RestoredHotChipRegionCount);
        Assert.True(recovery.Value.Snapshot.IsCausalBarrier);
        Assert.True(freshSim.GetTile(0).LiveSlotCount > 0);

        // Run the recovered Verdandi interaction net to normal form: 19 + 23 = 42 (return port = root 1 for Verdandi templates)!
        var simResult = freshSim.Run();
        Assert.True(simResult.ReachedNormalForm);
        var returnRootIdx = comp1.Container.Templates[(int)entryIdx].RootPortCount >= 2 ? 1u : 0u;
        Assert.Equal(42, freshSim.ReadRootValue(returnRootIdx, 0).AsI32());
    }
}
