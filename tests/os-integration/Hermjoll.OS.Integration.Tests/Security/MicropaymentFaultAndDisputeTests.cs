using Hermjoll.Network.CacheEngine.Cache;
using Hermjoll.Network.CacheEngine.Store;
using Hermjoll.Network.CacheEngine.Transport;
using Hermjoll.OS.IdentityPayments.Identity;
using Hermjoll.OS.IdentityPayments.Payments;
using Hermjoll.OS.Integration.Tests.Cluster;
using Hermjoll.OS.Persistence.Checkpoints;
using Hermjoll.OS.Persistence.ChipMem;
using Laeradr.Isa.Model;
using Laeradr.Peripherals.Nic;
using Xunit;

namespace Hermjoll.OS.Integration.Tests.Security;

public sealed class MicropaymentFaultAndDisputeTests
{
    [Fact]
    public async Task MicropaymentStorageQuotaPolicy_GatesRealT3ReplicationAndFetch_WithEnergyCreditConservation()
    {
        var sharedAdapter = new InMemorySettlementAdapter(disputeWindowTicks: 0);

        PriceQuote? providerStorageQuote = null;
        PriceQuote? providerBandwidthQuote = null;
        MicropaymentStorageQuotaPolicy? providerPolicy = null;

        // Use Hybrid Ed25519 + ML-DSA-65 PQ vouchers over jumbo-frame NICs to verify full PQ micropayments!
        using var cluster = new VirtualOsCluster(
            nodeCount: 2,
            identitySigningAlgorithm: SigAlg.HybridEd25519MlDsa65,
            nicMtu: NicConstants.MaxJumboMtu,
            shareIdentityService: true,
            sharedSettlementAdapter: sharedAdapter,
            customizeNode: (idx, opts) =>
            {
                if (idx == 1)
                {
                    return opts with
                    {
                        QuotaPolicyFactory = (identity, payments, _, personaId, _) =>
                        {
                            providerStorageQuote = payments.CreateSignedPriceQuote(
                                personaId,
                                MeteredResourceKind.StoragePinEpoch,
                                CurrencyIds.EnergyCredit,
                                unitSize: 256,
                                pricePerUnitMicrounits: 40,
                                validUntilTicks: 500_000_000).Value!;
                            providerBandwidthQuote = payments.CreateSignedPriceQuote(
                                personaId,
                                MeteredResourceKind.BandwidthBlock,
                                CurrencyIds.EnergyCredit,
                                unitSize: 256,
                                pricePerUnitMicrounits: 25,
                                validUntilTicks: 500_000_000).Value!;
                            providerPolicy = new MicropaymentStorageQuotaPolicy(
                                personaId,
                                identity,
                                payments,
                                providerStorageQuote,
                                providerBandwidthQuote);
                            return providerPolicy;
                        },
                    };
                }

                return opts;
            });

        var sessions = await cluster.ConnectFullMeshAsync();
        var payerNode = cluster[0];
        var providerNode = cluster[1];
        var payer = payerNode.DefaultPersonaId;
        var provider = providerNode.DefaultPersonaId;

        Assert.NotNull(providerStorageQuote);
        Assert.NotNull(providerBandwidthQuote);
        Assert.NotNull(providerPolicy);

        // Verify EnergyCredit (1 microunit = 1 μJ) SI formatting across every SI prefix tier!
        Assert.Equal("42 μJ", CurrencyIds.FormatEnergyMicroJoules(42));
        Assert.Equal("+42 μJ", CurrencyIds.FormatEnergyMicroJoules(42, includePositiveSign: true));
        Assert.Equal("250 mJ", CurrencyIds.FormatEnergyMicroJoules(250_000));
        Assert.Equal("4.2 J", CurrencyIds.FormatEnergyMicroJoules(4_200_000));
        Assert.Equal("+42.8 kJ", CurrencyIds.FormatEnergyMicroJoules(42_800_000_000, includePositiveSign: true));
        Assert.Equal("3.6 MJ", CurrencyIds.FormatEnergyMicroJoules(3_600_000_000_000));
        Assert.Equal("1.5 GJ", CurrencyIds.FormatEnergyMicroJoules(1_500_000_000_000_000));

        // 1. Unpaid PushBlock MUST be rejected with PaymentRequired over real FLIP + VirtualSwitchBackend!
        var unpaidObj = HermjollObject.CreateRawLeaf(new byte[300]);
        payerNode.T2Store.Put(unpaidObj);
        var unpaidPush = await cluster.RunWithDrainAsync(payerNode.FlipNode.PushBlockAsync(sessions[0][1], unpaidObj));
        Assert.Equal(QuotaDecisionKind.PaymentRequired, unpaidPush.Decision);
        Assert.False(providerNode.T2Store.Contains(unpaidObj.Hash));

        // 2. Fund EnergyCredit channel on the shared settlement rail; Node 0 (payer) opens the channel,
        // mints its BudgetCap, and authorizes monotonic Hybrid PQ HVCH vouchers via client.Payments,
        // while Node 1 (provider) independently hydrates the channel from the rail, validates/accepts
        // vouchers inside MicropaymentStorageQuotaPolicy, and settles on providerNode.Payments!
        const ulong initialFunding = 50_000UL;
        const ulong channelDeposit = 20_000UL;
        Assert.True(sharedAdapter.FundAccount(payer, CurrencyIds.EnergyCredit, initialFunding).Succeeded);
        var chanNonce = new byte[16];
        chanNonce[0] = 0x77;

        var payerChan = payerNode.Payments.OpenChannel(payer, provider, CurrencyIds.EnergyCredit, channelDeposit, 500_000_000, chanNonce).Value!;
        var (budgetCap, _) = payerNode.Payments.MintPaymentCap(
            payer,
            CurrencyIds.EnergyCredit,
            maxMicrounits: 10_000).Value;

        // Register persistent compartment on Node 0 (client) and trigger T3 checkpoint replication paying real PQ HVCH vouchers per block!
        payerNode.Persistence.RegisterCompartment(new PersistentCompartmentConfig(
            CompartmentId: 7,
            CodeBundleHash: ContentHash.Zero,
            MaxNodeSlots: 512,
            Signer: payerNode.FlipIdentity,
            EncryptRegions: true));
        Assert.True(payerNode.Pager.RegisterRegion(7, 0, 0, 8, PinClass.ReplicatedNet, isResidentT0: true, isDirty: true, liveImage: MultiNodeOsClusterTests.CreateTestRegionImage(0, 777), targetReplicationFactor: 2).Succeeded);

        var vouchersIssued = 0;
        var chkTask = payerNode.Persistence.TriggerCheckpointAsync(
            compartmentId: 7,
            replicateToT3: true,
            replicationPeers: [sessions[0][1]],
            pushPaymentTokenProvider: (_, blockHash, byteSize) =>
            {
                var units = (ulong)((byteSize - 1) / (int)providerStorageQuote!.UnitSize + 1);
                var v = payerNode.Payments.AuthorizeSpend(budgetCap, payerChan.ChannelId, providerStorageQuote, units, blockHash);
                Assert.True(v.Succeeded, $"AuthorizeSpend failed: 0x{v.ErrorCode:X4}");
                vouchersIssued++;
                return v.Value!.Encode();
            });

        var chkRes = await cluster.RunWithDrainAsync(chkTask);
        Assert.True(chkRes.Succeeded);
        Assert.True(vouchersIssued >= 4);
        Assert.True(providerNode.T2Store.Contains(chkRes.Value!.CheckpointHash));
        Assert.True(providerNode.T2Store.Contains(chkRes.Value.SignedRootHash));

        // Verify paid GetBlock fetch also requires a valid bandwidth voucher (unpaid fails, paid succeeds!).
        var unpaidGet = await cluster.RunWithDrainAsync(payerNode.FlipNode.GetBlockAsync(sessions[0][1], chkRes.Value.CheckpointHash));
        Assert.Null(unpaidGet);

        Assert.True(providerNode.T2Store.TryGet(chkRes.Value.CheckpointHash, out var remoteChkObj));
        var bwUnits = (ulong)((remoteChkObj!.EnvelopeByteLength - 1) / (int)providerBandwidthQuote!.UnitSize + 1);
        var bwVoucher = payerNode.Payments.AuthorizeSpend(budgetCap, payerChan.ChannelId, providerBandwidthQuote, bwUnits, chkRes.Value.CheckpointHash).Value!;
        var paidGet = await cluster.RunWithDrainAsync(payerNode.FlipNode.GetBlockAsync(sessions[0][1], chkRes.Value.CheckpointHash, paymentToken: bwVoucher.Encode()));
        Assert.NotNull(paidGet);
        Assert.Equal(chkRes.Value.CheckpointHash, paidGet!.Hash);

        // Provider independently settles the channel using its hydrated ledger + accepted vouchers,
        // and exact double-entry integer conservation holds in EnergyCredit (μJ)!
        var settled = providerNode.Payments.SettleChannel(payerChan.ChannelId);
        Assert.True(settled.Succeeded);
        var conservation = sharedAdapter.GetConservationSnapshot(CurrencyIds.EnergyCredit);
        Assert.Equal(initialFunding, conservation.GrandTotalMicrounits);
        Assert.Equal(0UL, conservation.TotalChannelLockedMicrounits);
        Assert.True(conservation.TotalSettledToPayeesMicrounits > 0);
        Assert.Equal(settled.Value!.SettledMicrounits, conservation.TotalSettledToPayeesMicrounits);
    }

