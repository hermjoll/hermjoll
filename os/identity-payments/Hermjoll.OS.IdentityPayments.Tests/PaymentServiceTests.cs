using System.Buffers.Binary;
using Hermjoll.Network.CacheEngine.Cache;
using Hermjoll.Network.CacheEngine.Store;
using Hermjoll.Network.CacheEngine.Transport;
using Hermjoll.OS.IdentityPayments.Identity;
using Hermjoll.OS.IdentityPayments.Payments;
using Hermjoll.OS.Microkernel.Capabilities;
using Laeradr.Isa.Model;
using Xunit;

namespace Hermjoll.OS.IdentityPayments.Tests;

public sealed class PaymentServiceTests
{
    private static readonly byte[] Passphrase = "payments-test-passphrase"u8.ToArray();

    private static (
        IdentityService Identity,
        InMemorySettlementAdapter Adapter,
        PaymentService Payments,
        VirtualNetworkClock Clock,
        PrincipalId DomainId,
        PrincipalId PayerId,
        PrincipalId PayeeId) CreateFixture(
            ulong initialFunds = 1_000_000,
            ulong disputeWindowTicks = 60_000,
            ulong staleCloseSlash = 0,
            SigAlg sigAlg = SigAlg.Ed25519)
    {
        var clock = new VirtualNetworkClock(10_000);
        var rng = new DeterministicNetworkRng(0xCAFE_BEEF_1234_5678UL);
        var identity = new IdentityService(clock, rng);
        var (owner, _) = identity.InitializeLocalVault(Passphrase, Argon2IdParameters.FastInteractive);
        Assert.True(identity.UnlockDeviceVault(AuthFactorKind.Passphrase, Passphrase, owner).Succeeded);

        var domain = identity.CreateDomain(autoIntroPolicy: AutoIntroPolicy.AllowMembersToContact, sigAlg: sigAlg).Value!.DomainId;
        var payer = identity.CreatePersona(domain, sigAlg: sigAlg).Value!.PersonaId;
        var payee = identity.CreatePersona(domain, sigAlg: sigAlg).Value!.PersonaId;

        var adapter = new InMemorySettlementAdapter(disputeWindowTicks, staleCloseSlash);
        Assert.True(adapter.FundAccount(payer, CurrencyIds.MicroUsd, initialFunds).Succeeded);

        var payments = new PaymentService(identity, adapter, clock, rng);
        return (identity, adapter, payments, clock, domain, payer, payee);
    }

