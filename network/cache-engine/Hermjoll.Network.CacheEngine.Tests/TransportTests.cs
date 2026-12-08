using System.Net;
using System.Text;
using Hermjoll.Network.CacheEngine.Store;
using Hermjoll.Network.CacheEngine.Transport;
using Laeradr.Isa.Model;
using Xunit;

namespace Hermjoll.Network.CacheEngine.Tests;

public sealed class TransportTests
{
    [Theory]
    [InlineData(SuiteId.HybridX25519MlKem768ChaCha20, SigAlg.Ed25519)]
    [InlineData(SuiteId.HybridX25519MlKem768Aes256Gcm, SigAlg.Ed25519)]
    [InlineData(SuiteId.HybridX25519MlKem768ChaCha20, SigAlg.MlDsa65)]
    [InlineData(SuiteId.HybridX25519MlKem768ChaCha20, SigAlg.HybridEd25519MlDsa65)]
    [InlineData(SuiteId.ClassicalX25519ChaCha20, SigAlg.Ed25519)]
    public async Task Handshake_PqHybridAndAgileSignatures_EstablishAuthenticatedSession(SuiteId suite, SigAlg sigAlg)
    {
        var net = new SimulatedFlipNetwork();
        var cfg = new FlipPeerConfig(DefaultSuite: suite, AllowClassicalSuite: suite == SuiteId.ClassicalX25519ChaCha20);
        using var uA = net.AttachNode(new UnderlayEndpoint("10.0.0.1", 4318));
        using var uB = net.AttachNode(new UnderlayEndpoint("10.0.0.2", 4318));
        using var nodeA = new FlipPeerNode(uA, SigningKeyPair.Generate(sigAlg), new InMemoryContentStore(), net.Clock, net.Rng, cfg);
        using var nodeB = new FlipPeerNode(uB, SigningKeyPair.Generate(sigAlg), new InMemoryContentStore(), net.Clock, net.Rng, cfg);

        var connectTask = nodeA.ConnectAsync(uB.LocalEndpoint, suite);
        net.DrainAll();
        var session = await connectTask.ConfigureAwait(true);

        Assert.Equal(nodeB.NodeId, session.RemoteNodeId);
        Assert.Equal(suite, session.SuiteId);
        Assert.Equal(1, nodeA.ActiveSessionCount);
        Assert.Equal(1, nodeB.ActiveSessionCount);

        var pingTask = nodeA.PingAsync(session);
        net.DrainAll();
        var rtt = await pingTask.ConfigureAwait(true);
        Assert.True(rtt >= 0);
    }

    [Fact]
    public void AntiReplayWindow_And_AeadHeaderTamper_DropDeterministically()
    {
        var window = new ReplayWindow();
        Assert.False(window.Check(0));
        Assert.True(window.TryAccept(1));
        Assert.False(window.TryAccept(1)); // duplicate
        Assert.True(window.TryAccept(100));
        Assert.True(window.TryAccept(50));  // out-of-order within 256
        Assert.False(window.TryAccept(50)); // duplicate out-of-order
        Assert.True(window.TryAccept(300));
        Assert.False(window.TryAccept(44)); // 300 - 44 == 256 -> outside window!
        Assert.True(window.TryAccept(45));  // 300 - 45 == 255 -> still inside window!
        Assert.True(window.TryAccept(700)); // jump > 256 resets bitmask cleanly

        // Full packet AEAD tamper + replay test on wire codec
        var id = SigningKeyPair.Generate(SigAlg.Ed25519);
        var nodeId = NodeId.Derive(id.Algorithm, id.PublicKey.Span);
        var key = new byte[32];
        new DeterministicNetworkRng(99).Fill(key);

        var pkt = FlipWireCodec.EncodeEncryptedPacket(
            PacketKind.SessionData,
            FlipPacketFlags.None,
            hopLimit: 8,
            sessionId: 77,
            packetSeq: 1,
            nodeId,
            SuiteId.HybridX25519MlKem768ChaCha20,
            key,
            "secret-frame"u8);

        var rw = new ReplayWindow();
        Assert.True(FlipWireCodec.TryDecodeHeader(pkt, out var hdr));

        // Tamper 1 bit in header AAD (hop_limit) -> MUST fail decryption and NOT advance ReplayWindow!
        var tamperedHdr = (byte[])pkt.Clone();
        tamperedHdr[6] ^= 0x01;
        Assert.True(FlipWireCodec.TryDecodeHeader(tamperedHdr, out var badHdr));
        Assert.False(FlipWireCodec.TryDecryptPacket(tamperedHdr, badHdr, SuiteId.HybridX25519MlKem768ChaCha20, key, rw, out _));
        Assert.Equal(0UL, rw.HighestSeq);

        // Original packet still succeeds once, then replay MUST fail!
        Assert.True(FlipWireCodec.TryDecryptPacket(pkt, hdr, SuiteId.HybridX25519MlKem768ChaCha20, key, rw, out var pt));
        Assert.Equal("secret-frame"u8.ToArray(), pt);
        Assert.False(FlipWireCodec.TryDecryptPacket(pkt, hdr, SuiteId.HybridX25519MlKem768ChaCha20, key, rw, out _));
    }

