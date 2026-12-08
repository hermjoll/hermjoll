using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Hermjoll.Network.CacheEngine.Cache;
using Hermjoll.Network.CacheEngine.Store;
using Hermjoll.Network.CacheEngine.Transport;
using Laeradr.Isa.Model;
using Xunit;

namespace Hermjoll.Network.CacheEngine.Tests;

public sealed class AuditRegressionTests
{
    // -------------------------------------------------------------------------
    // Defect #1: ValidateMerkleDag & PinSet.VerifyCompleteDag shared subtree height
    // -------------------------------------------------------------------------
    [Fact]
    public void Defect01_SharedSubtreeVisitedShallowThenDeep_DetectsHeightLimitExceeded()
    {
        var store = new InMemoryContentStore();

        // Build a shared chain of height 10 (10 MerkleBranch levels above a RawLeaf).
        var leaf = HermjollObject.CreateRawLeaf("shared-leaf"u8);
        store.Put(leaf);
        var shared = leaf;
        for (var i = 0; i < 10; i++)
        {
            shared = HermjollObject.CreateMerkleBranch([new BranchEntry(shared.Hash, shared.Header.LogicalSize)]);
            store.Put(shared);
        }

        // Shallow path: root -> left1 -> shared (shared is at depth 2 => 2 + 10 = 12 <= 32).
        var shallowBranch = HermjollObject.CreateMerkleBranch([new BranchEntry(shared.Hash, shared.Header.LogicalSize)]);
        store.Put(shallowBranch);

        // Deep path: 25 branch hops above shared (shared is at depth 26 => 26 + 10 = 36 > 32!).
        var deepNode = shared;
        for (var i = 0; i < 25; i++)
        {
            deepNode = HermjollObject.CreateMerkleBranch([new BranchEntry(deepNode.Hash, deepNode.Header.LogicalSize)]);
            store.Put(deepNode);
        }

        var exceedingRoot = HermjollObject.CreateMerkleBranch(
        [
            new BranchEntry(shallowBranch.Hash, shallowBranch.Header.LogicalSize),
            new BranchEntry(deepNode.Hash, deepNode.Header.LogicalSize),
        ]);
        store.Put(exceedingRoot);

        // ValidateMerkleDag MUST throw HeightLimitExceeded even though 'shared' was first visited at depth 2!
        var ex = Assert.Throws<StoreException>(() => HermjollObjectCodec.ValidateMerkleDag(exceedingRoot.Hash, store));
        Assert.Equal(StoreErrorCode.HeightLimitExceeded, ex.ErrorCode);

        // PinSet.TryPin(RecursiveDag) MUST ALSO reject the same DAG!
        var pinSet = new PinSet();
        Assert.False(pinSet.TryPin(new PinRecord(exceedingRoot.Hash, PinKind.RecursiveDag), store, out _));
        Assert.Equal(0, pinSet.PinCount);

        // Positive control: shared at depth 2 and depth 20 => max depth = 20 + 10 = 30 <= 32.
        var okDeep = shared;
        for (var i = 0; i < 19; i++)
        {
            okDeep = HermjollObject.CreateMerkleBranch([new BranchEntry(okDeep.Hash, okDeep.Header.LogicalSize)]);
            store.Put(okDeep);
        }

        var validRoot = HermjollObject.CreateMerkleBranch(
        [
            new BranchEntry(shallowBranch.Hash, shallowBranch.Header.LogicalSize),
            new BranchEntry(okDeep.Hash, okDeep.Header.LogicalSize),
        ]);
        store.Put(validRoot);

        Assert.Equal(30, HermjollObjectCodec.ValidateMerkleDag(validRoot.Hash, store));
        Assert.True(pinSet.TryPin(new PinRecord(validRoot.Hash, PinKind.RecursiveDag), store, out var missing));
        Assert.Null(missing);
    }

    // -------------------------------------------------------------------------
    // Defect #2: ContentChunker.SeekLeaf / ReadRange validation
    // -------------------------------------------------------------------------
    [Fact]
    public void Defect02_ContentChunker_RejectsMismatchedChildSize_CompressedLeaf_And_BadOffsets()
    {
        var store = new InMemoryContentStore();
        var leaf = HermjollObject.CreateRawLeaf("abcd"u8);
        store.Put(leaf);

        // Branch lies about child's SubtreeBytes (claims 100 instead of 4).
        var lyingBranch = HermjollObject.CreateMerkleBranch([new BranchEntry(leaf.Hash, 100)]);
        store.Put(lyingBranch);

        var ex1 = Assert.Throws<StoreException>(() => ContentChunker.ReadRange(lyingBranch.Hash, store, 0, 4));
        Assert.Equal(StoreErrorCode.InvalidEnvelope, ex1.ErrorCode);

        // Compressed RawLeaf (ObjectFlags.CompressedZstd) with larger LogicalSize than payload must be rejected cleanly.
        var compressedRaw = new byte[HermjollObjectCodec.HeaderSize + 4];
        var compHeader = new HermjollObjectHeader(
            Version: 1,
            HashAlg.Sha256,
            ObjectKind.RawLeaf,
            ObjectFlags.CompressedZstd,
            LinkCount: 0,
            PayloadLength: 4,
            LogicalSize: 1000,
            SchemaOrCodecTag: 0,
            Reserved: 0);
        WriteHeaderBytes(compressedRaw, compHeader);
        "zstd"u8.CopyTo(compressedRaw.AsSpan(HermjollObjectCodec.HeaderSize));
        var compLeaf = HermjollObjectCodec.Decode(compressedRaw);
        store.Put(compLeaf);

        var ex2 = Assert.Throws<StoreException>(() => ContentChunker.ReadRange(compLeaf.Hash, store, 500, 10));
        Assert.Equal(StoreErrorCode.InvalidEnvelope, ex2.ErrorCode);

        // Encrypted MerkleBranch rejected during seek.
        var (encBranch, _) = ObjectEncryption.Encrypt(lyingBranch);
        store.Put(encBranch);
        var ex3 = Assert.Throws<StoreException>(() => ContentChunker.ReadRange(encBranch.Hash, store, 0, 4));
        Assert.Equal(StoreErrorCode.InvalidEnvelope, ex3.ErrorCode);

        // Edge cases on ReadRange & FastCDC chunk lengths
        Assert.Empty(ContentChunker.ReadRange(leaf.Hash, store, offset: 0, length: 0));
        Assert.Empty(ContentChunker.ReadRange(leaf.Hash, store, offset: 100, length: 4));
        Assert.Equal([0], ContentChunker.ComputeFastCdcChunkLengths([]));
        var smallFastCdc = ContentChunker.ChunkFastCdc("tiny"u8, store);
        Assert.Equal("tiny"u8.ToArray(), ContentChunker.ReadRange(smallFastCdc, store, 0, 10));
    }

