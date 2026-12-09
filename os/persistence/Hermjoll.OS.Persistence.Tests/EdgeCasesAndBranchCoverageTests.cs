using System.Buffers.Binary;
using System.Text;
using Hermjoll.Network.CacheEngine.Cache;
using Hermjoll.Network.CacheEngine.Store;
using Hermjoll.OS.Microkernel.Capabilities;
using Hermjoll.OS.Microkernel.Isolation;
using Hermjoll.OS.Persistence.Checkpoints;
using Hermjoll.OS.Persistence.ChipMem;
using Hermjoll.OS.Persistence.DiskNet;
using Laeradr.Isa.Codec;
using Laeradr.Isa.Model;
using Laeradr.Peripherals.Bus;
using Laeradr.Simulator.Memory;
using Laeradr.Simulator.Observability;
using Laeradr.Simulator.Tile;
using Xunit;

namespace Hermjoll.OS.Persistence.Tests;

public sealed class EdgeCasesAndBranchCoverageTests
{
    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"hermjoll-persist-edge-{Guid.NewGuid():N}");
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
    public void ScriptedFaultInjector_AllMethods_And_CountdownBranches()
    {
        var inj = new ScriptedPersistenceFaultInjector();
        var hash = ContentHash.ComputeSha256("blk"u8);

        Assert.False(inj.InjectPowerCut(PowerCutPhase.None));
        Assert.False(inj.InjectPowerCut(PowerCutPhase.Phase1RegionWrite));

        inj.ArmPowerCut(PowerCutPhase.Phase1RegionWrite, skipCount: 1, triggerCount: 2);
        Assert.False(inj.InjectPowerCut(PowerCutPhase.Phase2SignedRootCommit)); // wrong phase
        Assert.False(inj.InjectPowerCut(PowerCutPhase.Phase1RegionWrite));      // skipped 1
        Assert.True(inj.InjectPowerCut(PowerCutPhase.Phase1RegionWrite));       // trigger 1
        Assert.True(inj.InjectPowerCut(PowerCutPhase.Phase1RegionWrite));       // trigger 2 (exhausts)
        Assert.False(inj.InjectPowerCut(PowerCutPhase.Phase1RegionWrite));      // cleared

        inj.ArmPowerCut(PowerCutPhase.Phase2SignedRootCommit);
        inj.ClearPowerCut();
        Assert.False(inj.InjectPowerCut(PowerCutPhase.Phase2SignedRootCommit));

        inj.ArmT2BitFlip(hash);
        inj.ClearT2BitFlips();
        Assert.False(inj.InjectT2BitFlip(hash));

        inj.SetT0SramPressure(32u);
        Assert.Equal(32u, inj.InjectT0SramPressure(100u));
        Assert.Equal(16u, inj.InjectT0SramPressure(16u));
        inj.SetT0SramPressure(null);
        Assert.Equal(100u, inj.InjectT0SramPressure(100u));
    }

    [Fact]
    public async Task ChipMemPager_ReRegistration_ReadCapGuard_SyntheticCapture_And_ErrorPaths()
    {
        var pager = new ChipMemPager();
        Assert.NotNull(pager.T1Cache);

        // Register & re-register compartment.
        pager.RegisterCompartment(1, simulator: null, maxNodeSlots: 16);
        pager.RegisterCompartment(1, simulator: null, maxNodeSlots: 32, defaultTileId: 0);

        // Register region with no staged image -> synthetic RegionImage capture!
        Assert.True(pager.RegisterRegion(1, 0, 0, slotCount: 4, PinClass.DurableDisk, isResidentT0: true, isDirty: false).Succeeded);
        var synthetic = pager.CaptureRegionImageForCheckpoint(1, 0);
        Assert.True(synthetic.Succeeded);
        Assert.Equal(4, synthetic.Value!.SlotCount);

        // Re-register existing region flipping T0 residency, dirty flag, ReadCap, and slot count.
        var key = new byte[ReadCap.KeyByteLength];
        key[0] = 0x11;
        var cap = ReadCap.FromKeyBytes(ContentHash.ComputeSha256("enc-r0"u8), key, CipherId.ChaCha20Poly1305, KeyMode.Random);
        Assert.True(pager.RegisterRegion(1, 0, 0, slotCount: 6, PinClass.WarmRam, cap.Hash, cap, isResidentT0: false, isDirty: true).Succeeded);
        Assert.True(pager.TryGetEntry(1, 0, out var updated));
        Assert.Equal(1UL, updated.CompartmentId);
        Assert.Equal(6u, updated.SlotCount);
        Assert.Equal(1, updated.TargetReplicationFactor);
        Assert.True(updated.LastAccessEpoch > 0);
        Assert.False(updated.IsResidentT0);

        // Re-register back to T0 resident & clean, then mark dirty with new slot count.
        Assert.True(pager.RegisterRegion(1, 0, 0, slotCount: 6, PinClass.WarmRam, cap.Hash, cap, isResidentT0: true, isDirty: false).Succeeded);
        Assert.True(pager.MarkDirty(1, 0, updatedSlotCount: 8));
        Assert.Equal(8u, pager.GetT0UsedSlots(1));

        // Spill with failing sink propagates error AND keeps live dirty region safely resident in T0!
        var failSpill = pager.SpillRegionFromT0(1, 0, spillSink: (_, _, _) => PersistenceResult.Fail<(ContentHash, ReadCap?)>(PersistenceErrorCodes.StorageQuotaExceeded));
        Assert.False(failSpill.Succeeded);
        Assert.Equal(PersistenceErrorCodes.StorageQuotaExceeded, failSpill.ErrorCode);
        Assert.True(pager.TryGetEntry(1, 0, out var stillResident) && stillResident.IsResidentT0 && stillResident.IsDirty);

        // Succeeding spill evicts from T0; spilling again when already non-resident fails cleanly.
        Assert.True(pager.SpillRegionFromT0(1, 0).Succeeded);
        Assert.False(pager.SpillRegionFromT0(1, 0).Succeeded);

        // Put a ReadCap-bound object in T1 via MarkCleanCommitted, verify wrong ReadCap misses T1!
        var img0 = ChipMemPagingTests.CreateTestRegionImage(0, slotCount: 4, chunkText: "cap-guard");
        var plainObj = RegionImageCodec.EncodeObject(img0);
        Assert.True(pager.MarkCleanCommitted(1, 0, cap.Hash, cap, plainObj));

        var wrongCap = cap with { Key0 = cap.Key0 ^ 1 };
        var lowerInvoked = false;
        var faultWrongCap = await pager.HandleRegionFaultAsync(
            1,
            0,
            cap.Hash,
            wrongCap,
            lowerTierResolver: (_, _, _, _, _) =>
            {
                lowerInvoked = true;
                return Task.FromResult(PersistenceResult.Fail<RegionImage>(PersistenceErrorCodes.None));
            }).ConfigureAwait(true);
        Assert.True(lowerInvoked);
        Assert.False(faultWrongCap.Succeeded);
        Assert.Equal(PersistenceErrorCodes.RegionFaultFailed, faultWrongCap.ErrorCode);

        // Fault oversized region exceeding compartment max_node_slots -> StorageQuotaExceeded!
        var hugeImg = ChipMemPagingTests.CreateTestRegionImage(2, slotCount: 64);
        var oversized = await pager.HandleRegionFaultAsync(
            1,
            2,
            RegionImageCodec.EncodeObject(hugeImg).Hash,
            null,
            lowerTierResolver: (_, _, _, _, _) => Task.FromResult(PersistenceResult.Ok(hugeImg))).ConfigureAwait(true);
        Assert.False(oversized.Succeeded);
        Assert.Equal(PersistenceErrorCodes.StorageQuotaExceeded, oversized.ErrorCode);

        // Fault on unregistered compartment fails cleanly.
        var unregFault = await pager.HandleRegionFaultAsync(
            999,
            0,
            ContentHash.Zero,
            null,
            lowerTierResolver: (_, _, _, _, _) => Task.FromResult(PersistenceResult.Ok(img0))).ConfigureAwait(true);
        Assert.False(unregFault.Succeeded);

        // Invalid pin class on RegisterRegion fails cleanly.
        Assert.False(pager.RegisterRegion(1, 5, 0, 4, (PinClass)77).Succeeded);

        // Global stats across all compartments.
        var allStats = pager.QueryStats();
        Assert.True(allStats.T0ResidentBytes >= 0);
        Assert.True(allStats.T1EvictionCount >= 0);
        Assert.Equal(0, allStats.ActiveStalledFaults);
        Assert.True(allStats.TotalDirtyRegions >= 0);
    }

    [Fact]
    public void RegionImageCodec_AdditionalTruncationBranches()
    {
        var img = ChipMemPagingTests.CreateTestRegionImage(1, slotCount: 2, chunkText: "abc");
        var payload = RegionImageCodec.EncodePayload(img);

        // Corrupt slotCount to overflow payload.
        var badSlots = (byte[])payload.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(badSlots.AsSpan(16, 4), 1000);
        Assert.False(RegionImageCodec.TryDecodePayload(badSlots, out _));

        // Corrupt pairCount to overflow payload.
        var badPairs = (byte[])payload.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(badPairs.AsSpan(20, 4), 1000);
        Assert.False(RegionImageCodec.TryDecodePayload(badPairs, out _));

        // Corrupt chunkCount to overflow payload.
        var badChunks = (byte[])payload.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(badChunks.AsSpan(24, 4), 1000);
        Assert.False(RegionImageCodec.TryDecodePayload(badChunks, out _));

        // Corrupt single chunk length > MaxChunkByteLength.
        var chunkLenOffset = RegionImageCodec.FixedHeaderBytes + (2 * NodeSlot.ByteSize) + 8 + 4;
        var badChunkLen = (byte[])payload.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(badChunkLen.AsSpan(chunkLenOffset, 4), RegionImageCodec.MaxChunkByteLength + 1);
        Assert.False(RegionImageCodec.TryDecodePayload(badChunkLen, out _));
    }

    [Fact]
    public async Task TieredRegionStore_AllEdgeBranches_And_JournalCorruption()
    {
        var tempDir = CreateTempDir();
        try
        {
            var rootJournal = Path.Combine(tempDir, "roots.journal");
            var disk = new DiskContentStore(Path.Combine(tempDir, "objs"));
            var faultInjector = new ScriptedPersistenceFaultInjector();
            var store = new TieredRegionStore(
                disk,
                faultInjector: faultInjector,
                signedRootJournalPath: rootJournal);

            Assert.NotNull(store.CacheEngine);
            Assert.NotNull(store.PinSet);
            Assert.Null(store.NetworkNode);
            Assert.Null(store.ReplicationManager);
            Assert.Empty(store.ScanSignedRootJournal());

            // StorePlaintextObject power cut & quota exceeded.
            var leaf = HermjollObject.CreateRawLeaf(Encoding.UTF8.GetBytes("hello-world"));
            faultInjector.ArmPowerCut(PowerCutPhase.Phase1RegionWrite);
            Assert.False(store.StorePlaintextObject(1, leaf, PowerCutPhase.Phase1RegionWrite).Succeeded);

            store.SetCompartmentQuota(1, 8UL);
            Assert.Equal(PersistenceErrorCodes.StorageQuotaExceeded, store.StorePlaintextObject(1, leaf).ErrorCode);
            Assert.Equal(PersistenceErrorCodes.StorageQuotaExceeded, store.WriteRegionImage(1, ChipMemPagingTests.CreateTestRegionImage(0, slotCount: 2), encrypt: false).ErrorCode);

            // TryPinRoot quota exceeded & missing block.
            Assert.Equal(PersistenceErrorCodes.StorageQuotaExceeded, store.TryPinRoot(1, new PinRecord(leaf.Hash, PinKind.LocalPersistent), additionalQuotaEstimateBytes: 100).ErrorCode);
            Assert.Equal(PersistenceErrorCodes.CheckpointCorrupted, store.TryPinRoot(1, new PinRecord(leaf.Hash, PinKind.LocalPersistent)).ErrorCode);

            // ReadRegionImageAsync on a RawLeaf (not RegionImage) -> RegionFaultFailed.
            store.SetCompartmentQuota(1, 1024 * 1024UL);
            Assert.True(store.StorePlaintextObject(1, leaf).Succeeded);
            var notRegion = await store.ReadRegionImageAsync(leaf.Hash, null, FreshnessMode.CacheOnly).ConfigureAwait(true);
            Assert.False(notRegion.Succeeded);
            Assert.Equal(PersistenceErrorCodes.RegionFaultFailed, notRegion.ErrorCode);

            // CommitSignedRoot with non-SignedRoot fails with CheckpointCorrupted.
            var badRootCommit = store.CommitSignedRoot(1, leaf);
            Assert.False(badRootCommit.Succeeded);
            Assert.Equal(PersistenceErrorCodes.CheckpointCorrupted, badRootCommit.ErrorCode);

            // VerifyCompleteDag with missing child fails cleanly.
            var danglingStruct = HermjollObject.CreateStructNode([ContentHash.ComputeSha256("missing-child"u8)], []);
            store.T2Store.Put(danglingStruct);
            Assert.False(store.VerifyCompleteDag(danglingStruct.Hash, out var missing));
            Assert.NotNull(missing);

            // Corrupt danglingStruct on disk -> VerifyCompleteDag catches StoreException and returns false; GC handles corrupt block too!
            var p = disk.GetObjectPath(danglingStruct.Hash);
            var raw = await File.ReadAllBytesAsync(p).ConfigureAwait(true);
            raw[^1] ^= 0xAA;
            await File.WriteAllBytesAsync(p, raw).ConfigureAwait(true);
            Assert.False(store.VerifyCompleteDag(danglingStruct.Hash, out _));

            // ReplicateToPeersAsync with no replication manager returns 0.
            Assert.Equal(0, await store.ReplicateToPeersAsync([leaf.Hash], 2, []).ConfigureAwait(true));

            // ScanSignedRootJournal with corrupt magic/CRC stops cleanly and truncates tail.
            await File.WriteAllBytesAsync(rootJournal, new byte[60]).ConfigureAwait(true);
            Assert.Empty(store.ScanSignedRootJournal(truncateTornTail: true));
            Assert.Equal(0L, new FileInfo(rootJournal).Length);

            // RunGarbageCollect(removeUnmarkedImmediately: false) marks without deleting, then true deletes!
            var (repNoDel, rec0, _) = store.RunGarbageCollect(removeUnmarkedImmediately: false);
            Assert.Equal(0, rec0);
            Assert.True(repNoDel.UnmarkedEvictable.Count >= 1);
            var (_, rec1, _) = store.RunGarbageCollect(removeUnmarkedImmediately: true);
            Assert.True(rec1 >= 1);

            var stats = store.QueryStats();
            Assert.True(stats.T2TotalBytes >= 0);
            Assert.True(stats.T2PinCount >= 0);
            Assert.True(stats.T2ManifestCount >= 0);
            Assert.True(stats.T3NetworkFetchCount >= 0);
            Assert.True(stats.T3CoalescedRequestCount >= 0);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public void CheckpointSnapshot_RegionTable_CapTable_And_DeltaJournal_EdgeBranches()
    {
        // WriteHeaderTo too small & SealTableReadCaps bad key throw ArgumentException.
        var snap = new CheckpointSnapshot(1, CheckpointFlags.None, 1, 1, 10, ContentHash.Zero, ContentHash.Zero, ContentHash.Zero, ContentHash.Zero, 0, 1, 0);
        Assert.Throws<ArgumentException>(() => snap.WriteHeaderTo(new byte[10]));
        Assert.Throws<ArgumentException>(() => CheckpointSnapshot.SealTableReadCaps(new byte[5], 1, 1, default, default));

        // RegionTable codec with null ReadCap + malformed variants.
        var regBytes = CheckpointSnapshot.EncodeRegionTable([
            new PersistedRegionRecord(0, 0, PinClass.HotChip, 4, 1, ContentHash.ComputeSha256("r0"u8), null),
        ]);
        Assert.True(CheckpointSnapshot.TryDecodeRegionTable(regBytes, out var regDecoded));
        Assert.Single(regDecoded);
        Assert.Null(regDecoded[0].ReadCap);

        var badPinReg = (byte[])regBytes.Clone();
        badPinReg[11] = 99;
        Assert.False(CheckpointSnapshot.TryDecodeRegionTable(badPinReg, out _));

        var badRfReg = (byte[])regBytes.Clone();
        BinaryPrimitives.WriteInt32LittleEndian(badRfReg.AsSpan(16, 4), 0);
        Assert.False(CheckpointSnapshot.TryDecodeRegionTable(badRfReg, out _));

        var badHasCap = (byte[])regBytes.Clone();
        badHasCap[^1] = 2;
        Assert.False(CheckpointSnapshot.TryDecodeRegionTable(badHasCap, out _));

        var truncatedReadCap = (byte[])regBytes.Clone();
        truncatedReadCap[^1] = 1; // claims ReadCap follows, but none present
        Assert.False(CheckpointSnapshot.TryDecodeRegionTable(truncatedReadCap, out _));

        var trailingReg = new byte[regBytes.Length + 2];
        regBytes.CopyTo(trailingReg, 0);
        Assert.False(CheckpointSnapshot.TryDecodeRegionTable(trailingReg, out _));

        // CapTable codec malformed variants.
        var capBytes = CheckpointSnapshot.EncodeCapTable([
            new PersistedCapabilityRecord(PersistedCapabilityKind.EphemeralHardwareMarker, OsResourceKind.Device, CapPermissions.Send, "dev"),
            new PersistedCapabilityRecord(PersistedCapabilityKind.LogicalService, OsResourceKind.Clock, CapPermissions.Read, "clk", LogicalServiceName: "Clock"),
        ]);
        Assert.True(CheckpointSnapshot.TryDecodeCapTable(capBytes, out var capDecoded));
        Assert.Equal(2, capDecoded.Length);

        var badCapKind = (byte[])capBytes.Clone();
        badCapKind[8] = 99;
        Assert.False(CheckpointSnapshot.TryDecodeCapTable(badCapKind, out _));

        var trailingCap = new byte[capBytes.Length + 1];
        capBytes.CopyTo(trailingCap, 0);
        Assert.False(CheckpointSnapshot.TryDecodeCapTable(trailingCap, out _));

        Assert.Throws<ArgumentException>(() => CheckpointSnapshot.EncodeCapTable([
            new PersistedCapabilityRecord(PersistedCapabilityKind.None, OsResourceKind.Unknown, CapPermissions.None, ""),
        ]));

        // DeltaJournal edge cases.
        var dj = new DeltaJournal();
        Assert.Null(dj.JournalPath);
        Assert.Equal(0UL, dj.GetLastSequence(999));
        Assert.Equal(0, dj.TruncateUpTo(1, 10).Value);

        // Explicit seq 0 fails.
        Assert.False(dj.AppendMergeChoice(1, new MergeChoice(1, 1, 2, ContentHash.Zero), explicitLogSeq: 0).Succeeded);

        // < 4 byte torn tail truncated cleanly.
        dj.ReplaceRawBytesForTesting([0x01, 0x02]);
        var tinyTorn = dj.ReadAndRecover();
        Assert.True(tinyTorn.Succeeded);
        Assert.Equal(2, tinyTorn.Value!.TornTailBytesTruncated);

        // Invalid bodyLen == 0 -> DeltaLogCorrupted.
        dj.ReplaceRawBytesForTesting([0, 0, 0, 0, 0, 0, 0, 0]);
        Assert.Equal(PersistenceErrorCodes.DeltaLogCorrupted, dj.ReadAndRecover().ErrorCode);
        Assert.Equal(PersistenceErrorCodes.DeltaLogCorrupted, dj.TruncateUpTo(1, 1).ErrorCode);

        // Complete record with log_seq == 0 and valid CRC -> DeltaLogCorrupted.
        var zeroSeqRec = new byte[4 + 21 + 4];
        BinaryPrimitives.WriteUInt32LittleEndian(zeroSeqRec.AsSpan(0, 4), 21);
        "HDLT"u8.CopyTo(zeroSeqRec.AsSpan(4, 4));
        BinaryPrimitives.WriteUInt64LittleEndian(zeroSeqRec.AsSpan(8, 8), 1);
        BinaryPrimitives.WriteUInt64LittleEndian(zeroSeqRec.AsSpan(16, 8), 0); // invalid seq 0
        zeroSeqRec[24] = 99; // invalid kind
        BinaryPrimitives.WriteUInt32LittleEndian(zeroSeqRec.AsSpan(25, 4), Crc32C.Compute(zeroSeqRec.AsSpan(0, 25)));
        dj.ReplaceRawBytesForTesting(zeroSeqRec);
        Assert.Equal(PersistenceErrorCodes.DeltaLogCorrupted, dj.ReadAndRecover().ErrorCode);

        // Complete record with valid seq 1 but unknown kind 99 -> DeltaLogCorrupted.
        BinaryPrimitives.WriteUInt64LittleEndian(zeroSeqRec.AsSpan(16, 8), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(zeroSeqRec.AsSpan(25, 4), Crc32C.Compute(zeroSeqRec.AsSpan(0, 25)));
        dj.ReplaceRawBytesForTesting(zeroSeqRec);
        Assert.Equal(PersistenceErrorCodes.DeltaLogCorrupted, dj.ReadAndRecover().ErrorCode);
    }

    [Fact]
    public async Task PersistenceManager_Unencrypted_RetentionPruning_SecondBarrier_And_RecoveryErrorBranches()
    {
        var memStore = new InMemoryContentStore();
        var store = new TieredRegionStore(memStore);
        var pager = new ChipMemPager();
        var delta = new DeltaJournal();
        var signer = SigningKeyPair.Generate(SigAlg.Ed25519);
        var manager = new PersistenceManager(pager, store, delta, signer, retainLatestCheckpoints: 2);

        Assert.Same(signer, manager.DefaultSigner);
        Assert.Null(manager.CompartmentManager);
        Assert.Null(manager.GetCausalFrontier(999));

        // Invalid storage key length throws ArgumentException.
        Assert.Throws<ArgumentException>(() => manager.RegisterCompartment(new PersistentCompartmentConfig(999, ContentHash.Zero, 64, StorageKey: new byte[5])));

        // Register unencrypted compartment (EncryptRegions: false) and test retention pruning (K = 2)!
        const ulong compId = 33;
        manager.RegisterCompartment(new PersistentCompartmentConfig(compId, ContentHash.Zero, 128, EncryptRegions: false));

        // Recovering before any checkpoint returns UnknownCheckpoint.
        var noChkRec = await manager.RecoverAfterPowerLossAsync(compId).ConfigureAwait(true);
        Assert.False(noChkRec.Succeeded);
        Assert.Equal(PersistenceErrorCodes.UnknownCheckpoint, noChkRec.ErrorCode);

        // Track a logical service capability that won't have a binder on recovery -> CapErrorCodes.Revoked.
        Assert.True(manager.TrackCapability(compId, OsCap.FromHardware(new CapabilityToken(10, 1, CapPermissions.Send), OsResourceKind.Actor, "svc"), logicalServiceName: "MissingSvc").Succeeded);
        Assert.False(manager.TrackCapability(999, OsCap.FromHardware(new CapabilityToken(10, 1, CapPermissions.Send))).Succeeded);

        pager.RegisterRegion(compId, 0, 0, 4, PinClass.HotChip, isResidentT0: true, isDirty: true, liveImage: ChipMemPagingTests.CreateTestRegionImage(0, slotCount: 4, chunkText: "u-v1"));
        var s1 = await manager.TriggerCheckpointAsync(compId).ConfigureAwait(true);
        Assert.True(s1.Succeeded);
        Assert.False(s1.Value!.Snapshot.IsEncryptedReadCap);
        Assert.Equal(compId, s1.Value.CompartmentId);
        Assert.Equal(0UL, s1.Value.DeltaLogAnchorSeq);

        // Pin S1 for Undo so retention pruning skips S1 and prunes S2 instead!
        Assert.True(manager.PinForUndo(compId, s1.Value.CheckpointHash).Succeeded);
        Assert.Equal(PersistenceErrorCodes.UnknownCheckpoint, manager.PinForUndo(compId, ContentHash.ComputeSha256("nope"u8)).ErrorCode);

        pager.MarkDirty(compId, 0, ChipMemPagingTests.CreateTestRegionImage(0, slotCount: 4, chunkText: "u-v2"));
        var s2 = await manager.TriggerCheckpointAsync(compId).ConfigureAwait(true);
        Assert.True(s2.Succeeded);

        pager.MarkDirty(compId, 0, ChipMemPagingTests.CreateTestRegionImage(0, slotCount: 4, chunkText: "u-v3"));
        var s3 = await manager.TriggerCheckpointAsync(compId).ConfigureAwait(true);
        Assert.True(s3.Succeeded);

        pager.MarkDirty(compId, 0, ChipMemPagingTests.CreateTestRegionImage(0, slotCount: 4, chunkText: "u-v4"));
        var s4 = await manager.TriggerCheckpointAsync(compId).ConfigureAwait(true);
        Assert.True(s4.Succeeded);

        // Run GC: S2 was pruned from retention (K=2 keeps S3, S4; explicit Undo pin keeps S1)!
        var gc = manager.RunGarbageCollect();
        Assert.True(gc.Succeeded);
        Assert.True(gc.Value!.MarkedReachableCount > 0);
        Assert.True(gc.Value.UnmarkedEvictableCount > 0);
        Assert.True(gc.Value.ReclaimedBytes > 0);
        Assert.True(gc.Value.ActivePinCount > 0);
        Assert.Equal(0, gc.Value.ExpiredLeaseCount);
        Assert.True(memStore.Contains(s1.Value.CheckpointHash));
        Assert.False(memStore.Contains(s2.Value!.CheckpointHash));

        // ListCheckpointHistory with cursor & unknown cursor.
        var histFromS4 = manager.ListCheckpointHistory(compId, limit: 2, cursor: s4.Value!.CheckpointHash);
        Assert.True(histFromS4.Succeeded);
        Assert.Equal(2, histFromS4.Value!.Count);
        Assert.Equal(s4.Value.CheckpointHash, histFromS4.Value[0].CheckpointHash);
        Assert.True(histFromS4.Value[0].ClockTicks > 0);
        Assert.False(histFromS4.Value[0].IsCausalBarrier);
        Assert.False(histFromS4.Value[0].IsEncryptedReadCap);
        Assert.Equal(1u, histFromS4.Value[0].RegionCount);
        Assert.Equal(1u, histFromS4.Value[0].DirtyRegionCount);

        var unknownCursor = manager.ListCheckpointHistory(compId, limit: 5, cursor: ContentHash.ComputeSha256("missing-cursor"u8));
        Assert.False(unknownCursor.Succeeded);
        Assert.Equal(PersistenceErrorCodes.UnknownCheckpoint, unknownCursor.ErrorCode);

        // Restore unencrypted S1 non-destructively!
        var restoredS5 = await manager.RestoreCheckpointAsync(compId, s1.Value.CheckpointHash).ConfigureAwait(true);
        Assert.True(restoredS5.Succeeded);
        Assert.Equal(5UL, restoredS5.Value!.CheckpointSeq);

        // Two consecutive workspace barriers on workspaceId 700 (chains prevWsRoot & increments seq).
        var b1 = manager.CreateWorkspaceBarrier(700, [compId]);
        var b2 = manager.CreateWorkspaceBarrier(700, [compId]);
        Assert.True(b1.Succeeded && b2.Succeeded);
        Assert.Equal(700UL, b2.Value!.WorkspaceId);
        Assert.NotEqual(b1.Value!.WorkspaceSnapshotHash, b2.Value.WorkspaceSnapshotHash);
        Assert.NotEqual(b1.Value.WorkspaceSignedRootHash, b2.Value.WorkspaceSignedRootHash);
        Assert.True(b2.Value.BarrierClockTicks >= b1.Value.BarrierClockTicks);

        // Workspace barrier error branches.
        Assert.False(manager.CreateWorkspaceBarrier(700, []).Succeeded);
        Assert.False(manager.CreateWorkspaceBarrier(700, [999]).Succeeded);

        // Recover unencrypted compartment with no logicalServiceBinder -> MissingSvc reports Revoked.
        var rec = await manager.RecoverAfterPowerLossAsync(compId).ConfigureAwait(true);
        Assert.True(rec.Succeeded);
        Assert.Equal(compId, rec.Value!.CompartmentId);
        Assert.NotNull(rec.Value.ReplayLog);
        Assert.Single(rec.Value.CapabilityBindings);
        Assert.False(rec.Value.CapabilityBindings[0].Rebound);
        Assert.Equal(CapErrorCodes.Revoked, rec.Value.CapabilityBindings[0].ErrorCode);
        Assert.Equal(OsResourceKind.Actor, rec.Value.CapabilityBindings[0].ResourceKind);
        Assert.Equal("svc", rec.Value.CapabilityBindings[0].DisplayLabel);
        Assert.Null(rec.Value.CapabilityBindings[0].CapabilityHandle);
        Assert.Null(rec.Value.CapabilityBindings[0].ReboundCap);

        // Recovery with invalid/corrupted CodeBundle fails with CheckpointCorrupted!
        var badLbc = HermjollObject.CreateCodeBundle([], [0x01, 0x02, 0x03]);
        memStore.Put(badLbc);
        manager.RegisterCompartment(new PersistentCompartmentConfig(88, badLbc.Hash, 64, EncryptRegions: false));
        pager.RegisterRegion(88, 0, 0, 2, PinClass.WarmRam, isResidentT0: true, isDirty: true, liveImage: ChipMemPagingTests.CreateTestRegionImage(0, slotCount: 2));
        Assert.True((await manager.TriggerCheckpointAsync(88).ConfigureAwait(true)).Succeeded);
        var badCodeRec = await manager.RecoverAfterPowerLossAsync(88, requireCodeBundleInStore: true).ConfigureAwait(true);
        Assert.False(badCodeRec.Succeeded);
        Assert.Equal(PersistenceErrorCodes.CheckpointCorrupted, badCodeRec.ErrorCode);

        // Recovery with wrong storage key on encrypted compartment fails with CheckpointCorrupted!
        manager.RegisterCompartment(new PersistentCompartmentConfig(89, ContentHash.Zero, 64, EncryptRegions: true));
        pager.RegisterRegion(89, 0, 0, 2, PinClass.WarmRam, isResidentT0: true, isDirty: true, liveImage: ChipMemPagingTests.CreateTestRegionImage(0, slotCount: 2));
        Assert.True((await manager.TriggerCheckpointAsync(89).ConfigureAwait(true)).Succeeded);

        var wrongKeyMgr = new PersistenceManager(new ChipMemPager(), store, delta, signer);
        wrongKeyMgr.RegisterCompartment(new PersistentCompartmentConfig(89, ContentHash.Zero, 64, StorageKey: new byte[32], Signer: signer, EncryptRegions: true));
        var wrongKeyRec = await wrongKeyMgr.RecoverAfterPowerLossAsync(89).ConfigureAwait(true);
        Assert.False(wrongKeyRec.Succeeded);
        Assert.Equal(PersistenceErrorCodes.CheckpointCorrupted, wrongKeyRec.ErrorCode);

        // QueryTierStats full inspection.
        var tierStats = manager.QueryTierStats();
        Assert.True(tierStats.Succeeded);
        Assert.True(tierStats.Value!.T0HitRate >= 0.0);
        Assert.True(tierStats.Value.T1HitRate >= 0.0);
        Assert.True(tierStats.Value.DeltaJournalBytes >= 0);
        Assert.True(tierStats.Value.ReclaimableObjectEstimate >= 0);

        // Error branches for unregistered compartment / bad inputs.
        Assert.Equal(PersistenceErrorCodes.UnknownCheckpoint, (await manager.TriggerCheckpointAsync(999).ConfigureAwait(true)).ErrorCode);
        Assert.Equal(PersistenceErrorCodes.UnknownCheckpoint, (await manager.RestoreCheckpointAsync(999, s1.Value.CheckpointHash).ConfigureAwait(true)).ErrorCode);
        Assert.Equal(PersistenceErrorCodes.UnknownCheckpoint, (await manager.RestoreCheckpointAsync(compId, ContentHash.Zero).ConfigureAwait(true)).ErrorCode);
        Assert.Equal(PersistenceErrorCodes.UnknownCheckpoint, (await manager.RecoverAfterPowerLossAsync(999).ConfigureAwait(true)).ErrorCode);
        Assert.Equal(PersistenceErrorCodes.UnknownCheckpoint, (await manager.ResolveForkMergeAsync(999, s1.Value.CheckpointHash).ConfigureAwait(true)).ErrorCode);
        Assert.Equal(PersistenceErrorCodes.UnknownCheckpoint, (await manager.ResolveForkMergeAsync(compId, ContentHash.ComputeSha256("x"u8)).ConfigureAwait(true)).ErrorCode);
        Assert.Equal(PersistenceErrorCodes.CheckpointCorrupted, manager.IngestRemoteSignedRoot(compId, HermjollObject.CreateRawLeaf([1, 2])).ErrorCode);
        Assert.Equal(PersistenceErrorCodes.RegionFaultFailed, manager.SetPinClass(999, 0, PinClass.HotChip).ErrorCode);
        Assert.Equal(PersistenceErrorCodes.RegionFaultFailed, manager.SetPinClass(compId, 0, (PinClass)99).ErrorCode);
    }

    [Fact]
    public async Task Recovery_ForkConflict_CorruptDelta_FallbackToPriorSignedRoot_And_WrongCompartmentRestore()
    {
        var signer = SigningKeyPair.Generate(SigAlg.Ed25519);
        var memStore = new InMemoryContentStore();
        var store = new TieredRegionStore(memStore);
        var pager = new ChipMemPager();
        var delta = new DeltaJournal();
        var mgr = new PersistenceManager(pager, store, delta, signer);

        var key1 = mgr.RegisterCompartment(new PersistentCompartmentConfig(1, ContentHash.Zero, 64, Signer: signer, NamespaceTag: 1));
        mgr.RegisterCompartment(new PersistentCompartmentConfig(2, ContentHash.Zero, 64, Signer: signer, NamespaceTag: 2));

        pager.RegisterRegion(1, 0, 0, 4, PinClass.HotChip, isResidentT0: true, isDirty: true, liveImage: ChipMemPagingTests.CreateTestRegionImage(0, slotCount: 4, chunkText: "c1-v1"));
        pager.RegisterRegion(2, 0, 0, 4, PinClass.HotChip, isResidentT0: true, isDirty: true, liveImage: ChipMemPagingTests.CreateTestRegionImage(0, slotCount: 4, chunkText: "c2-v1"));

        var c1s1 = await mgr.TriggerCheckpointAsync(1).ConfigureAwait(true);
        var c2s1 = await mgr.TriggerCheckpointAsync(2).ConfigureAwait(true);
        Assert.True(c1s1.Succeeded && c2s1.Succeeded);

        // Restoring compartment 2's checkpoint hash onto compartment 1 -> UnknownCheckpoint!
        var crossRestore = await mgr.RestoreCheckpointAsync(1, c2s1.Value!.CheckpointHash).ConfigureAwait(true);
        Assert.False(crossRestore.Succeeded);
        Assert.Equal(PersistenceErrorCodes.UnknownCheckpoint, crossRestore.ErrorCode);

        // Create S2 for compartment 1, then remove S2's region_table_root block so S2's DAG is incomplete ->
        // recovery MUST fall back cleanly to intact S1!
        pager.MarkDirty(1, 0, ChipMemPagingTests.CreateTestRegionImage(0, slotCount: 4, chunkText: "c1-v2"));
        var c1s2 = await mgr.TriggerCheckpointAsync(1).ConfigureAwait(true);
        Assert.True(c1s2.Succeeded);
        Assert.True(memStore.Remove(c1s2.Value!.Snapshot.RegionTableRoot));

        var fallbackMgr = new PersistenceManager(new ChipMemPager(), store, delta, signer);
        fallbackMgr.RegisterCompartment(new PersistentCompartmentConfig(1, ContentHash.Zero, 64, StorageKey: key1, Signer: signer, NamespaceTag: 1));
        var fallbackRec = await fallbackMgr.RecoverAfterPowerLossAsync(1).ConfigureAwait(true);
        Assert.True(fallbackRec.Succeeded);
        Assert.Equal(c1s1.Value!.CheckpointHash, fallbackRec.Value!.RecoveredCheckpointHash);

        // RestoreCheckpoint on S2 (whose DAG is now incomplete) fails with CheckpointCorrupted!
        var corruptRestore = await fallbackMgr.RestoreCheckpointAsync(1, c1s2.Value.CheckpointHash).ConfigureAwait(true);
        Assert.False(corruptRestore.Succeeded);
        Assert.Equal(PersistenceErrorCodes.CheckpointCorrupted, corruptRestore.ErrorCode);

        // Corrupt delta journal during recovery -> DeltaLogCorrupted!
        delta.ReplaceRawBytesForTesting([0, 0, 0, 0, 0, 0, 0, 0]);
        var badDeltaRec = await fallbackMgr.RecoverAfterPowerLossAsync(1).ConfigureAwait(true);
        Assert.False(badDeltaRec.Succeeded);
        Assert.Equal(PersistenceErrorCodes.DeltaLogCorrupted, badDeltaRec.ErrorCode);
        delta.ReplaceRawBytesForTesting([]);

        // Forked compartment recovery -> ForkConflict!
        var forkRootA = HermjollObject.CreateSignedRoot(c1s1.Value.CheckpointHash, [c1s2.Value.SignedRootHash], seqEpoch: 3, clockTicks: 900, signer, namespaceTag: 1);
        var forkRootB = HermjollObject.CreateSignedRoot(c1s1.Value.CheckpointHash, [c1s2.Value.SignedRootHash], seqEpoch: 3, clockTicks: 901, signer, namespaceTag: 1);
        Assert.True(store.CommitSignedRoot(1, forkRootA).Succeeded);
        Assert.Equal(PersistenceErrorCodes.ForkConflict, store.CommitSignedRoot(1, forkRootB).ErrorCode);

        var forkRec = await fallbackMgr.RecoverAfterPowerLossAsync(1).ConfigureAwait(true);
        Assert.False(forkRec.Succeeded);
        Assert.Equal(PersistenceErrorCodes.ForkConflict, forkRec.ErrorCode);
    }
}