    [Fact]
    public async Task HandshakeCookie_UdpFloodProtection_ZeroSessionAllocationUntilCookieRetry()
    {
        var net = new SimulatedFlipNetwork();
        var serverCfg = new FlipPeerConfig(RequireHandshakeCookie: true);
        using var uClient = net.AttachNode(new UnderlayEndpoint("10.0.1.1", 4318));
        using var uServer = net.AttachNode(new UnderlayEndpoint("10.0.1.2", 4318));
        using var client = new FlipPeerNode(uClient, SigningKeyPair.Generate(SigAlg.Ed25519), new InMemoryContentStore(), net.Clock, net.Rng);
        using var server = new FlipPeerNode(uServer, SigningKeyPair.Generate(SigAlg.Ed25519), new InMemoryContentStore(), net.Clock, net.Rng, serverCfg);

        // Flood 25 unauthenticated HandshakeInit packets from spoofed endpoints -> zero session allocation!
        var attackerKey = SigningKeyPair.Generate(SigAlg.Ed25519);
        var attackerNodeId = NodeId.Derive(attackerKey.Algorithm, attackerKey.PublicKey.Span);
        for (ulong i = 1; i <= 25; i++)
        {
            var spoofEp = new UnderlayEndpoint($"198.51.100.{i}", 50000);
            var (floodInit, _) = FlipHandshake.CreateInitiatorHello(
                attackerKey,
                attackerNodeId,
                SuiteId.HybridX25519MlKem768ChaCha20,
                initiatorSessionId: 1000 + i,
                uServer.LocalEndpoint,
                net.Clock.NowTicks);
            using var spoofUnderlay = net.AttachNode(spoofEp, activeMtu: 4096);
            var pkt = FlipWireCodec.EncodePlainPacket(PacketKind.HandshakeInit, FlipPacketFlags.None, 8, 1000 + i, 0, attackerNodeId, floodInit);
            spoofUnderlay.Send(uServer.LocalEndpoint, pkt);
        }

        net.DrainAll();
        Assert.Equal(0, server.ActiveSessionCount);
        Assert.Equal(25, server.HandshakeCookiesSent);

        // Legitimate client completes cookie retry automatically!
        var connectTask = client.ConnectAsync(uServer.LocalEndpoint);
        net.DrainAll();
        var session = await connectTask.ConfigureAwait(true);
        Assert.Equal(server.NodeId, session.RemoteNodeId);
        Assert.Equal(1, server.ActiveSessionCount);
    }