    // -------------------------------------------------------------------------
    // Defect #3: HandshakeInit cookie in fixed prefix + _handshakeFrags DoS caps & expiry
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Defect03_HandshakeCookieInFragment0_And_HandshakeFragsCapAndExpiry()
    {
        var key = SigningKeyPair.Generate(SigAlg.MlDsa65);
        var nodeId = NodeId.Derive(key.Algorithm, key.PublicKey.Span);
        var fakeCookie = new byte[HandshakeCookieService.CookieLength];
        new DeterministicNetworkRng(33).Fill(fakeCookie);

        var (initPayload, _) = FlipHandshake.CreateInitiatorHello(
            key,
            nodeId,
            SuiteId.HybridX25519MlKem768ChaCha20,
            initiatorSessionId: 0x1122334455667788UL,
            new UnderlayEndpoint("10.1.0.2", 4318),
            timestampTicks: 1000,
            cookie: fakeCookie);

        // Even truncated to 200 bytes (well below 1200 B WAN fragment 0), TryExtractInitHeaderFields MUST succeed!
        Assert.True(FlipHandshake.TryExtractInitHeaderFields(initPayload.AsSpan(0, 200), out var suite, out var sid, out var extractedCookie));
        Assert.Equal(SuiteId.HybridX25519MlKem768ChaCha20, suite);
        Assert.Equal(0x1122334455667788UL, sid);
        Assert.True(fakeCookie.AsSpan().SequenceEqual(extractedCookie));

        // 1200 B WAN MTU server with RequireHandshakeCookie = true:
        // Fragmented floods (frag 0 without cookie AND bogus frag 1 without frag 0) allocate ZERO _handshakeFrags!
        var net = new SimulatedFlipNetwork();
        using var uServer = net.AttachNode(new UnderlayEndpoint("10.1.0.10", 4318), activeMtu: FlipWireHeader.DefaultWanMtu);
        using var uClient = net.AttachNode(new UnderlayEndpoint("10.1.0.11", 4318), activeMtu: FlipWireHeader.DefaultWanMtu);
        using var server = new FlipPeerNode(
            uServer,
            SigningKeyPair.Generate(SigAlg.Ed25519),
            new InMemoryContentStore(),
            net.Clock,
            net.Rng,
            new FlipPeerConfig(RequireHandshakeCookie: true, MaxConcurrentTransfers: 4));
        using var client = new FlipPeerNode(
            uClient,
            SigningKeyPair.Generate(SigAlg.Ed25519),
            new InMemoryContentStore(),
            net.Clock,
            net.Rng);

        using var uAttacker = net.AttachNode(new UnderlayEndpoint("198.51.100.99", 55555), activeMtu: FlipWireHeader.DefaultWanMtu);
        // Send 20 bogus fragIdx=1 packets without fragIdx=0 or valid cookie
        for (ulong msgId = 1; msgId <= 20; msgId++)
        {
            var fragBuf = new byte[13 + 100];
            BinaryPrimitives.WriteUInt64LittleEndian(fragBuf.AsSpan(0, 8), msgId);
            BinaryPrimitives.WriteUInt16LittleEndian(fragBuf.AsSpan(8, 2), 1); // fragIdx = 1
            BinaryPrimitives.WriteUInt16LittleEndian(fragBuf.AsSpan(10, 2), 3); // fragCount = 3
            fragBuf[12] = 0; // fragCookieLen = 0
            var pkt = FlipWireCodec.EncodePlainPacket(PacketKind.HandshakeInit, FlipPacketFlags.Fragmented, 8, msgId, 1, nodeId, fragBuf);
            uAttacker.Send(uServer.LocalEndpoint, pkt);
        }

        // Send fragmented HandshakeInit frag 0 without cookie -> cookie sent, ZERO _handshakeFrags allocated!
        var frag0 = new byte[13 + 400];
        BinaryPrimitives.WriteUInt64LittleEndian(frag0.AsSpan(0, 8), 999);
        BinaryPrimitives.WriteUInt16LittleEndian(frag0.AsSpan(8, 2), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(frag0.AsSpan(10, 2), 4);
        frag0[12] = 0;
        var (noCookieInit, _) = FlipHandshake.CreateInitiatorHello(
            SigningKeyPair.Generate(SigAlg.Ed25519),
            nodeId,
            SuiteId.HybridX25519MlKem768ChaCha20,
            999,
            uServer.LocalEndpoint,
            net.Clock.NowTicks);
        noCookieInit.AsSpan(0, 400).CopyTo(frag0.AsSpan(13));
        uAttacker.Send(uServer.LocalEndpoint, FlipWireCodec.EncodePlainPacket(PacketKind.HandshakeInit, FlipPacketFlags.Fragmented, 8, 999, 0, nodeId, frag0));

        net.DrainAll();
        Assert.Equal(0, server.PendingHandshakeFragmentCount);
        Assert.Equal(0, server.ActiveSessionCount);
        Assert.Equal(1, server.HandshakeCookiesSent);

        // Legitimate client on 1200 B WAN MTU completes fragmented cookie handshake!
        var connTask = client.ConnectAsync(uServer.LocalEndpoint);
        net.DrainAll();
        var sess = await connTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(true);
        Assert.Equal(server.NodeId, sess.RemoteNodeId);

        // Without cookie required, _handshakeFrags is capped at MaxConcurrentTransfers * 2 and expires in Tick().
        using var uOpen = net.AttachNode(new UnderlayEndpoint("10.1.0.12", 4318), activeMtu: FlipWireHeader.DefaultWanMtu);
        using var openServer = new FlipPeerNode(
            uOpen,
            SigningKeyPair.Generate(SigAlg.Ed25519),
            new InMemoryContentStore(),
            net.Clock,
            net.Rng,
            new FlipPeerConfig(RequireHandshakeCookie: false, MaxConcurrentTransfers: 4));
        for (ulong m = 1; m <= 25; m++)
        {
            var f = new byte[13 + 32];
            BinaryPrimitives.WriteUInt64LittleEndian(f.AsSpan(0, 8), m);
            BinaryPrimitives.WriteUInt16LittleEndian(f.AsSpan(8, 2), 0);
            BinaryPrimitives.WriteUInt16LittleEndian(f.AsSpan(10, 2), 2);
            f[12] = 0;
            uAttacker.Send(uOpen.LocalEndpoint, FlipWireCodec.EncodePlainPacket(PacketKind.HandshakeInit, FlipPacketFlags.Fragmented, 8, m, 0, nodeId, f));
        }

        net.DrainAll();
        Assert.True(openServer.PendingHandshakeFragmentCount <= 8);

        net.Clock.AdvanceMilliseconds(15_000);
        openServer.Tick();
        Assert.Equal(0, openServer.PendingHandshakeFragmentCount);
    }

    // -------------------------------------------------------------------------
    // Defect #4: BouncyCastle exception wrapping + UdpFlipUnderlay hardening
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Defect04_UdpUnderlayValidationAndResilience_And_HandshakeCryptoErrorWrapping()
    {
        using var u1 = new UdpFlipUnderlay(IPAddress.Loopback, port: 0);
        using var u2 = new UdpFlipUnderlay(IPAddress.Loopback, port: 0);

        // Endpoint validation in UdpFlipUnderlay.Send
        var badAddrEx = Assert.Throws<TransportException>(() => u1.Send(new UnderlayEndpoint("not-an-ip", 4318), "x"u8));
        Assert.Equal(TransportErrorCode.InvalidPacket, badAddrEx.ErrorCode);
        var badPortEx = Assert.Throws<TransportException>(() => u1.Send(new UnderlayEndpoint("127.0.0.1", 0), "x"u8));
        Assert.Equal(TransportErrorCode.InvalidPacket, badPortEx.ErrorCode);
        var highPortEx = Assert.Throws<TransportException>(() => u1.Send(new UnderlayEndpoint("127.0.0.1", 70000), "x"u8));
        Assert.Equal(TransportErrorCode.InvalidPacket, highPortEx.ErrorCode);

        // ReceiveLoopAsync survives an exception thrown by a handler and continues receiving subsequent packets!
        var count = 0;
        var secondReceived = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        u2.DatagramReceived += (_, args) =>
        {
            var n = Interlocked.Increment(ref count);
            if (n == 1)
            {
                throw new InvalidOperationException("Simulated handler crash on packet 1");
            }

            secondReceived.TrySetResult(args.Datagram.ToArray());
        };

        u1.AddBroadcastPeer(u2.LocalEndpoint);
        u1.Broadcast("pkt1"u8);
        await Task.Delay(50).ConfigureAwait(true);
        u1.Send(u2.LocalEndpoint, "pkt2"u8);

        var received = await secondReceived.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(true);
        Assert.Equal("pkt2"u8.ToArray(), received);

        // Low-order all-zero X25519 key in signed HandshakeInit -> TransportException(AuthenticationFailed)
        var initKey = SigningKeyPair.Generate(SigAlg.Ed25519);
        var initId = NodeId.Derive(initKey.Algorithm, initKey.PublicKey.Span);
        var respKey = SigningKeyPair.Generate(SigAlg.Ed25519);
        var respId = NodeId.Derive(respKey.Algorithm, respKey.PublicKey.Span);

        var badXInit = BuildCustomSignedInit(initKey, initId, SuiteId.ClassicalX25519ChaCha20, new byte[32], []);
        var xEx = Assert.Throws<TransportException>(() =>
            FlipHandshake.ProcessInitiatorHello(badXInit, respKey, respId, 2, u1.LocalEndpoint, 100, allowClassicalSuite: true));
        Assert.True(xEx.ErrorCode is TransportErrorCode.AuthenticationFailed or TransportErrorCode.HandshakeFailed);

        // Invalid ML-KEM-768 public key (all 0xFF bytes => invalid coefficients >= q) -> TransportException(HandshakeFailed)
        var goodX = new byte[32];
        goodX[0] = 9;
        var badMlPub = new byte[FlipHandshake.MlKem768PublicKeyLength];
        Array.Fill(badMlPub, (byte)0xFF);
        var badMlInit = BuildCustomSignedInit(initKey, initId, SuiteId.HybridX25519MlKem768ChaCha20, goodX, badMlPub);
        var mlEx = Assert.Throws<TransportException>(() =>
            FlipHandshake.ProcessInitiatorHello(badMlInit, respKey, respId, 3, u1.LocalEndpoint, 100));
        Assert.Equal(TransportErrorCode.HandshakeFailed, mlEx.ErrorCode);
    }

    // -------------------------------------------------------------------------
    // Defect #5: FlipSession 2^32 nonce exhaustion guard & automatic rekey
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Defect05_SessionNonceExhaustionGuard_And_RekeyInConnectAndTick()
    {
        var key = new byte[32];
        var sess = new FlipSession(
            localSessionId: 10,
            remoteSessionId: 20,
            remoteNodeId: NodeId.Zero,
            remoteEndpoint: new UnderlayEndpoint("10.0.0.1", 4318),
            suiteId: SuiteId.HybridX25519MlKem768ChaCha20,
            sendKey: key,
            recvKey: key,
            createdAtTicks: 1000,
            initialSendSeq: FlipSession.MaxPacketsBeforeRekey - 2);

        Assert.False(sess.NeedsRekey(1500));
        Assert.Equal(FlipSession.MaxPacketsBeforeRekey - 1, sess.NextSendSeq());
        Assert.True(sess.NeedsRekey(1500));
        var seqEx = Assert.Throws<TransportException>(() => sess.NextSendSeq());
        Assert.Equal(TransportErrorCode.SessionExpired, seqEx.ErrorCode);

        // Time-based rekey via ConnectAsync and via Tick()
        var net = new SimulatedFlipNetwork();
        using var uA = net.AttachNode(new UnderlayEndpoint("10.2.0.1", 4318));
        using var uB = net.AttachNode(new UnderlayEndpoint("10.2.0.2", 4318));
        using var nodeA = new FlipPeerNode(uA, SigningKeyPair.Generate(SigAlg.Ed25519), new InMemoryContentStore(), net.Clock, net.Rng);
        using var nodeB = new FlipPeerNode(uB, SigningKeyPair.Generate(SigAlg.Ed25519), new InMemoryContentStore(), net.Clock, net.Rng);

        var c1 = nodeA.ConnectAsync(uB.LocalEndpoint);
        net.DrainAll();
        var s1 = await c1.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(true);

        // Advance past DefaultRekeyIntervalTicks -> ConnectAsync MUST negotiate a fresh session!
        net.Clock.AdvanceMilliseconds((long)FlipSession.DefaultRekeyIntervalTicks + 10);
        var c2 = nodeA.ConnectAsync(uB.LocalEndpoint);
        net.DrainAll();
        var s2 = await c2.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(true);
        Assert.NotEqual(s1.LocalSessionId, s2.LocalSessionId);
        Assert.Equal(1, nodeA.ActiveSessionCount);

        // Advance past DefaultRekeyIntervalTicks again -> Tick() initiates proactive rekey!
        net.Clock.AdvanceMilliseconds((long)FlipSession.DefaultRekeyIntervalTicks + 10);
        nodeA.Tick();
        net.DrainAll();
        Assert.True(nodeA.TryGetSession(nodeB.NodeId, out var s3));
        Assert.NotEqual(s2.LocalSessionId, s3!.LocalSessionId);
        Assert.Equal(1, nodeA.ActiveSessionCount);
    }

    // -------------------------------------------------------------------------
    // Defect #6: Random session IDs, bogus HandshakeResp drop, cookie source check, AllowClassicalSuite
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Defect06_RandomSessionIds_BogusRespDoesNotAbortWaiter_CookieSourceCheck_ClassicalPolicy()
    {
        var net = new SimulatedFlipNetwork();
        using var uA = net.AttachNode(new UnderlayEndpoint("10.3.0.1", 4318));
        using var uB = net.AttachNode(new UnderlayEndpoint("10.3.0.2", 4318));
        using var uAttacker = net.AttachNode(new UnderlayEndpoint("10.3.0.99", 4318));
        using var nodeA = new FlipPeerNode(uA, SigningKeyPair.Generate(SigAlg.Ed25519), new InMemoryContentStore(), net.Clock, net.Rng);
        using var nodeB = new FlipPeerNode(uB, SigningKeyPair.Generate(SigAlg.Ed25519), new InMemoryContentStore(), net.Clock, net.Rng);

        // Classical suite rejected when AllowClassicalSuite == false!
        var suiteEx = await Assert.ThrowsAsync<TransportException>(() =>
            nodeA.ConnectAsync(uB.LocalEndpoint, SuiteId.ClassicalX25519ChaCha20)).ConfigureAwait(true);
        Assert.Equal(TransportErrorCode.UnsupportedSuite, suiteEx.ErrorCode);

        // Partition A <-> B temporarily while A initiates ConnectAsync so attacker can inject bogus packets first.
        net.Partition(uA.LocalEndpoint, uB.LocalEndpoint);
        var connectTask = nodeA.ConnectAsync(uB.LocalEndpoint);

        // Find the random session ID from A's outbound HandshakeInit by peering at the next legitimate connection too,
        // and inject a spoofed HandshakeCookie from uAttacker plus a garbage HandshakeResp!
        ulong capturedSid = 0;
        var attackerNodeId = NodeId.Derive(SigAlg.Ed25519, SigningKeyPair.Generate(SigAlg.Ed25519).PublicKey.Span);
        net.HealAll();

        // Start a second clean connect on a fresh pair with a sniffer to capture exact initSessionId before server responds.
        using var uC = net.AttachNode(new UnderlayEndpoint("10.3.0.3", 4318));
        using var uD = net.AttachNode(new UnderlayEndpoint("10.3.0.4", 4318));
        using var nodeC = new FlipPeerNode(uC, SigningKeyPair.Generate(SigAlg.Ed25519), new InMemoryContentStore(), net.Clock, net.Rng);
        using var nodeD = new FlipPeerNode(uD, SigningKeyPair.Generate(SigAlg.Ed25519), new InMemoryContentStore(), net.Clock, net.Rng);

        net.Faults = new FaultProfile(
            MinLatencyMs: 20,
            MaxLatencyMs: 20,
            PayloadCorruptor: (src, dst, data) =>
            {
                if (src == uC.LocalEndpoint && dst == uD.LocalEndpoint && capturedSid == 0 && FlipWireCodec.TryDecodeHeader(data.Span, out var h))
                {
                    capturedSid = h.SessionId;
                }

                return null;
            });

        var cTask = nodeC.ConnectAsync(uD.LocalEndpoint);
        Assert.NotEqual(0UL, capturedSid);
        Assert.True(capturedSid > 1000, "Expected random 64-bit session ID instead of small sequential counter.");

        // Inject spoofed HandshakeCookie from wrong endpoint uAttacker -> MUST be ignored!
        var fakeCookie = new byte[HandshakeCookieService.CookieLength];
        uAttacker.Send(uC.LocalEndpoint, FlipWireCodec.EncodePlainPacket(PacketKind.HandshakeCookie, FlipPacketFlags.None, 8, capturedSid, 0, attackerNodeId, fakeCookie));

        // Inject forged HandshakeResp from uAttacker -> MUST be dropped WITHOUT aborting cTask!
        var bogusResp = new byte[128];
        uAttacker.Send(uC.LocalEndpoint, FlipWireCodec.EncodePlainPacket(PacketKind.HandshakeResp, FlipPacketFlags.None, 8, capturedSid, 0, attackerNodeId, bogusResp));

        net.Faults = FaultProfile.Clean;
        net.DrainAll();

        // Legitimate HandshakeResp from nodeD still completes cTask cleanly!
        var session = await cTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(true);
        Assert.Equal(nodeD.NodeId, session.RemoteNodeId);
        Assert.True(nodeC.DroppedAuthPackets >= 1);
        _ = connectTask;
    }

    // -------------------------------------------------------------------------
    // Defect #7: HEREIS replay across Invalidate, active locate nonce check, HostEndpoint hijack
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Defect07_HereIsMonotonicAcrossInvalidate_RequiresActiveNonce_And_PreventsHostEndpointHijack()
    {
        var table = new FlipRouteTable(capacity: 4);
        var actorKey = SigningKeyPair.Generate(SigAlg.Ed25519);
        var hostA = NodeId.Derive(SigAlg.Ed25519, SigningKeyPair.Generate(SigAlg.Ed25519).PublicKey.Span);
        var hostB = NodeId.Derive(SigAlg.Ed25519, SigningKeyPair.Generate(SigAlg.Ed25519).PublicKey.Span);
        var epA = new UnderlayEndpoint("10.4.0.1", 4318);
        var epB = new UnderlayEndpoint("10.4.0.2", 4318);

        var p1 = HereIsProof.Create(actorKey, hostA, epA, routeEpoch: 1, nonce: 10);
        var p2 = HereIsProof.Create(actorKey, hostB, epB, routeEpoch: 2, nonce: 11);
        var p3 = HereIsProof.Create(actorKey, hostB, epB, routeEpoch: 3, nonce: 12);

        Assert.True(table.TryApplyHereIs(p2, hopCount: 1, expiresAtTicks: 100_000, expectedNonce: 11));
        Assert.True(table.Invalidate(p2.FlipAddr));
        Assert.False(table.Invalidate(p2.FlipAddr));

        // After Invalidate, BOTH older epoch 1 AND invalidated epoch 2 MUST be rejected!
        Assert.False(table.TryApplyHereIs(p1, hopCount: 1, expiresAtTicks: 100_000));
        Assert.False(table.TryApplyHereIs(p2, hopCount: 1, expiresAtTicks: 100_000));
        // Strictly higher epoch 3 succeeds!
        Assert.True(table.TryApplyHereIs(p3, hopCount: 1, expiresAtTicks: 100_000));

        // Unsolicited HEREIS without active _locateActorWaiters nonce is rejected by FlipPeerNode!
        var net = new SimulatedFlipNetwork();
        using var uVictim = net.AttachNode(new UnderlayEndpoint("10.4.1.1", 4318));
        using var uHost = net.AttachNode(new UnderlayEndpoint("10.4.1.2", 4318));
        using var uAttacker = net.AttachNode(new UnderlayEndpoint("10.4.1.3", 4318));
        using var victim = new FlipPeerNode(uVictim, SigningKeyPair.Generate(SigAlg.Ed25519), new InMemoryContentStore(), net.Clock, net.Rng);
        using var host = new FlipPeerNode(uHost, SigningKeyPair.Generate(SigAlg.Ed25519), new InMemoryContentStore(), net.Clock, net.Rng);
        using var attacker = new FlipPeerNode(uAttacker, SigningKeyPair.Generate(SigAlg.Ed25519), new InMemoryContentStore(), net.Clock, net.Rng);

        var unsolicitedProof = HereIsProof.Create(actorKey, host.NodeId, uHost.LocalEndpoint, routeEpoch: 5, nonce: 777777);
        var hereIsPayload = BuildHereIsActorPayload(unsolicitedProof);
        uHost.Send(uVictim.LocalEndpoint, FlipWireCodec.EncodePlainPacket(PacketKind.HereIs, FlipPacketFlags.None, 4, 0, 0, host.NodeId, hereIsPayload));
        net.DrainAll();
        Assert.Equal(1, victim.RejectedHereIsCount);
        Assert.False(victim.RouteTable.TryLookup(unsolicitedProof.FlipAddr, net.Clock.NowTicks, out _));

        // HostEndpoint hijack defense: actor is registered on 'host' (signed HostNodeId = host.NodeId),
        // but a hijacked route points Underlay to 'attacker' -> DispatchActorMessage MUST NOT deliver to 'attacker'!
        var attackerDelivered = 0;
        var hijackedActorKey = SigningKeyPair.Generate(SigAlg.Ed25519);
        var hijackedAddr = attacker.RegisterActor(hijackedActorKey, routeEpoch: 1, _ => Interlocked.Increment(ref attackerDelivered));
        var hijackedProof = HereIsProof.Create(hijackedActorKey, host.NodeId, uAttacker.LocalEndpoint, routeEpoch: 1, nonce: 1);
        Assert.True(victim.RouteTable.TryApplyHereIs(hijackedProof, hopCount: 1, expiresAtTicks: 100_000));

        // Pre-connect victim <-> attacker so victim has a session to uAttacker.LocalEndpoint (with RemoteNodeId == attacker.NodeId != host.NodeId).
        var attConn = victim.ConnectAsync(uAttacker.LocalEndpoint);
        net.DrainAll();
        await attConn.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(true);

        var senderAddr = FlipAddr.Derive(SigAlg.Ed25519, SigningKeyPair.Generate(SigAlg.Ed25519).PublicKey.Span);
        var sendTask = victim.SendActorMessageAsync(hijackedAddr, senderAddr, "top-secret"u8.ToArray());
        net.DrainAll();
        Assert.False(sendTask.IsCompleted);
        Assert.Equal(0, attackerDelivered);
    }

    // -------------------------------------------------------------------------
    // Defect #8: BlockReassembler validates before latching + asymmetric MTU
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Defect08_BlockReassemblerRejectsPoisonFragmentBeforeLatch_And_AsymmetricMtuWorks()
    {
        var block = HermjollObject.CreateRawLeaf(new byte[5000]);
        var validFrags = BlockFragmenter.Fragment(transferId: 88, block.RawEnvelope, maxFragmentPayload: 1104);
        var reassembler = new BlockReassembler(transferId: 88, block.Hash, maxFragmentPayload: 4000);

        // Poison first fragment with impossible FragCount = 50 -> MUST be ignored without latching _buffer!
        var poisonFrag = new BlockFragment(88, FragIndex: 0, FragCount: 50, TotalBytes: (uint)block.EnvelopeByteLength, Data: new byte[1104]);
        Assert.Equal(BlockSackStatus.InProgress, reassembler.AddFragment(poisonFrag));
        Assert.Equal(0, reassembler.FragmentCount);

        // Now deliver valid fragments OUT OF ORDER starting with the LAST fragment (asymmetric stride 1104 < max 4000)!
        BlockSackStatus status = BlockSackStatus.InProgress;
        for (var i = validFrags.Length - 1; i >= 0; i--)
        {
            status = reassembler.AddFragment(validFrags[i]);
        }

        Assert.Equal(BlockSackStatus.CompleteVerified, status);
        Assert.Equal(block.Hash, reassembler.VerifiedObject!.Hash);

        // End-to-end asymmetric MTU: requester MTU 4096 fetches 64 KiB block from responder MTU 1200!
        var net = new SimulatedFlipNetwork();
        var serverStore = new InMemoryContentStore();
        var bigPayload = new byte[HermjollObjectCodec.MaxBodySize];
        new DeterministicNetworkRng(808).Fill(bigPayload);
        var bigBlock = HermjollObject.CreateRawLeaf(bigPayload);
        serverStore.Put(bigBlock);

        using var uClient = net.AttachNode(new UnderlayEndpoint("10.5.0.1", 4318), activeMtu: 4096);
        using var uServer = net.AttachNode(new UnderlayEndpoint("10.5.0.2", 4318), activeMtu: FlipWireHeader.DefaultWanMtu);
        using var client = new FlipPeerNode(uClient, SigningKeyPair.Generate(SigAlg.Ed25519), new InMemoryContentStore(), net.Clock, net.Rng);
        using var server = new FlipPeerNode(uServer, SigningKeyPair.Generate(SigAlg.Ed25519), serverStore, net.Clock, net.Rng);

        var cTask = client.ConnectAsync(uServer.LocalEndpoint);
        net.DrainAll();
        var sess = await cTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(true);

        var fTask = client.GetBlockAsync(sess, bigBlock.Hash);
        net.DrainAll();
        var fetched = await fTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(true);
        Assert.NotNull(fetched);
        Assert.Equal(bigBlock.Hash, fetched!.Hash);
    }

    // -------------------------------------------------------------------------
    // Defect #9: Cross-session TransferId isolation
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Defect09_CrossSessionTransferIdIsolation_BlocksInjectionAndSackSpoofing()
    {
        var net = new SimulatedFlipNetwork();
        var storeA = new InMemoryContentStore();
        var block = HermjollObject.CreateRawLeaf("authentic-block"u8);
        storeA.Put(block);

        using var uClient = net.AttachNode(new UnderlayEndpoint("10.6.0.1", 4318));
        using var uPeerA = net.AttachNode(new UnderlayEndpoint("10.6.0.2", 4318));
        using var uPeerB = net.AttachNode(new UnderlayEndpoint("10.6.0.3", 4318));
        using var client = new FlipPeerNode(uClient, SigningKeyPair.Generate(SigAlg.Ed25519), new InMemoryContentStore(), net.Clock, net.Rng);
        using var peerA = new FlipPeerNode(uPeerA, SigningKeyPair.Generate(SigAlg.Ed25519), storeA, net.Clock, net.Rng);
        using var peerB = new FlipPeerNode(uPeerB, SigningKeyPair.Generate(SigAlg.Ed25519), new InMemoryContentStore(), net.Clock, net.Rng);

        var sAT = client.ConnectAsync(uPeerA.LocalEndpoint);
        var sBT = client.ConnectAsync(uPeerB.LocalEndpoint);
        net.DrainAll();
        var sA = await sAT.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(true);
        _ = await sBT.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(true);

        // Partition client <-> peerA briefly while client starts GetBlockAsync (transferId == 2 on client).
        net.Partition(uClient.LocalEndpoint, uPeerA.LocalEndpoint);
        var getTask = client.GetBlockAsync(sA, block.Hash);

        // PeerB tries to abort client's transferId=2 by injecting a BlockSack(NotFound) over PeerB's session!
        Assert.True(peerB.TryGetSession(client.NodeId, out var peerBToClient));
        var spoofSack = new byte[18];
        BinaryPrimitives.WriteUInt64LittleEndian(spoofSack.AsSpan(0, 8), 2); // transferId = 2
        BinaryPrimitives.WriteUInt16LittleEndian(spoofSack.AsSpan(16, 2), (ushort)BlockSackStatus.NotFound);
        var spoofPkt = FlipWireCodec.EncodeEncryptedPacket(
            PacketKind.SessionData,
            FlipPacketFlags.HasSack,
            8,
            peerBToClient!.RemoteSessionId,
            peerBToClient.NextSendSeq(),
            peerB.NodeId,
            peerBToClient.SuiteId,
            peerBToClient.SendKey,
            FlipWireCodec.EncodeInnerFrames([new InnerFrame(InnerFrameType.BlockSack, 1, spoofSack)]));
        uPeerB.Send(uClient.LocalEndpoint, spoofPkt);
        net.DrainAll();

        // Client's transfer MUST STILL be alive (not cancelled by PeerB)!
        Assert.False(getTask.IsCompleted);

        // Heal and let Tick() retry -> completes cleanly from PeerA!
        net.HealAll();
        for (var i = 0; i < 20 && !getTask.IsCompleted; i++)
        {
            net.Step(100);
            client.Tick();
        }

        var fetched = await getTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(true);
        Assert.NotNull(fetched);
        Assert.Equal(block.Hash, fetched!.Hash);
    }

    // -------------------------------------------------------------------------
    // Defect #10: Thread safety of FlipRouteTable, AimdCongestionControl, BlockReassembler, XorDht
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Defect10_ConcurrentRouteTableAimdReassemblerAndDht_AreThreadSafe()
    {
        var routeTable = new FlipRouteTable(capacity: 32);
        var aimd = new AimdCongestionControl();
        var dht = new XorDht(NodeId.Derive(SigAlg.Ed25519, SigningKeyPair.Generate(SigAlg.Ed25519).PublicKey.Span), maxTrackedProviderKeys: 64);

        var actorKeys = Enumerable.Range(0, 8).Select(_ => SigningKeyPair.Generate(SigAlg.Ed25519)).ToArray();
        var hostId = NodeId.Derive(SigAlg.Ed25519, SigningKeyPair.Generate(SigAlg.Ed25519).PublicKey.Span);

        var tasks = Enumerable.Range(0, 4).Select(worker => Task.Run(() =>
        {
            for (var i = 1; i <= 50; i++)
            {
                var k = actorKeys[(worker + i) % actorKeys.Length];
                var proof = HereIsProof.Create(k, hostId, new UnderlayEndpoint("10.0.0.1", 4318), (ulong)((worker * 100) + i), (ulong)i);
                routeTable.TryApplyHereIs(proof, 1, 100_000);
                routeTable.TryLookup(proof.FlipAddr, 100, out _);

                aimd.OnAck(10.0 + (i % 5));
                if (i % 10 == 0)
                {
                    aimd.OnLossOrTimeout();
                }

                var h = HermjollObject.CreateRawLeaf(BitConverter.GetBytes((worker * 1000) + i)).Hash;
                dht.AnnounceProvider(h, new ProviderRecord(hostId, new UnderlayEndpoint("10.0.0.1", 4318), 5000, 1), 100);
                dht.FindProviders(h, 100);
            }
        })).ToArray();

        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(true);
        Assert.True(aimd.Cwnd is >= AimdCongestionControl.MinCwnd and <= AimdCongestionControl.MaxCwnd);
        Assert.True(aimd.SrttMs > 0);
        Assert.True(aimd.RttVarMs >= 0);
        Assert.True(aimd.Ssthresh >= AimdCongestionControl.MinCwnd);
        Assert.True(dht.TrackedProviderKeyCount <= 64);
    }

    // -------------------------------------------------------------------------
    // Defect #11: DoS caps on PushBlock totalBytes, _inboundPushTransfers, _earlyPushFragments, OutOfOrderBuffer
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Defect11_PushBlockBounds_InboundTransferCapAndExpiry_And_ActorOutOfOrderCap()
    {
        var net = new SimulatedFlipNetwork();
        using var uA = net.AttachNode(new UnderlayEndpoint("10.7.0.1", 4318));
        using var uB = net.AttachNode(new UnderlayEndpoint("10.7.0.2", 4318));
        var cfg = new FlipPeerConfig(MaxConcurrentTransfers: 2, DefaultActorCredits: 4);
        using var nodeA = new FlipPeerNode(uA, SigningKeyPair.Generate(SigAlg.Ed25519), new InMemoryContentStore(), net.Clock, net.Rng, cfg);
        using var nodeB = new FlipPeerNode(uB, SigningKeyPair.Generate(SigAlg.Ed25519), new InMemoryContentStore(), net.Clock, net.Rng, cfg);

        var cTask = nodeA.ConnectAsync(uB.LocalEndpoint);
        net.DrainAll();
        var sessA = await cTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(true);

        // Send crafted PushBlock with rawTotalBytes = uint.MaxValue (negative if cast to int!) -> rejected!
        var badOffer = new byte[55];
        BinaryPrimitives.WriteUInt64LittleEndian(badOffer.AsSpan(0, 8), 5001);
        BinaryPrimitives.WriteUInt32LittleEndian(badOffer.AsSpan(41, 4), uint.MaxValue);
        BinaryPrimitives.WriteUInt16LittleEndian(badOffer.AsSpan(53, 2), 1104);
        SendRawFrame(uA, nodeA.NodeId, sessA, new InnerFrame(InnerFrameType.PushBlock, 0, badOffer));
        net.DrainAll();
        Assert.Equal(0, nodeB.InboundPushTransferCount);

        // Send 5 valid PushBlock offers (without fragments) -> capped at MaxConcurrentTransfers = 2!
        for (ulong tid = 6001; tid <= 6005; tid++)
        {
            var offer = new byte[55];
            BinaryPrimitives.WriteUInt64LittleEndian(offer.AsSpan(0, 8), tid);
            BinaryPrimitives.WriteUInt32LittleEndian(offer.AsSpan(41, 4), 256);
            BinaryPrimitives.WriteUInt16LittleEndian(offer.AsSpan(53, 2), 1104);
            SendRawFrame(uA, nodeA.NodeId, sessA, new InnerFrame(InnerFrameType.PushBlock, 0, offer));
        }

        net.DrainAll();
        Assert.Equal(2, nodeB.InboundPushTransferCount);

        // Advance clock past stale transfer timeout -> Tick() expires stale inbound pushes!
        net.Clock.AdvanceMilliseconds(15_000);
        nodeB.Tick();
        Assert.Equal(0, nodeB.InboundPushTransferCount);

        // Out-of-order ActorSend buffer capped at DefaultActorCredits = 4!
        var actorKey = SigningKeyPair.Generate(SigAlg.Ed25519);
        var senderAddr = FlipAddr.Derive(SigAlg.Ed25519, SigningKeyPair.Generate(SigAlg.Ed25519).PublicKey.Span);
        var deliveredSeqs = new List<ulong>();
        var actorAddr = nodeB.RegisterActor(actorKey, routeEpoch: 1, m => deliveredSeqs.Add(m.CausalSeq));

        // Fill the 4-slot OutOfOrderBuffer with seqs 2..5 first, then attempt to overflow with 6..12!
        for (ulong seq = 2; seq <= 5; seq++)
        {
            SendRawActorFrame(uA, nodeA.NodeId, sessA, actorAddr, senderAddr, seq, "ooo"u8);
        }

        net.DrainAll();
        for (ulong seq = 6; seq <= 12; seq++)
        {
            SendRawActorFrame(uA, nodeA.NodeId, sessA, actorAddr, senderAddr, seq, "overflow"u8);
        }

        net.DrainAll();

        // Now deliver seq 1 -> drains seq 1 plus ONLY the 4 buffered messages (2..5); 6..12 were dropped at cap!
        SendRawActorFrame(uA, nodeA.NodeId, sessA, actorAddr, senderAddr, 1, "first"u8);
        net.DrainAll();
        Assert.Equal([1UL, 2UL, 3UL, 4UL, 5UL], deliveredSeqs);
    }

    // -------------------------------------------------------------------------
    // Defect #12: XorDht TTL clamping, saturating addition, tracked-key cap & pruning
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Defect12_XorDht_TtlClamp_SaturatingAdd_KeyCap_And_BucketOperations()
    {
        var net = new SimulatedFlipNetwork();
        using var uA = net.AttachNode(new UnderlayEndpoint("10.8.0.1", 4318));
        using var uB = net.AttachNode(new UnderlayEndpoint("10.8.0.2", 4318));
        var cfg = new FlipPeerConfig(DefaultProviderTtlTicks: 10_000);
        using var nodeA = new FlipPeerNode(uA, SigningKeyPair.Generate(SigAlg.Ed25519), new InMemoryContentStore(), net.Clock, net.Rng, cfg);
        using var nodeB = new FlipPeerNode(uB, SigningKeyPair.Generate(SigAlg.Ed25519), new InMemoryContentStore(), net.Clock, net.Rng, cfg);

        var cTask = nodeA.ConnectAsync(uB.LocalEndpoint);
        net.DrainAll();
        var sess = await cTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(true);

        var block = HermjollObject.CreateRawLeaf("ttl-clamped"u8);
        // Announce with ttl = ulong.MaxValue -> MUST clamp to DefaultProviderTtlTicks (10_000), no wrap-around!
        nodeA.AnnounceProvider(sess, block.Hash, ttlTicks: ulong.MaxValue);
        net.DrainAll();

        var providers = nodeB.Dht.FindProviders(block.Hash, net.Clock.NowTicks);
        Assert.Single(providers);
        Assert.True(providers[0].ExpiresAtTicks <= net.Clock.NowTicks + 10_000);

        // After 10_001 ticks, provider expires!
        Assert.Empty(nodeB.Dht.FindProviders(block.Hash, net.Clock.NowTicks + 10_001));

        // XorDht unit tests: BucketIndex across all 4 words, CompareXorDistance, bucket cap, key cap + expiry prune.
        var baseId = new NodeId(new ContentHash(0, 0, 0, 0));
        var dht = new XorDht(baseId, maxTrackedProviderKeys: 4);
        Assert.Equal(-1, XorDht.BucketIndex(baseId, baseId));
        Assert.Equal(0, XorDht.BucketIndex(baseId, new NodeId(new ContentHash(1, 0, 0, 0))));
        Assert.Equal(64, XorDht.BucketIndex(baseId, new NodeId(new ContentHash(0, 1, 0, 0))));
        Assert.Equal(128, XorDht.BucketIndex(baseId, new NodeId(new ContentHash(0, 0, 1, 0))));
        Assert.Equal(192, XorDht.BucketIndex(baseId, new NodeId(new ContentHash(0, 0, 0, 1))));
        Assert.True(XorDht.CompareXorDistance(new ContentHash(0, 0, 0, 0), new ContentHash(0, 0, 0, 1), new ContentHash(0, 0, 0, 2)) < 0);
        Assert.True(XorDht.CompareXorDistance(new ContentHash(0, 0, 0, 0), new ContentHash(0, 0, 1, 0), new ContentHash(0, 0, 2, 0)) < 0);
        Assert.True(XorDht.CompareXorDistance(new ContentHash(0, 0, 0, 0), new ContentHash(0, 1, 0, 0), new ContentHash(0, 2, 0, 0)) < 0);
        Assert.True(XorDht.CompareXorDistance(new ContentHash(0, 0, 0, 0), new ContentHash(1, 0, 0, 0), new ContentHash(2, 0, 0, 0)) < 0);

        Assert.False(dht.AddOrUpdatePeer(new DhtPeerRecord(baseId, uA.LocalEndpoint, 1)));
        // Fill single bucket (index 64) beyond BucketSizeK = 20
        for (ulong i = 0; i < 25; i++)
        {
            var pid = new NodeId(new ContentHash(i, 1, 0, 0));
            Assert.True(dht.AddOrUpdatePeer(new DhtPeerRecord(pid, uA.LocalEndpoint, i)));
        }

        Assert.Equal(XorDht.BucketSizeK, dht.TotalPeers);
        // Update existing peer moves to tail without growing bucket
        Assert.True(dht.AddOrUpdatePeer(new DhtPeerRecord(new NodeId(new ContentHash(24, 1, 0, 0)), uA.LocalEndpoint, 999)));
        Assert.Equal(XorDht.BucketSizeK, dht.TotalPeers);
        Assert.Equal(5, dht.FindClosestNodes(new ContentHash(0, 0, 0, 0), count: 5).Count);

        // Cap tracked provider keys at 4 + prune expired
        var peerId = new NodeId(new ContentHash(1, 2, 3, 4));
        for (var i = 0; i < 8; i++)
        {
            var h = HermjollObject.CreateRawLeaf(BitConverter.GetBytes(i)).Hash;
            dht.AnnounceProvider(h, new ProviderRecord(peerId, uA.LocalEndpoint, ExpiresAtTicks: (ulong)(i < 4 ? 100 : 500), 1), nowTicks: 10);
        }

        Assert.Equal(4, dht.TrackedProviderKeyCount);
        // Already-expired announcement ignored
        dht.AnnounceProvider(HermjollObject.CreateRawLeaf("expired"u8).Hash, new ProviderRecord(peerId, uA.LocalEndpoint, ExpiresAtTicks: 50, 1), nowTicks: 100);
        Assert.Equal(4, dht.TrackedProviderKeyCount);
        // Trigger pruning when full at nowTicks = 200
        var fresh = HermjollObject.CreateRawLeaf("fresh"u8).Hash;
        dht.AnnounceProvider(fresh, new ProviderRecord(peerId, uA.LocalEndpoint, ExpiresAtTicks: 1000, 1), nowTicks: 200);
        Assert.Equal(4, dht.TrackedProviderKeyCount);
        Assert.Single(dht.FindProviders(fresh, nowTicks: 200));
    }

    // -------------------------------------------------------------------------
    // Defects #13 & #14: S3FifoCache exact Ghost O(1) removal + Pin/Unpin tombstoning
    // -------------------------------------------------------------------------
    [Fact]
    public void Defects13And14_S3FifoCache_GhostExactRemoval_And_PinUnpinTombstoneAccounting()
    {
        var cache = new S3FifoCache(maxBytes: 2048, prefetchBudgetBytes: 512, ghostMaxEntries: 4);

        var items = Enumerable.Range(0, 12)
            .Select(i =>
            {
                var buf = new byte[480];
                buf[0] = (byte)i;
                return HermjollObject.CreateRawLeaf(buf);
            })
            .ToArray();

        // Fill cache so items[0] is evicted into Ghost
        for (var i = 0; i < 6; i++)
        {
            Assert.True(cache.Put(items[i]));
        }

        Assert.True(cache.GhostCount is > 0 and <= 4);

        // Re-insert evicted item (Ghost hit -> promoted directly to Main, removed from Ghost in O(1))
        var ghostBefore = cache.GhostCount;
        Assert.True(cache.Put(items[0]));
        Assert.True(cache.Contains(items[0].Hash));
        Assert.True(cache.GhostCount <= 4);

        // Repeatedly MarkPinned / UnmarkPinned on the same entry -> zero duplicate queue entries or negative byte drift!
        for (var round = 0; round < 15; round++)
        {
            cache.MarkPinned(items[0].Hash);
            Assert.True(cache.IsPinned(items[0].Hash));
            Assert.Equal(items[0].EnvelopeByteLength, cache.PinnedBytes);
            cache.UnmarkPinned(items[0].Hash);
            Assert.False(cache.IsPinned(items[0].Hash));
            Assert.Equal(0, cache.PinnedBytes);
        }

        // Now flush cache with new leaves -> must not double-subtract bytes or crash!
        for (var i = 6; i < 12; i++)
        {
            cache.Put(items[i]);
        }

        Assert.True(cache.SmallBytes >= 0);
        Assert.True(cache.MainBytes >= 0);
        Assert.True(cache.UnpinnedBytes <= cache.MaxBytes);

        // Prefetch budget & Remove coverage
        var bigLeaf = HermjollObject.CreateRawLeaf(new byte[3000]);
        Assert.False(cache.Put(bigLeaf)); // > MaxBytes
        var pre1 = HermjollObject.CreateRawLeaf(new byte[600]);
        Assert.False(cache.Put(pre1, isPrefetch: true)); // > PrefetchBudgetBytes
        var pre2 = HermjollObject.CreateRawLeaf(new byte[100]);
        var smallCache = new S3FifoCache(maxBytes: 2048, prefetchBudgetBytes: 512);
        Assert.True(smallCache.Put(pre2, isPrefetch: true));
        Assert.True(smallCache.PrefetchBytes > 0);
        Assert.True(smallCache.TryGet(pre2.Hash, out _)); // promotes out of prefetch budget
        Assert.Equal(0, smallCache.PrefetchBytes);
        Assert.True(smallCache.Remove(pre2.Hash));
        Assert.False(smallCache.Remove(pre2.Hash));
        Assert.False(smallCache.TryGet(pre2.Hash, out _));
        Assert.True(smallCache.MissCount >= 1);
        _ = ghostBefore;
    }

    // -------------------------------------------------------------------------
    // Defect #15: PinSet journal tail truncation + expired lease/manifest pruning
    // -------------------------------------------------------------------------
    [Fact]
    public void Defect15_PinSet_TruncatesCorruptedJournalTail_And_PrunesExpiredLeasesAndManifests()
    {
        var store = new InMemoryContentStore();
        var objA = HermjollObject.CreateRawLeaf("pin-A"u8);
        var objB = HermjollObject.CreateRawLeaf("pin-B"u8);
        var objEphemeral = HermjollObject.CreateRawLeaf("ephemeral-C"u8);
        var (encObj, _) = ObjectEncryption.Encrypt(HermjollObject.CreateRawLeaf("manifest-D"u8));
        store.Put(objA);
        store.Put(objB);
        store.Put(objEphemeral);
        store.Put(encObj);

        var tempJournal = Path.Combine(Path.GetTempPath(), $"hermjoll-audit-journal-{Guid.NewGuid():N}.log");
        try
        {
            var pinSet = new PinSet(tempJournal);
            pinSet.Pin(new PinRecord(objA.Hash, PinKind.LocalPersistent), store);

            // Corrupt tail with unaligned garbage bytes (crash mid-write!)
            File.AppendAllBytes(tempJournal, [0xDE, 0xAD, 0xBE, 0xEF, 0x42]);

            // Recover -> MUST truncate the 5 garbage bytes so subsequent appends stay record-aligned!
            var recovered = new PinSet(tempJournal);
            Assert.True(recovered.TryGetPin(objA.Hash, out _));

            // Now pin B post-recovery and reopen AGAIN -> BOTH A and B MUST survive!
            recovered.Pin(new PinRecord(objB.Hash, PinKind.LocalPersistent), store);
            var reopened = new PinSet(tempJournal);
            Assert.True(reopened.TryGetPin(objA.Hash, out _));
            Assert.True(reopened.TryGetPin(objB.Hash, out _));

            // Add expired EphemeralLease and expired PinManifest -> RunMarkAndSweepGc prunes both!
            reopened.Pin(new PinRecord(objEphemeral.Hash, PinKind.EphemeralLease, LeaseExpiryTicks: 500), store);
            var ownerKey = SigningKeyPair.Generate(SigAlg.Ed25519);
            var manifest = PinManifest.CreateSigned(42, ownerKey, leaseExpiryTicks: 500, [encObj.Hash]);
            Assert.True(reopened.TryAdmitManifest(manifest, store));
            Assert.Equal(3, reopened.PinCount);
            Assert.Equal(1, reopened.ManifestCount);

            var gc = reopened.RunMarkAndSweepGc(store, nowTicks: 600);
            Assert.Equal(2, gc.ExpiredLeaseCount);
            Assert.Equal(2, reopened.PinCount);      // expired EphemeralLease pruned!
            Assert.Equal(0, reopened.ManifestCount); // expired PinManifest pruned!
            Assert.False(reopened.TryGetPin(objEphemeral.Hash, out _));
        }
        finally
        {
            if (File.Exists(tempJournal))
            {
                File.Delete(tempJournal);
            }
        }
    }

    // -------------------------------------------------------------------------
    // Defect #16: SignedRootTable asymmetric partition forks + backingStore signature verification
    // -------------------------------------------------------------------------
    [Fact]
    public void Defect16_SignedRootTable_AsymmetricLengthFork_And_BackingStoreSignatureVerification()
    {
        var store = new InMemoryContentStore();
        var table = new SignedRootTable();
        var signer = SigningKeyPair.Generate(SigAlg.Ed25519);

        var t1 = HermjollObject.CreateRawLeaf("v1"u8);
        var t2A = HermjollObject.CreateRawLeaf("v2A"u8);
        var t3A = HermjollObject.CreateRawLeaf("v3A"u8);
        var t2B = HermjollObject.CreateRawLeaf("v2B"u8);
        var tDisjoint = HermjollObject.CreateRawLeaf("disjoint"u8);

        var r1 = HermjollObject.CreateSignedRoot(t1.Hash, [], seqEpoch: 1, clockTicks: 10, signer, namespaceTag: 7);
        var r2A = HermjollObject.CreateSignedRoot(t2A.Hash, [r1.Hash], seqEpoch: 2, clockTicks: 20, signer, namespaceTag: 7);
        var r3A = HermjollObject.CreateSignedRoot(t3A.Hash, [r2A.Hash], seqEpoch: 3, clockTicks: 30, signer, namespaceTag: 7);
        var r2B = HermjollObject.CreateSignedRoot(t2B.Hash, [r1.Hash], seqEpoch: 2, clockTicks: 25, signer, namespaceTag: 7);
        var rDisjoint = HermjollObject.CreateSignedRoot(tDisjoint.Hash, [], seqEpoch: 1, clockTicks: 26, signer, namespaceTag: 7);

        Assert.Equal(RootIngestStatus.AcceptedClean, table.TryIngest(r1, store));
        Assert.Equal(RootIngestStatus.AcceptedClean, table.TryIngest(r2A, store));
        Assert.Equal(RootIngestStatus.AcceptedClean, table.TryIngest(r3A, store));

        // Asymmetric fork: R2B (epoch 2 < existing head R3A epoch 3) shares multi-hop ancestor R1 -> AcceptedForked!
        Assert.Equal(RootIngestStatus.AcceptedForked, table.TryIngest(r2B, store));
        var key = SignedRootKey.FromObject(r1);
        Assert.True(table.TryGetResolution(key, out var resolution));
        Assert.True(resolution!.IsForked);
        Assert.Equal(2, resolution.Heads.Count);
        Assert.Contains(resolution.Heads, h => h.Hash == r3A.Hash);
        Assert.Contains(resolution.Heads, h => h.Hash == r2B.Hash);

        // Duplicate head returns Duplicate
        Assert.Equal(RootIngestStatus.Duplicate, table.TryIngest(r2B, store));

        // Disjoint lower-epoch root with NO common ancestor still returns InvalidEpoch!
        Assert.Equal(RootIngestStatus.InvalidEpoch, table.TryIngest(rDisjoint, store));

        // Invalid epoch 0 rejected
        var rZero = HermjollObject.CreateSignedRoot(t1.Hash, [], seqEpoch: 0, clockTicks: 1, signer, namespaceTag: 7);
        Assert.Equal(RootIngestStatus.InvalidEpoch, table.TryIngest(rZero, store));

        // Forged historical root sitting in backingStore MUST NOT be trusted by TryResolveHistorical!
        var poisonedStore = new InMemoryContentStore();
        var forgedBytes = r1.RawEnvelope.ToArray();
        forgedBytes[^1] ^= 0xFF;
        var forgedR1 = HermjollObjectCodec.Decode(forgedBytes);
        poisonedStore.Put(forgedR1);
        var freshTable = new SignedRootTable();
        var childOfForged = HermjollObject.CreateSignedRoot(t2A.Hash, [forgedR1.Hash], seqEpoch: 2, clockTicks: 20, signer, namespaceTag: 7);
        var highHead = HermjollObject.CreateSignedRoot(t3A.Hash, [forgedR1.Hash], seqEpoch: 3, clockTicks: 30, signer, namespaceTag: 7);
        Assert.Equal(RootIngestStatus.AcceptedClean, freshTable.TryIngest(highHead, poisonedStore));
        // Forged parent in backingStore is not verified as historical, though 1-hop parent hash matches highHead's direct parent;
        // verify multi-hop through a forged intermediate in backingStore does NOT resolve!
        var forgedMidBytes = r2A.RawEnvelope.ToArray();
        forgedMidBytes[^1] ^= 0xFF;
        var forgedMid = HermjollObjectCodec.Decode(forgedMidBytes);
        poisonedStore.Put(forgedMid);
        var table2 = new SignedRootTable();
        var topOverForgedMid = HermjollObject.CreateSignedRoot(t3A.Hash, [forgedMid.Hash], seqEpoch: 3, clockTicks: 30, signer, namespaceTag: 7);
        Assert.Equal(RootIngestStatus.AcceptedClean, table2.TryIngest(topOverForgedMid, poisonedStore));
        Assert.Equal(RootIngestStatus.InvalidEpoch, table2.TryIngest(r2B, poisonedStore));
        _ = childOfForged;
    }

    // -------------------------------------------------------------------------
    // Defects #17 & #18: TieredCacheEngine cancellation isolation, prefetch->demand upgrade, T1 RAM bound on TryPin
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Defects17And18_TieredCache_CancelIsolation_PrefetchUpgrade_And_T1BoundedOnPin()
    {
        var remoteBlock = HermjollObject.CreateRawLeaf(new byte[512]);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var remoteCalls = 0;

        // Tiny prefetchBudget (64 B < 544 B block) so pure prefetch CANNOT admit to T1/T2!
        var store = new InMemoryContentStore();
        var engine = new TieredCacheEngine(
            store,
            config: new TieredCacheConfig(T1RamMaxBytes: 4096, T2DiskUnpinnedMaxBytes: 8192, PrefetchWindow: 2, PrefetchBudgetBytes: 64),
            customRemoteFetcher: async (h, _) =>
            {
                Interlocked.Increment(ref remoteCalls);
                await gate.Task.ConfigureAwait(false);
                return h == remoteBlock.Hash ? remoteBlock : null;
            });

        // Caller 1 cancels, Caller 2 coalesced -> Caller 1 gets OperationCanceledException, Caller 2 STILL gets block!
        using var cts1 = new CancellationTokenSource();
        var t1 = engine.GetAsync(remoteBlock.Hash, cancellationToken: cts1.Token);
        var t2 = engine.GetAsync(remoteBlock.Hash);
        await cts1.CancelAsync().ConfigureAwait(true);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => t1.WaitAsync(TimeSpan.FromSeconds(5))).ConfigureAwait(true);
        gate.SetResult();
        var res2 = await t2.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(true);
        Assert.NotNull(res2);
        Assert.Equal(remoteBlock.Hash, res2!.Hash);
        Assert.Equal(1, remoteCalls);

        // Coalescing demand GetAsync onto an in-flight prefetch whose prefetch budget is full -> MUST promote to T1 & T2!
        var sib1 = HermjollObject.CreateRawLeaf(new byte[400]);
        var sib2 = HermjollObject.CreateRawLeaf(new byte[400]);
        var branch = HermjollObject.CreateMerkleBranch(
        [
            new BranchEntry(sib1.Hash, sib1.Header.LogicalSize),
            new BranchEntry(sib2.Hash, sib2.Header.LogicalSize),
        ]);

        var sib2Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store2 = new InMemoryContentStore();
        var engine2 = new TieredCacheEngine(
            store2,
            config: new TieredCacheConfig(T1RamMaxBytes: 4096, T2DiskUnpinnedMaxBytes: 8192, PrefetchWindow: 1, PrefetchBudgetBytes: 64),
            customRemoteFetcher: async (h, _) =>
            {
                if (h == sib1.Hash)
                {
                    return sib1;
                }

                await sib2Gate.Task.ConfigureAwait(false);
                return sib2;
            });

        // Triggers prefetch of sib2 (budget = 64 B < 432 B) while fetching sib1
        var gotSib1 = await engine2.GetMerkleChildWithPrefetchAsync(branch, childIndex: 0).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(true);
        Assert.Equal(sib1.Hash, gotSib1!.Hash);

        // Demand GetAsync coalesces onto in-flight sib2 prefetch
        var demandSib2Task = engine2.GetAsync(sib2.Hash);
        sib2Gate.SetResult();
        var gotSib2 = await demandSib2Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(true);
        Assert.Equal(sib2.Hash, gotSib2!.Hash);
        Assert.True(store2.Contains(sib2.Hash));
        Assert.True(engine2.T1Cache.Contains(sib2.Hash));

        // Defect #18: Pinning objects larger than T1RamMaxBytes keeps T1Cache.TotalBytes <= T1RamMaxBytes!
        var store3 = new InMemoryContentStore();
        var engine3 = new TieredCacheEngine(
            store3,
            config: new TieredCacheConfig(T1RamMaxBytes: 2048, T2DiskUnpinnedMaxBytes: 16384));
        var pinnedObjs = new List<HermjollObject>();
        for (var i = 0; i < 10; i++)
        {
            var buf = new byte[512];
            buf[0] = (byte)i;
            var obj = HermjollObject.CreateRawLeaf(buf);
            engine3.PutLocal(obj);
            Assert.True(engine3.TryPin(new PinRecord(obj.Hash, PinKind.LocalPersistent), out _));
            pinnedObjs.Add(obj);
        }

        Assert.Equal(0, engine3.T1Cache.PinnedBytes);
        Assert.True(engine3.T1Cache.TotalBytes <= 2048);
        Assert.All(pinnedObjs, o => Assert.True(store3.Contains(o.Hash)));
        Assert.All(pinnedObjs, o => Assert.True(engine3.T2UnpinnedTracker.IsPinned(o.Hash)));

        // Unpin works and returns false for unknown hash
        Assert.True(engine3.Unpin(pinnedObjs[0].Hash));
        Assert.False(engine3.Unpin(pinnedObjs[0].Hash));
    }

