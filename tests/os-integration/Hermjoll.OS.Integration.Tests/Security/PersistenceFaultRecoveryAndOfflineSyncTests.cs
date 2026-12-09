using System.Text;
using Hermjoll.Network.CacheEngine.Cache;
using Hermjoll.Network.CacheEngine.Store;
using Hermjoll.OS.Integration.Tests.Cluster;
using Hermjoll.OS.Microkernel.Capabilities;
using Hermjoll.OS.Microkernel.Isolation;
using Hermjoll.OS.Persistence.Checkpoints;
using Hermjoll.OS.Persistence.ChipMem;
using Laeradr.Isa.Model;
using Laeradr.Peripherals.Audio.Core;
using Laeradr.Peripherals.Audio.Mixer;
using Laeradr.Peripherals.Bus;
using Laeradr.Simulator.Observability;
using Laeradr.Simulator.Tile;
using Xunit;

namespace Hermjoll.OS.Integration.Tests.Security;

public sealed class PersistenceFaultRecoveryAndOfflineSyncTests
{
    private const string StatefulWorkerSource = """
        func Main yields i32
            ret 7 * 9
        end
        """;

    private sealed class PowerCutPersistenceInjector : IPersistenceFaultInjector
    {
        public PowerCutPhase CutPhase { get; set; } = PowerCutPhase.None;

        public uint InjectT0SramPressure(uint configuredMaxNodeSlots) => configuredMaxNodeSlots;

        public bool InjectT2BitFlip(ContentHash objectHash) => false;

        public bool InjectPowerCut(PowerCutPhase phase) => CutPhase != PowerCutPhase.None && phase == CutPhase;
    }

    private sealed class AudioDisconnectFaultInjector : IFaultInjector
    {
        public bool FailAudioSubmit { get; set; }

        public bool PowerOffAudioTile { get; set; }

        public bool ShouldDropFrame(ushort sourceTileId, ushort targetTileId, ulong messageSequence) => false;

        public bool ShouldReorderFrame(ushort sourceTileId, ushort targetTileId, ulong messageSequence) => false;

        public int GetIoDelaySteps(ushort edgeTileId, ulong requestSequence) => 0;

        public bool ShouldFailIo(ushort edgeTileId, ulong requestSequence, out ushort errorCode)
        {
            if (FailAudioSubmit)
            {
                errorCode = HardwareErrorCodes.DeviceDisconnected;
                return true;
            }

            errorCode = 0;
            return false;
        }

        public bool IsTilePoweredOff(ushort tileId, ulong globalStep) => PowerOffAudioTile && tileId == 0;
    }