    [Fact]
    public void WireCodec_PriceQuoteAndPaymentVoucher_MatchNormativeLayouts_AndFailClosedOnTamperOrUnknownFlags()
    {
        var (identity, _, payments, _, _, payer, payee) = CreateFixture(sigAlg: SigAlg.HybridEd25519MlDsa65);
        using var idScope = identity;

        var quote = payments.CreateSignedPriceQuote(
            payee,
            MeteredResourceKind.StoragePinEpoch,
            CurrencyIds.MicroUsd,
            unitSize: 65_536,
            pricePerUnitMicrounits: 250,
            validUntilTicks: 50_000).Value!;

        var encodedQuote = quote.Encode();
        Assert.Equal("HQUO"u8.ToArray(), encodedQuote[0..4]);
        Assert.Equal(1, BinaryPrimitives.ReadUInt16LittleEndian(encodedQuote.AsSpan(4, 2)));
        Assert.Equal((ushort)MeteredResourceKind.StoragePinEpoch, BinaryPrimitives.ReadUInt16LittleEndian(encodedQuote.AsSpan(6, 2)));
        Assert.Equal(CurrencyIds.MicroUsd, BinaryPrimitives.ReadUInt32LittleEndian(encodedQuote.AsSpan(40, 4)));
        Assert.Equal(65_536u, BinaryPrimitives.ReadUInt32LittleEndian(encodedQuote.AsSpan(44, 4)));
        Assert.Equal(250UL, BinaryPrimitives.ReadUInt64LittleEndian(encodedQuote.AsSpan(48, 8)));
        Assert.Equal(50_000UL, BinaryPrimitives.ReadUInt64LittleEndian(encodedQuote.AsSpan(56, 8)));
        Assert.Equal((byte)SigAlg.HybridEd25519MlDsa65, encodedQuote[64]);
        Assert.Equal(SigningKeyPair.HybridSignatureLength, BinaryPrimitives.ReadUInt16LittleEndian(encodedQuote.AsSpan(65, 2)));

        Assert.True(PriceQuote.TryDecode(encodedQuote, out var decodedQuote));
        Assert.Equal(quote.ComputeQuoteHash(), decodedQuote.ComputeQuoteHash());

        // Malformed quote checks.
        var badQuoteMagic = (byte[])encodedQuote.Clone();
        badQuoteMagic[0] = (byte)'X';
        Assert.False(PriceQuote.TryDecode(badQuoteMagic, out _));
        Assert.False(PriceQuote.TryDecode(encodedQuote.AsSpan(0, 10), out _));

        // Open channel, mint PaymentCap, issue voucher, check exact "HVCH" wire layout.
        var ch = payments.OpenChannel(payer, payee, CurrencyIds.MicroUsd, depositMicrounits: 10_000, expiryTicks: 100_000).Value!;
        var (cap, _) = payments.MintPaymentCap(payer, CurrencyIds.MicroUsd, maxMicrounits: 5_000).Value;
        var receiptHash = ContentHash.ComputeSha256("storage-receipt-1"u8);

        var voucher = payments.AuthorizeSpend(cap, ch.ChannelId, quote, units: 4, receiptHash, isFinalClose: true).Value!;
        var encodedVoucher = voucher.Encode();
        Assert.Equal("HVCH"u8.ToArray(), encodedVoucher[0..4]);
        Assert.Equal(1, BinaryPrimitives.ReadUInt16LittleEndian(encodedVoucher.AsSpan(4, 2)));
        Assert.Equal((ushort)PaymentVoucherFlags.IsFinalClose, BinaryPrimitives.ReadUInt16LittleEndian(encodedVoucher.AsSpan(6, 2)));
        Assert.Equal(1UL, BinaryPrimitives.ReadUInt64LittleEndian(encodedVoucher.AsSpan(40, 8)));
        Assert.Equal(1_000UL, BinaryPrimitives.ReadUInt64LittleEndian(encodedVoucher.AsSpan(48, 8)));
        Assert.Equal((byte)SigAlg.HybridEd25519MlDsa65, encodedVoucher[128]);
        Assert.Equal(SigningKeyPair.HybridSignatureLength, BinaryPrimitives.ReadUInt16LittleEndian(encodedVoucher.AsSpan(129, 2)));

        Assert.True(PaymentVoucher.TryDecode(encodedVoucher, out var decodedVoucher, out var err));
        Assert.Equal(PaymentErrorCodes.None, err);
        Assert.True(decodedVoucher.IsFinalClose);

        // Unknown flags bit MUST fail closed with ERR(InvalidVoucherSig)!
        var unknownFlagBytes = (byte[])encodedVoucher.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(unknownFlagBytes.AsSpan(6, 2), 0x0002);
        Assert.False(PaymentVoucher.TryDecode(unknownFlagBytes, out _, out var flagErr));
        Assert.Equal(PaymentErrorCodes.InvalidVoucherSig, flagErr);

        // 1-byte tamper in cumulative_microunits -> ERR(InvalidVoucherSig)!
        var tamperedAmount = (byte[])encodedVoucher.Clone();
        tamperedAmount[48] ^= 0x01;
        var tamperRes = payments.AcceptEncodedVoucher(tamperedAmount);
        Assert.False(tamperRes.Succeeded);
        Assert.Equal(PaymentErrorCodes.InvalidVoucherSig, tamperRes.ErrorCode);

        // 1-byte tamper in receipt_hash -> ERR(InvalidVoucherSig)!
        var tamperedReceipt = (byte[])encodedVoucher.Clone();
        tamperedReceipt[90] ^= 0x80;
        var tamperReceiptRes = payments.AcceptEncodedVoucher(tamperedReceipt);
        Assert.False(tamperReceiptRes.Succeeded);
        Assert.Equal(PaymentErrorCodes.InvalidVoucherSig, tamperReceiptRes.ErrorCode);
    }