    // -------------------------------------------------------------------------
    // Defect #19: ReplicationManager expired/mismatched-size receipt + RecursiveDag full repair
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Defect19_ReplicationManager_RejectsExpiredAndWrongSizeReceipts_And_RepairsRecursiveDag()
    {
        var net = new SimulatedFlipNetwork();
        var ownerStore = new InMemoryContentStore();
        var peerStore = new InMemoryContentStore();

        var child1 = HermjollObject.CreateRawLeaf("dag-child-1"u8);
        var child2 = HermjollObject.CreateRawLeaf("dag-child-2"u8);
        var root = HermjollObject.CreateStructNode([child1.Hash, child2.Hash], "dag-root"u8);
        ownerStore.Put(child1);
        ownerStore.Put(child2);
        ownerStore.Put(root);

        var pinSet = new PinSet();
        pinSet.Pin(new PinRecord(root.Hash, PinKind.RecursiveDag, TargetReplicationFactor: 2), ownerStore);

        using var uOwner = net.AttachNode(new UnderlayEndpoint("10.9.0.1", 4318));
        using var uPeer = net.AttachNode(new UnderlayEndpoint("10.9.0.2", 4318));
        var peerIdentity = SigningKeyPair.Generate(SigAlg.Ed25519);
        using var owner = new FlipPeerNode(uOwner, SigningKeyPair.Generate(SigAlg.Ed25519), ownerStore, net.Clock, net.Rng);
        using var peer = new FlipPeerNode(uPeer, peerIdentity, peerStore, net.Clock, net.Rng);

        var cTask = owner.ConnectAsync(uPeer.LocalEndpoint);
        net.DrainAll();
        var sess = await cTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(true);

        var repl = new ReplicationManager(owner, pinSet, net.Clock);

        // Already-expired receipt MUST be rejected!
        var expiredReceipt = StorageReceipt.CreateSigned(root.Hash, peerIdentity, peer.NodeId, net.Clock.NowTicks, (uint)root.EnvelopeByteLength);
        Assert.False(repl.TryRecordVerifiedReceipt(root.Hash, peer.NodeId, expiredReceipt));

        // Mismatched ByteSize receipt MUST be rejected!
        var wrongSizeReceipt = StorageReceipt.CreateSigned(root.Hash, peerIdentity, peer.NodeId, net.Clock.NowTicks + 60_000, (uint)(root.EnvelopeByteLength + 10));
        Assert.False(repl.TryRecordVerifiedReceipt(root.Hash, peer.NodeId, wrongSizeReceipt));
        Assert.Equal(1, repl.GetVerifiedReplicaCount(root.Hash));

        // AuditAndRepairAsync on RecursiveDag MUST replicate root AND BOTH transitively reachable children (3 blocks)!
        var repairTask = repl.AuditAndRepairAsync([sess]);
        for (var i = 0; i < 200 && !repairTask.IsCompleted; i++)
        {
            net.DrainAll();
            await Task.Delay(1).ConfigureAwait(true);
        }

        var repaired = await repairTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(true);
        Assert.Equal(3, repaired);
        Assert.True(peerStore.Contains(root.Hash));
        Assert.True(peerStore.Contains(child1.Hash));
        Assert.True(peerStore.Contains(child2.Hash));
        Assert.Single(repl.GetReceipts(root.Hash));
        Assert.Single(repl.GetReceipts(child1.Hash));
        Assert.Single(repl.GetReceipts(child2.Hash));
    }

