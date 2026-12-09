using System.Buffers.Binary;
using Hermjoll.Network.CacheEngine.Cache;
using Hermjoll.Network.CacheEngine.Store;
using Hermjoll.Network.CacheEngine.Transport;
using Hermjoll.OS.IdentityPayments.Identity;
using Hermjoll.OS.IdentityPayments.Payments;
using Hermjoll.OS.Integration.Tests.Cluster;
using Hermjoll.OS.Persistence.ChipMem;
using Hermjoll.OS.Persistence.DiskNet;
using Laeradr.Isa.Model;
using Laeradr.Peripherals.Bus;
using Laeradr.Peripherals.Nic;
using Laeradr.Simulator.Interconnect;
using Laeradr.Simulator.Observability;
using Laeradr.Simulator.Tile;
using Xunit;

namespace Hermjoll.OS.Integration.Tests.Security;

/// <summary>
/// Dedicated regression suite verifying every Pass-1 audit fix across FLIP quota admission,
/// pre-admission DoS hardening, paid GetBlock RTO retransmission, two-node PaymentService
/// channel hydration, SI energy formatting boundaries, paid AuditAndRepair / T3 self-heal,
/// PeripheralBus replay toggle, and OsNicFlipUnderlay partial-init cleanup.
/// </summary>
public sealed class AuditRegressionTests
{
    private sealed class ControlledFlipUnderlay : IFlipUnderlay
    {
        private readonly Queue<(UnderlayEndpoint Dst, byte[] Datagram)> _deferred = new();

        public ControlledFlipUnderlay(UnderlayEndpoint localEndpoint, int activeMtu = 1500)
        {
            LocalEndpoint = localEndpoint;
            ActiveMtu = activeMtu;
        }

        public UnderlayEndpoint LocalEndpoint { get; }

        public int ActiveMtu { get; }

        public ControlledFlipUnderlay? Peer { get; set; }

        public bool DeferDeliveries { get; set; }

        public bool ThrowOnSend { get; set; }

        public int SentCount { get; private set; }

        public Func<ReadOnlyMemory<byte>, bool>? ShouldDropPredicate { get; set; }

        public event EventHandler<DatagramReceivedEventArgs>? DatagramReceived;

        public void Send(UnderlayEndpoint destination, ReadOnlySpan<byte> datagram)
        {
            if (ThrowOnSend)
            {
                throw new InvalidOperationException("Simulated MTU overflow / underlay transmit error.");
            }

            SentCount++;
            var copy = datagram.ToArray();
            if (ShouldDropPredicate is not null && ShouldDropPredicate(copy))
            {
                return;
            }

            if (DeferDeliveries)
            {
                _deferred.Enqueue((destination, copy));
                return;
            }

            Peer?.Deliver(LocalEndpoint, copy);
        }

        public void Broadcast(ReadOnlySpan<byte> datagram) => Send(Peer?.LocalEndpoint ?? LocalEndpoint, datagram);

        public int FlushDeferred(Func<byte[], bool>? filter = null)
        {
            var remaining = new Queue<(UnderlayEndpoint Dst, byte[] Datagram)>();
            var delivered = 0;
            while (_deferred.Count > 0)
            {
                var item = _deferred.Dequeue();
                if (filter is null || filter(item.Datagram))
                {
                    Peer?.Deliver(LocalEndpoint, item.Datagram);
                    delivered++;
                }
                else
                {
                    remaining.Enqueue(item);
                }
            }

            while (remaining.Count > 0)
            {
                _deferred.Enqueue(remaining.Dequeue());
            }

            return delivered;
        }

        public void Deliver(UnderlayEndpoint source, byte[] datagram) =>
            DatagramReceived?.Invoke(this, new DatagramReceivedEventArgs(source, datagram));

        public void Dispose()
        {
            _deferred.Clear();
        }
    }

    private sealed class CountingQuotaPolicy : IStorageQuotaPolicy
    {
        private readonly IStorageQuotaPolicy _inner;

        public CountingQuotaPolicy(IStorageQuotaPolicy inner)
        {
            _inner = inner;
        }

        public int PrecheckPushCalls { get; private set; }

        public int AdmitPushCalls { get; private set; }

        public int AdmitFetchCalls { get; private set; }

        public QuotaDecision PrecheckPush(
            NodeId peerNodeId,
            ContentHash contentHash,
            int byteSize,
            ulong requestedLeaseTicks,
            ReadOnlySpan<byte> paymentToken = default,
            long inFlightReservedBytes = 0)
        {
            PrecheckPushCalls++;
            return _inner.PrecheckPush(peerNodeId, contentHash, byteSize, requestedLeaseTicks, paymentToken, inFlightReservedBytes);
        }

        public QuotaDecision AdmitPush(
            NodeId peerNodeId,
            ContentHash contentHash,
            int byteSize,
            ulong requestedLeaseTicks,
            ReadOnlySpan<byte> paymentToken = default)
        {
            AdmitPushCalls++;
            return _inner.AdmitPush(peerNodeId, contentHash, byteSize, requestedLeaseTicks, paymentToken);
        }