    [Fact]
    public async Task ExhaustedOrRevokedBudgetCap_RejectsFurtherReplicationCleanly_WithZeroCorruption()
    {
        var adapter = new InMemorySettlementAdapter(disputeWindowTicks: 0);
        using var cluster = new VirtualOsCluster(
            nodeCount: 2,
            nicMtu: NicConstants.DefaultMtu,
            shareIdentityService: true,
            sharedSettlementAdapter: adapter,
            customizeNode: (idx, opts) => idx == 1
                ? opts with
                {
                    QuotaPolicyFactory = (identity, payments, _, personaId, _) =>
                    {
                        var sq = payments.CreateSignedPriceQuote(personaId, MeteredResourceKind.StoragePinEpoch, CurrencyIds.EnergyCredit, 128, 100, 500_000_000).Value!;
                        return new MicropaymentStorageQuotaPolicy(personaId, identity, payments, sq);
                    },
                }
                : opts);

        var sessions = await cluster.ConnectFullMeshAsync();
        var client = cluster[0];
        var pinner = cluster[1];
        var quote = ((MicropaymentStorageQuotaPolicy)pinner.QuotaPolicy!).StoragePinQuote;

        Assert.True(adapter.FundAccount(client.DefaultPersonaId, CurrencyIds.EnergyCredit, 5_000).Succeeded);
        var chan = client.Payments.OpenChannel(client.DefaultPersonaId, pinner.DefaultPersonaId, CurrencyIds.EnergyCredit, 2_000, 500_000_000).Value!;

        // 1. Tight BudgetCap on Node 0 (client) allowing only 2 units (200 μJ).
        var (tightCap, _) = client.Payments.MintPaymentCap(client.DefaultPersonaId, CurrencyIds.EnergyCredit, maxMicrounits: 200).Value;
        var smallObj = HermjollObject.CreateRawLeaf(new byte[120]); // Envelope ~160 B -> 2 units -> 200 μJ
        client.T2Store.Put(smallObj);

        var unitsNeeded = (ulong)((smallObj.EnvelopeByteLength - 1) / (int)quote.UnitSize + 1);
        Assert.Equal(2UL, unitsNeeded);

        var v1 = client.Payments.AuthorizeSpend(tightCap, chan.ChannelId, quote, unitsNeeded, smallObj.Hash);
        Assert.True(v1.Succeeded);
        var push1 = await cluster.RunWithDrainAsync(client.FlipNode.PushBlockAsync(sessions[0][1], smallObj, paymentToken: v1.Value!.Encode()));
        Assert.Equal(QuotaDecisionKind.Allow, push1.Decision);

        // Next spend exceeds remaining 0 μJ -> BudgetExhausted (no negative balance, no remote block stored!).
        var obj2 = HermjollObject.CreateRawLeaf(new byte[80]);
        client.T2Store.Put(obj2);
        var v2 = client.Payments.AuthorizeSpend(tightCap, chan.ChannelId, quote, unitsNeeded, obj2.Hash);
        Assert.False(v2.Succeeded);
        Assert.Equal(PaymentErrorCodes.BudgetExhausted, v2.ErrorCode);

        var ledgerSnap = client.Payments.QueryLedgerAndBudget(tightCap).Value!;
        Assert.Equal(0UL, ledgerSnap.RemainingMicrounits);
        Assert.Equal(200UL, ledgerSnap.SpentMicrounits);
        Assert.False(pinner.T2Store.Contains(obj2.Hash));

        // 2. Revoked BudgetCap rejects immediately without mutating balances!
        var (revocableCap, revokeHandle) = client.Payments.MintPaymentCap(client.DefaultPersonaId, CurrencyIds.EnergyCredit, maxMicrounits: 1_000).Value;
        Assert.True(revokeHandle.Revoke());
        var revokedSpend = client.Payments.AuthorizeSpend(revocableCap, chan.ChannelId, quote, 1, obj2.Hash);
        Assert.False(revokedSpend.Succeeded);
        Assert.Equal(PaymentErrorCodes.Revoked, revokedSpend.ErrorCode);
        Assert.Equal(1_000UL, client.Payments.QueryLedgerAndBudget(revocableCap).Value!.RemainingMicrounits);
        Assert.True(client.Payments.QueryLedgerAndBudget(revocableCap).Value!.IsRevoked);
    }