    // -------------------------------------------------------------------------
    // Additional targeted coverage tests (DiskContentStore, StoreEnums, NetworkPrimitives, WireCodec, Quota, FlipPeerNode)
    // -------------------------------------------------------------------------
    [Fact]
    public void Coverage_DiskContentStore_StoreExceptions_And_NetworkPrimitives()
    {
        // StoreException constructors
        Assert.Equal(StoreErrorCode.InvalidEnvelope, new StoreException().ErrorCode);
        Assert.Equal(StoreErrorCode.InvalidEnvelope, new StoreException("msg").ErrorCode);
        Assert.Equal(StoreErrorCode.InvalidEnvelope, new StoreException("msg", new InvalidOperationException()).ErrorCode);
        Assert.Equal(StoreErrorCode.HashMismatch, new StoreException(StoreErrorCode.HashMismatch, "m", new InvalidOperationException()).ErrorCode);

        // TransportException constructors & NetworkPrimitives
        Assert.Equal(TransportErrorCode.InvalidPacket, new TransportException().ErrorCode);
        Assert.Equal(TransportErrorCode.InvalidPacket, new TransportException("msg").ErrorCode);
        Assert.Equal(TransportErrorCode.InvalidPacket, new TransportException("msg", new InvalidOperationException()).ErrorCode);
        Assert.Equal(TransportErrorCode.Timeout, new TransportException(TransportErrorCode.Timeout, "t", new InvalidOperationException()).ErrorCode);

        Assert.True(SystemNetworkClock.Instance.NowMilliseconds >= 0);
        Assert.True(SystemNetworkClock.Instance.NowTicks >= 0);
        var randBuf = new byte[16];
        CryptoNetworkRng.Instance.Fill(randBuf);
        _ = CryptoNetworkRng.Instance.NextDouble();
        _ = new DeterministicNetworkRng(1).NextDouble();
        Assert.NotEmpty(NodeId.Zero.ToString());
        Assert.NotEmpty(FlipAddr.Zero.ToString());
        Assert.Throws<ArgumentException>(() => NodeId.Zero.WriteSrcHint6(new byte[2]));
        Assert.StartsWith("l2://", new UnderlayEndpoint("aa:bb", 1, IsL2: true).ToString(), StringComparison.Ordinal);
        Assert.Equal("10.0.0.1:4318", new UnderlayEndpoint("10.0.0.1", 4318, IsL2: false).ToString());

        // DiskContentStore full lifecycle + rebuild index + missing/corrupted file handling
        var tempDir = Path.Combine(Path.GetTempPath(), $"hermjoll-disk-audit-{Guid.NewGuid():N}");
        try
        {
            var disk = new DiskContentStore(tempDir);
            Assert.Equal(Path.GetFullPath(tempDir), disk.RootDirectory);
            var obj1 = HermjollObject.CreateRawLeaf("disk-obj-1"u8);
            var obj2 = HermjollObject.CreateRawLeaf("disk-obj-2"u8);

            Assert.Equal(obj1.Hash, disk.Put(obj1));
            Assert.Equal(obj1.Hash, disk.Put(obj1)); // idempotent
            Assert.Equal(obj2.Hash, disk.PutVerified(obj2.RawEnvelope.Span, obj2.Hash));
            Assert.Equal(2, disk.Count);
            Assert.Equal(obj1.EnvelopeByteLength + obj2.EnvelopeByteLength, disk.TotalBytes);
            Assert.Equal(2, disk.EnumerateHashes().Count);
            Assert.Equal(obj1.Hash, disk.GetRequired(obj1.Hash).Hash);

            // Reopen from disk -> RebuildIndex restores both!
            File.WriteAllText(Path.Combine(tempDir, "not-a-hash.hjob"), "ignore");
            var disk2 = new DiskContentStore(tempDir);
            Assert.Equal(2, disk2.Count);
            Assert.True(disk2.Contains(obj1.Hash));

            // Remove existing and missing
            Assert.True(disk2.Remove(obj1.Hash));
            Assert.False(disk2.Remove(obj1.Hash));
            var notFoundEx = Assert.Throws<StoreException>(() => disk2.GetRequired(obj1.Hash));
            Assert.Equal(StoreErrorCode.NotFound, notFoundEx.ErrorCode);

            // External file deletion detected cleanly on TryGet
            File.Delete(disk2.GetObjectPath(obj2.Hash));
            Assert.False(disk2.TryGet(obj2.Hash, out _));
            Assert.Equal(0, disk2.Count);

            // InMemoryContentStore NotFound & Remove & PutVerified
            var mem = new InMemoryContentStore();
            Assert.Throws<StoreException>(() => mem.GetRequired(obj1.Hash));
            Assert.Equal(obj1.Hash, mem.PutVerified(obj1.RawEnvelope.Span, obj1.Hash));
            Assert.True(mem.Remove(obj1.Hash));
            Assert.False(mem.Remove(obj1.Hash));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Coverage_WireCodec_QuotaPolicy_SimulatedNetwork_And_PeerEdgePaths()
    {
        // FlipWireCodec negative paths
        Assert.False(FlipWireCodec.TryDecodeHeader([0x01, 0x02], out _));
        var hdrBuf = new byte[32];
        Assert.False(FlipWireCodec.TryDecodeHeader(hdrBuf, out _)); // bad magic
        hdrBuf[0] = (byte)'H';
        hdrBuf[1] = (byte)'F';
        Assert.False(FlipWireCodec.TryDecodeHeader(hdrBuf, out _)); // version 0
        hdrBuf[2] = FlipWireHeader.CurrentVersion;
        Assert.False(FlipWireCodec.TryDecodeHeader(hdrBuf, out _)); // kind 0
        hdrBuf[3] = (byte)PacketKind.Locate;
        hdrBuf[7] = 1; // reserved nonzero
        Assert.False(FlipWireCodec.TryDecodeHeader(hdrBuf, out _));
        hdrBuf[7] = 0;
        hdrBuf[3] = (byte)PacketKind.SessionData; // unencrypted SessionData rejected
        Assert.False(FlipWireCodec.TryDecodeHeader(hdrBuf, out _));
        Assert.Throws<TransportException>(() => FlipWireCodec.SuiteToCipher(SuiteId.None));
        Assert.Throws<TransportException>(() =>
            FlipWireCodec.EncodeEncryptedPacket(PacketKind.SessionData, FlipPacketFlags.None, 8, 1, 0, NodeId.Zero, SuiteId.HybridX25519MlKem768ChaCha20, new byte[32], "a"u8));
        Assert.Throws<TransportException>(() => FlipWireCodec.DecodeInnerFrames(new byte[3]));
        var badFrame = new byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(badFrame.AsSpan(4, 4), 100);
        Assert.Throws<TransportException>(() => FlipWireCodec.DecodeInnerFrames(badFrame));

        // DefaultStorageQuotaPolicy allowList, RateLimited, token refill, RecordReleased, GetPeerUsedBytes
        var clock = new VirtualNetworkClock(1_000);
        var allowedPeer = NodeId.Derive(SigAlg.Ed25519, SigningKeyPair.Generate(SigAlg.Ed25519).PublicKey.Span);
        var deniedPeer = NodeId.Derive(SigAlg.Ed25519, SigningKeyPair.Generate(SigAlg.Ed25519).PublicKey.Span);
        var policy = new DefaultStorageQuotaPolicy(maxBytesPerPeer: 1000, maxFetchBytesPerSecond: 100, allowList: [allowedPeer], clock: clock);
        var h = HermjollObject.CreateRawLeaf("q"u8).Hash;

        Assert.Equal(QuotaDecisionKind.Unauthorized, policy.AdmitPush(deniedPeer, h, 10, 0).Kind);
        Assert.Equal(QuotaDecisionKind.Unauthorized, policy.AdmitFetch(deniedPeer, h, 10).Kind);
        Assert.Equal(QuotaDecisionKind.Allow, policy.AdmitPush(allowedPeer, h, 500, 0).Kind);
        policy.RecordStored(allowedPeer, 500);
        Assert.Equal(500, policy.GetPeerUsedBytes(allowedPeer));
        policy.RecordReleased(allowedPeer, 200);
        Assert.Equal(300, policy.GetPeerUsedBytes(allowedPeer));
        Assert.Equal(0, policy.GetPeerUsedBytes(deniedPeer));
        Assert.Equal(QuotaDecisionKind.Allow, policy.AdmitFetch(allowedPeer, h, 80).Kind);
        Assert.Equal(QuotaDecisionKind.RateLimited, policy.AdmitFetch(allowedPeer, h, 80).Kind);
        clock.AdvanceMilliseconds(1_000);
        Assert.Equal(QuotaDecisionKind.Allow, policy.AdmitFetch(allowedPeer, h, 80).Kind);
        Assert.False(StorageReceipt.TryDeserialize([1, 2, 3], out _));

        // SimulatedFlipNetwork Isolate/Heal/Duplicate + FlipPeerNode BroadcastLocateContent, GetBlock NotFound, EarlyPushFragments, SessionClose
        var net = new SimulatedFlipNetwork();
        var ep1 = new UnderlayEndpoint("10.10.0.1", 4318, IsL2: true);
        var ep2 = new UnderlayEndpoint("10.10.0.2", 4318, IsL2: true);
        using var u1 = net.AttachNode(ep1);
        using var u2 = net.AttachNode(ep2);
        Assert.Throws<InvalidOperationException>(() => net.AttachNode(ep1));

        net.Isolate(ep1);
        Assert.True(net.IsPartitioned(ep1, ep2));
        net.Heal(ep1, ep2);
        Assert.False(net.IsPartitioned(ep1, ep2));

        var store2 = new InMemoryContentStore();
        var sharedBlock = HermjollObject.CreateRawLeaf("lan-located-block"u8);
        store2.Put(sharedBlock);

        using var n1 = new FlipPeerNode(u1, SigningKeyPair.Generate(SigAlg.Ed25519), new InMemoryContentStore(), net.Clock, net.Rng);
        using var n2 = new FlipPeerNode(u2, SigningKeyPair.Generate(SigAlg.Ed25519), store2, net.Clock, net.Rng);

        // BroadcastLocateContent over L2 underlay
        var locNonce = n1.BroadcastLocateContent(sharedBlock.Hash);
        net.DrainAll();
        var located = n1.GetLocatedContentProviders(locNonce);
        Assert.Single(located);
        Assert.Equal(n2.NodeId, located[0].PeerNodeId);

        // Connect, GetBlock NotFound, HaveQuery invalid length, and SessionClose
        var sTask = n1.ConnectAsync(ep2);
        net.DrainAll();
        var sess = await sTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(true);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => n1.HaveQueryAsync(sess, [])).ConfigureAwait(true);
        var missingTask = n1.GetBlockAsync(sess, HermjollObject.CreateRawLeaf("missing"u8).Hash);
        net.DrainAll();
        Assert.Null(await missingTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(true));

        // Send encrypted SessionClose from n1 to n2 -> n2 removes session cleanly!
        var closePkt = FlipWireCodec.EncodeEncryptedPacket(
            PacketKind.SessionClose,
            FlipPacketFlags.UnderlayL2,
            8,
            sess.RemoteSessionId,
            sess.NextSendSeq(),
            n1.NodeId,
            sess.SuiteId,
            sess.SendKey,
            []);
        u1.Send(ep2, closePkt);
        net.DrainAll();
        Assert.Equal(0, n2.ActiveSessionCount);
    }

    [Fact]
    public async Task Coverage_S3FifoCache_TieredCache_And_BlockTransfer_Branches()
    {
        // S3FifoCache: MarkPinned before Put, Small/Main/Prefetch promotion & eviction, Remove across all queues, Evicted event
        var cache = new S3FifoCache(maxBytes: 1500, prefetchBudgetBytes: 600, ghostMaxEntries: 4);
        var evictedHashes = new List<ContentHash>();
        cache.Evicted += (_, e) =>
        {
            Assert.NotNull(e.EvictedObject);
            evictedHashes.Add(e.Hash);
        };

        var prePinned = HermjollObject.CreateRawLeaf(new byte[200]);
        cache.MarkPinned(prePinned.Hash);
        Assert.True(cache.Put(prePinned));
        Assert.Equal(prePinned.EnvelopeByteLength, cache.PinnedBytes);
        Assert.True(cache.Remove(prePinned.Hash));
        Assert.Equal(0, cache.PinnedBytes);

        // Prefetch promoted on demand Put & MarkPinned while Small+Prefetch
        var pLeaf = HermjollObject.CreateRawLeaf(new byte[150]);
        Assert.True(cache.Put(pLeaf, isPrefetch: true));
        Assert.True(cache.Put(pLeaf, isPrefetch: false)); // upgrades out of prefetch
        Assert.Equal(0, cache.PrefetchBytes);
        cache.MarkPinned(pLeaf.Hash); // MarkPinned from Small
        cache.MarkPinned(pLeaf.Hash); // idempotent
        cache.UnmarkPinned(pLeaf.Hash);
        cache.UnmarkPinned(pLeaf.Hash); // idempotent
        Assert.True(cache.Remove(pLeaf.Hash)); // Remove from Main

        var pLeaf2 = HermjollObject.CreateRawLeaf(new byte[151]);
        Assert.True(cache.Put(pLeaf2, isPrefetch: true));
        cache.MarkPinned(pLeaf2.Hash); // MarkPinned clears IsPrefetch
        Assert.Equal(0, cache.PrefetchBytes);
        cache.UnmarkPinned(pLeaf2.Hash);
        cache.Remove(pLeaf2.Hash);

        // Fill Main with CodeBundles (Freq=1) and Small with touched RawLeaf (Freq>0 -> promoted to Main on eviction!)
        var c1 = HermjollObject.CreateCodeBundle([], new byte[400]);
        var c2 = HermjollObject.CreateCodeBundle([], new byte[400]);
        var sHot = HermjollObject.CreateRawLeaf(new byte[400]);
        cache.Put(c1);
        cache.Put(c2);
        cache.Put(sHot);
        Assert.True(cache.TryGet(sHot.Hash, out _)); // sHot.Freq = 1 in Small

        // Push more Main objects to force EvictFromSmall (promoting sHot to Main) AND EvictFromMain (decrementing Freq then evicting!)
        for (var i = 0; i < 6; i++)
        {
            var buf = new byte[400];
            buf[0] = (byte)(i + 10);
            cache.Put(HermjollObject.CreateCodeBundle([], buf));
        }

        Assert.NotEmpty(evictedHashes);

        // UnmarkPinned triggering eviction when unpinned > maxBytes
        var pinFull = HermjollObject.CreateRawLeaf(new byte[450]);
        cache.MarkPinned(pinFull.Hash);
        cache.Put(pinFull);
        cache.UnmarkPinned(pinFull.Hash);
        Assert.True(cache.UnpinnedBytes <= cache.MaxBytes);

        // TieredCacheEngine: properties, PutLocal SignedRoot, TryPin fail, T2 hit, CacheOnly miss, canceled token, SWR, QuorumUnavailable, network fetch, HashMismatch, faulted prefetch
        var net = new SimulatedFlipNetwork();
        var peerStore = new InMemoryContentStore();
        var remoteLeaf = HermjollObject.CreateRawLeaf("via-flip-peer"u8);
        peerStore.Put(remoteLeaf);

        using var uLocal = net.AttachNode(new UnderlayEndpoint("10.11.0.1", 4318));
        using var uRemote = net.AttachNode(new UnderlayEndpoint("10.11.0.2", 4318));
        using var localNode = new FlipPeerNode(uLocal, SigningKeyPair.Generate(SigAlg.Ed25519), new InMemoryContentStore(), net.Clock, net.Rng);
        using var remoteNode = new FlipPeerNode(uRemote, SigningKeyPair.Generate(SigAlg.Ed25519), peerStore, net.Clock, net.Rng);

        var connTask = localNode.ConnectAsync(uRemote.LocalEndpoint);
        net.DrainAll();
        await connTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(true);

        var engine = new TieredCacheEngine(
            localNode.Store,
            networkNode: localNode,
            config: new TieredCacheConfig(T1RamMaxBytes: 512, T2DiskUnpinnedMaxBytes: 8192, PrefetchWindow: 1),
            clock: net.Clock);
        Assert.Same(localNode.Store, engine.T2Store);
        Assert.NotNull(engine.PinSet);
        Assert.NotNull(engine.SignedRoots);

        var signer = SigningKeyPair.Generate(SigAlg.Ed25519);
        var sr = HermjollObject.CreateSignedRoot(remoteLeaf.Hash, [], 1, 10, signer, namespaceTag: 12);
        engine.PutLocal(sr);
        Assert.False(engine.TryPin(new PinRecord(HermjollObject.CreateRawLeaf("absent"u8).Hash, PinKind.LocalPersistent), out _));

        // Evict sr from T1 by pushing larger unpinned objects, then hit T2 on GetAsync!
        for (var i = 0; i < 4; i++)
        {
            var b = new byte[200];
            b[0] = (byte)i;
            engine.PutLocal(HermjollObject.CreateRawLeaf(b));
        }

        var fromT2 = await engine.GetAsync(sr.Hash, FreshnessMode.CacheOnly).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(true);
        Assert.NotNull(fromT2);
        Assert.Null(await engine.GetAsync(HermjollObject.CreateRawLeaf("not-here"u8).Hash, FreshnessMode.CacheOnly).ConfigureAwait(true));

        using var preCanceled = new CancellationTokenSource();
        await preCanceled.CancelAsync().ConfigureAwait(true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            engine.GetAsync(HermjollObject.CreateRawLeaf("canceled"u8).Hash, cancellationToken: preCanceled.Token)).ConfigureAwait(true);

        // Validation errors on GetMerkleChildWithPrefetchAsync
        await Assert.ThrowsAsync<StoreException>(() => engine.GetMerkleChildWithPrefetchAsync(remoteLeaf, 0)).ConfigureAwait(true);
        var smallBranch = HermjollObject.CreateMerkleBranch([new BranchEntry(remoteLeaf.Hash, remoteLeaf.Header.LogicalSize)]);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => engine.GetMerkleChildWithPrefetchAsync(smallBranch, 5)).ConfigureAwait(true);

        // SWR signed root query triggers background peer fetch and returns local resolution
        var swrRes = await engine.GetSignedRootAsync(SignedRootKey.FromObject(sr), signer.SignerIdHint, 12, FreshnessMode.StaleWhileRevalidate).ConfigureAwait(true);
        Assert.NotNull(swrRes);
        net.DrainAll();

        // Fetch remoteLeaf over FlipPeerNode T3 network
        var t3Task = engine.GetAsync(remoteLeaf.Hash);
        net.DrainAll();
        var fetchedT3 = await t3Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(true);
        Assert.Equal(remoteLeaf.Hash, fetchedT3!.Hash);

        // QuorumFresh without attached networkNode -> QuorumUnavailable
        var detachedEngine = new TieredCacheEngine(
            new InMemoryContentStore(),
            config: new TieredCacheConfig(PrefetchWindow: 1),
            customRemoteFetcher: (h, _) =>
            {
                if (h == remoteLeaf.Hash)
                {
                    return Task.FromResult<HermjollObject?>(HermjollObject.CreateRawLeaf("wrong-hash"u8));
                }

                return Task.FromException<HermjollObject?>(new InvalidOperationException("prefetch-boom"));
            });
        await Assert.ThrowsAsync<TransportException>(() =>
            detachedEngine.GetSignedRootAsync(SignedRootKey.FromObject(sr), signer.SignerIdHint, 12, FreshnessMode.QuorumFresh)).ConfigureAwait(true);
        var hmEx = await Assert.ThrowsAsync<StoreException>(() => detachedEngine.GetAsync(remoteLeaf.Hash)).ConfigureAwait(true);
        Assert.Equal(StoreErrorCode.HashMismatch, hmEx.ErrorCode);

        // Fire-and-forget prefetch throwing exception is observed cleanly
        var okLeaf = HermjollObject.CreateRawLeaf("ok"u8);
        var badSib = HermjollObject.CreateRawLeaf("bad-sib"u8);
        detachedEngine.PutLocal(okLeaf);
        var prefBranch = HermjollObject.CreateMerkleBranch(
        [
            new BranchEntry(okLeaf.Hash, okLeaf.Header.LogicalSize),
            new BranchEntry(badSib.Hash, badSib.Header.LogicalSize),
        ]);
        var gotOk = await detachedEngine.GetMerkleChildWithPrefetchAsync(prefBranch, 0).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(true);
        Assert.Equal(okLeaf.Hash, gotOk!.Hash);
        await Task.Delay(20).ConfigureAwait(true);

        // BlockTransfer negative paths
        Assert.Throws<TransportException>(() => BlockFragmenter.Fragment(1, new byte[4])); // < HeaderSize
        Assert.Throws<TransportException>(() => BlockFragmenter.Fragment(1, new byte[HermjollObjectCodec.MaxEnvelopeSize], maxFragmentPayload: 500)); // > 64 frags

        var blk = HermjollObject.CreateRawLeaf(new byte[3000]);
        var frags = BlockFragmenter.Fragment(99, blk.RawEnvelope, 1104);
        var reasm = new BlockReassembler(99, blk.Hash, 1104);
        Assert.Equal(blk.Hash, reasm.ExpectedHash);
        Assert.Equal(BlockSackStatus.InProgress, reasm.Status);
        // Invalid transferId, fragCount=0, fragIndex>=fragCount, dataLen>max, single-frag mismatch, last-frag bad arithmetic
        Assert.Equal(BlockSackStatus.InProgress, reasm.AddFragment(frags[0] with { TransferId = 1 }));
        Assert.Equal(BlockSackStatus.InProgress, reasm.AddFragment(frags[0] with { FragCount = 0 }));
        Assert.Equal(BlockSackStatus.InProgress, reasm.AddFragment(frags[0] with { Data = new byte[2000] }));
        Assert.Equal(BlockSackStatus.InProgress, reasm.AddFragment(new BlockFragment(99, 0, 1, 2000, new byte[500])));
        Assert.Equal(BlockSackStatus.InProgress, reasm.AddFragment(new BlockFragment(99, 2, 3, 2500, new byte[1]))); // (2500-1)%2 != 0
        Assert.Equal(BlockSackStatus.InProgress, reasm.AddFragment(new BlockFragment(99, 2, 3, 2500, new byte[200]))); // candidate 1150 > 1104
        // Latch with frag 0, then duplicate frag 0, mismatched fragCount, bad data length, complete, then extra frag after complete
        Assert.Equal(BlockSackStatus.InProgress, reasm.AddFragment(frags[0]));
        Assert.Equal(BlockSackStatus.InProgress, reasm.AddFragment(frags[0])); // duplicate
        Assert.Equal(BlockSackStatus.InProgress, reasm.AddFragment(frags[1] with { FragCount = 5 })); // mismatched count
        Assert.Equal(BlockSackStatus.InProgress, reasm.AddFragment(frags[1] with { Data = new byte[10] })); // wrong len
        Assert.Equal(BlockSackStatus.InProgress, reasm.AddFragment(frags[1]));
        Assert.Equal(BlockSackStatus.CompleteVerified, reasm.AddFragment(frags[2]));
        Assert.Equal(BlockSackStatus.CompleteVerified, reasm.AddFragment(frags[0])); // already complete
    }

