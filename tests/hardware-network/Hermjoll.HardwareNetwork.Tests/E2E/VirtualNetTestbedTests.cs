using System.Diagnostics;
using System.Net;
using Hermjoll.HardwareNetwork.Tests.VirtualNet;
using Hermjoll.Network.CacheEngine.Cache;
using Hermjoll.Network.CacheEngine.Store;
using Hermjoll.Network.CacheEngine.Transport;
using Laeradr.Isa.Model;
using Laeradr.Peripherals.Bus;
using Laeradr.Peripherals.Nic;
using Laeradr.Simulator.Observability;
using Xunit;

namespace Hermjoll.HardwareNetwork.Tests.E2E;

public sealed class VirtualNetTestbedTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task MultiNode_HybridPqHandshake_Ed25519AndMlDsa65_OverNicEdgeActorBufferCaps()
    {
        using var cluster = new VirtualHardwareCluster(
            nodeCount: 4,
            identityAlgorithmFactory: static idx => idx switch
            {
                0 => SigAlg.Ed25519,
                1 => SigAlg.MlDsa65,
                2 => SigAlg.HybridEd25519MlDsa65,
                _ => SigAlg.Ed25519,
            });

        var s01 = await cluster.ConnectAsync(0, 1, SuiteId.HybridX25519MlKem768ChaCha20).ConfigureAwait(true);
        var s02 = await cluster.ConnectAsync(0, 2, SuiteId.HybridX25519MlKem768Aes256Gcm).ConfigureAwait(true);
        var s13 = await cluster.ConnectAsync(1, 3, SuiteId.HybridX25519MlKem768ChaCha20).ConfigureAwait(true);

        Assert.Equal(cluster[1].FlipNode.NodeId, s01.RemoteNodeId);
        Assert.Equal(SuiteId.HybridX25519MlKem768ChaCha20, s01.SuiteId);
        Assert.Equal(cluster[2].FlipNode.NodeId, s02.RemoteNodeId);
        Assert.Equal(SuiteId.HybridX25519MlKem768Aes256Gcm, s02.SuiteId);
        Assert.Equal(cluster[3].FlipNode.NodeId, s13.RemoteNodeId);

        var pingTask = cluster[0].FlipNode.PingAsync(s02);
        cluster.DrainCluster(() => pingTask.IsCompleted);
        var rtt = await pingTask.WaitAsync(TestTimeout).ConfigureAwait(true);
        Assert.True(rtt >= 0);

        for (var i = 0; i < cluster.Nodes.Count; i++)
        {
            var stats = cluster[i].Nic.StatsSnapshot;
            Assert.True(stats.TxFrames > 0, $"Node {i} should have transmitted frames via NicEdgeActor.");
            Assert.True(stats.RxFrames > 0, $"Node {i} should have received frames via NicEdgeActor.");
            Assert.Equal(0UL, stats.RxDroppedNoCredit);
            Assert.Equal(0UL, stats.RxDroppedNoBuffer);
            Assert.Equal(0L, cluster[i].Underlay.TxFramesFailed);
        }
    }

    [Fact]
    public async Task LanLocateHereIsBroadcast_And_XorDhtProviderLookup_OverNicEdgeActor()
    {
        using var cluster = new VirtualHardwareCluster(nodeCount: 4);

        // Node 0 hosts content + a migratory actor.
        var block = HermjollObject.CreateRawLeaf("lan-and-dht-discoverable-payload"u8);
        cluster[0].Cache.PutLocal(block);

        var actorKey = SigningKeyPair.Generate(SigAlg.Ed25519);
        var actorAddr = cluster[0].FlipNode.RegisterActor(actorKey, routeEpoch: 1, static _ => { });

        // 1. LAN broadcast LOCATE / HEREIS for FlipAddr over VirtualSwitchBackend (0xFFFF_FFFF_FFFF_FFFF).
        var locateActorTask = cluster[2].FlipNode.LocateActorAsync(actorAddr);
        cluster.DrainCluster(() => locateActorTask.IsCompleted);
        var hereIs = await locateActorTask.WaitAsync(TestTimeout).ConfigureAwait(true);
        Assert.True(hereIs.Verify());
        Assert.Equal(cluster[0].FlipNode.NodeId, hereIs.HostNodeId);
        Assert.Equal(cluster[0].L2Endpoint, hereIs.HostEndpoint);

        // 2. LAN broadcast LOCATE for ContentHash.
        var contentNonce = cluster[3].FlipNode.BroadcastLocateContent(block.Hash);
        cluster.DrainCluster(() => cluster[3].FlipNode.GetLocatedContentProviders(contentNonce).Count > 0);
        var lanProviders = cluster[3].FlipNode.GetLocatedContentProviders(contentNonce);
        Assert.Contains(lanProviders, p => p.PeerNodeId == cluster[0].FlipNode.NodeId && p.Endpoint == cluster[0].L2Endpoint);

        // 3. Authenticated XorDht provider announce on Node 1 + provider lookup by Node 2 + direct fetch.
        var s0Dht = await cluster.ConnectAsync(0, 1).ConfigureAwait(true);
        var s2Dht = await cluster.ConnectAsync(2, 1).ConfigureAwait(true);

        cluster[0].FlipNode.AnnounceProvider(s0Dht, block.Hash, ttlTicks: 60_000);
        cluster.DrainCluster();

        var findProvTask = cluster[2].FlipNode.FindProvidersAsync(s2Dht, block.Hash);
        var findNodesTask = cluster[2].FlipNode.FindNodesAsync(s2Dht, block.Hash);
        cluster.DrainCluster(() => findProvTask.IsCompleted && findNodesTask.IsCompleted);

        var dhtProviders = await findProvTask.WaitAsync(TestTimeout).ConfigureAwait(true);
        var closestNodes = await findNodesTask.WaitAsync(TestTimeout).ConfigureAwait(true);
        Assert.Contains(dhtProviders, p => p.PeerNodeId == cluster[0].FlipNode.NodeId && p.Endpoint == cluster[0].L2Endpoint);
        Assert.NotEmpty(closestNodes);

        // Node 2 connects directly to the DHT-discovered L2 endpoint and fetches via TieredCacheEngine.
        var directConnTask = cluster[2].FlipNode.ConnectAsync(dhtProviders[0].Endpoint);
        cluster.DrainCluster(() => directConnTask.IsCompleted);
        await directConnTask.WaitAsync(TestTimeout).ConfigureAwait(true);

        var fetchTask = cluster[2].Cache.GetAsync(block.Hash);
        cluster.DrainCluster(() => fetchTask.IsCompleted);
        var fetched = await fetchTask.WaitAsync(TestTimeout).ConfigureAwait(true);
        Assert.NotNull(fetched);
        Assert.Equal(block.Hash, fetched!.Hash);
        Assert.True(block.Payload.Span.SequenceEqual(fetched.Payload.Span));
    }

    [Fact]
    public async Task MultiChunk_64KiBPlus_FixedAndFastCdc_EncryptedReadCap_MerkleDag_OverNic()
    {
        using var cluster = new VirtualHardwareCluster(nodeCount: 3);
        await cluster.ConnectAsync(1, 0).ConfigureAwait(true);
        await cluster.ConnectAsync(2, 0).ConfigureAwait(true);

        // Build a 96 KiB deterministic payload (> 64 KiB single-object cap) for multi-chunk Merkle DAGs.
        var payload = new byte[96 * 1024];
        new DeterministicNetworkRng(0xA1B2_C3D4_E5F6_0123UL).Fill(payload);

        var fixedRoot = ContentChunker.ChunkFixed(payload, cluster[0].Store);
        var cdcRoot = ContentChunker.ChunkFastCdc(payload, cluster[0].Store);

        // Also store an encrypted 48 KiB private object guarded by an unforgeable ReadCap.
        var secretBytes = new byte[48 * 1024];
        new DeterministicNetworkRng(0xFEED_FACE_CAFE_BABEUL).Fill(secretBytes);
        var plainSecret = HermjollObject.CreateRawLeaf(secretBytes);
        var (encryptedObj, readCap) = ObjectEncryption.Encrypt(
            plainSecret,
            CipherId.ChaCha20Poly1305,
            KeyMode.Random);
        cluster[0].Cache.PutLocal(encryptedObj);

        // Node 1 fetches the entire Fixed-4KiB Merkle DAG via TieredCacheEngine over NicEdgeActor.
        await FetchFullDagAsync(cluster[1].Cache, fixedRoot, cluster).ConfigureAwait(true);
        var fixedDepth = HermjollObjectCodec.ValidateMerkleDag(fixedRoot, cluster[1].Store);
        Assert.True(fixedDepth >= 1);
        var fixedReadBack = ContentChunker.ReadRange(fixedRoot, cluster[1].Store, offset: 0, length: payload.Length);
        Assert.Equal(payload, fixedReadBack);

        // Node 2 fetches the entire FastCDC Merkle DAG via TieredCacheEngine over NicEdgeActor.
        await FetchFullDagAsync(cluster[2].Cache, cdcRoot, cluster).ConfigureAwait(true);
        var cdcDepth = HermjollObjectCodec.ValidateMerkleDag(cdcRoot, cluster[2].Store);
        Assert.True(cdcDepth >= 1);
        var cdcReadBack = ContentChunker.ReadRange(cdcRoot, cluster[2].Store, offset: 0, length: payload.Length);
        Assert.Equal(payload, cdcReadBack);

        // Verify partial mid-stream O(log n) range read matches exact slice.
        var midSlice = ContentChunker.ReadRange(cdcRoot, cluster[2].Store, offset: 37_000, length: 8_192);
        Assert.True(payload.AsSpan(37_000, 8_192).SequenceEqual(midSlice));

        // Node 1 fetches the encrypted ciphertext block over NicEdgeActor and decrypts using ReadCap.
        var encFetchTask = cluster[1].Cache.GetAsync(encryptedObj.Hash);
        cluster.DrainCluster(() => encFetchTask.IsCompleted);
        var fetchedEncrypted = await encFetchTask.WaitAsync(TestTimeout).ConfigureAwait(true);
        Assert.NotNull(fetchedEncrypted);
        Assert.True(fetchedEncrypted!.IsEncrypted);

        var decrypted = ObjectEncryption.Decrypt(fetchedEncrypted, readCap);
        Assert.Equal(plainSecret.Hash, decrypted.Hash);
        Assert.True(secretBytes.AsSpan().SequenceEqual(decrypted.Payload.Span));

        // Negative control: wrong key in ReadCap fails AEAD authentication cleanly.
        var wrongCap = readCap with { Key0 = readCap.Key0 ^ 1UL };
        var ex = Assert.Throws<StoreException>(() => ObjectEncryption.Decrypt(fetchedEncrypted, wrongCap));
        Assert.Equal(StoreErrorCode.DecryptionFailed, ex.ErrorCode);

        // Verify sustained multi-frame transfer never dropped RX buffers or credits on any NIC.
        for (var i = 0; i < cluster.Nodes.Count; i++)
        {
            var stats = cluster[i].Nic.StatsSnapshot;
            Assert.Equal(0UL, stats.RxDroppedNoCredit);
            Assert.Equal(0UL, stats.RxDroppedNoBuffer);
        }
    }

    [Fact]
    public async Task DualModeBackendParity_VirtualSwitch_And_RealLoopbackUdpEncap_HandshakeHaveQueryAnd64KiBFetch()
    {
        var bigPayload = new byte[HermjollObjectCodec.MaxBodySize];
        new DeterministicNetworkRng(0x1122_3344_5566_7788UL).Fill(bigPayload);
        var bigBlock = HermjollObject.CreateRawLeaf(bigPayload);
        var missingHash = HermjollObject.CreateRawLeaf("absent-on-server"u8).Hash;

        // 1. VirtualSwitchBackend path (deterministic in-process L2 switch).
        var vswitch = new VirtualSwitchBackend();
        var vClock = new VirtualNetworkClock();
        var vRng = new DeterministicNetworkRng(0x7777UL);
        using (var server = new VirtualHardwareNode(new VirtualHardwareNodeOptions(
            HwAddr: 0x0000_0000_0001_0001UL,
            LinkBackend: vswitch,
            NetworkClock: vClock,
            NetworkRng: vRng,
            Name: "VSwitchServer")))
        using (var client = new VirtualHardwareNode(new VirtualHardwareNodeOptions(
            HwAddr: 0x0000_0000_0001_0002UL,
            LinkBackend: vswitch,
            NetworkClock: vClock,
            NetworkRng: vRng,
            Name: "VSwitchClient")))
        {
            server.Cache.PutLocal(bigBlock);
            var (haveMask, fetched) = await RunParityWorkflowAsync(
                client,
                server,
                bigBlock.Hash,
                missingHash,
                pumpAsync: () =>
                {
                    vClock.AdvanceMilliseconds(20);
                    vswitch.StepSwitch();
                    client.FlipNode.Tick();
                    server.FlipNode.Tick();
                    return Task.CompletedTask;
                }).ConfigureAwait(true);

            Assert.Equal(0b01u, haveMask);
            Assert.Equal(bigBlock.Hash, fetched.Hash);
            Assert.True(bigBlock.RawEnvelope.Span.SequenceEqual(fetched.RawEnvelope.Span));
            Assert.Equal(0UL, client.Nic.StatsSnapshot.RxDroppedNoCredit);
            Assert.Equal(0UL, client.Nic.StatsSnapshot.RxDroppedNoBuffer);
        }

        // 2. Real cross-platform loopback UdpEncapBackend path underneath NicEdgeActor -> NicFlipUnderlay!
        const ulong udpServerAddr = 0x0000_0000_0002_0001UL;
        const ulong udpClientAddr = 0x0000_0000_0002_0002UL;
        using var udpServerBackend = new UdpEncapBackend(new IPEndPoint(IPAddress.Loopback, 0));
        using var udpClientBackend = new UdpEncapBackend(new IPEndPoint(IPAddress.Loopback, 0));
        udpServerBackend.AddPeer(udpClientAddr, udpClientBackend.LocalEndPoint);
        udpClientBackend.AddPeer(udpServerAddr, udpServerBackend.LocalEndPoint);

        using (var server = new VirtualHardwareNode(new VirtualHardwareNodeOptions(
            HwAddr: udpServerAddr,
            LinkBackend: udpServerBackend,
            NetworkClock: SystemNetworkClock.Instance,
            NetworkRng: CryptoNetworkRng.Instance,
            Name: "UdpServer")))
        using (var client = new VirtualHardwareNode(new VirtualHardwareNodeOptions(
            HwAddr: udpClientAddr,
            LinkBackend: udpClientBackend,
            NetworkClock: SystemNetworkClock.Instance,
            NetworkRng: CryptoNetworkRng.Instance,
            Name: "UdpClient")))
        {
            server.Cache.PutLocal(bigBlock);
            var (haveMask, fetched) = await RunParityWorkflowAsync(
                client,
                server,
                bigBlock.Hash,
                missingHash,
                pumpAsync: async () =>
                {
                    client.FlipNode.Tick();
                    server.FlipNode.Tick();
                    await Task.Delay(5).ConfigureAwait(true);
                }).ConfigureAwait(true);

            Assert.Equal(0b01u, haveMask);
            Assert.Equal(bigBlock.Hash, fetched.Hash);
            Assert.True(bigBlock.RawEnvelope.Span.SequenceEqual(fetched.RawEnvelope.Span));
            Assert.True(client.Nic.StatsSnapshot.RxFrames > 0);
            Assert.True(server.Nic.StatsSnapshot.TxFrames > 0);
            Assert.Equal(0UL, client.Nic.StatsSnapshot.RxDroppedNoCredit);
            Assert.Equal(0UL, client.Nic.StatsSnapshot.RxDroppedNoBuffer);
        }
    }

    [Fact]
    public async Task FaultInjection_DeterministicDropsAndReordering_64KiBSackRecovery_OverNic()
    {
        var faults = new DeterministicFaultInjector();
        using var cluster = new VirtualHardwareCluster(nodeCount: 2, switchFaultInjector: faults);

        var bigPayload = new byte[HermjollObjectCodec.MaxBodySize];
        new DeterministicNetworkRng(0xDEAD_BEEF_1337_C0DEUL).Fill(bigPayload);
        var bigBlock = HermjollObject.CreateRawLeaf(bigPayload);
        cluster[0].Cache.PutLocal(bigBlock);

        // Complete initial hybrid PQ handshake cleanly before enabling deterministic transfer faults.
        await cluster.ConnectAsync(1, 0).ConfigureAwait(true);

        // Inject deterministic frame drops, frame reorderings, and link latency steps during the 64 KiB SACK transfer.
        var serverBaseTx = cluster[0].Nic.StatsSnapshot.TxFrames;
        faults.DropFrameSequence(serverBaseTx + 3);
        faults.DropFrameSequence(serverBaseTx + 11);
        faults.DropFrameSequence(serverBaseTx + 19);
        faults.DropFrameSequence(serverBaseTx + 27);
        faults.DropFrameSequence(serverBaseTx + 36);
        faults.ReorderFrameSequence(serverBaseTx + 5);
        faults.ReorderFrameSequence(serverBaseTx + 15);
        faults.ReorderFrameSequence(serverBaseTx + 29);
        faults.DelayIo(edgeTileId: 0, requestSequence: serverBaseTx + 7, delaySteps: 2);
        faults.DelayIo(edgeTileId: 0, requestSequence: serverBaseTx + 21, delaySteps: 3);

        var fetchTask = cluster[1].Cache.GetAsync(bigBlock.Hash);
        cluster.DrainCluster(() => fetchTask.IsCompleted, maxSteps: 300, stepMs: 35);

        var fetched = await fetchTask.WaitAsync(TestTimeout).ConfigureAwait(true);
        Assert.NotNull(fetched);
        Assert.Equal(bigBlock.Hash, fetched!.Hash);
        Assert.True(bigBlock.RawEnvelope.Span.SequenceEqual(fetched.RawEnvelope.Span));
        Assert.True(cluster.Switch.TotalFaultDroppedFrames >= 5, $"Expected >= 5 fault-dropped frames, got {cluster.Switch.TotalFaultDroppedFrames}.");
        Assert.True(faults.ReorderedFrameCount >= 3, $"Expected >= 3 reordered frames, got {faults.ReorderedFrameCount}.");
        Assert.True(faults.DelayedIoCount >= 2, $"Expected >= 2 delayed frames, got {faults.DelayedIoCount}.");
    }

    [Fact]
    public async Task PartitionHeal_SignedRootForkPreservation_MultiParentMerge_And_Rf3AntiEntropyRepair()
    {
        using var cluster = new VirtualHardwareCluster(nodeCount: 4);

        // Establish full mesh sessions from Node 0 -> {1, 2, 3} and Node 2 -> {3}.
        var s01 = await cluster.ConnectAsync(0, 1).ConfigureAwait(true);
        var s02 = await cluster.ConnectAsync(0, 2).ConfigureAwait(true);
        var s03 = await cluster.ConnectAsync(0, 3).ConfigureAwait(true);
        await cluster.ConnectAsync(2, 3).ConfigureAwait(true);

        var signer = SigningKeyPair.Generate(SigAlg.Ed25519);
        const uint namespaceTag = 42;
        var t1 = HermjollObject.CreateRawLeaf("root-state-v1"u8);
        var t2A = HermjollObject.CreateRawLeaf("root-state-v2-partition-A"u8);
        var t2B = HermjollObject.CreateRawLeaf("root-state-v2-partition-B"u8);
        var t3Merge = HermjollObject.CreateRawLeaf("root-state-v3-merged"u8);

        var r1 = HermjollObject.CreateSignedRoot(t1.Hash, [], seqEpoch: 1, clockTicks: 10, signer, namespaceTag);
        var rootKey = SignedRootKey.FromObject(r1);
        for (var i = 0; i < cluster.Nodes.Count; i++)
        {
            cluster[i].Cache.PutLocal(r1);
        }

        // Partition cluster into {0, 1} and {2, 3}.
        cluster.Partition([0, 1], [2, 3]);

        // Verify cross-partition traffic is blocked by VirtualSwitchBackend.
        _ = cluster[0].FlipNode.PingAsync(s02);
        cluster.DrainCluster(maxSteps: 5);
        Assert.True(cluster.Switch.TotalPartitionDroppedFrames > 0);

        // Concurrent partitioned writes on both sides of the split!
        var r2A = HermjollObject.CreateSignedRoot(t2A.Hash, [r1.Hash], seqEpoch: 2, clockTicks: 20, signer, namespaceTag);
        var r2B = HermjollObject.CreateSignedRoot(t2B.Hash, [r1.Hash], seqEpoch: 2, clockTicks: 21, signer, namespaceTag);
        cluster[0].Cache.PutLocal(r2A);
        cluster[1].Cache.PutLocal(r2A);
        cluster[2].Cache.PutLocal(r2B);
        cluster[3].Cache.PutLocal(r2B);

        // Heal network partition and run QuorumFresh SignedRoot sync over NicEdgeActor.
        cluster.Heal();
        var quorumTask = cluster[0].Cache.GetSignedRootAsync(
            rootKey,
            signer.SignerIdHint,
            namespaceTag,
            FreshnessMode.QuorumFresh,
            quorumK: 3);
        cluster.DrainCluster(() => quorumTask.IsCompleted);
        var resolution = await quorumTask.WaitAsync(TestTimeout).ConfigureAwait(true);

        Assert.NotNull(resolution);
        Assert.True(resolution!.IsForked, "Concurrent partitioned writes must be preserved as an explicit ForkSet.");
        Assert.Equal(2, resolution.Heads.Count);
        Assert.Contains(resolution.Heads, h => h.Hash == r2A.Hash);
        Assert.Contains(resolution.Heads, h => h.Hash == r2B.Hash);

        // Author multi-parent merge SignedRoot collapsing both fork heads into clean epoch 3.
        var r3Merge = HermjollObject.CreateSignedRoot(
            t3Merge.Hash,
            [r2A.Hash, r2B.Hash],
            seqEpoch: 3,
            clockTicks: 30,
            signer,
            namespaceTag);
        cluster[0].Cache.PutLocal(r3Merge);

        // Node 2 fetches updated SignedRoots from Node 0 over NicEdgeActor and collapses its ForkSet cleanly.
        Assert.True(cluster[2].FlipNode.TryGetSession(cluster[0].FlipNode.NodeId, out var s20));
        var syncTask = cluster[2].FlipNode.GetSignedRootsAsync(s20!, signer.SignerIdHint, namespaceTag);
        cluster.DrainCluster(() => syncTask.IsCompleted);
        var remoteHeads = await syncTask.WaitAsync(TestTimeout).ConfigureAwait(true);
        Assert.Single(remoteHeads);
        Assert.Equal(r3Merge.Hash, remoteHeads[0].Hash);
        Assert.True(cluster[2].SignedRoots.TryGetResolution(rootKey, out var mergedRes));
        Assert.False(mergedRes!.IsForked);
        Assert.Single(mergedRes.Heads);
        Assert.Equal(r3Merge.Hash, mergedRes.Heads[0].Hash);
        Assert.Equal(3UL, mergedRes.MaxSeqEpoch);

        // ReplicationManager RF = 3 anti-entropy repair over NicEdgeActor.
        var pinnedBlock = HermjollObject.CreateRawLeaf(new byte[4096]);
        cluster[0].Cache.PutLocal(pinnedBlock);
        Assert.True(cluster[0].Cache.TryPin(
            new PinRecord(pinnedBlock.Hash, PinKind.LocalPersistent, TargetReplicationFactor: 3),
            out _));

        var replicateTask = cluster[0].Replication.ReplicateObjectAsync(pinnedBlock.Hash, targetRf: 3, [s01, s02]);
        cluster.DrainCluster(() => replicateTask.IsCompleted);
        var rfBeforeDeparture = await replicateTask.WaitAsync(TestTimeout).ConfigureAwait(true);
        Assert.Equal(3, rfBeforeDeparture);
        Assert.True(cluster[1].Store.Contains(pinnedBlock.Hash));
        Assert.True(cluster[2].Store.Contains(pinnedBlock.Hash));
        Assert.False(cluster[3].Store.Contains(pinnedBlock.Hash));

        // Node 2 departs -> anti-entropy AuditAndRepair restores RF = 3 by pushing missing replica to Node 3!
        var repairTask = cluster[0].Replication.AuditAndRepairAsync([s01, s03]);
        cluster.DrainCluster(() => repairTask.IsCompleted);
        var repairedCount = await repairTask.WaitAsync(TestTimeout).ConfigureAwait(true);
        Assert.Equal(1, repairedCount);
        Assert.Equal(3, cluster[0].Replication.GetVerifiedReplicaCount(pinnedBlock.Hash));
        Assert.True(cluster[3].Store.Contains(pinnedBlock.Hash));
    }

    [Fact]
    public async Task NicFlipUnderlay_JumboMtu4096_ProtocolTagIsolation_InlineRxFastPath_And_LinkStateTransitions()
    {
        using var cluster = new VirtualHardwareCluster(nodeCount: 2, nicMtu: 4096);
        Assert.Equal(4096, cluster[0].Underlay.ActiveMtu);
        Assert.Equal(4096, cluster[1].Underlay.ActiveMtu);

        // Configure inline RX threshold = 64 on Node 1 so small frames traverse RxInlineFrame cleanly.
        Assert.True(cluster[1].Bus.Send(
            cluster[1].NicCap,
            NicCommandIds.ConfigureNic,
            payload: new NicConfig(4096, NicConfig.KeepPromiscuous, InlineRxThreshold: 64).Encode()).Succeeded);

        // Inject a non-FLIP (LinkDiscovery 0x88F1) inline frame -> ignored cleanly without polluting FLIP or RX pool.
        var nonFlipMeta = new byte[TxMeta.ByteSize + 12];
        new TxMeta(cluster[1].HwAddr, NicProtocolTags.LinkDiscovery, 0, 12).WriteTo(nonFlipMeta);
        Assert.True(cluster[0].Bus.Send(cluster[0].NicCap, NicCommandIds.TransmitInline, payload: nonFlipMeta).Succeeded);
        Assert.Equal(1L, cluster[1].Underlay.RxNonFlipIgnored);

        // Also inject a non-FLIP buffer-backed frame (IPv4 0x0800) -> ignored cleanly & RX BufferCap immediately re-posted!
        var rxDepthBefore = cluster[1].Nic.RxPoolDepth;
        var rawBufResp = cluster[0].Bus.Send(cluster[0].NicCap, NicCommandIds.AllocPacketBuffer, argument: 4096);
        Assert.True(rawBufResp.Succeeded);
        Assert.True(BufferCap.TryReadFrom(rawBufResp.PayloadBytes.Span, out var rawBuf));
        Assert.True(cluster[0].Bus.Send(
            cluster[0].NicCap,
            NicCommandIds.TransmitBuffer,
            payload: new TransmitBufferRequest(rawBuf, new TxMeta(cluster[1].HwAddr, NicProtocolTags.IPv4, 0, 256)).Encode()).Succeeded);
        Assert.Equal(2L, cluster[1].Underlay.RxNonFlipIgnored);
        Assert.Equal(rxDepthBefore, cluster[1].Nic.RxPoolDepth);
        Assert.True(cluster[0].Bus.Send(cluster[0].NicCap, NicCommandIds.FreePacketBuffer, payload: rawBuf.ToBytes()).Succeeded);

        // Establish FLIP session and fetch a full 64 KiB block over Jumbo 4096 MTU (~17 frames instead of ~60!).
        var bigPayload = new byte[HermjollObjectCodec.MaxBodySize];
        new DeterministicNetworkRng(0x4096_4096UL).Fill(bigPayload);
        var bigBlock = HermjollObject.CreateRawLeaf(bigPayload);
        cluster[0].Cache.PutLocal(bigBlock);

        await cluster.ConnectAsync(1, 0).ConfigureAwait(true);
        var txBefore = cluster[0].Nic.StatsSnapshot.TxFrames;
        var fetchTask = cluster[1].Cache.GetAsync(bigBlock.Hash);
        cluster.DrainCluster(() => fetchTask.IsCompleted);
        var fetched = await fetchTask.WaitAsync(TestTimeout).ConfigureAwait(true);
        var txDelta = cluster[0].Nic.StatsSnapshot.TxFrames - txBefore;

        Assert.NotNull(fetched);
        Assert.Equal(bigBlock.Hash, fetched!.Hash);
        Assert.True(txDelta <= 24, $"Expected Jumbo 4096 MTU 64 KiB transfer in <= 24 frames, took {txDelta}.");

        // Link state transition updates NicFlipUnderlay.IsLinkUp deterministically.
        Assert.True(cluster[1].Underlay.IsLinkUp);
        cluster[1].Nic.SetLinkState(linkUp: false);
        Assert.False(cluster[1].Underlay.IsLinkUp);
        cluster[1].Nic.SetLinkState(linkUp: true);
        Assert.True(cluster[1].Underlay.IsLinkUp);

        // Negative controls: non-L2 endpoint and oversize datagram reject with TransportException.
        var badEpEx = Assert.Throws<TransportException>(() =>
            cluster[0].Underlay.Send(new UnderlayEndpoint("127.0.0.1", 4318, IsL2: false), "hi"u8));
        Assert.Equal(TransportErrorCode.InvalidPacket, badEpEx.ErrorCode);

        var oversizeEx = Assert.Throws<TransportException>(() =>
            cluster[0].Underlay.Send(cluster[1].L2Endpoint, new byte[4097]));
        Assert.Equal(TransportErrorCode.InvalidPacket, oversizeEx.ErrorCode);
    }

    private static async Task FetchFullDagAsync(
        TieredCacheEngine cache,
        ContentHash rootHash,
        VirtualHardwareCluster cluster)
    {
        var visited = new HashSet<ContentHash>();
        var queue = new Queue<ContentHash>();
        queue.Enqueue(rootHash);
        visited.Add(rootHash);

        while (queue.Count > 0)
        {
            var currentHash = queue.Dequeue();
            var task = cache.GetAsync(currentHash);
            cluster.DrainCluster(() => task.IsCompleted);
            var obj = await task.WaitAsync(TestTimeout).ConfigureAwait(true);
            Assert.NotNull(obj);

            var links = obj!.Links.Span;
            for (var i = 0; i < links.Length; i++)
            {
                if (visited.Add(links[i]))
                {
                    queue.Enqueue(links[i]);
                }
            }
        }
    }

    private static async Task<(uint HaveMask, HermjollObject FetchedBlock)> RunParityWorkflowAsync(
        VirtualHardwareNode client,
        VirtualHardwareNode server,
        ContentHash presentHash,
        ContentHash missingHash,
        Func<Task> pumpAsync)
    {
        var sw = Stopwatch.StartNew();
        var connectTask = client.FlipNode.ConnectAsync(server.L2Endpoint);
        while (!connectTask.IsCompleted && sw.Elapsed < TestTimeout)
        {
            await pumpAsync().ConfigureAwait(true);
        }

        var session = await connectTask.WaitAsync(TestTimeout).ConfigureAwait(true);
        Assert.Equal(server.FlipNode.NodeId, session.RemoteNodeId);

        sw.Restart();
        var haveTask = client.FlipNode.HaveQueryAsync(session, [presentHash, missingHash]);
        while (!haveTask.IsCompleted && sw.Elapsed < TestTimeout)
        {
            await pumpAsync().ConfigureAwait(true);
        }

        var haveMask = await haveTask.WaitAsync(TestTimeout).ConfigureAwait(true);

        sw.Restart();
        var fetchTask = client.Cache.GetAsync(presentHash);
        while (!fetchTask.IsCompleted && sw.Elapsed < TestTimeout)
        {
            await pumpAsync().ConfigureAwait(true);
        }

        var fetched = await fetchTask.WaitAsync(TestTimeout).ConfigureAwait(true);
        Assert.NotNull(fetched);
        return (haveMask, fetched!);
    }
}