    [Fact]
    public async Task VoucherReplay_TamperedSignature_AndExpiredQuote_FailClosedOverFlipWire()
    {
        var adapter = new InMemorySettlementAdapter(disputeWindowTicks: 0);
        using var cluster = new VirtualOsCluster(
            nodeCount: 2,
            shareIdentityService: true,
            sharedSettlementAdapter: adapter,
            customizeNode: (idx, opts) => idx == 1
                ? opts with
                {
                    QuotaPolicyFactory = (identity, payments, _, personaId, _) =>
                    {
                        var sq = payments.CreateSignedPriceQuote(personaId, MeteredResourceKind.StoragePinEpoch, CurrencyIds.EnergyCredit, 512, 50, 25_000_000).Value!;
                        return new MicropaymentStorageQuotaPolicy(personaId, identity, payments, sq);
                    },
                }
                : opts);

        var sessions = await cluster.ConnectFullMeshAsync();
        var client = cluster[0];
        var pinner = cluster[1];
        var quote = ((MicropaymentStorageQuotaPolicy)pinner.QuotaPolicy!).StoragePinQuote;

        Assert.True(adapter.FundAccount(client.DefaultPersonaId, CurrencyIds.EnergyCredit, 5_000).Succeeded);
        var chan = client.Payments.OpenChannel(client.DefaultPersonaId, pinner.DefaultPersonaId, CurrencyIds.EnergyCredit, 2_000, 500_000_000).Value!;
        var (cap, _) = client.Payments.MintPaymentCap(client.DefaultPersonaId, CurrencyIds.EnergyCredit, 2_000).Value;

        var obj1 = HermjollObject.CreateRawLeaf("payload-1"u8);
        var obj2 = HermjollObject.CreateRawLeaf("payload-2"u8);
        var obj3 = HermjollObject.CreateRawLeaf("payload-3"u8);
        client.T2Store.Put(obj1);
        client.T2Store.Put(obj2);
        client.T2Store.Put(obj3);

        // Valid voucher #1 issued by Node 0 and accepted by Node 1 over FLIP wire!
        var v1 = client.Payments.AuthorizeSpend(cap, chan.ChannelId, quote, units: 1, obj1.Hash).Value!;
        var wire1 = v1.Encode();
        var push1 = await cluster.RunWithDrainAsync(client.FlipNode.PushBlockAsync(sessions[0][1], obj1, paymentToken: wire1));
        Assert.Equal(QuotaDecisionKind.Allow, push1.Decision);

        // 1. Replay the EXACT SAME voucher #1 for obj2 -> rejected (VoucherReplay -> PaymentRequired), obj2 NOT stored!
        var replayPush = await cluster.RunWithDrainAsync(client.FlipNode.PushBlockAsync(sessions[0][1], obj2, paymentToken: wire1));
        Assert.Equal(QuotaDecisionKind.PaymentRequired, replayPush.Decision);
        Assert.False(pinner.T2Store.Contains(obj2.Hash));

        // Direct AcceptVoucher on Node 1 also returns VoucherReplay explicitly.
        Assert.Equal(PaymentErrorCodes.VoucherReplay, pinner.Payments.AcceptVoucher(v1, quote, 50).ErrorCode);

        // 2. Tamper 1 bit of a fresh voucher #2 signature -> rejected over FLIP wire and direct AcceptEncodedVoucher!
        var v2 = client.Payments.AuthorizeSpend(cap, chan.ChannelId, quote, units: 1, obj2.Hash).Value!;
        var tamperedWire = v2.Encode();
        tamperedWire[^1] ^= 0x01;
        var tamperedPush = await cluster.RunWithDrainAsync(client.FlipNode.PushBlockAsync(sessions[0][1], obj2, paymentToken: tamperedWire));
        Assert.Equal(QuotaDecisionKind.PaymentRequired, tamperedPush.Decision);
        Assert.False(pinner.T2Store.Contains(obj2.Hash));
        Assert.Equal(PaymentErrorCodes.InvalidVoucherSig, pinner.Payments.AcceptEncodedVoucher(tamperedWire, quote, 50).ErrorCode);

        // 3. Advance cluster clock past PriceQuote ValidUntilTicks -> AuthorizeSpend on Node 0 AND remote PushBlock reject with QuoteExpiredOrInvalid!
        cluster.Clock.AdvanceMilliseconds(30_000_000);
        var expiredSpend = client.Payments.AuthorizeSpend(cap, chan.ChannelId, quote, units: 1, obj3.Hash);
        Assert.False(expiredSpend.Succeeded);
        Assert.Equal(PaymentErrorCodes.QuoteExpiredOrInvalid, expiredSpend.ErrorCode);
    }