    [Fact]
    public void Coverage_Handshake_Encryption_Signing_And_Codec_Validation()
    {
        // HandshakeCookieService: wrong length, previous bucket valid, expired bucket invalid
        var cookieSvc = new HandshakeCookieService(new DeterministicNetworkRng(55), bucketWidthTicks: 10_000);
        var ep = new UnderlayEndpoint("10.12.0.1", 4318);
        var c0 = cookieSvc.ComputeCookie(ep, 123, nowTicks: 10_000);
        Assert.False(cookieSvc.ValidateCookie(ep, 123, 10_000, [1, 2, 3]));
        Assert.True(cookieSvc.ValidateCookie(ep, 123, 10_000, c0));
        Assert.True(cookieSvc.ValidateCookie(ep, 123, 20_000, c0));  // previous bucket!
        Assert.False(cookieSvc.ValidateCookie(ep, 123, 35_000, c0)); // expired!

        // FlipHandshake error branches
        Assert.False(FlipHandshake.TryExtractInitHeaderFields(new byte[10], out _, out _, out _));
        var badCookieLenBuf = new byte[60];
        badCookieLenBuf[48] = 50; // 57 + 50 > 60
        Assert.False(FlipHandshake.TryExtractInitHeaderFields(badCookieLenBuf, out _, out _, out _));

        var initKey = SigningKeyPair.Generate(SigAlg.Ed25519);
        var initId = NodeId.Derive(initKey.Algorithm, initKey.PublicKey.Span);
        var respKey = SigningKeyPair.Generate(SigAlg.Ed25519);
        var respId = NodeId.Derive(respKey.Algorithm, respKey.PublicKey.Span);

        Assert.Throws<TransportException>(() => FlipHandshake.ProcessInitiatorHello(new byte[10], respKey, respId, 1, ep, 100));
        var (validInit, state) = FlipHandshake.CreateInitiatorHello(initKey, initId, SuiteId.HybridX25519MlKem768ChaCha20, 10, ep, 100);
        // Corrupt mlLen
        var badMlLen = validInit.ToArray();
        BinaryPrimitives.WriteUInt16LittleEndian(badMlLen.AsSpan(46, 2), 0);
        Assert.Throws<TransportException>(() => FlipHandshake.ProcessInitiatorHello(badMlLen, respKey, respId, 1, ep, 100));
        // Corrupt pubLen
        var badPubLen = validInit.ToArray();
        BinaryPrimitives.WriteUInt16LittleEndian(badPubLen.AsSpan(44, 2), 99);
        Assert.Throws<TransportException>(() => FlipHandshake.ProcessInitiatorHello(badPubLen, respKey, respId, 1, ep, 100));
        // Corrupt total length
        Assert.Throws<TransportException>(() => FlipHandshake.ProcessInitiatorHello(validInit.AsSpan(0, validInit.Length - 1), respKey, respId, 1, ep, 100));
        // Corrupt NodeId
        var badNodeInit = validInit.ToArray();
        badNodeInit[10] ^= 0xFF;
        Assert.Throws<TransportException>(() => FlipHandshake.ProcessInitiatorHello(badNodeInit, respKey, respId, 1, ep, 100));
        // Corrupt signature
        var badSigInit = validInit.ToArray();
        badSigInit[^1] ^= 0xFF;
        Assert.Throws<TransportException>(() => FlipHandshake.ProcessInitiatorHello(badSigInit, respKey, respId, 1, ep, 100));

        // HandshakeResp error branches
        var (validResp, _) = FlipHandshake.ProcessInitiatorHello(validInit, respKey, respId, 20, ep, 100);
        Assert.Throws<TransportException>(() => FlipHandshake.CompleteInitiatorHandshake(state, new byte[10], 100));
        var wrongSuiteResp = validResp.ToArray();
        BinaryPrimitives.WriteUInt16LittleEndian(wrongSuiteResp.AsSpan(0, 2), (ushort)SuiteId.ClassicalX25519ChaCha20);
        Assert.Throws<TransportException>(() => FlipHandshake.CompleteInitiatorHandshake(state, wrongSuiteResp, 100));
        Assert.Throws<TransportException>(() => FlipHandshake.CompleteInitiatorHandshake(state, validResp, 100, expectedResponderNodeId: initId));
        var badRespCtLen = validResp.ToArray();
        BinaryPrimitives.WriteUInt16LittleEndian(badRespCtLen.AsSpan(46, 2), 0);
        Assert.Throws<TransportException>(() => FlipHandshake.CompleteInitiatorHandshake(state, badRespCtLen, 100));
        var badRespPubLen = validResp.ToArray();
        BinaryPrimitives.WriteUInt16LittleEndian(badRespPubLen.AsSpan(44, 2), 99);
        Assert.Throws<TransportException>(() => FlipHandshake.CompleteInitiatorHandshake(state, badRespPubLen, 100));
        Assert.Throws<TransportException>(() => FlipHandshake.CompleteInitiatorHandshake(state, validResp.AsSpan(0, validResp.Length - 1), 100));
        var badRespNode = validResp.ToArray();
        badRespNode[10] ^= 0xFF;
        Assert.Throws<TransportException>(() => FlipHandshake.CompleteInitiatorHandshake(state, badRespNode, 100));
        var badRespSig = validResp.ToArray();
        badRespSig[^1] ^= 0xFF;
        Assert.Throws<TransportException>(() => FlipHandshake.CompleteInitiatorHandshake(state, badRespSig, 100));

        // ObjectEncryption & ReadCap: Aes256Gcm, Convergent, serialization, error paths
        var plain = HermjollObject.CreateRawLeaf("encrypt-me"u8);
        var (encAes, capAes) = ObjectEncryption.Encrypt(plain, CipherId.Aes256Gcm, KeyMode.Random);
        var decAes = ObjectEncryption.Decrypt(encAes, capAes);
        Assert.Equal(plain.Hash, decAes.Hash);

        var capBuf = new byte[ReadCap.ByteLength];
        capAes.WriteTo(capBuf);
        Assert.Equal(capAes, ReadCap.FromBytes(capBuf));
        Assert.Throws<ArgumentException>(() => ReadCap.FromKeyBytes(plain.Hash, new byte[16], CipherId.Aes256Gcm, KeyMode.Random));
        Assert.Throws<ArgumentException>(() => capAes.WriteKeyTo(new byte[16]));
        Assert.Throws<ArgumentException>(() => capAes.WriteTo(new byte[16]));
        Assert.Throws<ArgumentException>(() => ReadCap.FromBytes(new byte[16]));

        var (encConv, capConv) = ObjectEncryption.Encrypt(plain, CipherId.ChaCha20Poly1305, KeyMode.Convergent);
        var decConv = ObjectEncryption.Decrypt(encConv, capConv);
        Assert.Equal(plain.Hash, decConv.Hash);

        Assert.Throws<StoreException>(() => ObjectEncryption.Encrypt(plain, CipherId.None)); // unsupported cipher
        Assert.Throws<StoreException>(() => ObjectEncryption.Decrypt(plain, capAes)); // not encrypted
        Assert.Throws<StoreException>(() => ObjectEncryption.Decrypt(encAes, capAes with { Hash = plain.Hash })); // hash mismatch
        Assert.Throws<StoreException>(() => ObjectEncryption.Decrypt(encAes, capAes with { Key0 = capAes.Key0 ^ 1UL })); // wrong key
        Assert.Throws<StoreException>(() => ObjectEncryption.Decrypt(encAes, capAes with { CipherId = CipherId.None })); // unsupported cipher

        // SigningKeyPair: TryGetExpectedLengths & error paths
        Assert.True(SigningKeyPair.TryGetExpectedLengths(SigAlg.SlhDsaSha2128s, out _, out _));
        Assert.False(SigningKeyPair.TryGetExpectedLengths(SigAlg.None, out _, out _));
        Assert.Throws<StoreException>(() => SigningKeyPair.Generate(SigAlg.None));
        Assert.Throws<StoreException>(() => SigningKeyPair.Generate(SigAlg.SlhDsaSha2128s));
        Assert.False(SigningKeyPair.Verify(SigAlg.None, [], [], []));
        Assert.False(SigningKeyPair.Verify(SigAlg.Ed25519, new byte[5], "m"u8, new byte[64]));
        Assert.False(SigningKeyPair.Verify(SigAlg.MlDsa65, new byte[5], "m"u8, new byte[5]));
        Assert.False(SigningKeyPair.Verify(SigAlg.HybridEd25519MlDsa65, new byte[5], "m"u8, new byte[5]));

        // HermjollObjectCodec negative decode checks
        Assert.False(HermjollObjectCodec.VerifySignedRootSignature(plain));
        Assert.Throws<StoreException>(() => HermjollObjectCodec.Decode(new byte[10]));
        var badEnv = plain.RawEnvelope.ToArray();
        badEnv[4] = 99; // bad version
        Assert.Throws<StoreException>(() => HermjollObjectCodec.Decode(badEnv));
        badEnv = plain.RawEnvelope.ToArray();
        badEnv[5] = 99; // bad HashAlg
        Assert.Throws<StoreException>(() => HermjollObjectCodec.Decode(badEnv));
        badEnv = plain.RawEnvelope.ToArray();
        badEnv[6] = 99; // bad Kind
        Assert.Throws<StoreException>(() => HermjollObjectCodec.Decode(badEnv));
        badEnv = plain.RawEnvelope.ToArray();
        badEnv[28] = 1; // nonzero Reserved
        Assert.Throws<StoreException>(() => HermjollObjectCodec.Decode(badEnv));
        Assert.Throws<StoreException>(() => HermjollObjectCodec.Decode(plain.RawEnvelope.Span, HermjollObject.CreateRawLeaf("other"u8).Hash));
        Assert.Throws<StoreException>(() => HermjollObjectCodec.EncodeRawLeaf(new byte[HermjollObjectCodec.MaxBodySize + 1]));
        Assert.Throws<StoreException>(() => HermjollObjectCodec.EncodeMerkleBranch([]));
        Assert.Throws<StoreException>(() => SignedRootKey.FromObject(plain));
    }