    [Fact]
    public async Task SuddenPowerLoss_ColdRestart_RestoresCommittedHchkAndHdlt_AndDiscardsTornWrites()
    {
        var faultInjector = new PowerCutPersistenceInjector();
        using var cluster = new VirtualOsCluster(
            nodeCount: 1,
            customizeNode: (_, opts) => opts with
            {
                UseDiskBacking = true,
                PersistenceFaultInjector = faultInjector,
            });

        var node = cluster[0];
        var (codeHash, entryIdx, _) = node.CompileAndStoreVerdandi(StatefulWorkerSource);
        var budget = new BudgetSlice(8_192, 2_048, 256 * 1024, 4, 32, PriorityClass.Interactive, TilePlacement.AutoSpread);
        var sp = node.Microkernel.SpawnCompartment(new SpawnRequest(
            CompartmentManager.RootCompartmentId, codeHash, entryIdx, budget, RestartPolicy.OneForOne, [], "DurableApp")).Value!;
        Assert.True(node.Microkernel.TryGetCompartment(sp.CompartmentId, out var comp));

        var compId = comp!.Id;
        var storageKey = node.Persistence.RegisterMicrokernelCompartment(comp, sp.ControlCap, encryptRegions: true);
        var imgHot = MultiNodeOsClusterTests.CreateTestRegionImage(regionId: 1, seed: 101, slotCount: 6);
        var imgCold = MultiNodeOsClusterTests.CreateTestRegionImage(regionId: 2, seed: 202, slotCount: 6);
        Assert.True(node.Pager.RegisterRegion(compId, 1, 0, 6, PinClass.HotChip, isResidentT0: true, isDirty: true, liveImage: imgHot).Succeeded);
        Assert.True(node.Pager.RegisterRegion(compId, 2, 0, 6, PinClass.DurableDisk, isResidentT0: true, isDirty: true, liveImage: imgCold).Succeeded);

        // Commit checkpoint #1 durably to disk ("HCHK" + "HSRJ").
        var chk1 = await node.Persistence.TriggerCheckpointAsync(compId);
        Assert.True(chk1.Succeeded);

        // Append 2 committed HDLT delta records after checkpoint #1.
        var mc1 = new MergeChoice(ActorId: 10, Sequence: 1, SenderId: 1, MessageHash: ContentHash.ComputeSha256("m1"u8));
        var io1 = new IoReply(EdgeTileId: 0, RequestSequence: 1, PayloadBytes: Encoding.UTF8.GetBytes("reply-1"), Succeeded: true, ErrorCode: 0);
        Assert.True(node.DeltaJournal.AppendMergeChoice(compId, mc1).Succeeded);
        Assert.True(node.DeltaJournal.AppendIoReply(compId, io1).Succeeded);

        // Simulate abrupt power cut mid-HDLT append (leaves torn trailing bytes on disk!)
        faultInjector.CutPhase = PowerCutPhase.DeltaJournalAppend;
        var tornAppend = node.DeltaJournal.AppendMergeChoice(
            compId,
            new MergeChoice(ActorId: 10, Sequence: 2, SenderId: 1, MessageHash: ContentHash.ComputeSha256("torn"u8)));
        Assert.False(tornAppend.Succeeded);
        Assert.Equal(PersistenceErrorCodes.DeltaLogCorrupted, tornAppend.ErrorCode);

        // Also simulate an uncommitted Phase-2 checkpoint crash (dirty mutation + torn HSRJ tail -> must be discarded!).
        var imgUncommitted = MultiNodeOsClusterTests.CreateTestRegionImage(regionId: 1, seed: 999, slotCount: 6);
        node.Pager.MarkDirty(compId, 1, imgUncommitted);
        faultInjector.CutPhase = PowerCutPhase.Phase2SignedRootCommit;
        var failedChk2 = await node.Persistence.TriggerCheckpointAsync(compId);
        Assert.False(failedChk2.Succeeded);

        // COLD RESTART on the exact same disk directory!
        var restarted = node.ColdRestart();
        cluster.ReplaceNode(0, restarted);

        // Re-register the compartment on the fresh cold-booted HermjollOS instance and run power-loss recovery!
        restarted.Persistence.RegisterCompartment(new PersistentCompartmentConfig(
            CompartmentId: compId,
            CodeBundleHash: codeHash,
            MaxNodeSlots: 2_048,
            StorageKey: storageKey,
            Signer: restarted.FlipIdentity,
            EncryptRegions: true));

        var recovery = await restarted.Persistence.RecoverAfterPowerLossAsync(
            compId,
            requireCodeBundleInStore: true);
        Assert.True(recovery.Succeeded);
        var rec = recovery.Value!;

        // Exact committed checkpoint #1 restored, torn HSRJ & HDLT tails truncated cleanly, 2 valid HDLT deltas replayed!
        Assert.Equal(chk1.Value!.CheckpointHash, rec.RecoveredCheckpointHash);
        Assert.Equal(chk1.Value.SignedRootHash, rec.RecoveredSignedRootHash);
        Assert.Equal(1, rec.RestoredHotChipRegionCount);
        Assert.Equal(1, rec.DemandPagedColdRegionCount);
        Assert.True(rec.TornDeltaTailBytesTruncated > 0);
        Assert.Equal(2, rec.ReplayedDeltaRecords.Length);
        Assert.True(rec.ReplayPlayer.TryGetMergeChoice(10, 1, out var replayedMc));
        Assert.Equal(mc1.MessageHash, replayedMc.MessageHash);
        Assert.True(rec.ReplayPlayer.TryGetIoReply(0, 1, out var replayedIo));
        Assert.Equal("reply-1", Encoding.UTF8.GetString(replayedIo.PayloadBytes.Span));

        // Verify hot region 1 has committed seed=101 (NOT uncommitted seed=999!) and cold region 2 demand-pages cleanly!
        var hotImg = restarted.Pager.CaptureRegionImageForCheckpoint(compId, 1);
        Assert.True(hotImg.Succeeded);
        Assert.Equal(101UL, hotImg.Value!.Interactions);

        Assert.True(restarted.Pager.TryGetEntry(compId, 2, out var coldEntry));
        Assert.False(coldEntry!.IsResidentT0);
        var coldLoaded = await restarted.Persistence.HandleRegionFaultAsync(compId, 2, coldEntry.LastCommittedHash, coldEntry.ReadCap);
        Assert.True(coldLoaded.Succeeded);
        Assert.Equal(202UL, coldLoaded.Value!.Interactions);
    }