        public QuotaDecision AdmitFetch(
            NodeId peerNodeId,
            ContentHash contentHash,
            int byteSize,
            ReadOnlySpan<byte> paymentToken = default)
        {
            AdmitFetchCalls++;
            return _inner.AdmitFetch(peerNodeId, contentHash, byteSize, paymentToken);
        }

        public void RecordStored(NodeId peerNodeId, int byteSize) => _inner.RecordStored(peerNodeId, byteSize);

        public void RecordReleased(NodeId peerNodeId, int byteSize) => _inner.RecordReleased(peerNodeId, byteSize);
    }

    private static (ControlledFlipUnderlay UnderlayA, ControlledFlipUnderlay UnderlayB, FlipPeerNode NodeA, FlipPeerNode NodeB, InMemoryContentStore StoreA, InMemoryContentStore StoreB, VirtualNetworkClock Clock, DeterministicNetworkRng Rng)
        CreateControlledPair(IStorageQuotaPolicy? policyB = null, int mtu = 1500, int maxConcurrentTransfers = 64)
    {
        var clock = new VirtualNetworkClock(10_000);
        var rng = new DeterministicNetworkRng(0xA0D1_7001UL);
        var uA = new ControlledFlipUnderlay(new UnderlayEndpoint("10.0.0.1", 5001, IsL2: false), mtu);
        var uB = new ControlledFlipUnderlay(new UnderlayEndpoint("10.0.0.2", 5002, IsL2: false), mtu);
        uA.Peer = uB;
        uB.Peer = uA;

        var storeA = new InMemoryContentStore();
        var storeB = new InMemoryContentStore();
        var cfg = new FlipPeerConfig(MaxConcurrentTransfers: maxConcurrentTransfers);
        var nodeA = new FlipPeerNode(uA, SigningKeyPair.Generate(SigAlg.Ed25519), storeA, clock, rng, cfg);
        var nodeB = new FlipPeerNode(uB, SigningKeyPair.Generate(SigAlg.Ed25519), storeB, clock, rng, cfg, quotaPolicy: policyB);
        return (uA, uB, nodeA, nodeB, storeA, storeB, clock, rng);
    }

    [Fact]
    public async Task Concurrent32xPushBlock_EnforcesMaxBytesPerPeer_ZeroToctouBypass()
    {
        // Tight peer quota: 1,000 bytes -> at most 2 blocks of ~440 B each!
        const long maxBytesPerPeer = 1_000;
        var policyB = new DefaultStorageQuotaPolicy(maxBytesPerPeer: maxBytesPerPeer);
        var (uA, uB, nodeA, nodeB, _, storeB, _, _) = CreateControlledPair(policyB, mtu: 1500, maxConcurrentTransfers: 64);
        using var _1 = uA;
        using var _2 = uB;
        using var _3 = nodeA;
        using var _4 = nodeB;

        var session = await nodeA.ConnectAsync(uB.LocalEndpoint);

        // Defer all deliveries so all 32 PushBlock offers are enqueued before fragments finish!
        uA.DeferDeliveries = true;
        var tasks = new Task<PushBlockResult>[32];
        for (var i = 0; i < 32; i++)
        {
            var payload = new byte[400];
            BinaryPrimitives.WriteInt32LittleEndian(payload, i + 1);
            var obj = HermjollObject.CreateRawLeaf(payload);
            tasks[i] = nodeA.PushBlockAsync(session, obj);
        }

        // Flush all 32 offers + fragments through nodeB!
        uA.FlushDeferred();
        var results = await Task.WhenAll(tasks);

        var allowed = results.Count(static r => r.Decision == QuotaDecisionKind.Allow);
        var exceeded = results.Count(static r => r.Decision == QuotaDecisionKind.QuotaExceeded);

        Assert.Equal(2, allowed);
        Assert.Equal(30, exceeded);
        Assert.True(policyB.GetPeerUsedBytes(nodeA.NodeId) <= maxBytesPerPeer);
        Assert.True(storeB.TotalBytes <= maxBytesPerPeer);
        Assert.Equal(2, storeB.Count);
    }

    private static (IdentityService Identity, PrincipalId VaultOwner) CreateUnlockedIdentity(VirtualNetworkClock clock, DeterministicNetworkRng rng)
    {
        var identity = new IdentityService(clock, rng);
        var pass = "audit-test-pass"u8;
        var (owner, _) = identity.InitializeLocalVault(pass, Argon2IdParameters.FastInteractive);
        Assert.True(identity.UnlockDeviceVault(AuthFactorKind.Passphrase, pass, owner).Succeeded);
        return (identity, owner);
    }

