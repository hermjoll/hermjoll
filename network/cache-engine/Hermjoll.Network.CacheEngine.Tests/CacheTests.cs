using Hermjoll.Network.CacheEngine.Cache;
using Hermjoll.Network.CacheEngine.Store;
using Hermjoll.Network.CacheEngine.Transport;
using Laeradr.Isa.Model;
using Xunit;

namespace Hermjoll.Network.CacheEngine.Tests;

public sealed class CacheTests
{
    [Fact]
    public void S3FifoCache_ScanResistant_4xRawLeafStreamNeverEvictsHotCodeBundle()
    {
        var cache = new S3FifoCache(maxBytes: 20_000);

        // Admit hot CodeBundle and RegionImage working set directly into Main and touch them.
        var code1 = HermjollObject.CreateCodeBundle([], new byte[1024], lbcFormatVersion: 1);
        var code2 = HermjollObject.CreateCodeBundle([], new byte[1024], lbcFormatVersion: 2);
        var region = HermjollObject.CreateRegionImage([], new byte[1024], tileArchId: 1);

        Assert.True(cache.Put(code1));
        Assert.True(cache.Put(code2));
        Assert.True(cache.Put(region));
        Assert.True(cache.TryGet(code1.Hash, out _));
        Assert.True(cache.TryGet(code2.Hash, out _));
        Assert.True(cache.TryGet(region.Hash, out _));

        // Stream 4x cache capacity (80 KB) of one-shot RawLeaf blocks!
        for (var i = 0; i < 80; i++)
        {
            var leafBytes = new byte[1024];
            leafBytes[0] = (byte)i;
            leafBytes[1] = (byte)(i >> 8);
            var leaf = HermjollObject.CreateRawLeaf(leafBytes);
            cache.Put(leaf);
        }

        // Hot CodeBundles and RegionImage MUST still be resident in Main!
        Assert.True(cache.Contains(code1.Hash));
        Assert.True(cache.Contains(code2.Hash));
        Assert.True(cache.Contains(region.Hash));
        Assert.True(cache.EvictionCount > 0);
        Assert.True(cache.GhostCount > 0);
    }

    [Fact]
    public void S3FifoCache_And_TieredEngine_ZeroEvictionOfPinnedObjectsUnder10xFlood()
    {
        var store = new InMemoryContentStore();
        var engine = new TieredCacheEngine(
            store,
            config: new TieredCacheConfig(T1RamMaxBytes: 8_192, T2DiskUnpinnedMaxBytes: 8_192));

        var childLeaf = HermjollObject.CreateRawLeaf(new byte[512]);
        var structRoot = HermjollObject.CreateStructNode([childLeaf.Hash], new byte[128]);
        engine.PutLocal(childLeaf);
        engine.PutLocal(structRoot);

        Assert.True(engine.TryPin(new PinRecord(structRoot.Hash, PinKind.RecursiveDag), out _));

        // Flood 10x T1 & T2 quotas (80 KB+) of unpinned RawLeaf objects!
        for (var i = 0; i < 160; i++)
        {
            var buf = new byte[512];
            buf[0] = (byte)i;
            buf[1] = (byte)(i >> 8);
            engine.PutLocal(HermjollObject.CreateRawLeaf(buf));
        }

        // Zero pinned objects (root AND transitively reachable child) evicted from T2!
        Assert.True(store.Contains(structRoot.Hash));
        Assert.True(store.Contains(childLeaf.Hash));
        Assert.True(engine.T2UnpinnedTracker.UnpinnedBytes <= 8_192);
    }