    [Fact]
    public void ExactDoubleEntryConservation_AndStaleCloseDisputeProtection()
    {
        const ulong initialFunds = 500_000;
        var (identity, adapter, payments, clock, _, payer, payee) = CreateFixture(
            initialFunds: initialFunds,
            disputeWindowTicks: 10_000,
            staleCloseSlash: 500);
        using var idScope = identity;

        var quote = payments.CreateSignedPriceQuote(payee, MeteredResourceKind.ComputeSteps, CurrencyIds.MicroUsd, 1_000_000, 1_000, 200_000).Value!;
        var ch = payments.OpenChannel(payer, payee, CurrencyIds.MicroUsd, depositMicrounits: 100_000, expiryTicks: 200_000).Value!;
        Assert.True(payments.TopUpChannel(ch.ChannelId, 50_000).Succeeded);
        Assert.Equal(initialFunds, adapter.GetConservationSnapshot(CurrencyIds.MicroUsd).GrandTotalMicrounits);
        Assert.Equal(150_000UL, adapter.GetConservationSnapshot(CurrencyIds.MicroUsd).TotalChannelLockedMicrounits);

        var (cap, _) = payments.MintPaymentCap(payer, CurrencyIds.MicroUsd, maxMicrounits: 150_000, displayLabel: "ComputeCap").Value;
        var v1 = payments.AuthorizeSpend(cap, ch.ChannelId, quote, units: 10, ContentHash.ComputeSha256("r1"u8)).Value!;
        var v2 = payments.AuthorizeSpend(cap, ch.ChannelId, quote, units: 20, ContentHash.ComputeSha256("r2"u8)).Value!;
        var v3 = payments.AuthorizeSpend(cap, ch.ChannelId, quote, units: 30, ContentHash.ComputeSha256("r3"u8)).Value!;

        Assert.Equal(10_000UL, payments.AcceptVoucher(v1, quote, 10_000).Value);
        Assert.Equal(20_000UL, payments.AcceptVoucher(v2, quote, 20_000).Value);
        Assert.Equal(30_000UL, payments.AcceptVoucher(v3, quote, 30_000).Value);

        // QueryLedgerAndBudget (0x0405) returns exact remaining, unsettled exposure, and CapDescriptor.
        var query = payments.QueryLedgerAndBudget(cap).Value!;
        Assert.Equal(60_000UL, query.SpentMicrounits);
        Assert.Equal(90_000UL, query.RemainingMicrounits);
        Assert.Equal(60_000UL, query.TotalUnsettledExposureMicrounits);
        Assert.Equal("ComputeCap", query.CapDescriptor.DisplayLabel);
        Assert.Contains(query.CapDescriptor.Caveats, c => c.Kind == CaveatKind.BudgetCap && c.BudgetMaxMicrounits == 150_000UL);

        // Counterparty attempts stale close with v1 (seq=1, cumulative=10_000) instead of v3 (seq=3, cumulative=60_000)!
        var staleSettle = payments.SettleChannel(ch.ChannelId, v1);
        Assert.True(staleSettle.Succeeded);
        Assert.Equal(10_000UL, staleSettle.Value!.SettledMicrounits);
        Assert.Equal(initialFunds, adapter.GetConservationSnapshot(CurrencyIds.MicroUsd).GrandTotalMicrounits);

        // Payee submits DisputeChannel with v1 (not strictly newer) -> ERR(VoucherReplay)!
        Assert.Equal(PaymentErrorCodes.VoucherReplay, payments.DisputeChannel(ch.ChannelId, v1).ErrorCode);

        // Payee submits DisputeChannel with v3 (seq=3 > seq=1) within dispute window -> supersedes stale close!
        clock.AdvanceMilliseconds(2_000);
        var dispute = payments.DisputeChannel(ch.ChannelId, v3);
        Assert.True(dispute.Succeeded);
        Assert.True(dispute.Value!.WasDisputeResolution);
        Assert.Equal(3UL, dispute.Value.SettledSeq);
        Assert.Equal(60_000UL, dispute.Value.SettledMicrounits);
        Assert.Equal(500UL, dispute.Value.SlashPenaltyMicrounits);
        Assert.Equal(60_500UL, adapter.GetSettledBalance(payee, CurrencyIds.MicroUsd));

        // Exact double-entry conservation holds to the exact microunit!
        var snap = adapter.GetConservationSnapshot(CurrencyIds.MicroUsd);
        Assert.Equal(0UL, snap.TotalChannelLockedMicrounits);
        Assert.Equal(initialFunds, snap.GrandTotalMicrounits);
    }