    [Fact]
    public async Task CorruptedT2DiskBlock_BitFlip_SelfHealsAutomaticallyFromIntactT3Peer()
    {
        using var cluster = new VirtualOsCluster(
            nodeCount: 2,
            customizeNode: (idx, opts) => idx == 0 ? opts with { UseDiskBacking = true } : opts);
        var sessions = await cluster.ConnectFullMeshAsync();
        var localNode = cluster[0];
        var peerNode = cluster[1];

        var (codeHash, entryIdx, _) = localNode.CompileAndStoreVerdandi(StatefulWorkerSource);
        var budget = new BudgetSlice(8_192, 2_048, 256 * 1024, 4, 16, PriorityClass.Interactive, TilePlacement.AutoSpread);
        var sp = localNode.Microkernel.SpawnCompartment(new SpawnRequest(
            CompartmentManager.RootCompartmentId, codeHash, entryIdx, budget, RestartPolicy.OneForOne, [], "SelfHealApp")).Value!;
        Assert.True(localNode.Microkernel.TryGetCompartment(sp.CompartmentId, out var comp));

        localNode.Persistence.RegisterMicrokernelCompartment(comp!, sp.ControlCap, encryptRegions: true);
        var regionImg = MultiNodeOsClusterTests.CreateTestRegionImage(regionId: 1, seed: 5150, slotCount: 8);
        Assert.True(localNode.Pager.RegisterRegion(comp!.Id, 1, 0, 8, PinClass.ReplicatedNet, isResidentT0: true, isDirty: true, liveImage: regionImg, targetReplicationFactor: 2).Succeeded);

        // Commit & replicate encrypted region block to T3 peer over VirtualSwitchBackend.
        var chkRes = await cluster.RunWithDrainAsync(
            localNode.Persistence.TriggerCheckpointAsync(comp.Id, replicateToT3: true, replicationPeers: [sessions[0][1]]));
        Assert.True(chkRes.Succeeded);
        Assert.True(localNode.Pager.TryGetEntry(comp.Id, 1, out var regEntry));
        var cipherHash = regEntry!.LastCommittedHash;
        var readCap = regEntry.ReadCap;
        Assert.True(readCap.HasValue);
        Assert.True(peerNode.T2Store.Contains(cipherHash));

        // Evict region from T0 and invalidate T1 so the next fault MUST hit T2 local disk!
        Assert.True(localNode.Pager.SpillRegionFromT0(comp.Id, 1).Succeeded);
        localNode.Pager.InvalidateT1(cipherHash);
        localNode.RegionStore.CacheEngine.T1Cache.Remove(cipherHash);

        // Flip a real byte in the on-disk T2 file on localNode!
        var diskPath = localNode.DiskStore!.GetObjectPath(cipherHash);
        var bytesOnDisk = await File.ReadAllBytesAsync(diskPath);
        bytesOnDisk[^1] ^= 0x80;
        await File.WriteAllBytesAsync(diskPath, bytesOnDisk);

        // Demand-fault on localNode detects the T2 bit-flip, fetches intact replica from peerNode over FLIP,
        // heals T2 disk, and returns the exact verified RegionImage!
        var healedTask = localNode.Persistence.HandleRegionFaultAsync(
            comp.Id,
            regionId: 1,
            cipherHash,
            readCap,
            bypassT1Cache: true);
        var healed = await cluster.RunWithDrainAsync(healedTask);

        Assert.True(healed.Succeeded);
        Assert.Equal(5150UL, healed.Value!.Interactions);
        Assert.Equal(1L, localNode.RegionStore.T2CorruptionDetectedCount);
        Assert.Equal(1L, localNode.RegionStore.T2SelfHealCount);

        // Subsequent CacheOnly read succeeds from the now-healed T2 disk!
        var localVerify = await localNode.RegionStore.ReadRegionImageAsync(cipherHash, readCap, FreshnessMode.CacheOnly);
        Assert.True(localVerify.Succeeded);
        Assert.Equal(5150UL, localVerify.Value!.Interactions);
    }