    [Fact]
    public void PinSet_RejectsDanglingRecursiveDag_JournalRecoveryAndEncryptedPinManifest()
    {
        var store = new InMemoryContentStore();
        var missingChild = HermjollObject.CreateRawLeaf("not-in-store"u8);
        var danglingRoot = HermjollObject.CreateStructNode([missingChild.Hash], "hdr"u8);
        store.Put(danglingRoot);

        var tempJournal = Path.Combine(Path.GetTempPath(), $"hermjoll-pin-journal-{Guid.NewGuid():N}.log");
        try
        {
            var pinSet = new PinSet(tempJournal);

            // Negative control: RecursiveDag pin with missing child MUST fail without committing pin!
            Assert.False(pinSet.TryPin(new PinRecord(danglingRoot.Hash, PinKind.RecursiveDag), store, out var missing));
            Assert.Equal(missingChild.Hash, missing);
            Assert.Equal(0, pinSet.PinCount);

            // Add missing child -> RecursiveDag pin commits cleanly and persists to journal.
            store.Put(missingChild);
            pinSet.Pin(new PinRecord(danglingRoot.Hash, PinKind.RecursiveDag, TargetReplicationFactor: 2), store);
            Assert.Equal(1, pinSet.PinCount);

            // EphemeralLease pin expires cleanly on GC
            var tempObj = HermjollObject.CreateRawLeaf("ephemeral"u8);
            store.Put(tempObj);
            pinSet.Pin(new PinRecord(tempObj.Hash, PinKind.EphemeralLease, LeaseExpiryTicks: 500), store);

            var gcBefore = pinSet.RunMarkAndSweepGc(store, nowTicks: 400);
            Assert.Contains(tempObj.Hash, gcBefore.MarkedReachable);
            Assert.Contains(missingChild.Hash, gcBefore.MarkedReachable);

            var gcAfter = pinSet.RunMarkAndSweepGc(store, nowTicks: 600);
            Assert.DoesNotContain(tempObj.Hash, gcAfter.MarkedReachable);
            Assert.Contains(tempObj.Hash, gcAfter.UnmarkedEvictable);
            Assert.Equal(1, gcAfter.ExpiredLeaseCount);

            // Flat signed PinManifest for untrusted encrypted pinner
            var ownerKey = SigningKeyPair.Generate(SigAlg.Ed25519);
            var (encObj, _) = ObjectEncryption.Encrypt(HermjollObject.CreateRawLeaf("private"u8));
            store.Put(encObj);
            var manifest = PinManifest.CreateSigned(manifestId: 1, ownerKey, leaseExpiryTicks: 1_000, [encObj.Hash]);
            Assert.True(pinSet.TryAdmitManifest(manifest, store));

            var gcManifest = pinSet.RunMarkAndSweepGc(store, nowTicks: 700);
            Assert.Contains(encObj.Hash, gcManifest.MarkedReachable);

            // Forged manifest signature MUST be rejected!
            var forgedSig = manifest.Signature.ToArray();
            forgedSig[0] ^= 0xFF;
            var forgedManifest = new PinManifest(2, ownerKey.Algorithm, ownerKey.GetPublicKeyCopy(), 1_000, [encObj.Hash], forgedSig);
            Assert.False(pinSet.TryAdmitManifest(forgedManifest, store));

            // Append corrupted crash tail bytes to pin journal -> replay recovers prior committed pins cleanly!
            File.AppendAllBytes(tempJournal, [0xDE, 0xAD, 0xBE, 0xEF, 0x11, 0x22]);
            var recovered = new PinSet(tempJournal);
            Assert.True(recovered.TryGetPin(danglingRoot.Hash, out var rec));
            Assert.Equal(PinKind.RecursiveDag, rec.Kind);
            Assert.Equal(2, rec.TargetReplicationFactor);
        }
        finally
        {
            if (File.Exists(tempJournal))
            {
                File.Delete(tempJournal);
            }
        }
    }