    [Fact]
    public async Task BudgetCapConfinement_ConcurrentRaceFor60PercentTwice_AllowsExactlyOneAndRejectsSecond()
    {
        var (identity, _, payments, _, _, payer, payee) = CreateFixture(initialFunds: 10_000_000);
        using var idScope = identity;

        var quote = payments.CreateSignedPriceQuote(payee, MeteredResourceKind.BandwidthBlock, CurrencyIds.MicroUsd, 65_536, 1, 200_000).Value!;
        var ch = payments.OpenChannel(payer, payee, CurrencyIds.MicroUsd, depositMicrounits: 1_000_000, expiryTicks: 200_000).Value!;
        var receipt = ContentHash.ComputeSha256("race-block"u8);

        for (var round = 0; round < 10; round++)
        {
            const ulong budgetB = 1_000;
            const ulong spend60Pct = 600;
            var (cap, _) = payments.MintPaymentCap(payer, CurrencyIds.MicroUsd, maxMicrounits: budgetB).Value;

            using var barrier = new Barrier(2);
            var t1 = Task.Run(() =>
            {
                barrier.SignalAndWait();
                return payments.AuthorizeSpend(cap, ch.ChannelId, quote, units: spend60Pct, receipt);
            });
            var t2 = Task.Run(() =>
            {
                barrier.SignalAndWait();
                return payments.AuthorizeSpend(cap, ch.ChannelId, quote, units: spend60Pct, receipt);
            });

            var results = await Task.WhenAll(t1, t2);
            var succeeded = results.Count(static r => r.Succeeded);
            var exhausted = results.Count(static r => !r.Succeeded && r.ErrorCode == PaymentErrorCodes.BudgetExhausted);

            Assert.Equal(1, succeeded);
            Assert.Equal(1, exhausted);

            var ledger = payments.QueryLedgerAndBudget(cap).Value!;
            Assert.Equal(spend60Pct, ledger.SpentMicrounits);
            Assert.Equal(budgetB - spend60Pct, ledger.RemainingMicrounits);
        }
    }