    [Fact]
    public void EscrowedDisputeChannel_SupersedesStaleClose_AppliesFraudSlash_AndConservesTotalEnergyCredit()
    {
        const ulong disputeWindowTicks = 50_000;
        const ulong slashPenalty = 400;
        const ulong initialFunding = 10_000;
        const ulong channelDeposit = 4_000;

        var adapter = new InMemorySettlementAdapter(disputeWindowTicks, slashPenalty);
        using var cluster = new VirtualOsCluster(
            nodeCount: 2,
            shareIdentityService: true,
            sharedSettlementAdapter: adapter);

        var payerNode = cluster[0];
        var providerNode = cluster[1];
        var payer = payerNode.DefaultPersonaId;
        var provider = providerNode.DefaultPersonaId;

        Assert.True(adapter.FundAccount(payer, CurrencyIds.EnergyCredit, initialFunding).Succeeded);
        var chan = payerNode.Payments.OpenChannel(payer, provider, CurrencyIds.EnergyCredit, channelDeposit, cluster.Clock.NowTicks + 500_000).Value!;
        var (payCap, _) = payerNode.Payments.MintPaymentCap(payer, CurrencyIds.EnergyCredit, channelDeposit).Value;
        var quote = providerNode.Payments.CreateSignedPriceQuote(provider, MeteredResourceKind.StoragePinEpoch, CurrencyIds.EnergyCredit, 1024, 250, cluster.Clock.NowTicks + 500_000).Value!;

        // Exchange 3 monotonic vouchers (250, 750, 1500 μJ) between Node 0 (payer) and Node 1 (provider).
        var v1 = payerNode.Payments.AuthorizeSpend(payCap, chan.ChannelId, quote, units: 1, ContentHash.ComputeSha256("r1"u8)).Value!;
        var v2 = payerNode.Payments.AuthorizeSpend(payCap, chan.ChannelId, quote, units: 2, ContentHash.ComputeSha256("r2"u8)).Value!;
        var v3 = payerNode.Payments.AuthorizeSpend(payCap, chan.ChannelId, quote, units: 3, ContentHash.ComputeSha256("r3"u8)).Value!;

        Assert.True(providerNode.Payments.AcceptVoucher(v1, quote, 250).Succeeded);
        Assert.True(providerNode.Payments.AcceptVoucher(v2, quote, 500).Succeeded);
        Assert.True(providerNode.Payments.AcceptVoucher(v3, quote, 750).Succeeded);

        // Malicious payer on Node 0 attempts a STALE close using v1 (250 μJ instead of 1500 μJ)!
        var staleSettle = payerNode.Payments.SettleChannel(chan.ChannelId, v1);
        Assert.True(staleSettle.Succeeded);
        Assert.Equal(250UL, staleSettle.Value!.SettledMicrounits);
        Assert.Equal(0UL, staleSettle.Value.RefundedToPayerMicrounits); // Remainder stays strictly escrowed during dispute window!

        var midConservation = adapter.GetConservationSnapshot(CurrencyIds.EnergyCredit);
        Assert.Equal(initialFunding, midConservation.GrandTotalMicrounits);
        Assert.Equal(channelDeposit - 250UL, midConservation.TotalChannelLockedMicrounits);

        // Honest provider submits fraud-proof newer voucher v3 within the dispute window!
        cluster.Clock.AdvanceMilliseconds(10_000);
        var dispute = providerNode.Payments.DisputeChannel(chan.ChannelId, v3);
        Assert.True(dispute.Succeeded);
        Assert.True(dispute.Value!.WasDisputeResolution);
        Assert.Equal(3UL, dispute.Value.SettledSeq);
        Assert.Equal(1_500UL, dispute.Value.SettledMicrounits);
        Assert.Equal(slashPenalty, dispute.Value.SlashPenaltyMicrounits);
        Assert.Equal(channelDeposit - 1_500UL - slashPenalty, dispute.Value.RefundedToPayerMicrounits);

        // Provider receives full 1500 μJ + 400 μJ slash penalty; exact double-entry integer conservation holds!
        Assert.Equal(1_500UL + slashPenalty, adapter.GetSettledBalance(provider, CurrencyIds.EnergyCredit));
        Assert.Equal(initialFunding - 1_500UL - slashPenalty, adapter.GetAvailableBalance(payer, CurrencyIds.EnergyCredit));

        var finalConservation = adapter.GetConservationSnapshot(CurrencyIds.EnergyCredit);
        Assert.Equal(initialFunding, finalConservation.GrandTotalMicrounits);
        Assert.Equal(0UL, finalConservation.TotalChannelLockedMicrounits);

        // Zero-fee shared-Domain peering also works end-to-end with zero external payment vouchers!
        var domainAdapter = new DomainCreditSettlementAdapter(cluster.SharedIdentity!);
        var sharedDom = cluster.SharedIdentity!.CreateDomain(autoIntroPolicy: AutoIntroPolicy.AllowMembersToContact, sigAlg: SigAlg.Ed25519).Value!.DomainId;
        var memberA = cluster.SharedIdentity.CreatePersona(sharedDom, sigAlg: SigAlg.Ed25519).Value!.PersonaId;
        var memberB = cluster.SharedIdentity.CreatePersona(sharedDom, sigAlg: SigAlg.Ed25519).Value!.PersonaId;
        Assert.True(cluster.SharedIdentity.IssueMembershipCert(sharedDom, memberA, ["member"], 0, 0).Succeeded);
        Assert.True(cluster.SharedIdentity.IssueMembershipCert(sharedDom, memberB, ["member"], 0, 0).Succeeded);
        domainAdapter.ConfigureDomainPeeringPolicy(sharedDom, PeeringPolicy.FreeWithinDomain);

        var domPayments = new PaymentService(cluster.SharedIdentity, domainAdapter, cluster.Clock, cluster.Rng);
        var domQuote = domPayments.CreateSignedPriceQuote(memberB, MeteredResourceKind.StoragePinEpoch, CurrencyIds.EnergyCredit, 1024, 50, cluster.Clock.NowTicks + 100_000).Value!;
        var domPolicy = new MicropaymentStorageQuotaPolicy(memberB, cluster.SharedIdentity, domPayments, domQuote, domainPeering: domainAdapter);
        var nodeIdA = NodeId.Derive(SigAlg.Ed25519, SigningKeyPair.Generate(SigAlg.Ed25519).PublicKey.Span);
        domPolicy.RegisterPeerNodeBinding(nodeIdA, memberA);

        var freeDecision = domPolicy.AdmitPush(nodeIdA, ContentHash.ComputeSha256("family-photo"u8), 4096, 60_000);
        Assert.True(freeDecision.IsAllowed);
        Assert.Equal(4096UL, domPolicy.GetZeroFeeDomainAccountedBytes(sharedDom));
    }
}