    private static void WriteHeaderBytes(Span<byte> dest, HermjollObjectHeader h)
    {
        "HJOB"u8.CopyTo(dest[..4]);
        dest[4] = h.Version;
        dest[5] = (byte)h.HashAlg;
        dest[6] = (byte)h.Kind;
        dest[7] = (byte)h.Flags;
        BinaryPrimitives.WriteUInt32LittleEndian(dest[8..12], h.LinkCount);
        BinaryPrimitives.WriteUInt32LittleEndian(dest[12..16], h.PayloadLength);
        BinaryPrimitives.WriteUInt64LittleEndian(dest[16..24], h.LogicalSize);
        BinaryPrimitives.WriteUInt32LittleEndian(dest[24..28], h.SchemaOrCodecTag);
        BinaryPrimitives.WriteUInt32LittleEndian(dest[28..32], h.Reserved);
    }

    private static byte[] BuildCustomSignedInit(
        SigningKeyPair key,
        NodeId nodeId,
        SuiteId suiteId,
        ReadOnlySpan<byte> xPub,
        ReadOnlySpan<byte> mlPub)
    {
        var pub = key.PublicKey.Span;
        var unsignedLen = 57 + pub.Length + xPub.Length + mlPub.Length;
        var unsignedBuf = new byte[unsignedLen];
        var offset = 0;
        BinaryPrimitives.WriteUInt16LittleEndian(unsignedBuf.AsSpan(offset, 2), (ushort)suiteId);
        offset += 2;
        BinaryPrimitives.WriteUInt64LittleEndian(unsignedBuf.AsSpan(offset, 8), 42);
        offset += 8;
        nodeId.WriteTo(unsignedBuf.AsSpan(offset, NodeId.ByteLength));
        offset += NodeId.ByteLength;
        BinaryPrimitives.WriteUInt16LittleEndian(unsignedBuf.AsSpan(offset, 2), (ushort)key.Algorithm);
        offset += 2;
        BinaryPrimitives.WriteUInt16LittleEndian(unsignedBuf.AsSpan(offset, 2), (ushort)pub.Length);
        offset += 2;
        BinaryPrimitives.WriteUInt16LittleEndian(unsignedBuf.AsSpan(offset, 2), (ushort)mlPub.Length);
        offset += 2;
        unsignedBuf[offset++] = 0; // cookieLen
        BinaryPrimitives.WriteUInt64LittleEndian(unsignedBuf.AsSpan(offset, 8), 100);
        offset += 8;
        pub.CopyTo(unsignedBuf.AsSpan(offset));
        offset += pub.Length;
        xPub.CopyTo(unsignedBuf.AsSpan(offset));
        offset += xPub.Length;
        mlPub.CopyTo(unsignedBuf.AsSpan(offset));

        using var hasher = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        hasher.AppendData("HERMJOLL-FLIP-HS-INIT-V1\0"u8);
        hasher.AppendData(unsignedBuf);
        var sig = key.Sign(hasher.GetHashAndReset());

        var full = new byte[unsignedLen + sig.Length];
        unsignedBuf.CopyTo(full, 0);
        sig.CopyTo(full, unsignedLen);
        return full;
    }