    [Fact]
    public void NegativeControls_Replay_OverDeposit_Overflow_CurrencyMismatch_ConfirmAbove_RateLimit_AndMembraneRevocation()
    {
        var (identity, _, payments, clock, _, payer, payee) = CreateFixture(initialFunds: 100_000);
        using var idScope = identity;

        var quoteUsd = payments.CreateSignedPriceQuote(payee, MeteredResourceKind.StoragePinEpoch, CurrencyIds.MicroUsd, 4096, 100, validUntilTicks: 50_000).Value!;
        var quoteCredit = payments.CreateSignedPriceQuote(payee, MeteredResourceKind.StoragePinEpoch, CurrencyIds.DomainCredit, 4096, 100, validUntilTicks: 50_000).Value!;
        var ch = payments.OpenChannel(payer, payee, CurrencyIds.MicroUsd, depositMicrounits: 1_000, expiryTicks: 40_000).Value!;
        var receipt = ContentHash.ComputeSha256("r"u8);

        // 1. Currency isolation: paying MicroUsd quote with DomainCredit PaymentCap -> QuoteExpiredOrInvalid!
        var (creditCap, _) = payments.MintPaymentCap(payer, CurrencyIds.DomainCredit, maxMicrounits: 5_000).Value;
        Assert.Equal(PaymentErrorCodes.QuoteExpiredOrInvalid, payments.AuthorizeSpend(creditCap, ch.ChannelId, quoteUsd, 1, receipt).ErrorCode);
        Assert.Equal(PaymentErrorCodes.QuoteExpiredOrInvalid, payments.AuthorizeSpend(creditCap, ch.ChannelId, quoteCredit, 1, receipt).ErrorCode);

        // 2. ConfirmAboveMicrounits pauses cleanly without deducting budget, succeeds once humanConfirmed=true!
        var (confirmCap, confirmRevoke) = payments.MintPaymentCap(
            payer,
            CurrencyIds.MicroUsd,
            maxMicrounits: 5_000,
            notAfterTicks: 30_000,
            rateLimit: (2, 10_000),
            confirmAboveMicrounits: 250).Value;

        var needsConfirm = payments.AuthorizeSpend(confirmCap, ch.ChannelId, quoteUsd, units: 3, receipt, humanConfirmed: false);
        Assert.Equal(PaymentErrorCodes.ConfirmationRequired, needsConfirm.ErrorCode);
        Assert.Equal(5_000UL, payments.QueryLedgerAndBudget(confirmCap).Value!.RemainingMicrounits);

        var confirmedV1 = payments.AuthorizeSpend(confirmCap, ch.ChannelId, quoteUsd, units: 3, receipt, humanConfirmed: true);
        Assert.True(confirmedV1.Succeeded);
        Assert.Equal(300UL, payments.AcceptVoucher(confirmedV1.Value!, quoteUsd, 300).Value);

        // 3. Replay & non-increasing cumulative -> ERR(VoucherReplay)!
        Assert.Equal(PaymentErrorCodes.VoucherReplay, payments.AcceptVoucher(confirmedV1.Value!).ErrorCode);

        // Construct a signed voucher with seq=2 but same cumulative=300 (no strict progress) -> ERR(VoucherReplay)!
        var fakeNoProgressDigest = PaymentVoucher.ComputeSigningDigest(PaymentVoucherFlags.None, ch.ChannelId, seq: 2, cumulativeMicrounits: 300, quoteUsd.ComputeQuoteHash(), receipt, clock.NowTicks);
        var fakeNoProgressSig = identity.SignPayload(payer, fakeNoProgressDigest).Value!;
        var noProgressVoucher = new PaymentVoucher(PaymentVoucherFlags.None, ch.ChannelId, 2, 300, quoteUsd.ComputeQuoteHash(), receipt, clock.NowTicks, fakeNoProgressSig.SigAlg, fakeNoProgressSig.Signature);
        Assert.Equal(PaymentErrorCodes.VoucherReplay, payments.AcceptVoucher(noProgressVoucher).ErrorCode);

        // 4. Over-deposit & u64.MaxValue -> ERR(InsufficientChannelFunds)!
        var overflowDigest = PaymentVoucher.ComputeSigningDigest(PaymentVoucherFlags.None, ch.ChannelId, seq: 2, cumulativeMicrounits: ulong.MaxValue, quoteUsd.ComputeQuoteHash(), receipt, clock.NowTicks);
        var overflowSig = identity.SignPayload(payer, overflowDigest).Value!;
        var overflowVoucher = new PaymentVoucher(PaymentVoucherFlags.None, ch.ChannelId, 2, ulong.MaxValue, quoteUsd.ComputeQuoteHash(), receipt, clock.NowTicks, overflowSig.SigAlg, overflowSig.Signature);
        Assert.Equal(PaymentErrorCodes.InsufficientChannelFunds, payments.AcceptVoucher(overflowVoucher).ErrorCode);
        Assert.Equal(PaymentErrorCodes.InsufficientChannelFunds, payments.AuthorizeSpend(confirmCap, ch.ChannelId, quoteUsd, units: 20, receipt, humanConfirmed: true).ErrorCode);

        // 5. RateLimit (max 2 ops per 10_000 ticks): 2nd call succeeds, 3rd call hits RateLimited!
        Assert.True(payments.AuthorizeSpend(confirmCap, ch.ChannelId, quoteUsd, units: 1, receipt, humanConfirmed: true).Succeeded);
        Assert.Equal(CapErrorCodes.RateLimited, payments.AuthorizeSpend(confirmCap, ch.ChannelId, quoteUsd, units: 1, receipt, humanConfirmed: true).ErrorCode);

        // 6. Monotonic attenuation + O(1) Membrane revocation cuts both parent and child with ERR(Revoked)!
        var (childCap, _) = payments.AttenuatePaymentCap(confirmCap, maxMicrounits: 200).Value;
        Assert.True(confirmRevoke.Revoke());
        Assert.Equal(PaymentErrorCodes.Revoked, payments.AuthorizeSpend(confirmCap, ch.ChannelId, quoteUsd, units: 1, receipt, humanConfirmed: true).ErrorCode);
        Assert.Equal(PaymentErrorCodes.Revoked, payments.AuthorizeSpend(childCap, ch.ChannelId, quoteUsd, units: 1, receipt, humanConfirmed: true).ErrorCode);

        // 7. NotAfter expiry & ChannelExpired.
        var (shortCap, _) = payments.MintPaymentCap(payer, CurrencyIds.MicroUsd, maxMicrounits: 500, notAfterTicks: 15_000).Value;
        clock.AdvanceMilliseconds(6_000);
        Assert.Equal(CapErrorCodes.Expired, payments.AuthorizeSpend(shortCap, ch.ChannelId, quoteUsd, units: 1, receipt).ErrorCode);

        var (longCap, _) = payments.MintPaymentCap(payer, CurrencyIds.MicroUsd, maxMicrounits: 500).Value;
        clock.AdvanceMilliseconds(30_000); // now 46_000 > channel expiry 40_000
        Assert.Equal(PaymentErrorCodes.ChannelExpired, payments.AuthorizeSpend(longCap, ch.ChannelId, quoteUsd, units: 1, receipt).ErrorCode);
    }