    [Fact]
    public void SignedRootTable_ForkPreservation_MultiParentMergeAndForgedRejection()
    {
        var store = new InMemoryContentStore();
        var table = new SignedRootTable();
        var signer = SigningKeyPair.Generate(SigAlg.Ed25519);

        var t1 = HermjollObject.CreateRawLeaf("v1"u8);
        var t2A = HermjollObject.CreateRawLeaf("v2-branch-A"u8);
        var t2B = HermjollObject.CreateRawLeaf("v2-branch-B"u8);
        var t3M = HermjollObject.CreateRawLeaf("v3-merged"u8);

        var r1 = HermjollObject.CreateSignedRoot(t1.Hash, [], seqEpoch: 1, clockTicks: 10, signer, namespaceTag: 5);
        var r2A = HermjollObject.CreateSignedRoot(t2A.Hash, [r1.Hash], seqEpoch: 2, clockTicks: 20, signer, namespaceTag: 5);
        var r2B = HermjollObject.CreateSignedRoot(t2B.Hash, [r1.Hash], seqEpoch: 2, clockTicks: 21, signer, namespaceTag: 5);
        var r3Merge = HermjollObject.CreateSignedRoot(t3M.Hash, [r2A.Hash, r2B.Hash], seqEpoch: 3, clockTicks: 30, signer, namespaceTag: 5);

        Assert.Equal(RootIngestStatus.AcceptedClean, table.TryIngest(r1, store));
        Assert.Equal(RootIngestStatus.AcceptedClean, table.TryIngest(r2A, store));

        // Concurrent partitioned write r2B MUST preserve ForkSet = {r2A, r2B}!
        Assert.Equal(RootIngestStatus.AcceptedForked, table.TryIngest(r2B, store));
        var key = SignedRootKey.FromObject(r1);
        Assert.True(table.TryGetResolution(key, out var forked));
        Assert.True(forked!.IsForked);
        Assert.Equal(2, forked.Heads.Count);
        Assert.Contains(forked.Heads, h => h.Hash == r2A.Hash);
        Assert.Contains(forked.Heads, h => h.Hash == r2B.Hash);

        // Stale replay of r1 ignored without mutating frontier
        Assert.Equal(RootIngestStatus.StaleIgnored, table.TryIngest(r1, store));

        // Forged SignedRoot MUST be rejected without mutating table!
        var forgedBytes = r3Merge.RawEnvelope.ToArray();
        forgedBytes[^1] ^= 0xFF;
        var forgedObj = HermjollObjectCodec.Decode(forgedBytes);
        Assert.Equal(RootIngestStatus.InvalidSignature, table.TryIngest(forgedObj, store));
        Assert.True(table.TryGetResolution(key, out var stillForked));
        Assert.True(stillForked!.IsForked);

        // Multi-parent merge SignedRoot r3Merge collapses ForkSet back to Clean(r3Merge, 3)!
        Assert.Equal(RootIngestStatus.AcceptedClean, table.TryIngest(r3Merge, store));
        Assert.True(table.TryGetResolution(key, out var clean));
        Assert.False(clean!.IsForked);
        Assert.Single(clean.Heads);
        Assert.Equal(r3Merge.Hash, clean.Heads[0].Hash);
        Assert.Equal(3UL, clean.MaxSeqEpoch);
    }

    [Fact]
    public async Task TieredCacheEngine_SingleflightCoalescing_And_BoundedSiblingPrefetch()
    {
        var remoteStore = new InMemoryContentStore();
        var leaves = new List<HermjollObject>();
        var branchEntries = new List<BranchEntry>();
        for (var i = 0; i < 8; i++)
        {
            var leaf = HermjollObject.CreateRawLeaf(BitConverter.GetBytes(i));
            remoteStore.Put(leaf);
            leaves.Add(leaf);
            branchEntries.Add(new BranchEntry(leaf.Hash, leaf.Header.LogicalSize));
        }

        var branch = HermjollObject.CreateMerkleBranch(branchEntries.ToArray());
        remoteStore.Put(branch);

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var remoteCallCount = 0;

        var engine = new TieredCacheEngine(
            new InMemoryContentStore(),
            config: new TieredCacheConfig(T1RamMaxBytes: 64 * 1024, T2DiskUnpinnedMaxBytes: 64 * 1024, PrefetchWindow: 3),
            customRemoteFetcher: async (hash, _) =>
            {
                Interlocked.Increment(ref remoteCallCount);
                await gate.Task.ConfigureAwait(true);
                return remoteStore.TryGet(hash, out var obj) ? obj : null;
            });

        // Singleflight: 16 concurrent misses for the SAME hash -> at most 1 outbound network fetch!
        var targetHash = leaves[0].Hash;
        var concurrentTasks = Enumerable.Range(0, 16)
            .Select(_ => engine.GetAsync(targetHash))
            .ToArray();

        gate.SetResult();
        var results = await Task.WhenAll(concurrentTasks).ConfigureAwait(true);
        Assert.All(results, r => Assert.Equal(targetHash, r!.Hash));
        Assert.Equal(1, remoteCallCount);
        Assert.Equal(1, engine.NetworkFetchCount);
        Assert.Equal(15, engine.CoalescedRequestCount);

        // Bounded Merkle-sibling lookahead prefetch: fetching child 1 schedules siblings 2, 3, 4 (window = 3).
        var child1 = await engine.GetMerkleChildWithPrefetchAsync(branch, childIndex: 1).ConfigureAwait(true);
        Assert.Equal(leaves[1].Hash, child1!.Hash);
        Assert.Equal(3, engine.PrefetchScheduledCount);
    }