    private static byte[] BuildHereIsActorPayload(HereIsProof proof)
    {
        var addrBytes = Encoding.UTF8.GetBytes(proof.HostEndpoint.Address);
        var pub = proof.EndpointPublicKey.Span;
        var sig = proof.Signature.Span;
        var buf = new byte[1 + 32 + 32 + 8 + 8 + 2 + 2 + 2 + 4 + 1 + 2 + addrBytes.Length + pub.Length + sig.Length];
        var offset = 0;
        buf[offset++] = (byte)LocateTargetKind.FlipAddr;
        proof.FlipAddr.WriteTo(buf.AsSpan(offset, 32));
        offset += 32;
        proof.HostNodeId.WriteTo(buf.AsSpan(offset, 32));
        offset += 32;
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(offset, 8), proof.RouteEpoch);
        offset += 8;
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(offset, 8), proof.Nonce);
        offset += 8;
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(offset, 2), (ushort)proof.SigAlg);
        offset += 2;
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(offset, 2), (ushort)pub.Length);
        offset += 2;
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(offset, 2), (ushort)sig.Length);
        offset += 2;
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(offset, 4), proof.HostEndpoint.Port);
        offset += 4;
        buf[offset++] = proof.HostEndpoint.IsL2 ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(offset, 2), (ushort)addrBytes.Length);
        offset += 2;
        addrBytes.CopyTo(buf.AsSpan(offset));
        offset += addrBytes.Length;
        pub.CopyTo(buf.AsSpan(offset));
        offset += pub.Length;
        sig.CopyTo(buf.AsSpan(offset));
        return buf;
    }

    private static void SendRawFrame(IFlipUnderlay underlay, NodeId srcNodeId, FlipSession sess, InnerFrame frame)
    {
        var pkt = FlipWireCodec.EncodeEncryptedPacket(
            PacketKind.SessionData,
            FlipPacketFlags.None,
            8,
            sess.RemoteSessionId,
            sess.NextSendSeq(),
            srcNodeId,
            sess.SuiteId,
            sess.SendKey,
            FlipWireCodec.EncodeInnerFrames([frame]));
        underlay.Send(sess.RemoteEndpoint, pkt);
    }

    private static void SendRawActorFrame(
        IFlipUnderlay underlay,
        NodeId srcNodeId,
        FlipSession sess,
        FlipAddr dst,
        FlipAddr src,
        ulong causalSeq,
        ReadOnlySpan<byte> body)
    {
        var buf = new byte[81 + body.Length];
        dst.WriteTo(buf.AsSpan(0, 32));
        src.WriteTo(buf.AsSpan(32, 32));
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(64, 8), causalSeq);
        body.CopyTo(buf.AsSpan(81));
        SendRawFrame(underlay, srcNodeId, sess, new InnerFrame(InnerFrameType.ActorSend, 0, buf));
    }
}