    [Fact]
    public async Task NetworkPartition_OfflineWrites_ForkConflict_DeterministicMerge_AndNonDestructiveUndo()
    {
        var sharedSigner = SigningKeyPair.Generate(SigAlg.Ed25519);
        var sharedStorageKey = new byte[ReadCap.KeyByteLength];
        sharedStorageKey[0] = 0x3C;
        sharedStorageKey[31] = 0xA5;

        using var cluster = new VirtualOsCluster(nodeCount: 2);
        var sessions = await cluster.ConnectFullMeshAsync();
        var nodeA = cluster[0];
        var nodeB = cluster[1];

        const ulong sharedCompId = 42;
        const uint sharedNsTag = 0x4242_0001u;
        nodeA.Persistence.RegisterCompartment(new PersistentCompartmentConfig(sharedCompId, ContentHash.Zero, 1024, StorageKey: sharedStorageKey, Signer: sharedSigner, NamespaceTag: sharedNsTag, EncryptRegions: true));
        nodeB.Persistence.RegisterCompartment(new PersistentCompartmentConfig(sharedCompId, ContentHash.Zero, 1024, StorageKey: sharedStorageKey, Signer: sharedSigner, NamespaceTag: sharedNsTag, EncryptRegions: true));

        // Common ancestor checkpoint S1 committed on Node A and synced to Node B before partition.
        var baseImg = MultiNodeOsClusterTests.CreateTestRegionImage(0, seed: 100, slotCount: 6);
        Assert.True(nodeA.Pager.RegisterRegion(sharedCompId, 0, 0, 6, PinClass.HotChip, isResidentT0: true, isDirty: true, liveImage: baseImg).Succeeded);
        var s1 = await cluster.RunWithDrainAsync(
            nodeA.Persistence.TriggerCheckpointAsync(sharedCompId, replicateToT3: true, replicationPeers: [sessions[0][1]]));
        Assert.True(s1.Succeeded);
        Assert.True(nodeA.T2Store.TryGet(s1.Value!.SignedRootHash, out var s1Root));
        Assert.True(nodeB.Persistence.IngestRemoteSignedRoot(sharedCompId, s1Root!).Succeeded);

        // Hydrate Node B's live pager from S1 before partitioning.
        Assert.True(nodeB.Pager.RegisterRegion(sharedCompId, 0, 0, 6, PinClass.HotChip, isResidentT0: true, isDirty: false, liveImage: baseImg).Succeeded);

        // PARTITION the cluster via VirtualSwitchBackend link drop!
        cluster.Partition([0], [1]);

        // Independent concurrent offline edits on BOTH sides of the partition!
        var imgA = MultiNodeOsClusterTests.CreateTestRegionImage(0, seed: 200, slotCount: 6);
        nodeA.Pager.MarkDirty(sharedCompId, 0, imgA);
        var s2A = await nodeA.Persistence.TriggerCheckpointAsync(sharedCompId);
        Assert.True(s2A.Succeeded);

        var imgB = MultiNodeOsClusterTests.CreateTestRegionImage(0, seed: 300, slotCount: 6);
        nodeB.Pager.MarkDirty(sharedCompId, 0, imgB);
        var s2B = await nodeB.Persistence.TriggerCheckpointAsync(sharedCompId);
        Assert.True(s2B.Succeeded);
        Assert.NotEqual(s2A.Value!.SignedRootHash, s2B.Value!.SignedRootHash);

        // Pin S2A for Undo test later.
        Assert.True(nodeA.Persistence.PinForUndo(sharedCompId, s2A.Value.CheckpointHash).Succeeded);

        // HEAL the network partition!
        cluster.Heal();

        // Push Node B's concurrent SignedRoot & checkpoint DAG blocks to Node A over healed VirtualSwitchBackend.
        Assert.True(nodeB.T2Store.TryGet(s2B.Value.SignedRootHash, out var s2BRoot));
        var pushRootRes = await cluster.RunWithDrainAsync(nodeB.FlipNode.PushBlockAsync(sessions[1][0], s2BRoot!));
        Assert.Equal(QuotaDecisionKind.Allow, pushRootRes.Decision);

        // Ingesting Node B's concurrent head MUST detect ForkConflict without silently overwriting either head!
        var ingestFork = nodeA.Persistence.IngestRemoteSignedRoot(sharedCompId, s2BRoot!);
        Assert.False(ingestFork.Succeeded);
        Assert.Equal(PersistenceErrorCodes.ForkConflict, ingestFork.ErrorCode);

        var frontier = nodeA.Persistence.GetCausalFrontier(sharedCompId);
        Assert.NotNull(frontier);
        Assert.True(frontier!.IsForked);
        Assert.Equal(2, frontier.Heads.Count);

        // Deterministic merge resolution: create merged state (seed 200 + 300 = 500) as a valid checkpoint DAG,
        // and collapse ForkSet cleanly back to 1 canonical multi-parent head!
        var mergedImg = MultiNodeOsClusterTests.CreateTestRegionImage(0, seed: 500, slotCount: 6);
        var mergedWrite = nodeA.RegionStore.WriteRegionImage(sharedCompId, mergedImg, encrypt: true);
        Assert.True(mergedWrite.Succeeded);

        var mergedRegRec = new PersistedRegionRecord(0, 0, PinClass.HotChip, 6, 1, mergedWrite.Value.Hash, mergedWrite.Value.ReadCap);
        var encRegTbl = nodeA.RegionStore.StoreEncryptedObject(sharedCompId, HermjollObject.CreateRawLeaf(CheckpointSnapshot.EncodeRegionTable([mergedRegRec]))).Value;
        var encCapTbl = nodeA.RegionStore.StoreEncryptedObject(sharedCompId, HermjollObject.CreateRawLeaf(CheckpointSnapshot.EncodeCapTable([]))).Value;
        var wrapper = HermjollObject.CreateStructNode([encRegTbl.CiphertextHash, mergedWrite.Value.Hash], []);
        Assert.True(nodeA.RegionStore.StorePlaintextObject(sharedCompId, wrapper).Succeeded);

        var mergeSeq = frontier.MaxSeqEpoch + 1;
        var sealedBag = CheckpointSnapshot.SealTableReadCaps(sharedStorageKey, sharedCompId, mergeSeq, encRegTbl.ReadCap, encCapTbl.ReadCap);
        var mergeSnap = new CheckpointSnapshot(
            CheckpointSnapshot.CurrentVersion,
            CheckpointFlags.IsEncryptedReadCap,
            sharedCompId,
            mergeSeq,
            nodeA.Bus.Clock.CurrentTicks,
            s2A.Value.CheckpointHash,
            ContentHash.Zero,
            wrapper.Hash,
            encCapTbl.CiphertextHash,
            DeltaLogAnchorSeq: 0,
            RegionCount: 1,
            DirtyRegionCount: 1,
            SealedKeyBag: sealedBag);
        var mergeChkObj = HermjollObject.CreateStructNode([wrapper.Hash, encCapTbl.CiphertextHash], mergeSnap.EncodePayload());
        Assert.True(nodeA.RegionStore.StorePlaintextObject(sharedCompId, mergeChkObj).Succeeded);

        var resolved = await nodeA.Persistence.ResolveForkMergeAsync(sharedCompId, mergeChkObj.Hash);
        Assert.True(resolved.Succeeded);
        var resolvedFrontier = nodeA.Persistence.GetCausalFrontier(sharedCompId);
        Assert.False(resolvedFrontier!.IsForked);
        Assert.Single(resolvedFrontier.Heads);
        Assert.Equal(500UL, nodeA.Pager.CaptureRegionImageForCheckpoint(sharedCompId, 0).Value!.Interactions);

        // Non-destructive Undo: restore back to S2A (seed 200) -> commits a NEW causal revision S4, then Undo-of-Undo back to Merge (seed 500)!
        var undoToS2A = await nodeA.Persistence.RestoreCheckpointAsync(sharedCompId, s2A.Value.CheckpointHash);
        Assert.True(undoToS2A.Succeeded);
        Assert.Equal(200UL, nodeA.Pager.CaptureRegionImageForCheckpoint(sharedCompId, 0).Value!.Interactions);

        var undoOfUndo = await nodeA.Persistence.RestoreCheckpointAsync(sharedCompId, resolved.Value!.CheckpointHash);
        Assert.True(undoOfUndo.Succeeded);
        Assert.Equal(500UL, nodeA.Pager.CaptureRegionImageForCheckpoint(sharedCompId, 0).Value!.Interactions);

        var history = nodeA.Persistence.ListCheckpointHistory(sharedCompId, limit: 10);
        Assert.True(history.Succeeded);
        Assert.True(history.Value!.Count >= 3);
    }

