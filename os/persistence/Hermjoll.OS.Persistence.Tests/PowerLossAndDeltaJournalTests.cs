using System.Buffers.Binary;
using System.Text;
using Hermjoll.Network.CacheEngine.Cache;
using Hermjoll.Network.CacheEngine.Store;
using Hermjoll.Network.CacheEngine.Transport;
using Hermjoll.OS.Microkernel.Capabilities;
using Hermjoll.OS.Persistence.Checkpoints;
using Hermjoll.OS.Persistence.ChipMem;
using Hermjoll.OS.Persistence.DiskNet;
using Laeradr.Isa.Model;
using Laeradr.Peripherals.Bus;
using Laeradr.Simulator.Observability;
using Laeradr.Simulator.Tile;
using Xunit;

namespace Hermjoll.OS.Persistence.Tests;

public sealed class PowerLossAndDeltaJournalTests
{
    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"hermjoll-powerloss-test-{Guid.NewGuid():N}");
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
    public void DeltaJournal_HDLT_RoundTrip_Threshold_Truncate_TornTail_And_TamperDetection()
    {
        var tempDir = CreateTempDir();
        try
        {
            var journalPath = Path.Combine(tempDir, "delta.hdlt");
            var faultInjector = new ScriptedPersistenceFaultInjector();
            var thresholdHits = 0;

            var journal = new DeltaJournal(journalPath, maxBytes: 150, faultInjector: faultInjector)
            {
                AutoCheckpointThresholdReached = (_, _) => thresholdHits++,
            };

            var msgHash1 = ContentHash.ComputeSha256("msg-1"u8);
            var mc1 = new MergeChoice(ActorId: 10, Sequence: 1, SenderId: 2, MessageHash: msgHash1);
            var io1 = new IoReply(EdgeTileId: 0, RequestSequence: 1, PayloadBytes: Encoding.UTF8.GetBytes("keystroke-A"), Succeeded: true, ErrorCode: 0);
            var inbound1 = new InFlightMessageRecord(SenderCompartmentId: 2, TargetCompartmentId: 1, Opcode: 0x20, ClockTicks: 100, Payload: Encoding.UTF8.GetBytes("hello"));

            var seq1 = journal.AppendMergeChoice(compartmentId: 1, mc1);
            var seq2 = journal.AppendIoReply(compartmentId: 1, io1);
            var seq3 = journal.AppendInboundMessage(compartmentId: 1, inbound1);
            var otherSeq = journal.AppendMergeChoice(compartmentId: 2, mc1);

            Assert.True(seq1.Succeeded && seq1.Value == 1UL);
            Assert.True(seq2.Succeeded && seq2.Value == 2UL);
            Assert.True(seq3.Succeeded && seq3.Value == 3UL);
            Assert.True(otherSeq.Succeeded && otherSeq.Value == 1UL);
            Assert.True(journal.ExceedsAutoCheckpointThreshold);
            Assert.True(thresholdHits >= 1);

            // Inject power cut mid-HDLT append -> writes torn trailing prefix!
            faultInjector.ArmPowerCut(PowerCutPhase.DeltaJournalAppend);
            var tornAppend = journal.AppendIoReply(compartmentId: 1, io1);
            Assert.False(tornAppend.Succeeded);
            Assert.Equal(PersistenceErrorCodes.DeltaLogCorrupted, tornAppend.ErrorCode);

            // Re-open fresh DeltaJournal from disk: torn tail MUST be ignored & truncated safely while all 3 prior valid records recover!
            var reopened = new DeltaJournal(journalPath, maxBytes: 150);
            var recovered = reopened.ReadAndRecover(compartmentIdFilter: 1, afterSeq: 0, truncateTornTail: true);
            Assert.True(recovered.Succeeded);
            Assert.True(recovered.Value!.TornTailBytesTruncated > 0);
            Assert.Equal(3, recovered.Value.Records.Length);
            Assert.Equal(3UL, recovered.Value.HighestLogSeq);
            Assert.True(recovered.Value.ReplayPlayer.TryGetMergeChoice(10, 1, out var replayedMc));
            Assert.Equal(msgHash1, replayedMc.MessageHash);
            Assert.True(recovered.Value.ReplayPlayer.TryGetIoReply(0, 1, out var replayedIo));
            Assert.Equal("keystroke-A", Encoding.UTF8.GetString(replayedIo.PayloadBytes.Span));

            // TruncateUpTo(2) removes seq 1 & 2 for compartment 1 while keeping seq 3 AND compartment 2's record!
            var truncRes = reopened.TruncateUpTo(compartmentId: 1, anchorSeq: 2);
            Assert.True(truncRes.Succeeded);
            Assert.Equal(2, truncRes.Value);

            var afterTrunc1 = reopened.ReadAndRecover(compartmentIdFilter: 1);
            Assert.True(afterTrunc1.Succeeded);
            Assert.Single(afterTrunc1.Value!.Records);
            Assert.Equal(3UL, afterTrunc1.Value.Records[0].LogSeq);

            var afterTrunc2 = reopened.ReadAndRecover(compartmentIdFilter: 2);
            Assert.True(afterTrunc2.Succeeded);
            Assert.Single(afterTrunc2.Value!.Records);

            // Negative controls: CRC32C bit-flip tampering -> ERR(DeltaLogCorrupted)!
            var rawValid = reopened.SnapshotRawBytes();
            var crcTampered = (byte[])rawValid.Clone();
            crcTampered[24] ^= 0x01;
            reopened.ReplaceRawBytesForTesting(crcTampered);
            var badCrc = reopened.ReadAndRecover();
            Assert.False(badCrc.Succeeded);
            Assert.Equal(PersistenceErrorCodes.DeltaLogCorrupted, badCrc.ErrorCode);

            // Bad magic -> ERR(DeltaLogCorrupted)!
            var badMagic = (byte[])rawValid.Clone();
            badMagic[4] = (byte)'X';
            reopened.ReplaceRawBytesForTesting(badMagic);
            Assert.Equal(PersistenceErrorCodes.DeltaLogCorrupted, reopened.ReadAndRecover().ErrorCode);

            // Non-monotonic log_seq regression -> ERR(DeltaLogCorrupted)!
            var inMem = new DeltaJournal();
            Assert.True(inMem.AppendMergeChoice(1, mc1, explicitLogSeq: 5).Succeeded);
            var regressedAppend = inMem.AppendMergeChoice(1, mc1, explicitLogSeq: 5);
            Assert.False(regressedAppend.Succeeded);
            Assert.Equal(PersistenceErrorCodes.DeltaLogCorrupted, regressedAppend.ErrorCode);

            // Duplicate valid record bytes directly to simulate regressed seq on disk.
            var singleRecord = inMem.SnapshotRawBytes();
            var doubled = new byte[singleRecord.Length * 2];
            singleRecord.CopyTo(doubled, 0);
            singleRecord.CopyTo(doubled, singleRecord.Length);
            inMem.ReplaceRawBytesForTesting(doubled);
            var seqCheck = inMem.ReadAndRecover();
            Assert.False(seqCheck.Succeeded);
            Assert.Equal(PersistenceErrorCodes.DeltaLogCorrupted, seqCheck.ErrorCode);

            // Truncating mid-record manually on valid buffer -> torn tail safely truncated!
            inMem.ReplaceRawBytesForTesting(singleRecord.AsSpan(0, singleRecord.Length - 5));
            var manualTorn = inMem.ReadAndRecover();
            Assert.True(manualTorn.Succeeded);
            Assert.Empty(manualTorn.Value!.Records);
            Assert.Equal(singleRecord.Length - 5, manualTorn.Value.TornTailBytesTruncated);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task PowerLoss_AllPhases_Phase1_Phase2_DeltaReplay_And_OsCapRebinding()
    {
        var tempDir = CreateTempDir();
        try
        {
            var objectsDir = Path.Combine(tempDir, "t2-objects");
            var pinJournal = Path.Combine(tempDir, "pins.journal");
            var rootJournal = Path.Combine(tempDir, "roots.journal");
            var deltaPath = Path.Combine(tempDir, "delta.hdlt");

            var signer = SigningKeyPair.Generate(SigAlg.Ed25519);
            var faultInjector = new ScriptedPersistenceFaultInjector();

            var disk1 = new DiskContentStore(objectsDir);
            var store1 = new TieredRegionStore(
                disk1,
                pinSet: new PinSet(pinJournal),
                faultInjector: faultInjector,
                signedRootJournalPath: rootJournal);
            var pager1 = new ChipMemPager(faultInjector: faultInjector);
            var delta1 = new DeltaJournal(deltaPath, faultInjector: faultInjector);
            var mgr1 = new PersistenceManager(pager1, store1, delta1, signer);

            const ulong compId = 55;
            var storageKey = mgr1.RegisterCompartment(new PersistentCompartmentConfig(
                compId,
                ContentHash.Zero,
                MaxNodeSlots: 256,
                Signer: signer,
                EncryptRegions: true));

            // Track 4 capability kinds: ReadCap, CapToken, LogicalService, and ephemeral HardwareCap (Device + Actor)!
            var dummyKey = new byte[ReadCap.KeyByteLength];
            dummyKey[0] = 0xAA;
            var sampleReadCap = ReadCap.FromKeyBytes(ContentHash.ComputeSha256("doc"u8), dummyKey, CipherId.ChaCha20Poly1305, KeyMode.Random);
            var tokenIssuer = SigningKeyPair.Generate(SigAlg.Ed25519);
            var capToken = CapToken.IssueRoot(
                tokenIssuer,
                FlipAddr.Derive(SigAlg.Ed25519, tokenIssuer.PublicKey.Span),
                CapPermissions.Send | CapPermissions.Read,
                revocationEpoch: 1,
                notAfterTicks: 100_000,
                tokenNonce: 7,
                OsResourceKind.StorageScope,
                CapTokenFlags.Delegatable,
                CapToken.ComputeKeyHash(tokenIssuer)).Value!;

            Assert.True(mgr1.TrackCapability(compId, OsCap.FromReadCap(sampleReadCap, "doc-readcap")).Succeeded);
            Assert.True(mgr1.TrackCapability(compId, OsCap.FromToken(capToken, "remote-token")).Succeeded);
            Assert.True(mgr1.TrackCapability(compId, OsCap.FromHardware(new CapabilityToken(999, 1, CapPermissions.Send | CapPermissions.Read), OsResourceKind.Clock, "sys-clock"), logicalServiceName: "Clock").Succeeded);
            Assert.True(mgr1.TrackCapability(compId, OsCap.FromHardware(new CapabilityToken(777, 1, CapPermissions.Send | CapPermissions.Write), OsResourceKind.DisplaySurface, "ephemeral-display")).Succeeded);
            Assert.True(mgr1.TrackCapability(compId, OsCap.FromHardware(new CapabilityToken(888, 1, CapPermissions.Send), OsResourceKind.Actor, "ephemeral-actor")).Succeeded);

            // Register 1 HotChip region and 1 cold DurableDisk region.
            var hotImg = ChipMemPagingTests.CreateTestRegionImage(0, slotCount: 4, chunkText: "hot-v1");
            var coldImg = ChipMemPagingTests.CreateTestRegionImage(1, slotCount: 4, chunkText: "cold-v1");
            pager1.RegisterRegion(compId, 0, 0, 4, PinClass.HotChip, isResidentT0: true, isDirty: true, liveImage: hotImg);
            pager1.RegisterRegion(compId, 1, 0, 4, PinClass.DurableDisk, isResidentT0: true, isDirty: true, liveImage: coldImg);

            // Commit healthy checkpoint S1!
            var s1 = await mgr1.TriggerCheckpointAsync(compId).ConfigureAwait(true);
            Assert.True(s1.Succeeded);
            Assert.Equal(1UL, s1.Value!.CheckpointSeq);

            // Record post-S1 non-deterministic events in HDLT delta journal.
            var postMc = new MergeChoice(ActorId: 42, Sequence: 1, SenderId: 9, MessageHash: ContentHash.ComputeSha256("post-s1-msg"u8));
            var postIo = new IoReply(EdgeTileId: 0, RequestSequence: 7, PayloadBytes: Encoding.UTF8.GetBytes("user-keystroke-enter"), Succeeded: true);
            Assert.True(delta1.AppendMergeChoice(compId, postMc).Succeeded);
            Assert.True(delta1.AppendIoReply(compId, postIo).Succeeded);

            // --- POWER CUT 1: Mid-Phase 1 (RegionImage write) ---
            pager1.MarkDirty(compId, 0, ChipMemPagingTests.CreateTestRegionImage(0, slotCount: 4, chunkText: "hot-v2-aborted-p1"));
            faultInjector.ArmPowerCut(PowerCutPhase.Phase1RegionWrite);
            var p1Cut = await mgr1.TriggerCheckpointAsync(compId).ConfigureAwait(true);
            Assert.False(p1Cut.Succeeded);

            // --- POWER CUT 2: Mid-Phase 2 (SignedRoot journal append leaving torn tail!) ---
            faultInjector.ArmPowerCut(PowerCutPhase.Phase2SignedRootCommit);
            var p2Cut = await mgr1.TriggerCheckpointAsync(compId).ConfigureAwait(true);
            Assert.False(p2Cut.Succeeded);

            // --- POWER CUT 3: Mid-HDLT delta append leaving torn tail! ---
            faultInjector.ArmPowerCut(PowerCutPhase.DeltaJournalAppend);
            var p3Cut = delta1.AppendIoReply(compId, new IoReply(0, 8, Encoding.UTF8.GetBytes("uncommitted-partial")));
            Assert.False(p3Cut.Succeeded);

            // Simulate COMPLETE REBOOT: brand-new DiskContentStore, PinSet, TieredRegionStore, ChipMemPager, DeltaJournal, PersistenceManager!
            var diskReboot = new DiskContentStore(objectsDir);
            var storeReboot = new TieredRegionStore(
                diskReboot,
                pinSet: new PinSet(pinJournal),
                signedRootJournalPath: rootJournal);
            var pagerReboot = new ChipMemPager();
            var deltaReboot = new DeltaJournal(deltaPath);
            var mgrReboot = new PersistenceManager(pagerReboot, storeReboot, deltaReboot, signer);

            mgrReboot.RegisterCompartment(new PersistentCompartmentConfig(
                compId,
                ContentHash.Zero,
                MaxNodeSlots: 256,
                StorageKey: storageKey,
                Signer: signer,
                EncryptRegions: true));

            var recoveredCapTable = new CapabilityTable();
            var recovery = await mgrReboot.RecoverAfterPowerLossAsync(
                compId,
                targetCapabilityTable: recoveredCapTable,
                logicalServiceBinder: (svcName, resKind, perms) =>
                    svcName == "Clock"
                        ? OsCap.FromHardware(new CapabilityToken(1, 2, perms), resKind, "rebound-clock")
                        : null).ConfigureAwait(true);

            Assert.True(recovery.Succeeded);
            var rec = recovery.Value!;

            // Exact S1 recovered despite Phase-1, Phase-2, and HDLT power cuts!
            Assert.Equal(s1.Value.CheckpointHash, rec.RecoveredCheckpointHash);
            Assert.Equal(s1.Value.SignedRootHash, rec.RecoveredSignedRootHash);
            Assert.Equal(1, rec.RestoredHotChipRegionCount);
            Assert.Equal(1, rec.DemandPagedColdRegionCount);
            Assert.True(rec.TornDeltaTailBytesTruncated > 0);

            // HotChip region 0 is immediately resident in T0 with bit-identical S1 content; cold region 1 is demand-paged!
            Assert.True(pagerReboot.TryGetEntry(compId, 0, out var hotRec) && hotRec.IsResidentT0);
            Assert.True(pagerReboot.TryGetEntry(compId, 1, out var coldRec) && !coldRec.IsResidentT0);

            var hotCaptured = pagerReboot.CaptureRegionImageForCheckpoint(compId, 0);
            Assert.Equal("hot-v1", Encoding.UTF8.GetString(hotCaptured.Value!.ChunkPayloads[0].Data));

            // Demand-page cold region 1 transparently from T2!
            var faultCold = await mgrReboot.HandleRegionFaultAsync(compId, 1, coldRec!.LastCommittedHash, coldRec.ReadCap).ConfigureAwait(true);
            Assert.True(faultCold.Succeeded);
            Assert.Equal("cold-v1", Encoding.UTF8.GetString(faultCold.Value!.ChunkPayloads[0].Data));

            // Verify post-S1 HDLT (MergeChoice, IoReply) records replayed deterministically via ReplayPlayer!
            Assert.Equal(2, rec.ReplayedDeltaRecords.Length);
            Assert.True(rec.ReplayPlayer.TryGetMergeChoice(42, 1, out var gotMc));
            Assert.Equal(postMc.MessageHash, gotMc.MessageHash);
            Assert.True(rec.ReplayPlayer.TryGetIoReply(0, 7, out var gotIo));
            Assert.Equal("user-keystroke-enter", Encoding.UTF8.GetString(gotIo.PayloadBytes.Span));

            // Verify OsCap re-binding: ReadCap, CapToken, and Clock LogicalService rebound; ephemeral hardware caps fail cleanly!
            Assert.Equal(5, rec.CapabilityBindings.Length);
            Assert.True(rec.CapabilityBindings[0].Rebound && rec.CapabilityBindings[0].Kind == PersistedCapabilityKind.ReadCap);
            Assert.True(rec.CapabilityBindings[1].Rebound && rec.CapabilityBindings[1].Kind == PersistedCapabilityKind.CapToken);
            Assert.True(rec.CapabilityBindings[2].Rebound && rec.CapabilityBindings[2].Kind == PersistedCapabilityKind.LogicalService);
            Assert.False(rec.CapabilityBindings[3].Rebound);
            Assert.Equal(HardwareErrorCodes.DeviceDisconnected, rec.CapabilityBindings[3].ErrorCode);
            Assert.False(rec.CapabilityBindings[4].Rebound);
            Assert.Equal(CapErrorCodes.Revoked, rec.CapabilityBindings[4].ErrorCode);
            Assert.Equal(3, recoveredCapTable.LiveCount);

            // Phase-1/Phase-2 orphan blocks left on T2 disk from the power cuts are reclaimed harmlessly by RunGarbageCollect!
            var gc = mgrReboot.RunGarbageCollect();
            Assert.True(gc.Succeeded);
            Assert.True(gc.Value!.ReclaimedObjectCount > 0);
            Assert.True(storeReboot.VerifyCompleteDag(s1.Value.CheckpointHash, out _));
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }
}