    [Fact]
    public void FlipRouteTable_RejectsSpoofedHereIsAndStaleRouteEpoch()
    {
        var table = new FlipRouteTable(capacity: 2);
        var actorKey = SigningKeyPair.Generate(SigAlg.Ed25519);
        var attackerKey = SigningKeyPair.Generate(SigAlg.Ed25519);
        var hostA = NodeId.Derive(SigAlg.Ed25519, SigningKeyPair.Generate(SigAlg.Ed25519).PublicKey.Span);
        var hostB = NodeId.Derive(SigAlg.Ed25519, SigningKeyPair.Generate(SigAlg.Ed25519).PublicKey.Span);
        var epA = new UnderlayEndpoint("10.0.2.1", 4318);
        var epB = new UnderlayEndpoint("10.0.2.2", 4318);

        var proofEpoch2 = HereIsProof.Create(actorKey, hostA, epA, routeEpoch: 2, nonce: 11);
        Assert.True(table.TryApplyHereIs(proofEpoch2, hopCount: 1, expiresAtTicks: 10_000, expectedNonce: 11));

        // Stale route_epoch (1 <= 2) MUST be rejected without poisoning route table!
        var staleProof = HereIsProof.Create(actorKey, hostB, epB, routeEpoch: 1, nonce: 12);
        Assert.False(table.TryApplyHereIs(staleProof, hopCount: 1, expiresAtTicks: 10_000));
        Assert.True(table.TryLookup(proofEpoch2.FlipAddr, nowTicks: 100, out var current));
        Assert.Equal(hostA, current.HostNodeId);
        Assert.Equal(2UL, current.RouteEpoch);

        // Spoofed signature (wrong signing key claiming actor's FlipAddr) MUST be rejected!
        var forgedSig = attackerKey.Sign(HereIsProof.ComputeTranscript(proofEpoch2.FlipAddr, hostB, routeEpoch: 99, nonce: 13));
        var spoofedProof = new HereIsProof(
            proofEpoch2.FlipAddr,
            hostB,
            epB,
            routeEpoch: 99,
            nonce: 13,
            SigAlg.Ed25519,
            actorKey.GetPublicKeyCopy(),
            forgedSig);
        Assert.False(table.TryApplyHereIs(spoofedProof, hopCount: 1, expiresAtTicks: 10_000));
        Assert.True(table.TryLookup(proofEpoch2.FlipAddr, nowTicks: 100, out current));
        Assert.Equal(hostA, current.HostNodeId);

        // Higher valid route_epoch atomically supersedes route!
        var proofEpoch3 = HereIsProof.Create(actorKey, hostB, epB, routeEpoch: 3, nonce: 14);
        Assert.True(table.TryApplyHereIs(proofEpoch3, hopCount: 1, expiresAtTicks: 10_000));
        Assert.True(table.TryLookup(proofEpoch2.FlipAddr, nowTicks: 100, out current));
        Assert.Equal(hostB, current.HostNodeId);
        Assert.Equal(3UL, current.RouteEpoch);
    }

    [Fact]
    public async Task BlockSackTransfer_64KiB_Under20PercentDropAndReorder_CompletesBitIdentically()
    {
        var net = new SimulatedFlipNetwork(
            rng: new DeterministicNetworkRng(0xCAFE_1234_5678_9ABCuL),
            faultProfile: FaultProfile.Clean);

        var serverStore = new InMemoryContentStore();
        var bigPayload = new byte[HermjollObjectCodec.MaxBodySize];
        new DeterministicNetworkRng(42).Fill(bigPayload);
        var block = HermjollObject.CreateRawLeaf(bigPayload);
        serverStore.Put(block);

        using var uClient = net.AttachNode(new UnderlayEndpoint("10.0.3.1", 4318), activeMtu: FlipWireHeader.DefaultWanMtu);
        using var uServer = net.AttachNode(new UnderlayEndpoint("10.0.3.2", 4318), activeMtu: FlipWireHeader.DefaultWanMtu);
        using var client = new FlipPeerNode(uClient, SigningKeyPair.Generate(SigAlg.Ed25519), new InMemoryContentStore(), net.Clock, net.Rng);
        using var server = new FlipPeerNode(uServer, SigningKeyPair.Generate(SigAlg.Ed25519), serverStore, net.Clock, net.Rng);

        var connectTask = client.ConnectAsync(uServer.LocalEndpoint);
        net.DrainAll();
        var session = await connectTask.ConfigureAwait(true);

        // Enable 20% deterministic frame drop + 30% packet reordering AFTER handshake!
        net.Faults = new FaultProfile(DropProbability: 0.20, ReorderProbability: 0.30, MinLatencyMs: 2, MaxLatencyMs: 8, ReorderExtraDelayMs: 20);

        var fetchTask = client.GetBlockAsync(session, block.Hash);
        for (var round = 0; round < 120 && !fetchTask.IsCompleted; round++)
        {
            net.Step(advanceMs: 25);
            client.Tick();
            server.Tick();
        }

        Assert.True(fetchTask.IsCompletedSuccessfully);
        var fetched = await fetchTask.ConfigureAwait(true);
        Assert.NotNull(fetched);
        Assert.Equal(block.Hash, fetched!.Hash);
        Assert.True(block.RawEnvelope.Span.SequenceEqual(fetched.RawEnvelope.Span));
        Assert.True(net.TotalDroppedDatagrams > 0, "Expected deterministic fault injector to drop packets.");
    }