    [Fact]
    public void DomainCreditPeering_AndMicropaymentStorageQuotaPolicy_IntegrateWithStorageReceiptAndZeroFeePeering()
    {
        var clock = new VirtualNetworkClock(10_000);
        var rng = new DeterministicNetworkRng(0xABCD_EF01UL);
        using var identity = new IdentityService(clock, rng);
        var (owner, _) = identity.InitializeLocalVault(Passphrase, Argon2IdParameters.FastInteractive);
        Assert.True(identity.UnlockDeviceVault(AuthFactorKind.Passphrase, Passphrase, owner).Succeeded);

        var household = identity.CreateDomain(autoIntroPolicy: AutoIntroPolicy.AllowMembersToContact, sigAlg: SigAlg.Ed25519).Value!.DomainId;
        var externalDomain = identity.CreateDomain(autoIntroPolicy: AutoIntroPolicy.Deny, sigAlg: SigAlg.Ed25519).Value!.DomainId;

        var provider = identity.CreatePersona(household, sigAlg: SigAlg.Ed25519).Value!.PersonaId;
        var familyPeer = identity.CreatePersona(household, sigAlg: SigAlg.Ed25519).Value!.PersonaId;
        var outsider = identity.CreatePersona(externalDomain, sigAlg: SigAlg.Ed25519).Value!.PersonaId;

        Assert.True(identity.IssueMembershipCert(household, provider).Succeeded);
        Assert.True(identity.IssueMembershipCert(household, familyPeer).Succeeded);

        // Enroll devices so NodeId -> PrincipalId resolution works via IdentityService.
        var familyNodeId = NodeId.Derive(SigAlg.Ed25519, SigningKeyPair.Generate(SigAlg.Ed25519).PublicKey.Span);
        var outsiderNodeId = NodeId.Derive(SigAlg.Ed25519, SigningKeyPair.Generate(SigAlg.Ed25519).PublicKey.Span);
        identity.EnrollDevice(familyPeer, familyNodeId, 100_000, 50_000, SigAlg.Ed25519);
        identity.EnrollDevice(outsider, outsiderNodeId, 100_000, 50_000, SigAlg.Ed25519);

        // Configure DomainCreditSettlementAdapter for household peering.
        var domainAdapter = new DomainCreditSettlementAdapter(identity, disputeWindowTicks: 0);
        domainAdapter.ConfigureDomainPeeringPolicy(household, PeeringPolicy.FreeWithinDomain);
        Assert.True(domainAdapter.AllocateDepartmentBudget(familyPeer, 50_000).Succeeded);

        // DomainCredit channel succeeds for household members and fails for outsider!
        var domainPaySvc = new PaymentService(identity, domainAdapter, clock, rng);
        var domChan = domainPaySvc.OpenChannel(familyPeer, provider, CurrencyIds.DomainCredit, 10_000, 100_000);
        Assert.True(domChan.Succeeded);
        Assert.Equal(PaymentErrorCodes.SettlementFailed, domainPaySvc.OpenChannel(outsider, provider, CurrencyIds.DomainCredit, 10_000, 100_000).ErrorCode);

        var domQuote = domainPaySvc.CreateSignedPriceQuote(provider, MeteredResourceKind.StoragePinEpoch, CurrencyIds.DomainCredit, 4096, 10, 100_000).Value!;
        var (domCap, _) = domainPaySvc.MintPaymentCap(familyPeer, CurrencyIds.DomainCredit, 10_000).Value;
        var domV1 = domainPaySvc.AuthorizeSpend(domCap, domChan.Value!.ChannelId, domQuote, 5, ContentHash.ComputeSha256("dom-r"u8)).Value!;
        Assert.True(domainPaySvc.AcceptVoucher(domV1, domQuote, 50).Succeeded);
        Assert.True(domainPaySvc.SettleChannel(domChan.Value.ChannelId, domV1).Succeeded);
        Assert.Equal(50UL, domainAdapter.GetDepartmentSettledTotal(household));
        Assert.Equal(50_000UL, domainAdapter.GetConservationSnapshot().GrandTotalMicrounits);

        // Paid external settlement rail + MicropaymentStorageQuotaPolicy implementing R3-04 IStorageQuotaPolicy!
        var paidAdapter = new InMemorySettlementAdapter(disputeWindowTicks: 0);
        Assert.True(paidAdapter.FundAccount(outsider, CurrencyIds.MicroUsd, 100_000).Succeeded);
        var paidService = new PaymentService(identity, paidAdapter, clock, rng);

        var storageQuote = paidService.CreateSignedPriceQuote(provider, MeteredResourceKind.StoragePinEpoch, CurrencyIds.MicroUsd, unitSize: 4096, pricePerUnitMicrounits: 50, validUntilTicks: 100_000).Value!;
        var bwQuote = paidService.CreateSignedPriceQuote(provider, MeteredResourceKind.BandwidthBlock, CurrencyIds.MicroUsd, unitSize: 4096, pricePerUnitMicrounits: 25, validUntilTicks: 100_000).Value!;

        var quotaPolicy = new MicropaymentStorageQuotaPolicy(
            provider,
            identity,
            paidService,
            storageQuote,
            bwQuote,
            domainAdapter,
            maxBytesPerPeer: 16_384,
            maxLeaseTicks: 50_000);

        var blockHash = ContentHash.ComputeSha256("replicated-merkle-block"u8);

        // 1. Household peer gets zero-fee FreeWithinDomain peering without paymentToken!
        var familyPush = quotaPolicy.AdmitPush(familyNodeId, blockHash, byteSize: 8192, requestedLeaseTicks: 20_000);
        Assert.True(familyPush.IsAllowed);
        Assert.Equal(20_000UL, familyPush.GrantedLeaseTicks);
        Assert.True(quotaPolicy.AdmitFetch(familyNodeId, blockHash, byteSize: 4096).IsAllowed);
        Assert.Equal(12_288UL, quotaPolicy.GetZeroFeeDomainAccountedBytes(household));

        // 2. Outsider without PaymentVoucher -> PaymentRequired!
        var unpaidPush = quotaPolicy.AdmitPush(outsiderNodeId, blockHash, byteSize: 8192, requestedLeaseTicks: 20_000);
        Assert.Equal(QuotaDecisionKind.PaymentRequired, unpaidPush.Kind);
        Assert.Equal(QuotaDecisionKind.PaymentRequired, quotaPolicy.AdmitFetch(outsiderNodeId, blockHash, byteSize: 4096).Kind);

        // 3. Full Section 3.2 proof-of-delivery flow: StorageReceipt -> hash -> AuthorizeSpend -> AdmitPush!
        var providerKeyForReceipt = SigningKeyPair.Generate(SigAlg.Ed25519);
        var providerNodeId = NodeId.Derive(SigAlg.Ed25519, providerKeyForReceipt.PublicKey.Span);
        var storageReceipt = StorageReceipt.CreateSigned(blockHash, providerKeyForReceipt, providerNodeId, leaseExpiryTicks: 30_000, byteSize: 8192);
        Assert.True(MicropaymentStorageQuotaPolicy.TryVerifyStorageReceiptHash(storageReceipt, blockHash, providerNodeId, out var receiptHash));
        Assert.False(MicropaymentStorageQuotaPolicy.TryVerifyStorageReceiptHash(storageReceipt, ContentHash.Zero, providerNodeId, out _));

        var outChan = paidService.OpenChannel(outsider, provider, CurrencyIds.MicroUsd, 10_000, 100_000).Value!;
        var (outCap, _) = paidService.MintPaymentCap(outsider, CurrencyIds.MicroUsd, 5_000).Value;
        // 8192 bytes / 4096 unitSize = 2 units * 50 = 100 microunits.
        var pushVoucher = paidService.AuthorizeSpend(outCap, outChan.ChannelId, storageQuote, units: 2, receiptHash).Value!;
        var paidPush = quotaPolicy.AdmitPush(outsiderNodeId, blockHash, byteSize: 8192, requestedLeaseTicks: 20_000, paymentToken: pushVoucher.Encode());
        Assert.True(paidPush.IsAllowed);

        quotaPolicy.RecordStored(outsiderNodeId, 8192);
        Assert.Equal(8192, quotaPolicy.GetPeerUsedBytes(outsiderNodeId));

        // Exceeding maxBytesPerPeer (16384) -> QuotaExceeded!
        var overQuota = quotaPolicy.AdmitPush(outsiderNodeId, blockHash, byteSize: 12_000, requestedLeaseTicks: 20_000);
        Assert.Equal(QuotaDecisionKind.QuotaExceeded, overQuota.Kind);
        quotaPolicy.RecordReleased(outsiderNodeId, 8192);
        Assert.Equal(0, quotaPolicy.GetPeerUsedBytes(outsiderNodeId));

        // Paid fetch with BandwidthBlock voucher succeeds!
        var fetchVoucher = paidService.AuthorizeSpend(outCap, outChan.ChannelId, bwQuote, units: 1, blockHash).Value!;
        Assert.True(quotaPolicy.AdmitFetch(outsiderNodeId, blockHash, byteSize: 4096, paymentToken: fetchVoucher.Encode()).IsAllowed);
    }
}
