using System.Text;
using Hermjoll.Network.CacheEngine.Cache;
using Hermjoll.Network.CacheEngine.Store;
using Hermjoll.Network.CacheEngine.Transport;
using Hermjoll.OS.Persistence.Checkpoints;
using Hermjoll.OS.Persistence.ChipMem;
using Hermjoll.OS.Persistence.DiskNet;
using Laeradr.Isa.Model;
using Xunit;

namespace Hermjoll.OS.Persistence.Tests;

public sealed class DiskNetConfidentialityAndSelfHealTests
{
    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"hermjoll-persist-test-{Guid.NewGuid():N}");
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

    private static async Task<T> PumpUntilCompleteAsync<T>(SimulatedFlipNetwork network, Task<T> task)
    {
        for (var i = 0; i < 400 && !task.IsCompleted; i++)
        {
            network.DrainAll();
            await Task.Delay(1).ConfigureAwait(true);
        }

        network.DrainAll();
        return await task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(true);
    }

    [Fact]
    public async Task ZeroPlaintext_On_T2_Disk_And_T3_Network_Blocks()
    {
        var tempDir = CreateTempDir();
        try
        {
            const string secretString = "SUPER_SECRET_PRIVATE_USER_DOCUMENT_PAYLOAD_987654321";
            var secretBytes = Encoding.UTF8.GetBytes(secretString);

            var diskA = new DiskContentStore(Path.Combine(tempDir, "nodeA-objects"));
            var diskB = new DiskContentStore(Path.Combine(tempDir, "nodeB-objects"));
            var network = new SimulatedFlipNetwork();
            var underlayA = network.AttachNode(new UnderlayEndpoint("10.0.0.1", 9001, IsL2: false));
            var underlayB = network.AttachNode(new UnderlayEndpoint("10.0.0.2", 9002, IsL2: false));

            using var peerA = new FlipPeerNode(underlayA, SigningKeyPair.Generate(SigAlg.Ed25519), diskA, clock: network.Clock);
            using var peerB = new FlipPeerNode(underlayB, SigningKeyPair.Generate(SigAlg.Ed25519), diskB, clock: network.Clock);

            var session = await PumpUntilCompleteAsync(network, peerA.ConnectAsync(underlayB.LocalEndpoint)).ConfigureAwait(true);

            var storeA = new TieredRegionStore(
                diskA,
                pinSet: new PinSet(Path.Combine(tempDir, "pinsetA.journal")),
                networkNode: peerA,
                clock: network.Clock,
                signedRootJournalPath: Path.Combine(tempDir, "rootsA.journal"));
            var pagerA = new ChipMemPager();
            var deltaA = new DeltaJournal(Path.Combine(tempDir, "deltaA.journal"));
            var managerA = new PersistenceManager(pagerA, storeA, deltaA);

            managerA.RegisterCompartment(new PersistentCompartmentConfig(
                CompartmentId: 42,
                CodeBundleHash: ContentHash.Zero,
                MaxNodeSlots: 256,
                EncryptRegions: true));

            var secretRegion = ChipMemPagingTests.CreateTestRegionImage(
                regionId: 1,
                slotCount: 4,
                chunkText: secretString);
            pagerA.RegisterRegion(42, 1, 0, 4, PinClass.ReplicatedNet, isResidentT0: true, isDirty: true, liveImage: secretRegion, targetReplicationFactor: 2);

            // Checkpoint and replicate encrypted blocks over simulated FLIP network to peerB!
            var chkRes = await PumpUntilCompleteAsync(
                network,
                managerA.TriggerCheckpointAsync(42, replicateToT3: true, replicationPeers: [session])).ConfigureAwait(true);
            Assert.True(chkRes.Succeeded);
            Assert.True(chkRes.Value!.Snapshot.IsEncryptedReadCap);

            // Inspect EVERY single raw file on BOTH Node A (T2) and Node B (T3): ZERO plaintext bytes allowed!
            var filesA = Directory.GetFiles(diskA.RootDirectory, "*.hjob", SearchOption.AllDirectories);
            var filesB = Directory.GetFiles(diskB.RootDirectory, "*.hjob", SearchOption.AllDirectories);
            Assert.NotEmpty(filesA);
            Assert.NotEmpty(filesB);

            foreach (var file in filesA.Concat(filesB))
            {
                var raw = await File.ReadAllBytesAsync(file).ConfigureAwait(true);
                Assert.Equal(-1, raw.AsSpan().IndexOf(secretBytes));
            }
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task T2_BitFlip_AutoSelfHeals_From_T3_Peer_And_FailsClosed_Without_Replica()
    {
        var tempDir = CreateTempDir();
        try
        {
            var diskLocal = new DiskContentStore(Path.Combine(tempDir, "local"));
            var diskPeer = new DiskContentStore(Path.Combine(tempDir, "peer"));
            var faultInjector = new ScriptedPersistenceFaultInjector();

            // Back T3 peer with an async fetcher simulating a remote FLIP peer holding verified replicas.
            var peerOnline = true;
            var store = new TieredRegionStore(
                diskLocal,
                faultInjector: faultInjector,
                customT3Fetcher: (hash, _) =>
                {
                    if (!peerOnline)
                    {
                        return Task.FromResult<HermjollObject?>(null);
                    }

                    return Task.FromResult(diskPeer.TryGet(hash, out var obj) ? obj : null);
                });

            var pager = new ChipMemPager(faultInjector: faultInjector);
            var manager = new PersistenceManager(pager, store, new DeltaJournal());
            manager.RegisterCompartment(new PersistentCompartmentConfig(7, ContentHash.Zero, MaxNodeSlots: 128));

            var regionImg = ChipMemPagingTests.CreateTestRegionImage(regionId: 2, slotCount: 6, chunkText: "self-heal-verified-data");
            var writeRes = store.WriteRegionImage(7, regionImg, encrypt: true);
            Assert.True(writeRes.Succeeded);
            var (cipherHash, readCap, _) = writeRes.Value;

            // Replicate verified encrypted block to T3 peer store.
            Assert.True(diskLocal.TryGet(cipherHash, out var encryptedBlock));
            diskPeer.Put(encryptedBlock);

            // Inject 1-byte bit flip on local T2 disk file!
            faultInjector.ArmT2BitFlip(cipherHash);

            // Faulting the region MUST detect HashMismatch, evict corrupt T2 file, fetch verified replica from T3,
            // heal T2 on disk, and return bit-identical RegionImage!
            var healedRes = await manager.HandleRegionFaultAsync(
                7,
                regionId: 2,
                cipherHash,
                readCap,
                bypassT1Cache: true).ConfigureAwait(true);

            Assert.True(healedRes.Succeeded);
            Assert.Equal("self-heal-verified-data", Encoding.UTF8.GetString(healedRes.Value!.ChunkPayloads[0].Data));
            Assert.Equal(1L, store.T2CorruptionDetectedCount);
            Assert.Equal(1L, store.T2SelfHealCount);

            // Confirm local T2 disk file is now physically healed and readable without T3!
            peerOnline = false;
            var localAfterHeal = await store.ReadRegionImageAsync(cipherHash, readCap, FreshnessMode.CacheOnly).ConfigureAwait(true);
            Assert.True(localAfterHeal.Succeeded);
            Assert.True(regionImg.Slots.SequenceEqual(localAfterHeal.Value!.Slots));

            // Negative control: corrupt local T2 block when NO T3 replica exists -> MUST fail closed ERR(RegionFaultFailed)!
            Assert.True(pager.SpillRegionFromT0(7, 2).Succeeded);
            var blockPath = diskLocal.GetObjectPath(cipherHash);
            var rawDiskBytes = await File.ReadAllBytesAsync(blockPath).ConfigureAwait(true);
            rawDiskBytes[^1] ^= 0xFF;
            await File.WriteAllBytesAsync(blockPath, rawDiskBytes).ConfigureAwait(true);
            pager.InvalidateT1(cipherHash);

            var failClosed = await manager.HandleRegionFaultAsync(
                7,
                regionId: 2,
                cipherHash,
                readCap,
                bypassT1Cache: true).ConfigureAwait(true);

            Assert.False(failClosed.Succeeded);
            Assert.Equal(PersistenceErrorCodes.RegionFaultFailed, failClosed.ErrorCode);
            Assert.Equal(2L, store.T2CorruptionDetectedCount);
            Assert.Equal(1L, store.T2SelfHealCount);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task T2_BitFlip_Over_Real_SimulatedFlipNetwork_SelfHeals()
    {
        var tempDir = CreateTempDir();
        try
        {
            var diskA = new DiskContentStore(Path.Combine(tempDir, "flipA"));
            var diskB = new DiskContentStore(Path.Combine(tempDir, "flipB"));
            var network = new SimulatedFlipNetwork();
            var uA = network.AttachNode(new UnderlayEndpoint("10.0.1.1", 9101, IsL2: false));
            var uB = network.AttachNode(new UnderlayEndpoint("10.0.1.2", 9102, IsL2: false));

            using var peerA = new FlipPeerNode(uA, SigningKeyPair.Generate(SigAlg.Ed25519), diskA, clock: network.Clock);
            using var peerB = new FlipPeerNode(uB, SigningKeyPair.Generate(SigAlg.Ed25519), diskB, clock: network.Clock);

            var session = await PumpUntilCompleteAsync(network, peerA.ConnectAsync(uB.LocalEndpoint)).ConfigureAwait(true);

            var storeA = new TieredRegionStore(diskA, networkNode: peerA, clock: network.Clock);
            var img = ChipMemPagingTests.CreateTestRegionImage(0, slotCount: 4, chunkText: "flip-replica");
            var write = storeA.WriteRegionImage(1, img, encrypt: true);
            Assert.True(write.Succeeded);

            // Push verified replica to peerB via ReplicationManager.
            var repCount = await PumpUntilCompleteAsync(
                network,
                storeA.ReplicateToPeersAsync([write.Value.Hash], targetRf: 2, [session], SigningKeyPair.Generate(SigAlg.Ed25519))).ConfigureAwait(true);
            Assert.Equal(1, repCount);

            // Physically corrupt local T2 file on peerA.
            var pathA = diskA.GetObjectPath(write.Value.Hash);
            var bytes = await File.ReadAllBytesAsync(pathA).ConfigureAwait(true);
            bytes[bytes.Length / 2] ^= 0x80;
            await File.WriteAllBytesAsync(pathA, bytes).ConfigureAwait(true);

            // Read triggers automatic FLIP GetBlock self-healing!
            var readRes = await PumpUntilCompleteAsync(
                network,
                storeA.ReadRegionImageAsync(write.Value.Hash, write.Value.ReadCap)).ConfigureAwait(true);

            Assert.True(readRes.Succeeded);
            Assert.Equal("flip-replica", Encoding.UTF8.GetString(readRes.Value!.ChunkPayloads[0].Data));
            Assert.Equal(1L, storeA.T2CorruptionDetectedCount);
            Assert.Equal(1L, storeA.T2SelfHealCount);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task QuotaEnforcement_ReadCapAuth_And_GarbageCollection()
    {
        var memStore = new InMemoryContentStore();
        var faultInjector = new ScriptedPersistenceFaultInjector();
        var store = new TieredRegionStore(memStore, faultInjector: faultInjector);
        var pager = new ChipMemPager();
        var manager = new PersistenceManager(pager, store, new DeltaJournal());

        // Tight storage quota (300 bytes) for compartment 99.
        manager.RegisterCompartment(new PersistentCompartmentConfig(
            CompartmentId: 99,
            CodeBundleHash: ContentHash.Zero,
            MaxNodeSlots: 128,
            StorageQuotaBytes: 300UL));

        Assert.Equal(300UL, store.GetCompartmentQuota(99));
        Assert.Null(store.GetCompartmentQuota(1234));

        var smallImg = ChipMemPagingTests.CreateTestRegionImage(0, slotCount: 2);
        var bigImg = ChipMemPagingTests.CreateTestRegionImage(1, slotCount: 32, chunkText: new string('A', 400));

        // Writing oversized region MUST fail ERR(StorageQuotaExceeded).
        var quotaFail = store.WriteRegionImage(99, bigImg, encrypt: true);
        Assert.False(quotaFail.Succeeded);
        Assert.Equal(PersistenceErrorCodes.StorageQuotaExceeded, quotaFail.ErrorCode);

        // Pinning beyond compartment QuotaBytes via SetPinClass MUST fail ERR(StorageQuotaExceeded).
        pager.RegisterRegion(99, 1, 0, slotCount: 32, PinClass.WarmRam, isResidentT0: true, liveImage: bigImg);
        var pinFail = manager.SetPinClass(99, 1, PinClass.ReplicatedNet, targetReplicationFactor: 3);
        Assert.False(pinFail.Succeeded);
        Assert.Equal(PersistenceErrorCodes.StorageQuotaExceeded, pinFail.ErrorCode);

        // Increase quota, write an encrypted block, verify wrong ReadCap fails closed, and GC reclaims unpinned blocks.
        store.SetCompartmentQuota(99, 65536UL);
        var okWrite = store.WriteRegionImage(99, smallImg, encrypt: true);
        Assert.True(okWrite.Succeeded);
        Assert.True(store.GetCompartmentUsageBytes(99) > 0);

        // Attempting to read encrypted block without ReadCap or with wrong key fails closed WITHOUT deleting the intact T2 block!
        var noCapRead = await store.ReadVerifiedObjectAsync(okWrite.Value.Hash, readCap: null, FreshnessMode.CacheOnly).ConfigureAwait(true);
        Assert.False(noCapRead.Succeeded);
        Assert.Equal(PersistenceErrorCodes.RegionFaultFailed, noCapRead.ErrorCode);
        Assert.True(memStore.Contains(okWrite.Value.Hash));
        Assert.Equal(0L, store.T2CorruptionDetectedCount);

        var wrongCap = okWrite.Value.ReadCap!.Value with { Key0 = okWrite.Value.ReadCap.Value.Key0 ^ 0xFF };
        var wrongCapRead = await store.ReadVerifiedObjectAsync(okWrite.Value.Hash, wrongCap, FreshnessMode.CacheOnly).ConfigureAwait(true);
        Assert.False(wrongCapRead.Succeeded);
        Assert.True(memStore.Contains(okWrite.Value.Hash));
        Assert.Equal(0L, store.T2CorruptionDetectedCount);

        // Valid ReadCap still succeeds cleanly because the intact T2 block was never evicted!
        var validRead = await store.ReadRegionImageAsync(okWrite.Value.Hash, okWrite.Value.ReadCap, FreshnessMode.CacheOnly).ConfigureAwait(true);
        Assert.True(validRead.Succeeded);

        // Simulated in-memory T2 bit flip without T3 peer fails closed.
        faultInjector.ArmT2BitFlip(okWrite.Value.Hash);
        var memFlip = await store.ReadRegionImageAsync(okWrite.Value.Hash, okWrite.Value.ReadCap, FreshnessMode.CacheOnly).ConfigureAwait(true);
        Assert.False(memFlip.Succeeded);
        Assert.Equal(PersistenceErrorCodes.RegionFaultFailed, memFlip.ErrorCode);

        // Write another unpinned orphan and run RunGarbageCollect -> reclaims it and frees compartment quota!
        var orphan = store.WriteRegionImage(99, smallImg, encrypt: false);
        Assert.True(orphan.Succeeded);
        var gcRes = manager.RunGarbageCollect();
        Assert.True(gcRes.Succeeded);
        Assert.True(gcRes.Value!.ReclaimedObjectCount >= 1);
        Assert.Equal(0UL, store.GetCompartmentUsageBytes(99));

        var stats = manager.QueryTierStats(99);
        Assert.True(stats.Succeeded);
        Assert.Equal(0, stats.Value!.DiskAndNetwork.T2ObjectCount);
    }
}