    [Fact]
    public void BlockReassembler_OneBitFlipInFragment_EmitsHashMismatch()
    {
        var block = HermjollObject.CreateRawLeaf(new byte[5000]);
        var frags = BlockFragmenter.Fragment(transferId: 55, block.RawEnvelope, maxFragmentPayload: 1104);
        Assert.True(frags.Length > 1);

        // Corrupt 1 bit in fragment 2
        var badData = frags[2].Data.ToArray();
        badData[10] ^= 0x01;
        frags[2] = frags[2] with { Data = badData };

        var reassembler = new BlockReassembler(transferId: 55, block.Hash, maxFragmentPayload: 1104);
        BlockSackStatus status = BlockSackStatus.InProgress;
        for (var i = frags.Length - 1; i >= 0; i--)
        {
            status = reassembler.AddFragment(frags[i]);
        }

        Assert.Equal(BlockSackStatus.HashMismatch, status);
        Assert.Null(reassembler.VerifiedObject);
    }

    [Fact]
    public async Task CausalActorSend_TransparentMigration_DeliversExactOrderWithZeroLossOrDup()
    {
        var net = new SimulatedFlipNetwork();
        using var uA = net.AttachNode(new UnderlayEndpoint("10.0.4.1", 4318));
        using var uB = net.AttachNode(new UnderlayEndpoint("10.0.4.2", 4318));
        using var uC = net.AttachNode(new UnderlayEndpoint("10.0.4.3", 4318));
        using var nodeA = new FlipPeerNode(uA, SigningKeyPair.Generate(SigAlg.Ed25519), new InMemoryContentStore(), net.Clock, net.Rng);
        using var nodeB = new FlipPeerNode(uB, SigningKeyPair.Generate(SigAlg.Ed25519), new InMemoryContentStore(), net.Clock, net.Rng);
        using var nodeC = new FlipPeerNode(uC, SigningKeyPair.Generate(SigAlg.Ed25519), new InMemoryContentStore(), net.Clock, net.Rng);

        var actorKey = SigningKeyPair.Generate(SigAlg.Ed25519);
        var senderActorKey = SigningKeyPair.Generate(SigAlg.Ed25519);
        var senderAddr = FlipAddr.Derive(senderActorKey.Algorithm, senderActorKey.PublicKey.Span);

        var delivered = new List<string>();
        var actorAddr = nodeA.RegisterActor(actorKey, routeEpoch: 1, m => delivered.Add($"A:{m.CausalSeq}:{Encoding.UTF8.GetString(m.Payload.Span)}"));

        // Pre-connect C -> A and C -> B
        var cA = nodeC.ConnectAsync(uA.LocalEndpoint);
        var cB = nodeC.ConnectAsync(uB.LocalEndpoint);
        net.DrainAll();
        await Task.WhenAll(cA, cB).ConfigureAwait(true);

        // Locate actor on Node A
        var loc = nodeC.LocateActorAsync(actorAddr);
        net.DrainAll();
        var proofA = await loc.ConfigureAwait(true);
        Assert.Equal(nodeA.NodeId, proofA.HostNodeId);

        // Send messages 1..3 while actor is on Node A
        var t1 = nodeC.SendActorMessageAsync(actorAddr, senderAddr, "m1"u8.ToArray());
        var t2 = nodeC.SendActorMessageAsync(actorAddr, senderAddr, "m2"u8.ToArray());
        var t3 = nodeC.SendActorMessageAsync(actorAddr, senderAddr, "m3"u8.ToArray());
        net.DrainAll();
        Assert.All(await Task.WhenAll(t1, t2, t3).ConfigureAwait(true), Assert.True);

        // Migrate actor (linear endpoint key + causal watermarks + bumped route_epoch = 2) from Node A -> Node B!
        var watermarks = nodeA.UnregisterActor(actorAddr, migratedToHost: nodeB.NodeId, newRouteEpoch: 2);
        nodeB.RegisterActor(actorKey, routeEpoch: 2, m => delivered.Add($"B:{m.CausalSeq}:{Encoding.UTF8.GetString(m.Payload.Span)}"), watermarks);

        // Send messages 4..6 while C still has stale route to A -> ActorNotHere -> LOCATE -> HEREIS -> retransmit!
        var t4 = nodeC.SendActorMessageAsync(actorAddr, senderAddr, "m4"u8.ToArray());
        var t5 = nodeC.SendActorMessageAsync(actorAddr, senderAddr, "m5"u8.ToArray());
        var t6 = nodeC.SendActorMessageAsync(actorAddr, senderAddr, "m6"u8.ToArray());

        for (var i = 0; i < 60 && !(t4.IsCompleted && t5.IsCompleted && t6.IsCompleted); i++)
        {
            net.Step(30);
            nodeC.Tick();
        }

        Assert.All(await Task.WhenAll(t4, t5, t6).ConfigureAwait(true), Assert.True);
        Assert.True(nodeC.RouteTable.TryLookup(actorAddr, net.Clock.NowTicks, out var route));
        Assert.Equal(nodeB.NodeId, route.HostNodeId);
        Assert.Equal(2UL, route.RouteEpoch);
        Assert.Equal(["A:1:m1", "A:2:m2", "A:3:m3", "B:4:m4", "B:5:m5", "B:6:m6"], delivered);
    }