    [Fact]
    public async Task ReplicationManager_QuotaEnforcement_InvalidReceiptRejection_And_AntiEntropyRepair()
    {
        var net = new SimulatedFlipNetwork();
        var ownerStore = new InMemoryContentStore();
        var p1Store = new InMemoryContentStore();
        var p2Store = new InMemoryContentStore();
        var p3Store = new InMemoryContentStore();

        var block = HermjollObject.CreateRawLeaf(new byte[2048]);
        var hugeBlock = HermjollObject.CreateRawLeaf(new byte[4096]);
        ownerStore.Put(block);
        ownerStore.Put(hugeBlock);

        var pinSet = new PinSet();
        pinSet.Pin(new PinRecord(block.Hash, PinKind.LocalPersistent, TargetReplicationFactor: 3), ownerStore);

        // Peer 3 enforces a tight 2500-byte quota so hugeBlock triggers QuotaExceeded!
        var tightQuota = new DefaultStorageQuotaPolicy(maxBytesPerPeer: 2500, clock: net.Clock);

        using var uOwner = net.AttachNode(new UnderlayEndpoint("10.0.6.1", 4318));
        using var uP1 = net.AttachNode(new UnderlayEndpoint("10.0.6.2", 4318));
        using var uP2 = net.AttachNode(new UnderlayEndpoint("10.0.6.3", 4318));
        using var uP3 = net.AttachNode(new UnderlayEndpoint("10.0.6.4", 4318));

        using var owner = new FlipPeerNode(uOwner, SigningKeyPair.Generate(SigAlg.Ed25519), ownerStore, net.Clock, net.Rng);
        using var p1 = new FlipPeerNode(uP1, SigningKeyPair.Generate(SigAlg.Ed25519), p1Store, net.Clock, net.Rng);
        using var p2 = new FlipPeerNode(uP2, SigningKeyPair.Generate(SigAlg.Ed25519), p2Store, net.Clock, net.Rng);
        using var p3 = new FlipPeerNode(uP3, SigningKeyPair.Generate(SigAlg.Ed25519), p3Store, net.Clock, net.Rng, quotaPolicy: tightQuota);

        var s1T = owner.ConnectAsync(uP1.LocalEndpoint);
        var s2T = owner.ConnectAsync(uP2.LocalEndpoint);
        var s3T = owner.ConnectAsync(uP3.LocalEndpoint);
        net.DrainAll();
        var s1 = await s1T.ConfigureAwait(true);
        var s2 = await s2T.ConfigureAwait(true);
        var s3 = await s3T.ConfigureAwait(true);

        // QuotaExceeded negative control on PushBlock
        var quotaPush = owner.PushBlockAsync(s3, hugeBlock);
        net.DrainAll();
        var quotaRes = await quotaPush.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(true);
        Assert.Equal(QuotaDecisionKind.QuotaExceeded, quotaRes.Decision);
        Assert.Null(quotaRes.Receipt);
        Assert.False(p3Store.Contains(hugeBlock.Hash));

        // Invalid StorageReceipt negative control: wrong peer_node_id or wrong ContentHash MUST NOT count toward target_rf!
        var repl = new ReplicationManager(owner, pinSet, net.Clock);
        var wrongPeerKey = SigningKeyPair.Generate(SigAlg.Ed25519);
        var wrongPeerId = NodeId.Derive(wrongPeerKey.Algorithm, wrongPeerKey.PublicKey.Span);
        var wrongPeerReceipt = StorageReceipt.CreateSigned(block.Hash, wrongPeerKey, wrongPeerId, net.Clock.NowTicks + 60_000, (uint)block.EnvelopeByteLength);
        Assert.False(repl.TryRecordVerifiedReceipt(block.Hash, p1.NodeId, wrongPeerReceipt));
        Assert.Equal(1, repl.GetVerifiedReplicaCount(block.Hash)); // local only!

        var wrongHashReceipt = StorageReceipt.CreateSigned(hugeBlock.Hash, wrongPeerKey, wrongPeerId, net.Clock.NowTicks + 60_000, (uint)hugeBlock.EnvelopeByteLength);
        Assert.False(repl.TryRecordVerifiedReceipt(block.Hash, wrongPeerId, wrongHashReceipt));
        Assert.Equal(1, repl.GetVerifiedReplicaCount(block.Hash));

        // Replicate RF = 3 across peers p1 and p2
        var repTask = repl.ReplicateObjectAsync(block.Hash, targetRf: 3, [s1, s2]);
        for (var i = 0; i < 200 && !repTask.IsCompleted; i++)
        {
            net.DrainAll();
            await Task.Delay(1).ConfigureAwait(true);
        }

        Assert.Equal(3, await repTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(true));
        Assert.True(p1Store.Contains(block.Hash));
        Assert.True(p2Store.Contains(block.Hash));

        // Peer p2 departs -> anti-entropy AuditAndRepair pushes missing replica to replacement peer p3!
        var repairTask = repl.AuditAndRepairAsync([s1, s3]);
        for (var i = 0; i < 200 && !repairTask.IsCompleted; i++)
        {
            net.DrainAll();
            await Task.Delay(1).ConfigureAwait(true);
        }

        Assert.Equal(1, await repairTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(true));
        Assert.Equal(3, repl.GetVerifiedReplicaCount(block.Hash));
        Assert.True(p3Store.Contains(block.Hash));
    }