    [Fact]
    public async Task AbortedOrCorruptedPush_DoesNotInflateFreeWithinDomainAccountingOrConsumeVoucher()
    {
        var clock = new VirtualNetworkClock(10_000);
        var rng = new DeterministicNetworkRng(0xA0D1_7002UL);
        var (identity, owner) = CreateUnlockedIdentity(clock, rng);
        using var _id = identity;
        var adapter = new InMemorySettlementAdapter(disputeWindowTicks: 0);
        var domainPeering = new DomainCreditSettlementAdapter(identity);

        var dom = identity.CreateDomain(autoIntroPolicy: AutoIntroPolicy.AllowMembersToContact, sigAlg: SigAlg.Ed25519, vaultOwner: owner).Value!.DomainId;
        var peerA = identity.CreatePersona(dom, sigAlg: SigAlg.Ed25519, vaultOwner: owner).Value!.PersonaId;
        var peerB = identity.CreatePersona(dom, sigAlg: SigAlg.Ed25519, vaultOwner: owner).Value!.PersonaId;
        Assert.True(identity.IssueMembershipCert(dom, peerA, ["member"], 0, 0, vaultOwner: owner).Succeeded);
        Assert.True(identity.IssueMembershipCert(dom, peerB, ["member"], 0, 0, vaultOwner: owner).Succeeded);
        domainPeering.ConfigureDomainPeeringPolicy(dom, PeeringPolicy.FreeWithinDomain);

        var payB = new PaymentService(identity, adapter, clock, rng);
        var quoteB = payB.CreateSignedPriceQuote(peerB, MeteredResourceKind.StoragePinEpoch, CurrencyIds.EnergyCredit, 512, 50, 500_000_000, vaultOwner: owner).Value!;
        var policyB = new MicropaymentStorageQuotaPolicy(peerB, identity, payB, quoteB, domainPeering: domainPeering, maxBytesPerPeer: 1024);

        var (uA, uB, nodeA, nodeB, _, storeB, netClock, _) = CreateControlledPair(policyB);
        using var _1 = uA;
        using var _2 = uB;
        using var _3 = nodeA;
        using var _4 = nodeB;
        policyB.RegisterPeerNodeBinding(nodeA.NodeId, peerA);

        var session = await nodeA.ConnectAsync(uB.LocalEndpoint);

        // 1. FreeWithinDomain offer whose fragment is dropped (aborted transfer) -> times out cleanly!
        var obj = HermjollObject.CreateRawLeaf(new byte[400]);
        var packetIndex = 0;
        uA.ShouldDropPredicate = _ => ++packetIndex > 1; // Deliver ONLY the PushBlock offer, drop BlockFrag!
        _ = nodeA.PushBlockAsync(session, obj);

        // FreeWithinDomain accounting MUST still be 0 because block never committed!
        Assert.Equal(0UL, policyB.GetZeroFeeDomainAccountedBytes(dom));
        Assert.Equal(0, storeB.Count);

        // Advance past stale timeout and Tick() -> releases reserved in-flight bytes cleanly!
        uA.ShouldDropPredicate = null;
        netClock.AdvanceMilliseconds(15_000);
        nodeB.Tick();

        // Subsequent legitimate push succeeds and increments accounting bytes exactly once!
        var pushOk = await nodeA.PushBlockAsync(session, obj);
        Assert.Equal(QuotaDecisionKind.Allow, pushOk.Decision);
        Assert.Equal((ulong)obj.EnvelopeByteLength, policyB.GetZeroFeeDomainAccountedBytes(dom));

        // 2. Paid push whose fragment is dropped (aborted offer) MUST NOT consume the HVCH voucher!
        domainPeering.ConfigureDomainPeeringPolicy(dom, PeeringPolicy.StandardPaid);
        var payA = new PaymentService(identity, adapter, clock, rng);
        Assert.True(adapter.FundAccount(peerA, CurrencyIds.EnergyCredit, 5_000).Succeeded);
        var chan = payA.OpenChannel(peerA, peerB, CurrencyIds.EnergyCredit, 2_000, 500_000_000).Value!;
        var (capA, _) = payA.MintPaymentCap(peerA, CurrencyIds.EnergyCredit, 2_000).Value;

        var paidObj = HermjollObject.CreateRawLeaf(new byte[300]);
        var voucher = payA.AuthorizeSpend(capA, chan.ChannelId, quoteB, units: 1, paidObj.Hash, vaultOwner: owner).Value!;
        var wireVoucher = voucher.Encode();

        packetIndex = 0;
        uA.ShouldDropPredicate = _ => ++packetIndex > 1; // Drop fragment so offer times out!
        _ = nodeA.PushBlockAsync(session, paidObj, paymentToken: wireVoucher);

        netClock.AdvanceMilliseconds(15_000);
        nodeB.Tick();
        uA.ShouldDropPredicate = null;

        // Re-sending with the EXACT SAME voucher succeeds because PrecheckPush did not advance LastAcceptedSeq!
        var retryPaid = await nodeA.PushBlockAsync(session, paidObj, paymentToken: wireVoucher);
        Assert.Equal(QuotaDecisionKind.Allow, retryPaid.Decision);
        Assert.True(storeB.Contains(paidObj.Hash));
    }