    [Fact]
    public async Task XorDht_OverAuthenticatedChannels_AnnouncesAndFindsProviders()
    {
        var net = new SimulatedFlipNetwork();
        using var uProvider = net.AttachNode(new UnderlayEndpoint("10.0.5.1", 4318));
        using var uDht = net.AttachNode(new UnderlayEndpoint("10.0.5.2", 4318));
        using var uSeeker = net.AttachNode(new UnderlayEndpoint("10.0.5.3", 4318));

        var providerStore = new InMemoryContentStore();
        var block = HermjollObject.CreateRawLeaf("dht-discovered-block"u8);
        providerStore.Put(block);

        using var provider = new FlipPeerNode(uProvider, SigningKeyPair.Generate(SigAlg.Ed25519), providerStore, net.Clock, net.Rng);
        using var dhtNode = new FlipPeerNode(uDht, SigningKeyPair.Generate(SigAlg.Ed25519), new InMemoryContentStore(), net.Clock, net.Rng);
        using var seeker = new FlipPeerNode(uSeeker, SigningKeyPair.Generate(SigAlg.Ed25519), new InMemoryContentStore(), net.Clock, net.Rng);

        var pSessTask = provider.ConnectAsync(uDht.LocalEndpoint);
        var sSessTask = seeker.ConnectAsync(uDht.LocalEndpoint);
        net.DrainAll();
        var pSess = await pSessTask.ConfigureAwait(true);
        var sSess = await sSessTask.ConfigureAwait(true);

        provider.AnnounceProvider(pSess, block.Hash, ttlTicks: 60_000);
        net.DrainAll();

        var findProvTask = seeker.FindProvidersAsync(sSess, block.Hash);
        var findNodesTask = seeker.FindNodesAsync(sSess, block.Hash);
        net.DrainAll();

        var providers = await findProvTask.ConfigureAwait(true);
        var closestNodes = await findNodesTask.ConfigureAwait(true);
        Assert.Contains(providers, p => p.PeerNodeId == provider.NodeId && p.Endpoint == uProvider.LocalEndpoint);
        Assert.NotEmpty(closestNodes);

        // Connect directly to discovered provider and fetch block!
        var directSessTask = seeker.ConnectAsync(providers[0].Endpoint);
        net.DrainAll();
        var directSess = await directSessTask.ConfigureAwait(true);
        var fetchTask = seeker.GetBlockAsync(directSess, block.Hash);
        net.DrainAll();
        var fetched = await fetchTask.ConfigureAwait(true);
        Assert.NotNull(fetched);
        Assert.Equal(block.Hash, fetched!.Hash);
    }

    [Fact]
    public async Task RealUdpLoopback_HybridPqHandshakeHaveQueryAnd64KiBFetch()
    {
        using var uServer = new UdpFlipUnderlay(IPAddress.Loopback, port: 0);
        using var uClient = new UdpFlipUnderlay(IPAddress.Loopback, port: 0);

        var serverStore = new InMemoryContentStore();
        var payload = new byte[HermjollObjectCodec.MaxBodySize];
        new DeterministicNetworkRng(777).Fill(payload);
        var bigBlock = HermjollObject.CreateRawLeaf(payload);
        var missingHash = HermjollObject.CreateRawLeaf("not-stored"u8).Hash;
        serverStore.Put(bigBlock);

        using var server = new FlipPeerNode(uServer, SigningKeyPair.Generate(SigAlg.Ed25519), serverStore);
        using var client = new FlipPeerNode(uClient, SigningKeyPair.Generate(SigAlg.Ed25519), new InMemoryContentStore());

        var session = await client.ConnectAsync(uServer.LocalEndpoint).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(true);
        Assert.Equal(server.NodeId, session.RemoteNodeId);

        var haveMask = await client.HaveQueryAsync(session, [bigBlock.Hash, missingHash]).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(true);
        Assert.Equal(0b01u, haveMask);

        var fetched = await client.GetBlockAsync(session, bigBlock.Hash).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(true);
        Assert.NotNull(fetched);
        Assert.Equal(bigBlock.Hash, fetched!.Hash);
        Assert.True(bigBlock.RawEnvelope.Span.SequenceEqual(fetched.RawEnvelope.Span));
    }
}