    [Fact]
    public void AudioDspHotUnplug_AndFaultInjectorPowerLoss_AbortInFlightPromisesFailClosed_WithoutCrashingMicrokernel()
    {
        var faultInjector = new AudioDisconnectFaultInjector();
        using var cluster = new VirtualOsCluster(
            nodeCount: 1,
            customizeNode: (_, opts) => opts with { ChipFaultInjector = faultInjector });
        var node = cluster[0];

        // Spawn an unrelated healthy compartment to prove Audio DSP disconnect never crashes the microkernel or siblings!
        var (codeHash, entryIdx, _) = node.CompileAndStoreVerdandi(StatefulWorkerSource);
        var spHealthy = node.Microkernel.SpawnCompartment(new SpawnRequest(
            CompartmentManager.RootCompartmentId,
            codeHash,
            entryIdx,
            new BudgetSlice(8_192, 2_048, 128 * 1024, 4, 16, PriorityClass.Interactive, TilePlacement.AutoSpread),
            RestartPolicy.OneForOne,
            [],
            "HealthySibling")).Value!;

        var (_, _, _, _, capA, _, tapCap) = MultiNodeOsClusterTests.SetupMultiStreamAudioGraph(node);
        const uint frames = AudioDspConstants.DefaultQuantumFrames;
        Assert.True(BufferCap.TryReadFrom(capA.AllocAudioBuffer(frames, 2, SampleFormat.Float32Planar).PayloadBytes.Span, out var inBuf));
        Assert.True(BufferCap.TryReadFrom(tapCap.AllocAudioBuffer(frames, 2, SampleFormat.Float32Planar).PayloadBytes.Span, out var tapBuf));

        // Submit in-flight playback & tap buffers (promises pending until quantum tick).
        var subIn = capA.SubmitInputBuffer(inBuf, frames, 2, SampleFormat.Float32Planar);
        var subTap = tapCap.PostTapBuffer(tapBuf, frames, 2, SampleFormat.Float32Planar);
        Assert.True(subIn.Succeeded && subTap.Succeeded);
        Assert.True(node.AudioDsp.TryGetBufferPromise(subIn.ScalarResult, out var inPromise));
        Assert.True(node.AudioDsp.TryGetBufferPromise(subTap.ScalarResult, out var tapPromise));
        Assert.False(inPromise!.IsCompleted);
        Assert.False(tapPromise!.IsCompleted);

        // 1. Trigger IFaultInjector I/O disconnect failure on a fresh submission before hot-unplug.
        Assert.True(BufferCap.TryReadFrom(capA.AllocAudioBuffer(frames, 2, SampleFormat.Float32Planar).PayloadBytes.Span, out var extraBuf));
        faultInjector.FailAudioSubmit = true;
        var injectedFail = capA.SubmitInputBuffer(extraBuf, frames, 2, SampleFormat.Float32Planar);
        Assert.False(injectedFail.Succeeded);
        Assert.Equal(HardwareErrorCodes.DeviceDisconnected, injectedFail.ErrorCode);
        faultInjector.FailAudioSubmit = false;

        // 2. Simulate Audio DSP hot-unplug / power-loss mid-stream!
        faultInjector.PowerOffAudioTile = true;
        Assert.True(node.DetachAudioDsp(HardwareErrorCodes.DeviceDisconnected));

        // Both in-flight BufferCap promises MUST abort fail-closed with ERR(DeviceDisconnected)!
        Assert.True(inPromise.IsCompleted);
        Assert.False(inPromise.Succeeded);
        Assert.Equal(HardwareErrorCodes.DeviceDisconnected, inPromise.ErrorCode);
        Assert.True(tapPromise.IsCompleted);
        Assert.False(tapPromise.Succeeded);
        Assert.Equal(HardwareErrorCodes.DeviceDisconnected, tapPromise.ErrorCode);
        Assert.Equal(0, node.AudioDsp.InFlightPromiseCount);

        // Further audio submissions fail closed cleanly.
        Assert.False(capA.IsLive);
        Assert.False(tapCap.IsLive);
        Assert.Equal(HardwareErrorCodes.Revoked, capA.SubmitInputBuffer(extraBuf, frames, 2, SampleFormat.Float32Planar).ErrorCode);

        // Microkernel and healthy sibling compartment continue executing completely unaffected!
        Assert.True(node.Microkernel.TryGetCompartment(spHealthy.CompartmentId, out var healthyComp));
        for (var e = 0; e < 16 && healthyComp!.HasRunnableWork; e++)
        {
            node.Microkernel.RunSchedulingEpoch();
        }

        Assert.Equal(CompartmentState.Running, healthyComp!.State);
        Assert.Equal(63, healthyComp.LastNormalForm!.AsI32());
    }
}