    [Fact]
    public async Task Garbage1ByteToken_OversizedToken_AndFragTotalBytesMismatch_RejectedBeforeReassembly()
    {
        var clock = new VirtualNetworkClock(10_000);
        var rng = new DeterministicNetworkRng(0xA0D1_7003UL);
        var (identity, owner) = CreateUnlockedIdentity(clock, rng);
        using var _id = identity;
        var adapter = new InMemorySettlementAdapter(disputeWindowTicks: 0);
        var dom = identity.CreateDomain(sigAlg: SigAlg.Ed25519, vaultOwner: owner).Value!.DomainId;
        var provider = identity.CreatePersona(dom, sigAlg: SigAlg.Ed25519, vaultOwner: owner).Value!.PersonaId;
        var payB = new PaymentService(identity, adapter, clock, rng);
        var quoteB = payB.CreateSignedPriceQuote(provider, MeteredResourceKind.StoragePinEpoch, CurrencyIds.EnergyCredit, 512, 50, 500_000_000, vaultOwner: owner).Value!;
        var innerPolicy = new MicropaymentStorageQuotaPolicy(provider, identity, payB, quoteB);
        var countingPolicy = new CountingQuotaPolicy(innerPolicy);

        var (uA, uB, nodeA, nodeB, _, storeB, _, _) = CreateControlledPair(countingPolicy);
        using var _1 = uA;
        using var _2 = uB;
        using var _3 = nodeA;
        using var _4 = nodeB;

        var session = await nodeA.ConnectAsync(uB.LocalEndpoint);

        // 1. 1-byte garbage paymentToken is rejected immediately in PrecheckPush BEFORE AdmitPush or BlockReassembler allocation!
        var obj = HermjollObject.CreateRawLeaf(new byte[256]);
        var garbageResp = await nodeA.PushBlockAsync(session, obj, paymentToken: new byte[] { 0xFF });
        Assert.Equal(QuotaDecisionKind.PaymentRequired, garbageResp.Decision);
        Assert.Equal(1, countingPolicy.PrecheckPushCalls);
        Assert.Equal(0, countingPolicy.AdmitPushCalls);
        Assert.False(storeB.Contains(obj.Hash));

        // 2. Oversized paymentToken (> FlipPeerNode.MaxPaymentTokenBytes) is rejected upfront on both PushBlockAsync & GetBlockAsync!
        var oversized = new byte[FlipPeerNode.MaxPaymentTokenBytes + 1];
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => nodeA.PushBlockAsync(session, obj, paymentToken: oversized));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => nodeA.GetBlockAsync(session, obj.Hash, paymentToken: oversized));

        // 3. Fragment declaring mismatched TotalBytes != DeclaredTotalBytes is rejected BEFORE BlockReassembler.AddFragment!
        var tightPolicy = new DefaultStorageQuotaPolicy(maxBytesPerPeer: 600);
        var (uC, uD, nodeC, nodeD, _, storeD, _, _) = CreateControlledPair(tightPolicy);
        using var _5 = uC;
        using var _6 = uD;
        using var _7 = nodeC;
        using var _8 = nodeD;

        var sC = await nodeC.ConnectAsync(uD.LocalEndpoint);
        const ulong craftedTransferId = 99_999;
        var fakeHash = ContentHash.ComputeSha256("crafted"u8);

        // Craft PushBlock offer declaring 200 bytes (allowed under 600 B quota).
        var offer = new byte[55];
        BinaryPrimitives.WriteUInt64LittleEndian(offer.AsSpan(0, 8), craftedTransferId);
        fakeHash.WriteTo(offer.AsSpan(8, ContentHash.ByteLength));
        offer[40] = (byte)ObjectKind.RawLeaf;
        BinaryPrimitives.WriteUInt32LittleEndian(offer.AsSpan(41, 4), 200u);
        BinaryPrimitives.WriteUInt64LittleEndian(offer.AsSpan(45, 8), 60_000UL);
        BinaryPrimitives.WriteUInt16LittleEndian(offer.AsSpan(53, 2), 1024);

        // Craft BlockFrag claiming TotalBytes = 65_536 (!= 200) -> MUST reject immediately and release 200 B in-flight reservation!
        var badFrag = new byte[16 + 32];
        BinaryPrimitives.WriteUInt64LittleEndian(badFrag.AsSpan(0, 8), craftedTransferId);
        BinaryPrimitives.WriteUInt16LittleEndian(badFrag.AsSpan(8, 2), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(badFrag.AsSpan(10, 2), 64);
        BinaryPrimitives.WriteUInt32LittleEndian(badFrag.AsSpan(12, 4), 65_536u);

        var inner = FlipWireCodec.EncodeInnerFrames(
        [
            new InnerFrame(InnerFrameType.PushBlock, 0, offer),
            new InnerFrame(InnerFrameType.BlockFrag, 0, badFrag),
        ]);
        var pkt = FlipWireCodec.EncodeEncryptedPacket(
            PacketKind.SessionData,
            FlipPacketFlags.None,
            hopLimit: 8,
            sC.RemoteSessionId,
            sC.NextSendSeq(),
            nodeC.NodeId,
            sC.SuiteId,
            sC.SendKey,
            inner);
        uC.Send(sC.RemoteEndpoint, pkt);

        // Verify the 200 B in-flight reservation was released by pushing a full 540 B block under the 600 B quota!
        var legitObj = HermjollObject.CreateRawLeaf(new byte[500]);
        var legitRes = await nodeC.PushBlockAsync(sC, legitObj);
        Assert.Equal(QuotaDecisionKind.Allow, legitRes.Decision);
        Assert.True(storeD.Contains(legitObj.Hash));
    }

    [Fact]
    public async Task PaidGetBlock_PacketDropRtoRetransmission_SucceedsWithoutVoucherReplayFailure()
    {
        var clock = new VirtualNetworkClock(10_000);
        var rng = new DeterministicNetworkRng(0xA0D1_7004UL);
        var (identity, owner) = CreateUnlockedIdentity(clock, rng);
        using var _id = identity;
        var adapter = new InMemorySettlementAdapter(disputeWindowTicks: 0);

        var dom = identity.CreateDomain(sigAlg: SigAlg.Ed25519, vaultOwner: owner).Value!.DomainId;
        var payer = identity.CreatePersona(dom, sigAlg: SigAlg.Ed25519, vaultOwner: owner).Value!.PersonaId;
        var provider = identity.CreatePersona(dom, sigAlg: SigAlg.Ed25519, vaultOwner: owner).Value!.PersonaId;

        var payA = new PaymentService(identity, adapter, clock, rng);
        var payB = new PaymentService(identity, adapter, clock, rng);
        var storageQuote = payB.CreateSignedPriceQuote(provider, MeteredResourceKind.StoragePinEpoch, CurrencyIds.EnergyCredit, 512, 20, 500_000_000, vaultOwner: owner).Value!;
        var bwQuote = payB.CreateSignedPriceQuote(provider, MeteredResourceKind.BandwidthBlock, CurrencyIds.EnergyCredit, 512, 20, 500_000_000, vaultOwner: owner).Value!;
        var innerPolicy = new MicropaymentStorageQuotaPolicy(provider, identity, payB, storageQuote, bwQuote);
        var countingPolicy = new CountingQuotaPolicy(innerPolicy);

        var (uA, uB, nodeA, nodeB, _, storeB, netClock, _) = CreateControlledPair(countingPolicy, mtu: 1500);
        using var _1 = uA;
        using var _2 = uB;
        using var _3 = nodeA;
        using var _4 = nodeB;

        var session = await nodeA.ConnectAsync(uB.LocalEndpoint);

        // Store a 4 KiB block on provider B (fragments into 4 fragments over 1500 B MTU).
        var bigPayload = new byte[4096];
        rng.Fill(bigPayload);
        var bigObj = HermjollObject.CreateRawLeaf(bigPayload);
        storeB.Put(bigObj);

        Assert.True(adapter.FundAccount(payer, CurrencyIds.EnergyCredit, 10_000).Succeeded);
        var chan = payA.OpenChannel(payer, provider, CurrencyIds.EnergyCredit, 5_000, 500_000_000).Value!;
        var (cap, _) = payA.MintPaymentCap(payer, CurrencyIds.EnergyCredit, 5_000).Value;
        var units = (ulong)((bigObj.EnvelopeByteLength - 1) / (int)bwQuote.UnitSize + 1);
        var voucher = payA.AuthorizeSpend(cap, chan.ChannelId, bwQuote, units, bigObj.Hash, vaultOwner: owner).Value!;

        // Drop the 2nd fragment sent by provider B on the initial response so client A receives fragments 0, 2, 3 (receivedMask != 0)!
        var bSendIdx = 0;
        uB.ShouldDropPredicate = _ => ++bSendIdx == 2;

        var getTask = nodeA.GetBlockAsync(session, bigObj.Hash, paymentToken: voucher.Encode());
        Assert.False(getTask.IsCompleted);
        Assert.Equal(1, countingPolicy.AdmitFetchCalls);

        // Stop dropping, advance past RTO, and trigger client A's Tick() SACK retransmission!
        uB.ShouldDropPredicate = null;
        netClock.AdvanceMilliseconds(500);
        nodeA.Tick();

        var fetched = await getTask.ConfigureAwait(true);
        Assert.NotNull(fetched);
        Assert.Equal(bigObj.Hash, fetched!.Hash);
        // Responder skipped re-calling AdmitFetch on the SACK retry!
        Assert.Equal(1, countingPolicy.AdmitFetchCalls);

        // After CompleteVerified SACK evicted the lease, replaying the exact same voucher on a fresh GetBlock MUST fail closed!
        var replayGet = await nodeA.GetBlockAsync(session, bigObj.Hash, paymentToken: voucher.Encode());
        Assert.Null(replayGet);
        Assert.Equal(2, countingPolicy.AdmitFetchCalls);
    }

    [Fact]
    public async Task PushAndGetBlock_SendException_CleansUpWaitersWithZeroLeak()
    {
        var (uA, uB, nodeA, nodeB, _, storeB, netClock, _) = CreateControlledPair(maxConcurrentTransfers: 2);
        using var _1 = uA;
        using var _2 = uB;
        using var _3 = nodeA;
        using var _4 = nodeB;

        var session = await nodeA.ConnectAsync(uB.LocalEndpoint);
        var obj = HermjollObject.CreateRawLeaf(new byte[128]);
        storeB.Put(obj);

        // Simulate underlay throw during send (e.g., MTU overflow) on both PushBlockAsync and GetBlockAsync!
        uA.ThrowOnSend = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => nodeA.PushBlockAsync(session, obj));
        await Assert.ThrowsAsync<InvalidOperationException>(() => nodeA.GetBlockAsync(session, obj.Hash));
        await Assert.ThrowsAsync<InvalidOperationException>(() => nodeA.GetBlockAsync(session, obj.Hash));

        // Verify Tick() does NOT spam retries for leaked outbound transfers!
        uA.ThrowOnSend = false;
        var sentBeforeTick = uA.SentCount;
        netClock.AdvanceMilliseconds(500);
        nodeA.Tick();
        Assert.Equal(sentBeforeTick, uA.SentCount);

        // Verify concurrent transfer slots were NOT leaked (MaxConcurrentTransfers == 2 still accepts fresh transfers)!
        var okGet = await nodeA.GetBlockAsync(session, obj.Hash);
        Assert.NotNull(okGet);
        Assert.Equal(obj.Hash, okGet!.Hash);
    }

    [Fact]
    public void TwoNodePaymentChannelHydration_TopUp_Voucher_Settle_AndDispute()
    {
        var clock = new VirtualNetworkClock(10_000);
        var rng = new DeterministicNetworkRng(0xA0D1_7005UL);
        var (identity, owner) = CreateUnlockedIdentity(clock, rng);
        using var _id = identity;
        var adapter = new InMemorySettlementAdapter(50_000, 100);

        var dom = identity.CreateDomain(sigAlg: SigAlg.Ed25519, vaultOwner: owner).Value!.DomainId;
        var payer = identity.CreatePersona(dom, sigAlg: SigAlg.Ed25519, vaultOwner: owner).Value!.PersonaId;
        var payee = identity.CreatePersona(dom, sigAlg: SigAlg.Ed25519, vaultOwner: owner).Value!.PersonaId;

        var node0Payments = new PaymentService(identity, adapter, clock, rng);
        var node1Payments = new PaymentService(identity, adapter, clock, rng);

        Assert.True(adapter.FundAccount(payer, CurrencyIds.EnergyCredit, 5_000).Succeeded);
        var chan = node0Payments.OpenChannel(payer, payee, CurrencyIds.EnergyCredit, depositMicrounits: 500, expiryTicks: 500_000).Value!;
        var (cap, _) = node0Payments.MintPaymentCap(payer, CurrencyIds.EnergyCredit, maxMicrounits: 2_000).Value;
        var quote = node1Payments.CreateSignedPriceQuote(payee, MeteredResourceKind.StoragePinEpoch, CurrencyIds.EnergyCredit, 256, 300, 500_000, vaultOwner: owner).Value!;

        // Node 1 NEVER called OpenChannel, yet TryGetChannelPayee & AcceptVoucher hydrate directly from the settlement rail!
        Assert.True(node1Payments.TryGetChannelPayee(chan.ChannelId, out var hydratedPayee));
        Assert.Equal(payee, hydratedPayee);

        var v1 = node0Payments.AuthorizeSpend(cap, chan.ChannelId, quote, units: 1, ContentHash.ComputeSha256("h1"u8), vaultOwner: owner).Value!;
        Assert.True(node1Payments.ValidateVoucher(v1, quote, 300).Succeeded);
        Assert.True(node1Payments.AcceptVoucher(v1, quote, 300).Succeeded);

        // Node 0 tops up channel remotely (+500 -> 1,000 μJ); Node 1 automatically syncs the increased deposit!
        Assert.True(node0Payments.TopUpChannel(chan.ChannelId, 500).Succeeded);
        var v2 = node0Payments.AuthorizeSpend(cap, chan.ChannelId, quote, units: 2, ContentHash.ComputeSha256("h2"u8), vaultOwner: owner).Value!; // cumulative 900 μJ > initial 500 μJ
        Assert.True(node1Payments.AcceptVoucher(v2, quote, 600).Succeeded);

        // Node 0 submits stale close v1; Node 1 disputes with v2 cleanly via hydrated ledger!
        Assert.True(node0Payments.SettleChannel(chan.ChannelId, v1).Succeeded);
        var dispute = node1Payments.DisputeChannel(chan.ChannelId, v2);
        Assert.True(dispute.Succeeded);
        Assert.Equal(900UL, dispute.Value!.SettledMicrounits);
        Assert.Equal(100UL, dispute.Value.SlashPenaltyMicrounits);
    }

    [Fact]
    public void CurrencyIds_FormatEnergyMicroJoules_BoundaryPromotion_AndSignedOverload()
    {
        // Unsigned exact boundary & rounding promotion tests (never "1000 mJ" / "1000 J" etc.!)
        Assert.Equal("0 μJ", CurrencyIds.FormatEnergyMicroJoules(0UL));
        Assert.Equal("0 μJ", CurrencyIds.FormatEnergyMicroJoules(0UL, includePositiveSign: true));
        Assert.Equal("1 μJ", CurrencyIds.FormatEnergyMicroJoules(1UL));
        Assert.Equal("999 μJ", CurrencyIds.FormatEnergyMicroJoules(999UL));
        Assert.Equal("1 mJ", CurrencyIds.FormatEnergyMicroJoules(1_000UL));
        Assert.Equal("999.99 mJ", CurrencyIds.FormatEnergyMicroJoules(999_994UL));
        Assert.Equal("1 J", CurrencyIds.FormatEnergyMicroJoules(999_995UL));
        Assert.Equal("1 J", CurrencyIds.FormatEnergyMicroJoules(999_999UL));
        Assert.Equal("1 J", CurrencyIds.FormatEnergyMicroJoules(1_000_000UL));
        Assert.Equal("999.99 J", CurrencyIds.FormatEnergyMicroJoules(999_994_999UL));
        Assert.Equal("1 kJ", CurrencyIds.FormatEnergyMicroJoules(999_995_000UL));
        Assert.Equal("1 MJ", CurrencyIds.FormatEnergyMicroJoules(999_995_000_000UL));
        Assert.Equal("1 GJ", CurrencyIds.FormatEnergyMicroJoules(999_995_000_000_000UL));
        Assert.Equal("18446.74 GJ", CurrencyIds.FormatEnergyMicroJoules(ulong.MaxValue));

        // Signed long overload (positive, zero, negative, boundary promotion, and long.MinValue without overflow!)
        Assert.Equal("0 μJ", CurrencyIds.FormatEnergyMicroJoules(0L));
        Assert.Equal("0 μJ", CurrencyIds.FormatEnergyMicroJoules(0L, includePositiveSign: true));
        Assert.Equal("+42 μJ", CurrencyIds.FormatEnergyMicroJoules(42L, includePositiveSign: true));
        Assert.Equal("-42 μJ", CurrencyIds.FormatEnergyMicroJoules(-42L));
        Assert.Equal("-42 μJ", CurrencyIds.FormatEnergyMicroJoules(-42L, includePositiveSign: true));
        Assert.Equal("-1 J", CurrencyIds.FormatEnergyMicroJoules(-999_995L));
        Assert.Equal("-9223.37 GJ", CurrencyIds.FormatEnergyMicroJoules(long.MinValue));
    }

    [Fact]
    public async Task PaidAuditAndRepairAsync_AndTieredRegionStore_PaidT3SelfHeal_SucceedEndToEnd()
    {
        var adapter = new InMemorySettlementAdapter(disputeWindowTicks: 0);
        using var cluster = new VirtualOsCluster(
            nodeCount: 2,
            nicMtu: NicConstants.DefaultMtu,
            shareIdentityService: true,
            sharedSettlementAdapter: adapter,
            customizeNode: (idx, opts) => idx switch
            {
                0 => opts with { UseDiskBacking = true },
                1 => opts with
                {
                    QuotaPolicyFactory = (identity, payments, _, personaId, _) =>
                    {
                        var sq = payments.CreateSignedPriceQuote(personaId, MeteredResourceKind.StoragePinEpoch, CurrencyIds.EnergyCredit, 512, 30, 500_000_000).Value!;
                        var bq = payments.CreateSignedPriceQuote(personaId, MeteredResourceKind.BandwidthBlock, CurrencyIds.EnergyCredit, 512, 20, 500_000_000).Value!;
                        return new MicropaymentStorageQuotaPolicy(personaId, identity, payments, sq, bq);
                    },
                },
                _ => opts,
            });

        var sessions = await cluster.ConnectFullMeshAsync();
        var client = cluster[0];
        var pinner = cluster[1];
        var policy = (MicropaymentStorageQuotaPolicy)pinner.QuotaPolicy!;

        Assert.True(adapter.FundAccount(client.DefaultPersonaId, CurrencyIds.EnergyCredit, 10_000).Succeeded);
        var chan = client.Payments.OpenChannel(client.DefaultPersonaId, pinner.DefaultPersonaId, CurrencyIds.EnergyCredit, 5_000, 500_000_000).Value!;
        var (cap, _) = client.Payments.MintPaymentCap(client.DefaultPersonaId, CurrencyIds.EnergyCredit, 5_000).Value;

        // 1. Pin a block with RF=2 on client and run ReplicationManager.AuditAndRepairAsync with pushPaymentTokenProvider!
        var obj = HermjollObject.CreateRawLeaf(new byte[300]);
        client.RegionStore.CacheEngine.PutLocal(obj);
        client.RegionStore.PinSet.Pin(new PinRecord(obj.Hash, PinKind.LocalPersistent, TargetReplicationFactor: 2), client.T2Store);

        var repaired = await cluster.RunWithDrainAsync(
            client.RegionStore.ReplicationManager!.AuditAndRepairAsync(
                [sessions[0][1]],
                pushPaymentTokenProvider: (_, hash, byteSize) =>
                {
                    var units = (ulong)((byteSize - 1) / (int)policy.StoragePinQuote.UnitSize + 1);
                    return client.Payments.AuthorizeSpend(cap, chan.ChannelId, policy.StoragePinQuote, units, hash).Value!.Encode();
                }));

        Assert.Equal(1, repaired);
        Assert.True(pinner.T2Store.Contains(obj.Hash));

        // 2. Corrupt client's on-disk T2 block (bit-flip) and self-heal from pinner via TieredRegionStore.FetchPaymentTokenProvider!
        client.RegionStore.CacheEngine.T1Cache.Remove(obj.Hash);
        var diskPath = client.DiskStore!.GetObjectPath(obj.Hash);
        var corrupted = await File.ReadAllBytesAsync(diskPath);
        corrupted[^1] ^= 0x40;
        await File.WriteAllBytesAsync(diskPath, corrupted);

        client.RegionStore.FetchPaymentTokenProvider = (_, hash) =>
        {
            var units = (ulong)((obj.EnvelopeByteLength - 1) / (int)policy.BandwidthBlockQuote!.UnitSize + 1);
            return client.Payments.AuthorizeSpend(cap, chan.ChannelId, policy.BandwidthBlockQuote, units, hash).Value!.Encode();
        };

        var healed = await cluster.RunWithDrainAsync(
            client.RegionStore.ReadVerifiedObjectAsync(obj.Hash, readCap: null, FreshnessMode.StaleWhileRevalidate));

        Assert.True(healed.Succeeded);
        Assert.Equal(obj.Hash, healed.Value!.Hash);
        Assert.Equal(1L, client.RegionStore.T2CorruptionDetectedCount);
        Assert.Equal(1L, client.RegionStore.T2SelfHealCount);
    }

    [Fact]
    public void PeripheralBus_ReplayRecordingDisabled_ZeroLogGrowth_AndOsNicFlipUnderlayPartialInitCleanup()
    {
        var clock = new ClockEdgeActor();
        var actors = new ActorDirectory();
        var busNoReplay = new PeripheralBus(actors, clock, enableReplayRecording: false);
        var vswitch = new VirtualSwitchBackend();
        var nic = new NicEdgeActor(busNoReplay.Directory.AllocatePeripheralActorId(), 0x0000_AA00_0000_0001UL, busNoReplay.Buffers, clock, vswitch);
        var desc = busNoReplay.AttachPeripheral(nic);
        var claim = busNoReplay.Send(busNoReplay.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, argument: desc.DeviceId);
        Assert.True(claim.Succeeded);
        Assert.True(CapabilityToken.TryReadFrom(claim.PayloadBytes.Span, out var nicCap));

        for (var i = 0; i < 64; i++)
        {
            Assert.True(busNoReplay.Send(nicCap, NicCommandIds.GetNicInfo).Succeeded);
        }

        var log = busNoReplay.ExportReplayLog();
        Assert.Empty(log.IoReplies);
        Assert.Empty(log.MergeChoices);

        // Verify OsNicFlipUnderlay cleans up its registered sink if construction fails after RegisterSink!
        // Attenuate nicCap to strip Write permission so Subscribe succeeds or fails cleanly:
        // Use a read-only NIC capability (GetNicInfo succeeds with Read, Subscribe fails without Write!).
        var readOnlyNicCap = nicCap.Attenuate(CapPermissions.Send | CapPermissions.Read);
        const uint sinkId = 88_123;
        Assert.Throws<InvalidOperationException>(() =>
            new OsNicFlipUnderlay(busNoReplay, readOnlyNicCap, sinkActorId: sinkId));

        // Because the failed constructor called Dispose() -> TerminateSink(sinkId), re-registering sinkId succeeds cleanly!
        var retryUnderlay = new OsNicFlipUnderlay(busNoReplay, nicCap, sinkActorId: sinkId);
        retryUnderlay.Dispose();
        busNoReplay.DetachPeripheral(desc.DeviceId);
    }
}