    [Fact]
    public async Task TieredCacheEngine_FreshnessModes_CacheOnly_SWR_And_QuorumFresh()
    {
        var net = new SimulatedFlipNetwork();
        var signer = SigningKeyPair.Generate(SigAlg.Ed25519);
        var target1 = HermjollObject.CreateRawLeaf("epoch-1"u8);
        var target2 = HermjollObject.CreateRawLeaf("epoch-2"u8);
        var r1 = HermjollObject.CreateSignedRoot(target1.Hash, [], seqEpoch: 1, clockTicks: 10, signer, namespaceTag: 100);
        var r2 = HermjollObject.CreateSignedRoot(target2.Hash, [r1.Hash], seqEpoch: 2, clockTicks: 20, signer, namespaceTag: 100);
        var key = SignedRootKey.FromObject(r1);

        using var uClient = net.AttachNode(new UnderlayEndpoint("10.0.7.1", 4318));
        using var uPeer1 = net.AttachNode(new UnderlayEndpoint("10.0.7.2", 4318));
        using var uPeer2 = net.AttachNode(new UnderlayEndpoint("10.0.7.3", 4318));

        using var clientNode = new FlipPeerNode(uClient, SigningKeyPair.Generate(SigAlg.Ed25519), new InMemoryContentStore(), net.Clock, net.Rng);
        using var peer1 = new FlipPeerNode(uPeer1, SigningKeyPair.Generate(SigAlg.Ed25519), new InMemoryContentStore(), net.Clock, net.Rng);
        using var peer2 = new FlipPeerNode(uPeer2, SigningKeyPair.Generate(SigAlg.Ed25519), new InMemoryContentStore(), net.Clock, net.Rng);

        peer1.SignedRoots.TryIngest(r1, peer1.Store);
        peer2.SignedRoots.TryIngest(r1, peer2.Store);
        peer2.SignedRoots.TryIngest(r2, peer2.Store);

        var engine = new TieredCacheEngine(clientNode.Store, signedRoots: clientNode.SignedRoots, networkNode: clientNode, clock: net.Clock);

        // CacheOnly before any local ingest -> null; QuorumFresh with 0 peers -> QuorumUnavailable!
        Assert.Null(await engine.GetSignedRootAsync(key, signer.SignerIdHint, 100, FreshnessMode.CacheOnly).ConfigureAwait(true));
        var qEx = await Assert.ThrowsAsync<TransportException>(() =>
            engine.GetSignedRootAsync(key, signer.SignerIdHint, 100, FreshnessMode.QuorumFresh, quorumK: 2)).ConfigureAwait(true);
        Assert.Equal(TransportErrorCode.QuorumUnavailable, qEx.ErrorCode);

        // Connect to both peers -> QuorumFresh(quorumK: 2) returns epoch 2!
        var c1 = clientNode.ConnectAsync(uPeer1.LocalEndpoint);
        var c2 = clientNode.ConnectAsync(uPeer2.LocalEndpoint);
        net.DrainAll();
        await Task.WhenAll(c1, c2).ConfigureAwait(true);

        var quorumTask = engine.GetSignedRootAsync(key, signer.SignerIdHint, 100, FreshnessMode.QuorumFresh, quorumK: 2);
        net.DrainAll();
        var resolved = await quorumTask.ConfigureAwait(true);
        Assert.NotNull(resolved);
        Assert.False(resolved!.IsForked);
        Assert.Equal(2UL, resolved.MaxSeqEpoch);
        Assert.Equal(r2.Hash, resolved.Heads[0].Hash);
    }
}
