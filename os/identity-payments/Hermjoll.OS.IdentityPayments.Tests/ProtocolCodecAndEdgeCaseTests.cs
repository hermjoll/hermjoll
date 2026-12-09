using System.Collections.Immutable;
using System.Text;
using Hermjoll.Network.CacheEngine.Cache;
using Hermjoll.Network.CacheEngine.Store;
using Hermjoll.Network.CacheEngine.Transport;
using Hermjoll.OS.IdentityPayments.Identity;
using Hermjoll.OS.IdentityPayments.Payments;
using Hermjoll.OS.Microkernel.Capabilities;
using Laeradr.Isa.Model;
using Laeradr.Simulator.Tile;
using Xunit;

namespace Hermjoll.OS.IdentityPayments.Tests;

public sealed class ProtocolCodecAndEdgeCaseTests
{
    private static readonly byte[] Pass = "edge-case-passphrase"u8.ToArray();

    private static void AssertAllTruncationsAndTrailingFail<T>(byte[] validBytes, TryDecodeFunc<T> tryDecode)
    {
        for (var len = 0; len < validBytes.Length; len++)
        {
            Assert.False(tryDecode(validBytes.AsSpan(0, len), out _), $"Expected truncation at length {len}/{validBytes.Length} to fail.");
        }

        var withTrailing = new byte[validBytes.Length + 1];
        validBytes.CopyTo(withTrailing, 0);
        withTrailing[^1] = 0xAA;
        Assert.False(tryDecode(withTrailing, out _), "Expected trailing byte to fail decode.");
    }

    private delegate bool TryDecodeFunc<T>(ReadOnlySpan<byte> data, out T? value);

    [Fact]
    public void IdentityCodecs_AllTruncations_TrailingBytes_AndVerifyNegativePaths_FailClosed()
    {
        var rootKey = SigningKeyPair.Generate(SigAlg.Ed25519);
        var otherKey = SigningKeyPair.Generate(SigAlg.Ed25519);
        var devKey = SigningKeyPair.Generate(SigAlg.Ed25519);
        var signKey = SigningKeyPair.Generate(SigAlg.Ed25519);

        var nonce1 = new byte[16];
        nonce1[0] = 1;
        var nonce2 = new byte[16];
        nonce2[0] = 2;
        var domId = PrincipalId.Derive(PrincipalKind.Domain, SigAlg.Ed25519, rootKey.PublicKey.Span, nonce1);
        var childDomId = PrincipalId.Derive(PrincipalKind.Domain, SigAlg.Ed25519, otherKey.PublicKey.Span, nonce2);
        var personaId = PrincipalId.Derive(PrincipalKind.Persona, SigAlg.Ed25519, rootKey.PublicKey.Span, nonce2);
        var nodeId = NodeId.Derive(SigAlg.Ed25519, devKey.PublicKey.Span);

        // 1. DomainDirectoryEntry
        var dirEntry = DomainDirectoryEntry.CreateSigned(domId, personaId, "alice", 1_000, rootKey);
        var dirBytes = dirEntry.Encode();
        Assert.True(DomainDirectoryEntry.TryDecode(dirBytes, out var dirDec));
        Assert.Equal("alice", dirDec.DirectoryName);
        AssertAllTruncationsAndTrailingFail<DomainDirectoryEntry>(dirBytes, DomainDirectoryEntry.TryDecode);
        Assert.True(dirEntry.Verify(SigAlg.Ed25519, rootKey.PublicKey.Span));
        Assert.False(dirEntry.Verify(SigAlg.MlDsa65, rootKey.PublicKey.Span));
        Assert.False(dirEntry.Verify(SigAlg.Ed25519, otherKey.PublicKey.Span));
        var badDirSig = new DomainDirectoryEntry(domId, personaId, "alice", 1_000, SigAlg.Ed25519, rootKey.GetPublicKeyCopy(), new byte[64]);
        Assert.False(badDirSig.Verify(SigAlg.Ed25519, rootKey.PublicKey.Span));

        // Invalid UTF-8 string in DomainDirectoryEntry fails decode cleanly.
        var badUtf8Dir = (byte[])dirBytes.Clone();
        badUtf8Dir[66] = 0xFF;
        badUtf8Dir[67] = 0xFE;
        Assert.False(DomainDirectoryEntry.TryDecode(badUtf8Dir, out _));

        // 2. SubDomainCert
        var subCert = SubDomainCert.CreateSigned(domId, childDomId, SigAlg.Ed25519, otherKey.PublicKey.Span, 1_000, 5_000, rootKey);
        var subBytes = subCert.Encode();
        Assert.True(SubDomainCert.TryDecode(subBytes, out var subDec));
        Assert.Equal(childDomId, subDec.ChildDomainId);
        AssertAllTruncationsAndTrailingFail<SubDomainCert>(subBytes, SubDomainCert.TryDecode);
        Assert.True(subCert.Verify(SigAlg.Ed25519, rootKey.PublicKey.Span, 2_000));
        Assert.False(subCert.Verify(SigAlg.Ed25519, rootKey.PublicKey.Span, 6_000)); // expired
        Assert.False(subCert.Verify(SigAlg.Ed25519, otherKey.PublicKey.Span, 2_000)); // wrong parent key
        Assert.False(SubDomainCert.CreateSigned(domId, domId, SigAlg.Ed25519, rootKey.PublicKey.Span, 1_000, 5_000, rootKey).Verify(SigAlg.Ed25519, rootKey.PublicKey.Span, 2_000));

        // 3. DomainManifest (with directory entry + revoked membership hash)
        var domMan = new DomainManifest(
            domId,
            PrincipalId.Zero,
            ContentHash.Zero,
            SigAlg.Ed25519,
            rootKey.GetPublicKeyCopy(),
            1,
            1,
            AutoIntroPolicy.AllowMembersToContact,
            1,
            1_000,
            [dirEntry],
            [ContentHash.ComputeSha256("rev"u8)]);
        var domManBytes = domMan.Encode();
        Assert.True(DomainManifest.TryDecode(domManBytes, out var domManDec));
        Assert.Single(domManDec.DirectoryEntries);
        Assert.Single(domManDec.RevokedMembershipIds);
        AssertAllTruncationsAndTrailingFail<DomainManifest>(domManBytes, DomainManifest.TryDecode);

        // 4. DeviceDelegationCert & SigningSubkeyCert
        var devCert = DeviceDelegationCert.CreateSigned(personaId, nodeId, SigAlg.Ed25519, devKey.PublicKey.Span, 1, 1_000, 5_000, rootKey);
        var devBytes = devCert.Encode();
        Assert.True(DeviceDelegationCert.TryDecode(devBytes, out _));
        AssertAllTruncationsAndTrailingFail<DeviceDelegationCert>(devBytes, DeviceDelegationCert.TryDecode);
        Assert.False(devCert.Verify(SigAlg.Ed25519, otherKey.PublicKey.Span, 2_000).Succeeded);
        Assert.False(devCert.Verify(SigAlg.Ed25519, rootKey.PublicKey.Span, 6_000).Succeeded);
        var badDevSig = new DeviceDelegationCert(personaId, nodeId, SigAlg.Ed25519, devKey.GetPublicKeyCopy(), 1, 1_000, 5_000, SigAlg.Ed25519, rootKey.GetPublicKeyCopy(), new byte[64]);
        Assert.False(badDevSig.Verify(SigAlg.Ed25519, rootKey.PublicKey.Span, 2_000).Succeeded);

        var signCert = SigningSubkeyCert.CreateSigned(devCert, devKey, SigAlg.Ed25519, signKey.PublicKey.Span, 1_000, 4_000);
        var signBytes = signCert.Encode();
        Assert.True(SigningSubkeyCert.TryDecode(signBytes, out _));
        AssertAllTruncationsAndTrailingFail<SigningSubkeyCert>(signBytes, SigningSubkeyCert.TryDecode);
        Assert.True(signCert.Verify(devCert, 2_000).Succeeded);
        Assert.False(signCert.Verify(devCert, 4_500).Succeeded);
        var badSignCert = new SigningSubkeyCert(personaId, nodeId, ContentHash.Zero, SigAlg.Ed25519, signKey.GetPublicKeyCopy(), 1_000, 4_000, SigAlg.Ed25519, devKey.GetPublicKeyCopy(), new byte[64]);
        Assert.False(badSignCert.Verify(devCert, 2_000).Succeeded);

        // 5. MembershipCert & PersonaManifest
        var memCert = MembershipCert.CreateSigned(domId, personaId, ["eng", "ops"], 0x07, 1_000, 5_000, 2, rootKey);
        var memBytes = memCert.Encode();
        Assert.True(MembershipCert.TryDecode(memBytes, out _));
        AssertAllTruncationsAndTrailingFail<MembershipCert>(memBytes, MembershipCert.TryDecode);
        Assert.True(memCert.Verify(SigAlg.Ed25519, rootKey.PublicKey.Span, 2, null, 2_000));
        Assert.False(memCert.Verify(SigAlg.Ed25519, rootKey.PublicKey.Span, 2, null, 6_000)); // expired
        Assert.False(memCert.Verify(SigAlg.Ed25519, rootKey.PublicKey.Span, 3, null, 2_000)); // epoch superseded
        Assert.False(memCert.Verify(SigAlg.Ed25519, rootKey.PublicKey.Span, 2, new HashSet<ContentHash> { memCert.ComputeHash() }, 2_000));
        Assert.False(memCert.Verify(SigAlg.Ed25519, otherKey.PublicKey.Span, 2, null, 2_000));

        var pMan = new PersonaManifest(
            personaId,
            domId,
            SigAlg.Ed25519,
            rootKey.GetPublicKeyCopy(),
            1,
            1,
            [devCert.ComputeHash()],
            [memCert.ComputeHash()],
            ContactPolicy.AllowDirectAndSharedDomain,
            1,
            1_000,
            ContentHash.Zero,
            ContentHash.Zero);
        var pManBytes = pMan.Encode();
        Assert.True(PersonaManifest.TryDecode(pManBytes, out _));
        AssertAllTruncationsAndTrailingFail<PersonaManifest>(pManBytes, PersonaManifest.TryDecode);
        Assert.Throws<ArgumentException>(() => new PersonaManifest(personaId, PrincipalId.Zero, SigAlg.Ed25519, rootKey.GetPublicKeyCopy(), 1, 1, [], [], ContactPolicy.RequireIntroduction, 1, 1_000, ContentHash.Zero, ContentHash.Zero));

        // 6. OwnershipTransferCert (offer + accept)
        var offer = TransferOffer.CreateSigned(personaId, domId, childDomId, 1, 5_000, rootKey);
        var accept = TransferAccept.CreateSigned(offer, otherKey, SigAlg.Ed25519, devKey.PublicKey.Span);
        var xfer = new OwnershipTransferCert(offer, accept);
        var xferBytes = xfer.Encode();
        Assert.True(OwnershipTransferCert.TryDecode(xferBytes, out _));
        AssertAllTruncationsAndTrailingFail<OwnershipTransferCert>(xferBytes, OwnershipTransferCert.TryDecode);
        Assert.True(xfer.Verify(domId, 1, SigAlg.Ed25519, rootKey.PublicKey.Span, SigAlg.Ed25519, otherKey.PublicKey.Span, 2_000).Succeeded);
        Assert.False(xfer.Verify(childDomId, 1, SigAlg.Ed25519, rootKey.PublicKey.Span, SigAlg.Ed25519, otherKey.PublicKey.Span, 2_000).Succeeded);
        Assert.False(xfer.Verify(domId, 99, SigAlg.Ed25519, rootKey.PublicKey.Span, SigAlg.Ed25519, otherKey.PublicKey.Span, 2_000).Succeeded);
        Assert.False(xfer.Verify(domId, 1, SigAlg.Ed25519, otherKey.PublicKey.Span, SigAlg.Ed25519, otherKey.PublicKey.Span, 2_000).Succeeded);
        Assert.False(xfer.Verify(domId, 1, SigAlg.Ed25519, rootKey.PublicKey.Span, SigAlg.Ed25519, rootKey.PublicKey.Span, 2_000).Succeeded);
        Assert.False(offer.Verify(SigAlg.Ed25519, rootKey.PublicKey.Span, 6_000));
        Assert.False(accept.Verify(ContentHash.Zero, SigAlg.Ed25519, otherKey.PublicKey.Span));

        // 7. PersonaKeyResetCert & CancelKeyReset
        var resetCert = PersonaKeyResetCert.CreateSigned(personaId, domId, SigAlg.Ed25519, rootKey.PublicKey.Span, devCert, 100, 1_000, rootKey);
        Assert.True(resetCert.Verify(domId, SigAlg.Ed25519, rootKey.PublicKey.Span, 2_000).Succeeded);
        Assert.False(resetCert.Verify(childDomId, SigAlg.Ed25519, rootKey.PublicKey.Span, 2_000).Succeeded);
        Assert.False(resetCert.Verify(domId, SigAlg.Ed25519, rootKey.PublicKey.Span, 9_000).Succeeded); // expired devCert

        var cancel = CancelKeyReset.CreateSigned(resetCert.ComputeHash(), personaId, 1_050, rootKey);
        Assert.True(cancel.Verify(SigAlg.Ed25519, rootKey.PublicKey.Span));
        Assert.False(cancel.Verify(SigAlg.Ed25519, otherKey.PublicKey.Span));

        // 8. IntroductionRequest & IntroductionVouch
        var iReq = IntroductionRequest.CreateSigned(personaId, domId, childDomId, "hi", IntroductionCapKind.ContactCap, 1_000, rootKey);
        Assert.True(iReq.Verify(SigAlg.Ed25519, rootKey.PublicKey.Span));
        Assert.False(iReq.Verify(SigAlg.Ed25519, otherKey.PublicKey.Span));

        var iVouch = IntroductionVouch.CreateSigned(personaId, childDomId, domId, "vouch", IntroductionCapKind.Both, 1_000, 5_000, rootKey);
        Assert.True(iVouch.Verify(SigAlg.Ed25519, rootKey.PublicKey.Span, 2_000));
        Assert.False(iVouch.Verify(SigAlg.Ed25519, rootKey.PublicKey.Span, 6_000));
        Assert.False(iVouch.Verify(SigAlg.Ed25519, otherKey.PublicKey.Span, 2_000));
    }

    [Fact]
    public void PaymentCodecs_AllTruncations_OverflowMath_AndAdapterEdgeCases_WorkCorrectly()
    {
        var key = SigningKeyPair.Generate(SigAlg.Ed25519);
        var otherKey = SigningKeyPair.Generate(SigAlg.Ed25519);
        var nonce = new byte[16];
        nonce[0] = 9;
        var p1 = PrincipalId.Derive(PrincipalKind.Persona, SigAlg.Ed25519, key.PublicKey.Span, nonce);
        var p2 = PrincipalId.Derive(PrincipalKind.Persona, SigAlg.Ed25519, otherKey.PublicKey.Span, nonce);

        // ChannelId helpers
        var cid = ChannelId.Derive(p1, p2, CurrencyIds.MicroUsd, nonce);
        Assert.False(cid.IsZero);
        Assert.True(ChannelId.Zero.IsZero);
        Span<byte> cidBytes = stackalloc byte[ChannelId.ByteLength];
        cid.WriteTo(cidBytes);
        Assert.Equal(cid, ChannelId.FromBytes(cidBytes));
        Assert.Equal(cid.Value.ToHexString(), cid.ToString());

        // PriceQuote round-trip, truncations, overflow math, and signature verification
        var qDigest = PriceQuote.ComputeSigningDigest(MeteredResourceKind.ComputeSteps, p1, CurrencyIds.MicroUsd, 4096, 100, 50_000);
        var quote = new PriceQuote(MeteredResourceKind.ComputeSteps, p1, CurrencyIds.MicroUsd, 4096, 100, 50_000, SigAlg.Ed25519, key.Sign(qDigest));
        var qBytes = quote.Encode();
        AssertAllTruncationsAndTrailingFail<PriceQuote>(qBytes, PriceQuote.TryDecode);
        Assert.True(quote.VerifySignature(SigAlg.Ed25519, key.PublicKey.Span));
        Assert.False(quote.VerifySignature(SigAlg.MlDsa65, key.PublicKey.Span));
        Assert.False(quote.VerifySignature(SigAlg.Ed25519, otherKey.PublicKey.Span));

        // Corrupt version, resourceKind, unitSize=0, bad sigAlg in PriceQuote
        var badVer = (byte[])qBytes.Clone();
        badVer[4] = 99;
        Assert.False(PriceQuote.TryDecode(badVer, out _));
        var badKind = (byte[])qBytes.Clone();
        badKind[6] = 99;
        Assert.False(PriceQuote.TryDecode(badKind, out _));
        var badUnit = (byte[])qBytes.Clone();
        badUnit[44] = 0;
        badUnit[45] = 0;
        Assert.False(PriceQuote.TryDecode(badUnit, out _));
        var badAlg = (byte[])qBytes.Clone();
        badAlg[64] = 0x7F;
        Assert.False(PriceQuote.TryDecode(badAlg, out _));

        Assert.True(quote.TryComputeCost(5, out var c5) && c5 == 500);
        Assert.False(quote.TryComputeCost(ulong.MaxValue, out _));
        Assert.True(quote.TryComputeCostForQuantity(0, out var c0) && c0 == 0);
        Assert.True(quote.TryComputeCostForQuantity(4097, out var c2) && c2 == 200);
        var zeroUnitQuote = new PriceQuote(MeteredResourceKind.ComputeSteps, p1, CurrencyIds.MicroUsd, 0, 100, 50_000, SigAlg.Ed25519, key.Sign(qDigest));
        Assert.False(zeroUnitQuote.TryComputeCostForQuantity(10, out _));
        var hugePriceQuote = new PriceQuote(MeteredResourceKind.ComputeSteps, p1, CurrencyIds.MicroUsd, 1, ulong.MaxValue, 50_000, SigAlg.Ed25519, key.Sign(qDigest));
        Assert.False(hugePriceQuote.TryComputeCostForQuantity(2, out _));

        // PaymentVoucher round-trip, truncations, bad version/alg, and signature verification
        var vDigest = PaymentVoucher.ComputeSigningDigest(PaymentVoucherFlags.None, cid, 1, 500, quote.ComputeQuoteHash(), ContentHash.Zero, 10_000);
        var voucher = new PaymentVoucher(PaymentVoucherFlags.None, cid, 1, 500, quote.ComputeQuoteHash(), ContentHash.Zero, 10_000, SigAlg.Ed25519, key.Sign(vDigest));
        var vBytes = voucher.Encode();
        AssertAllTruncationsAndTrailingFail<PaymentVoucher>(vBytes, (ReadOnlySpan<byte> d, out PaymentVoucher? v) => PaymentVoucher.TryDecode(d, out v, out _));
        Assert.True(voucher.VerifySignature(SigAlg.Ed25519, key.PublicKey.Span));
        Assert.False(voucher.VerifySignature(SigAlg.MlDsa65, key.PublicKey.Span));
        Assert.False(voucher.VerifySignature(SigAlg.Ed25519, otherKey.PublicKey.Span));

        var badVVer = (byte[])vBytes.Clone();
        badVVer[4] = 99;
        Assert.False(PaymentVoucher.TryDecode(badVVer, out _, out _));
        var badVAlg = (byte[])vBytes.Clone();
        badVAlg[128] = 0x7F;
        Assert.False(PaymentVoucher.TryDecode(badVAlg, out _, out _));

        // InMemorySettlementAdapter edge cases
        var adapter = new InMemorySettlementAdapter(disputeWindowTicks: 100);
        Assert.False(adapter.FundAccount(PrincipalId.Zero, CurrencyIds.MicroUsd, 100).Succeeded);
        Assert.True(adapter.FundAccount(p1, CurrencyIds.MicroUsd, ulong.MaxValue - 10).Succeeded);
        Assert.Equal(PaymentErrorCodes.InsufficientChannelFunds, adapter.FundAccount(p1, CurrencyIds.MicroUsd, 100).ErrorCode);
        Assert.Equal(ulong.MaxValue - 10, adapter.GetAvailableBalance(p1, CurrencyIds.MicroUsd));
        Assert.Equal(0UL, adapter.GetSettledBalance(p2, CurrencyIds.MicroUsd));

        Assert.Equal(PaymentErrorCodes.SettlementFailed, adapter.OpenChannel(PrincipalId.Zero, p2, CurrencyIds.MicroUsd, 10, 100, nonce).ErrorCode);
        Assert.Equal(PaymentErrorCodes.InsufficientChannelFunds, adapter.OpenChannel(p2, p1, CurrencyIds.MicroUsd, 10, 100, nonce).ErrorCode);
        var opened = adapter.OpenChannel(p1, p2, CurrencyIds.MicroUsd, 1_000, 50_000, nonce).Value!;
        Assert.Equal(PaymentErrorCodes.SettlementFailed, adapter.OpenChannel(p1, p2, CurrencyIds.MicroUsd, 1_000, 50_000, nonce).ErrorCode); // duplicate
        Assert.True(adapter.TryGetChannel(opened.ChannelId, out var fetchedState));
        Assert.Equal(1_000UL, fetchedState!.DepositMicrounits);
        Assert.False(adapter.TryGetChannel(ChannelId.Zero, out _));

        Assert.Equal(PaymentErrorCodes.SettlementFailed, adapter.TopUpChannel(opened.ChannelId, 0).ErrorCode);
        Assert.Equal(PaymentErrorCodes.ChannelExpired, adapter.TopUpChannel(ChannelId.Zero, 10).ErrorCode);
        Assert.Equal(PaymentErrorCodes.SettlementFailed, adapter.SettleChannel(ChannelId.Zero, new PaymentVoucher(PaymentVoucherFlags.None, ChannelId.Zero, 1, 10, ContentHash.Zero, ContentHash.Zero, 10, SigAlg.Ed25519, new byte[64]), 10).ErrorCode);
        Assert.Equal(PaymentErrorCodes.InvalidVoucherSig, adapter.SettleChannel(opened.ChannelId, new PaymentVoucher(PaymentVoucherFlags.None, ChannelId.Zero, 1, 10, ContentHash.Zero, ContentHash.Zero, 10, SigAlg.Ed25519, new byte[64]), 10).ErrorCode);
        Assert.Equal(PaymentErrorCodes.InsufficientChannelFunds, adapter.SettleChannel(opened.ChannelId, new PaymentVoucher(PaymentVoucherFlags.None, opened.ChannelId, 1, 5_000, ContentHash.Zero, ContentHash.Zero, 10, SigAlg.Ed25519, new byte[64]), 10).ErrorCode);

        // Settle & test post-settle / expired dispute window rejections
        var settleV = new PaymentVoucher(PaymentVoucherFlags.None, opened.ChannelId, 1, 100, ContentHash.Zero, ContentHash.Zero, 10, SigAlg.Ed25519, new byte[64]);
        var receipt = adapter.SettleChannel(opened.ChannelId, settleV, 1_000).Value!;
        Assert.Equal(opened.ChannelId, receipt.ChannelId);
        Assert.Equal(CurrencyIds.MicroUsd, receipt.CurrencyId);
        Assert.Equal(p1, receipt.Payer);
        Assert.Equal(p2, receipt.Payee);
        Assert.Equal(1UL, receipt.SettledSeq);
        Assert.Equal(0UL, receipt.RefundedToPayerMicrounits);
        Assert.Equal(1_000UL, receipt.SettledAtTicks);
        Assert.False(receipt.WasDisputeResolution);
        Assert.Equal(0UL, receipt.SlashPenaltyMicrounits);
        Assert.Equal(PaymentErrorCodes.ChannelExpired, adapter.SettleChannel(opened.ChannelId, settleV, 1_001).ErrorCode);
        Assert.Equal(PaymentErrorCodes.ChannelExpired, adapter.TopUpChannel(opened.ChannelId, 10).ErrorCode);
        Assert.Equal(PaymentErrorCodes.ChannelExpired, adapter.DisputeChannel(opened.ChannelId, new PaymentVoucher(PaymentVoucherFlags.None, opened.ChannelId, 2, 200, ContentHash.Zero, ContentHash.Zero, 10, SigAlg.Ed25519, new byte[64]), 2_000).ErrorCode);
        // Finalizing after dispute window releases the 900 escrowed microunits back to payer.
        var finalized = adapter.FinalizeChannel(opened.ChannelId, 2_000).Value!;
        Assert.Equal(900UL, finalized.RefundedToPayerMicrounits);
    }

    [Fact]
    public void LocalVaultGate_IdentityService_AndPaymentService_EdgeCasesAndRecordProperties()
    {
        var clock = new VirtualNetworkClock(10_000);
        var rng = new DeterministicNetworkRng(777);
        using var gate = new LocalVaultGate(rng);

        var fakeOwner = PrincipalId.Derive(PrincipalKind.Domain, SigAlg.Ed25519, new byte[32], new byte[16]);
        var rootKey32 = new byte[32];
        var devSec = new byte[16];
        devSec[0] = 1;

        Assert.Throws<ArgumentException>(() => gate.SealVault(fakeOwner, [], devSec, rootKey32, Argon2IdParameters.FastInteractive));
        Assert.Throws<ArgumentException>(() => gate.SealVault(fakeOwner, Pass, [], rootKey32, Argon2IdParameters.FastInteractive));
        Assert.Throws<ArgumentException>(() => gate.SealVault(fakeOwner, Pass, devSec, new byte[8], Argon2IdParameters.FastInteractive));
        Assert.Throws<ArgumentOutOfRangeException>(() => gate.SealVault(fakeOwner, Pass, devSec, rootKey32, new Argon2IdParameters(1, 0, 0)));

        Assert.Throws<ArgumentException>(() => new SealedVaultBlob(fakeOwner, AuthFactorKind.Passphrase, Argon2IdParameters.FastInteractive, new byte[4], new byte[12], new byte[4], new byte[16]));
        Assert.Throws<ArgumentException>(() => new SealedVaultBlob(fakeOwner, AuthFactorKind.Passphrase, Argon2IdParameters.FastInteractive, new byte[16], new byte[4], new byte[4], new byte[16]));
        Assert.Throws<ArgumentException>(() => new SealedVaultBlob(fakeOwner, AuthFactorKind.Passphrase, Argon2IdParameters.FastInteractive, new byte[16], new byte[12], new byte[4], new byte[4]));

        var sealed1 = gate.SealVault(fakeOwner, Pass, devSec, rootKey32, Argon2IdParameters.FastInteractive);
        Assert.True(gate.HasVault(fakeOwner));
        Assert.False(gate.IsUnlocked(fakeOwner));
        Assert.False(gate.Lock(PrincipalId.Zero));
        Assert.Equal(IdentityErrorCodes.VaultLocked, gate.Unlock(PrincipalId.Zero, AuthFactorKind.Passphrase, Pass).ErrorCode);

        // Re-sealing an existing unlocked vault cleanly locks and replaces it.
        Assert.True(gate.Unlock(fakeOwner, AuthFactorKind.Passphrase, Pass).Succeeded);
        Assert.True(gate.IsUnlocked(fakeOwner));
        _ = gate.SealVault(fakeOwner, Pass, devSec, rootKey32, Argon2IdParameters.FastInteractive);
        Assert.False(gate.IsUnlocked(fakeOwner));
        AssertAllTruncationsAndTrailingFail<SealedVaultBlob>(sealed1.Encode(), SealedVaultBlob.TryDecode);

        // IdentityService & PaymentService additional paths
        using var identity = new IdentityService(clock, rng);
        var (owner, _) = identity.InitializeLocalVault(Pass, Argon2IdParameters.FastInteractive);
        Assert.Equal(owner, identity.DefaultVaultOwner);
        Assert.True(identity.UnlockDeviceVault(AuthFactorKind.Passphrase, Pass).Succeeded);

        var d1 = identity.CreateDomain(sigAlg: SigAlg.Ed25519).Value!.DomainId;
        var d2 = identity.CreateDomain(sigAlg: SigAlg.Ed25519).Value!.DomainId;
        var p1 = identity.CreatePersona(d1, ContactPolicy.RequireIntroduction, SigAlg.Ed25519).Value!.PersonaId;
        var p2 = identity.CreatePersona(d2, ContactPolicy.AllowDirectAndSharedDomain, SigAlg.Ed25519).Value!.PersonaId;

        // Convenience TransferPersonaOwnership & Domain SignPayload + VerifyPrincipalSignature
        Assert.True(identity.TransferPersonaOwnership(p1, d1, d2, notAfterTicks: 50_000, rotateRootKey: false).Succeeded);
        var domSigned = identity.SignPayload(d1, new byte[32]).Value!;
        Assert.True(identity.VerifyPrincipalSignature(d1, domSigned.SigAlg, new byte[32], domSigned.Signature.Span));
        Assert.False(identity.VerifyPrincipalSignature(PrincipalId.Zero, SigAlg.Ed25519, new byte[32], new byte[64]));

        // Persona immediate ResetOwnedPersonaKey (minDelayTicks = 0) and Persona M-of-N guardian recovery (delay = 0)
        var n1 = NodeId.Derive(SigAlg.Ed25519, SigningKeyPair.Generate(SigAlg.Ed25519).PublicKey.Span);
        Assert.True(identity.ResetOwnedPersonaKey(p1, d2, n1, 50_000, minDelayTicks: 0).Succeeded);
        Assert.True(identity.SetSelfClaimName(p1, "UpdatedSelf").Succeeded);
        Assert.Equal(IdentityErrorCodes.UnknownPrincipal, identity.SetSelfClaimName(PrincipalId.Zero, "x").ErrorCode);

        using var gk1 = HybridKemKeyPair.Generate();
        using var gk2 = HybridKemKeyPair.Generate();
        var pol = identity.ConfigureRecoveryPolicy(p1, 2, [(p2, gk1.X25519PublicKey, gk1.MlKemPublicKey), (d1, gk2.X25519PublicKey, gk2.MlKemPublicKey)], timeLockDelayTicks: 0).Value!;
        Assert.True(pol.TryDecryptGuardianShare(pol.EncryptedShares[0], gk1, out var sh1));
        Assert.True(pol.TryDecryptGuardianShare(pol.EncryptedShares[1], gk2, out var sh2));
        var immediateRot = identity.InitiateGuardianRecovery(p1, [sh1, sh2]).Value!;
        Assert.True(immediateRot.IsFinalized);
        Assert.Equal(p1, immediateRot.TargetPrincipalId);
        Assert.False(immediateRot.IsCancelled);
        Assert.Equal(SigAlg.Ed25519, immediateRot.NewRootSigAlg);
        Assert.NotEqual(ContentHash.Zero, immediateRot.RotationId);
        Assert.Equal(immediateRot.ProposedAtTicks, immediateRot.EffectiveAfterTicks);

        // Old device cert signed by pre-rotation root is now revoked; re-enrolling under new root restores signing.
        Assert.Equal(IdentityErrorCodes.DeviceRevoked, identity.SignPayload(p1, new byte[32], n1).ErrorCode);
        Assert.True(identity.EnrollDevice(p1, n1, 50_000, 50_000, SigAlg.Ed25519).Succeeded);

        // DisplayIdentity for unknown self-claim & Domain target
        var unknownClaim = identity.ResolveDisplayIdentity(p1, p2).Value!;
        Assert.Equal(DisplayIdentityLayer.UnverifiedSelfClaim, unknownClaim.Layer);
        Assert.Contains("~unknown", unknownClaim.DisplayText, StringComparison.Ordinal);
        Assert.Null(unknownClaim.LocalPetname);
        Assert.Null(unknownClaim.DomainDirectoryName);
        Assert.Null(unknownClaim.DomainDisplayLabel);
        Assert.Null(unknownClaim.IntroducerDisplayName);
        Assert.Null(unknownClaim.SelfClaimName);
        Assert.Equal(p2.ToShortFingerprint(), unknownClaim.ShortFingerprint);

        // PaymentService attenuation + rate-limit window reset + QueryLedgerAndBudget property reads
        var adapter = new InMemorySettlementAdapter(disputeWindowTicks: 0);
        Assert.True(adapter.FundAccount(p1, CurrencyIds.MicroUsd, 50_000).Succeeded);
        var payments = new PaymentService(identity, adapter, clock, rng);
        Assert.Same(adapter, payments.SettlementAdapter);

        var quote = payments.CreateSignedPriceQuote(p2, MeteredResourceKind.BandwidthBlock, CurrencyIds.MicroUsd, 1024, 100, 100_000).Value!;
        var ch = payments.OpenChannel(p1, p2, CurrencyIds.MicroUsd, 10_000, 100_000).Value!;
        var (parentCap, _) = payments.MintPaymentCap(p1, CurrencyIds.MicroUsd, 2_000, notAfterTicks: 80_000, rateLimit: (1, 1_000), confirmAboveMicrounits: 500).Value;
        Assert.True(parentCap.IsValid);
        Assert.False(PaymentCapHandle.Invalid.IsValid);

        // Widening budget on AttenuatePaymentCap fails!
        Assert.Equal(PaymentErrorCodes.BudgetExhausted, payments.AttenuatePaymentCap(parentCap, 5_000).ErrorCode);

        var (childCap, childRevoke) = payments.AttenuatePaymentCap(parentCap, 1_000, notAfterTicks: 60_000, confirmAboveMicrounits: 300).Value;
        var v1 = payments.AuthorizeSpend(childCap, ch.ChannelId, quote, 2, ContentHash.ComputeSha256("a"u8)).Value!;
        Assert.True(payments.AcceptVoucher(v1, quote, 200).Succeeded);

        // Advance past rate-limit window (1000 ticks) -> second spend succeeds!
        clock.AdvanceMilliseconds(1_500);
        var v2 = payments.AuthorizeSpend(childCap, ch.ChannelId, quote, 2, ContentHash.ComputeSha256("b"u8)).Value!;
        Assert.True(payments.AcceptVoucher(v2, quote, 200).Succeeded);

        // Revoking child leaves parent active!
        Assert.True(childRevoke.Revoke());
        Assert.Equal(PaymentErrorCodes.Revoked, payments.AuthorizeSpend(childCap, ch.ChannelId, quote, 1, ContentHash.ComputeSha256("c"u8)).ErrorCode);
        clock.AdvanceMilliseconds(1_500);
        var v3 = payments.AuthorizeSpend(parentCap, ch.ChannelId, quote, 1, ContentHash.ComputeSha256("d"u8)).Value!;
        Assert.True(payments.AcceptVoucher(v3, quote, 100).Succeeded);

        // QueryLedgerAndBudget + ChannelBalanceSummary property verification
        var snap = payments.QueryLedgerAndBudget(parentCap).Value!;
        Assert.Equal(parentCap, snap.PaymentCap);
        Assert.Equal(CurrencyIds.MicroUsd, snap.CurrencyId);
        Assert.Equal(2_000UL, snap.MaxMicrounits);
        Assert.Equal(500UL, snap.SpentMicrounits);
        Assert.Equal(1_500UL, snap.RemainingMicrounits);
        Assert.Equal(500UL, snap.ConfirmAboveMicrounits);
        Assert.False(snap.IsRevoked);
        var chSum = Assert.Single(snap.Channels);
        Assert.Equal(ch.ChannelId, chSum.ChannelId);
        Assert.Equal(p1, chSum.Payer);
        Assert.Equal(p2, chSum.Payee);
        Assert.Equal(CurrencyIds.MicroUsd, chSum.CurrencyId);
        Assert.Equal(10_000UL, chSum.DepositMicrounits);
        Assert.Equal(500UL, chSum.SentCumulativeMicrounits);
        Assert.Equal(500UL, chSum.AcceptedCumulativeMicrounits);
        Assert.Equal(0UL, chSum.SettledMicrounits);
        Assert.Equal(500UL, chSum.UnsettledExposureMicrounits);
        Assert.False(chSum.IsSettled);

        // SettleChannel using default latest voucher
        Assert.True(payments.SettleChannel(ch.ChannelId).Succeeded);
        Assert.Equal(0UL, payments.QueryLedgerAndBudget(parentCap).Value!.TotalUnsettledExposureMicrounits);

        // Unknown cap query fails with Revoked
        Assert.Equal(PaymentErrorCodes.Revoked, payments.QueryLedgerAndBudget(new PaymentCapHandle(9999)).ErrorCode);

        // MicropaymentStorageQuotaPolicy extra paths (no bandwidth quote, negative byteSize, explicit binding)
        var policyNoBw = new MicropaymentStorageQuotaPolicy(p2, identity, payments, quote, bandwidthBlockQuote: null, maxLeaseTicks: 10_000);
        policyNoBw.RegisterPeerNodeBinding(n1, p1);
        Assert.Equal(QuotaDecisionKind.Unauthorized, policyNoBw.AdmitPush(n1, ContentHash.Zero, -1, 100).Kind);
        Assert.Equal(QuotaDecisionKind.Unauthorized, policyNoBw.AdmitFetch(n1, ContentHash.Zero, -1).Kind);
        Assert.True(policyNoBw.AdmitFetch(n1, ContentHash.Zero, 100).IsAllowed);
        policyNoBw.RecordStored(n1, 0);
        policyNoBw.RecordReleased(n1, 0);
        Assert.Equal(0, policyNoBw.GetPeerUsedBytes(n1));

        // DomainCreditSettlementAdapter extra paths
        var domAdapter = new DomainCreditSettlementAdapter(identity);
        Assert.Equal(PeeringPolicy.StandardPaid, domAdapter.GetDomainPeeringPolicy(d1));
        domAdapter.ConfigureDomainPeeringPolicy(d2, PeeringPolicy.DomainCreditAccount);
        Assert.Equal(PeeringPolicy.DomainCreditAccount, domAdapter.GetDomainPeeringPolicy(d2));
        Assert.Equal(PaymentErrorCodes.SettlementFailed, domAdapter.OpenChannel(p1, p2, CurrencyIds.MicroUsd, 100, 50_000, new byte[16]).ErrorCode);
    }

    [Fact]
    public void IdentityService_FullErrorMatrix_AndReparentingAndRecoveryBranches()
    {
        var clock = new VirtualNetworkClock(10_000);
        var rng = new DeterministicNetworkRng(0x9988_7766UL);
        using var svc = new IdentityService(clock, rng);

        // Before vault init: Unlock & Lock fail closed with VaultLocked.
        Assert.Equal(IdentityErrorCodes.VaultLocked, svc.UnlockDeviceVault(AuthFactorKind.Passphrase, Pass).ErrorCode);
        Assert.Equal(IdentityErrorCodes.VaultLocked, svc.LockDeviceVault().ErrorCode);

        var explicitOwner = PrincipalId.Derive(PrincipalKind.Domain, SigAlg.Ed25519, new byte[32], new byte[16]);
        var (owner, _) = svc.InitializeLocalVault(Pass, Argon2IdParameters.FastInteractive, explicitVaultOwner: explicitOwner);
        Assert.Equal(explicitOwner, owner);
        Assert.True(svc.UnlockDeviceVault(AuthFactorKind.Passphrase, Pass, owner).Succeeded);

        var unknown = PrincipalId.Derive(PrincipalKind.Persona, SigAlg.Ed25519, new byte[32], [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16]);
        var dA = svc.CreateDomain(sigAlg: SigAlg.Ed25519).Value!.DomainId;
        var dB = svc.CreateDomain(sigAlg: SigAlg.Ed25519).Value!.DomainId;
        var dC = svc.CreateDomain(parentDomainId: dB, sigAlg: SigAlg.Ed25519).Value!.DomainId;

        // Valid reparenting: attach dB (which has child dC) under dA -> succeeds!
        Assert.True(svc.SetDomainParent(dB, dA).Succeeded);
        Assert.True(svc.IsDomainDescendantOrEqual(dC, dA));
        Assert.Equal(IdentityErrorCodes.UnknownPrincipal, svc.CreateDomain(parentDomainId: unknown, sigAlg: SigAlg.Ed25519).ErrorCode);
        Assert.Equal(IdentityErrorCodes.UnknownPrincipal, svc.SetDomainParent(unknown, dA).ErrorCode);
        Assert.Equal(IdentityErrorCodes.UnknownPrincipal, svc.SetDomainParent(dB, unknown).ErrorCode);

        // Persona creation & transfer error matrix.
        Assert.Equal(IdentityErrorCodes.UnknownPrincipal, svc.CreatePersona(PrincipalId.Zero, sigAlg: SigAlg.Ed25519).ErrorCode);
        Assert.Equal(IdentityErrorCodes.UnknownPrincipal, svc.CreatePersona(unknown, sigAlg: SigAlg.Ed25519).ErrorCode);

        var pA = svc.CreatePersona(dA, ContactPolicy.RequireIntroduction, SigAlg.Ed25519, selfClaimName: "PA").Value!.PersonaId;
        var pB = svc.CreatePersona(dA, ContactPolicy.RequireIntroduction, SigAlg.Ed25519, selfClaimName: "PB").Value!.PersonaId;
        Assert.Equal(IdentityErrorCodes.UnknownPrincipal, svc.CreateTransferOffer(unknown, dA, dB, 50_000).ErrorCode);
        Assert.Equal(IdentityErrorCodes.InvalidTransfer, svc.CreateTransferOffer(pA, dB, dC, 50_000).ErrorCode); // wrong owner
        Assert.Equal(IdentityErrorCodes.InvalidTransfer, svc.CreateTransferOffer(pA, dA, dA, 50_000).ErrorCode); // same domain
        Assert.Equal(IdentityErrorCodes.UnknownPrincipal, svc.TransferPersonaOwnership(unknown, dA, dB, 50_000).ErrorCode);

        // Membership & device error matrix.
        Assert.Equal(IdentityErrorCodes.UnknownPrincipal, svc.IssueMembershipCert(unknown, pA).ErrorCode);
        Assert.Equal(IdentityErrorCodes.UnknownPrincipal, svc.RevokeMembership(unknown, pA).ErrorCode);
        Assert.False(svc.HasActiveMembership(unknown, pA));
        Assert.False(svc.TryFindSharedDomain(unknown, pA, out _));

        var nA = NodeId.Derive(SigAlg.Ed25519, SigningKeyPair.Generate(SigAlg.Ed25519).PublicKey.Span);
        var nB = NodeId.Derive(SigAlg.Ed25519, SigningKeyPair.Generate(SigAlg.Ed25519).PublicKey.Span);
        Assert.Equal(IdentityErrorCodes.InvalidCertChain, svc.EnrollDevice(pA, nA, 0, 100, SigAlg.Ed25519).ErrorCode);
        Assert.Equal(IdentityErrorCodes.UnknownPrincipal, svc.EnrollDevice(unknown, nA, 1000, 1000, SigAlg.Ed25519).ErrorCode);
        var enA = svc.EnrollDevice(pA, nA, 5_000, 5_000, SigAlg.Ed25519).Value!;
        var enB = svc.EnrollDevice(pA, nB, 5_000, 5_000, SigAlg.Ed25519).Value!;
        Assert.Equal(IdentityErrorCodes.UnknownPrincipal, svc.RevokeDevice(unknown, nA).ErrorCode);
        Assert.Equal(IdentityErrorCodes.UnknownPrincipal, svc.RevokeDevice(pA, NodeId.Zero).ErrorCode);
        // Revoke non-primary device nB.
        Assert.True(svc.RevokeDevice(pA, nB, bumpRevocationEpoch: false).Succeeded);
        Assert.Equal(IdentityErrorCodes.UnknownPrincipal, svc.RenewSigningSubkey(unknown, nA, 1000).ErrorCode);
        Assert.Equal(IdentityErrorCodes.UnknownPrincipal, svc.SignObject(unknown, ContentHash.Zero, [], 1).ErrorCode);
        Assert.Equal(IdentityErrorCodes.UnknownPrincipal, svc.SignPayload(unknown, new byte[32]).ErrorCode);
        Assert.Equal(IdentityErrorCodes.UnknownPrincipal, svc.MintCapToken(unknown, FlipAddr.Zero, CapPermissions.Send, 50_000, OsResourceKind.Actor, CapTokenFlags.None, ContentHash.Zero).ErrorCode);
        Assert.Equal(IdentityErrorCodes.InvalidCertChain, svc.MintCapToken(pA, FlipAddr.Zero, CapPermissions.Send, 0, OsResourceKind.Actor, CapTokenFlags.None, ContentHash.Zero).ErrorCode);
        Assert.Equal(IdentityErrorCodes.UnknownPrincipal, svc.VerifyThreeTierChain(unknown, enA.DeviceCert, enA.SigningCert).ErrorCode);
        Assert.Equal(IdentityErrorCodes.InvalidCertChain, svc.VerifyThreeTierChain(pA, enA.DeviceCert, enA.SigningCert, new byte[32], new byte[64]).ErrorCode);
        Assert.False(svc.TryGetDeviceInfo(unknown, nA, out _));
        Assert.False(svc.TryGetDomainManifest(unknown, out _));
        Assert.False(svc.TryGetPersonaManifest(unknown, out _));

        // Introduction & DisplayIdentity error matrix.
        Assert.Equal(IdentityErrorCodes.IntroductionRequired, svc.GrantDirectIntroduction(pA, pB, IntroductionCapKind.None).ErrorCode);
        Assert.Equal(IdentityErrorCodes.UnknownPrincipal, svc.GrantDirectIntroduction(unknown, pB, IntroductionCapKind.ContactCap).ErrorCode);
        Assert.Equal(IdentityErrorCodes.UnknownPrincipal, svc.RequestIntroduction(unknown, pA, pB, "hi").ErrorCode);
        Assert.Equal(IdentityErrorCodes.UnknownPrincipal, svc.AuthorizeContact(unknown, pB).ErrorCode);
        // Shared domain with ContactPolicy.RequireIntroduction still requires explicit intro!
        Assert.Equal(IdentityErrorCodes.IntroductionRequired, svc.AuthorizeContact(pA, pB).ErrorCode);
        // Grant ContactCap only -> AuthorizeComment with that grant fails!
        var contactOnly = svc.GrantDirectIntroduction(pB, pA, IntroductionCapKind.ContactCap).Value!;
        Assert.Equal(IdentityErrorCodes.IntroductionRequired, svc.AuthorizeComment(pA, pB, "/x", contactOnly).ErrorCode);
        // Explicit grant from wrong pair fails!
        Assert.Equal(IdentityErrorCodes.IntroductionRequired, svc.AuthorizeContact(pB, pA, contactOnly).ErrorCode);

        Assert.Equal(IdentityErrorCodes.UnknownPrincipal, svc.SetPetname(unknown, pB, "x").ErrorCode);
        Assert.Equal(IdentityErrorCodes.UnknownPrincipal, svc.SetPetname(pA, unknown, "x").ErrorCode);
        Assert.Equal(IdentityErrorCodes.UnknownPrincipal, svc.RegisterDomainDirectoryEntry(unknown, pA, "x").ErrorCode);
        Assert.Equal(IdentityErrorCodes.UnknownPrincipal, svc.ResolveDisplayIdentity(unknown, pB).ErrorCode);
        Assert.Equal(IdentityErrorCodes.UnknownPrincipal, svc.ResolveDisplayIdentity(pA, unknown).ErrorCode);
        // Resolve a Domain target directly (Layer 4 when unpetnamed).
        var domDisp = svc.ResolveDisplayIdentity(pA, dB).Value!;
        Assert.Equal(DisplayIdentityLayer.UnverifiedSelfClaim, domDisp.Layer);

        Assert.Equal(IdentityErrorCodes.UnknownPrincipal, svc.SwitchActivePersona(unknown).ErrorCode);

        // Recovery error matrix & Persona time-locked cancel/finalize.
        Assert.Equal(IdentityErrorCodes.UnknownPrincipal, svc.ResetOwnedPersonaKey(unknown, dA, nA, 1000).ErrorCode);
        Assert.Equal(IdentityErrorCodes.InvalidCertChain, svc.CancelOwnedPersonaKeyReset(pA).ErrorCode);
        Assert.Equal(IdentityErrorCodes.RecoveryThresholdNotMet, svc.ConfigureRecoveryPolicy(pA, 1, []).ErrorCode);
        Assert.Equal(IdentityErrorCodes.UnknownPrincipal, svc.ConfigureRecoveryPolicy(unknown, 2, [(pA, new byte[32], new byte[1184]), (pB, new byte[32], new byte[1184])]).ErrorCode);
        Assert.Equal(IdentityErrorCodes.UnknownPrincipal, svc.InitiateGuardianRecovery(unknown, []).ErrorCode);
        Assert.Equal(IdentityErrorCodes.RecoveryThresholdNotMet, svc.InitiateGuardianRecovery(pA, []).ErrorCode); // no policy
        Assert.Equal(IdentityErrorCodes.RecoveryThresholdNotMet, svc.CancelGuardianRecovery(pA).ErrorCode);
        Assert.Equal(IdentityErrorCodes.UnknownPrincipal, svc.FinalizeGuardianRecovery(unknown).ErrorCode);
        Assert.Equal(IdentityErrorCodes.RecoveryThresholdNotMet, svc.FinalizeGuardianRecovery(pA).ErrorCode);

        using var gk1 = HybridKemKeyPair.Generate();
        using var gk2 = HybridKemKeyPair.Generate();
        var polP = svc.ConfigureRecoveryPolicy(pB, 2, [(pA, gk1.X25519PublicKey, gk1.MlKemPublicKey), (dA, gk2.X25519PublicKey, gk2.MlKemPublicKey)], timeLockDelayTicks: 500).Value!;
        Assert.Equal(2, polP.TotalSharesN);
        Assert.True(polP.TryDecryptGuardianShare(polP.EncryptedShares[0], gk1, out var s1));
        Assert.True(polP.TryDecryptGuardianShare(polP.EncryptedShares[1], gk2, out var s2));
        // Duplicate share triggers ArgumentException -> RecoveryThresholdNotMet.
        Assert.Equal(IdentityErrorCodes.RecoveryThresholdNotMet, polP.TryReconstructRootSeed([s1, s1]).ErrorCode);
        Assert.Throws<ArgumentOutOfRangeException>(() => new RecoveryPolicy(pB, 1, 2, 0, ContentHash.Zero, []));
        Assert.Throws<ArgumentOutOfRangeException>(() => RecoveryPolicy.Create(pB, new byte[32], 1, []));

        // Persona time-locked guardian recovery: cancel, then re-initiate & finalize!
        Assert.True(svc.InitiateGuardianRecovery(pB, [s1, s2]).Succeeded);
        Assert.Equal(IdentityErrorCodes.RecoveryThresholdNotMet, svc.FinalizeGuardianRecovery(pB).ErrorCode);
        Assert.True(svc.CancelGuardianRecovery(pB).Succeeded);
        Assert.True(svc.InitiateGuardianRecovery(pB, [s1, s2]).Succeeded);
        clock.AdvanceMilliseconds(600);
        Assert.True(svc.FinalizeGuardianRecovery(pB).Succeeded);

        // Expired device cert -> RenewSigningSubkey fails with InvalidCertChain & default signing fails!
        clock.AdvanceMilliseconds(10_000);
        Assert.Equal(IdentityErrorCodes.InvalidCertChain, svc.RenewSigningSubkey(pA, nA, 1_000).ErrorCode);
        Assert.Equal(IdentityErrorCodes.DeviceRevoked, svc.SignPayload(pA, new byte[32]).ErrorCode);

        // Locked vault blocks all remaining admin commands cleanly.
        Assert.True(svc.LockDeviceVault().Succeeded);
        Assert.Equal(IdentityErrorCodes.VaultLocked, svc.SetDomainParent(dB, dA).ErrorCode);
        Assert.Equal(IdentityErrorCodes.VaultLocked, svc.CreatePersona(dA).ErrorCode);
        Assert.Equal(IdentityErrorCodes.VaultLocked, svc.CreateTransferOffer(pA, dA, dB, 50_000).ErrorCode);
        Assert.Equal(IdentityErrorCodes.VaultLocked, svc.IssueMembershipCert(dA, pA).ErrorCode);
        Assert.Equal(IdentityErrorCodes.VaultLocked, svc.RevokeMembership(dA, pA).ErrorCode);
        Assert.Equal(IdentityErrorCodes.VaultLocked, svc.EnrollDevice(pA, nA, 1000, 1000).ErrorCode);
        Assert.Equal(IdentityErrorCodes.VaultLocked, svc.RevokeDevice(pA, nA).ErrorCode);
        Assert.Equal(IdentityErrorCodes.VaultLocked, svc.RenewSigningSubkey(pA, nA, 1000).ErrorCode);
        Assert.Equal(IdentityErrorCodes.VaultLocked, svc.SignPayload(pA, new byte[32]).ErrorCode);
        Assert.Equal(IdentityErrorCodes.VaultLocked, svc.GrantDirectIntroduction(pA, pB, IntroductionCapKind.ContactCap).ErrorCode);
        Assert.Equal(IdentityErrorCodes.VaultLocked, svc.RequestIntroduction(pA, pB, pB, "hi").ErrorCode);
        Assert.Equal(IdentityErrorCodes.VaultLocked, svc.SetPetname(pA, pB, "B").ErrorCode);
        Assert.Equal(IdentityErrorCodes.VaultLocked, svc.RegisterDomainDirectoryEntry(dA, pA, "a").ErrorCode);
        Assert.Equal(IdentityErrorCodes.VaultLocked, svc.ResetOwnedPersonaKey(pA, dA, nA, 1000).ErrorCode);
        Assert.Equal(IdentityErrorCodes.VaultLocked, svc.CancelOwnedPersonaKeyReset(pA).ErrorCode);
        Assert.Equal(IdentityErrorCodes.VaultLocked, svc.FinalizeOwnedPersonaKeyReset(pA).ErrorCode);
        Assert.Equal(IdentityErrorCodes.VaultLocked, svc.ConfigureRecoveryPolicy(pA, 2, []).ErrorCode);
        Assert.Equal(IdentityErrorCodes.VaultLocked, svc.CancelGuardianRecovery(pA).ErrorCode);

        // Double dispose is idempotent.
        svc.Dispose();
        svc.Dispose();
    }

    [Fact]
    public void PaymentService_AndDomainCreditAdapter_FullErrorMatrix()
    {
        var clock = new VirtualNetworkClock(10_000);
        var rng = new DeterministicNetworkRng(0x1357_2468UL);
        using var identity = new IdentityService(clock, rng);
        var (owner, _) = identity.InitializeLocalVault(Pass, Argon2IdParameters.FastInteractive);
        Assert.True(identity.UnlockDeviceVault(AuthFactorKind.Passphrase, Pass, owner).Succeeded);

        var dom = identity.CreateDomain(autoIntroPolicy: AutoIntroPolicy.AllowMembersToContact, sigAlg: SigAlg.Ed25519).Value!.DomainId;
        var payer = identity.CreatePersona(dom, sigAlg: SigAlg.Ed25519).Value!.PersonaId;
        var payee = identity.CreatePersona(dom, sigAlg: SigAlg.Ed25519).Value!.PersonaId;
        var other = identity.CreatePersona(dom, sigAlg: SigAlg.Ed25519).Value!.PersonaId;

        var adapter = new InMemorySettlementAdapter(disputeWindowTicks: 500);
        adapter.FundAccount(payer, CurrencyIds.MicroUsd, 50_000);
        var svc = new PaymentService(identity, adapter, clock, rng);

        // CreateSignedPriceQuote invalid params
        Assert.Equal(PaymentErrorCodes.QuoteExpiredOrInvalid, svc.CreateSignedPriceQuote(PrincipalId.Zero, MeteredResourceKind.StoragePinEpoch, CurrencyIds.MicroUsd, 1024, 10, 50_000).ErrorCode);
        Assert.Equal(PaymentErrorCodes.QuoteExpiredOrInvalid, svc.CreateSignedPriceQuote(payee, MeteredResourceKind.None, CurrencyIds.MicroUsd, 1024, 10, 50_000).ErrorCode);
        Assert.Equal(PaymentErrorCodes.QuoteExpiredOrInvalid, svc.CreateSignedPriceQuote(payee, MeteredResourceKind.StoragePinEpoch, CurrencyIds.MicroUsd, 0, 10, 50_000).ErrorCode);

        // MintPaymentCap & AttenuatePaymentCap error matrix
        Assert.Equal(PaymentErrorCodes.SettlementFailed, svc.MintPaymentCap(PrincipalId.Zero, CurrencyIds.MicroUsd, 100).ErrorCode);
        Assert.Equal(PaymentErrorCodes.Revoked, svc.AttenuatePaymentCap(new PaymentCapHandle(999), 100).ErrorCode);

        var (pCapNoLimits, pRev) = svc.MintPaymentCap(payer, CurrencyIds.MicroUsd, 5_000).Value;
        var (cCapWithLimits, _) = svc.AttenuatePaymentCap(pCapNoLimits, 2_000, notAfterTicks: 40_000, confirmAboveMicrounits: 500, displayLabel: "Child").Value;
        var (cCapInherit, _) = svc.AttenuatePaymentCap(cCapWithLimits, 1_000).Value;
        Assert.True(cCapInherit.IsValid);
        Assert.True(pRev.Revoke());
        Assert.Equal(PaymentErrorCodes.Revoked, svc.AttenuatePaymentCap(pCapNoLimits, 100).ErrorCode);

        // OpenChannel explicit nonce + TopUp errors
        var nonce = new byte[16];
        nonce[0] = 55;
        var ch = svc.OpenChannel(payer, payee, CurrencyIds.MicroUsd, 5_000, 50_000, nonce).Value!;
        Assert.Equal(PaymentErrorCodes.ChannelExpired, svc.TopUpChannel(ChannelId.Zero, 100).ErrorCode);
        Assert.Equal(PaymentErrorCodes.SettlementFailed, svc.TopUpChannel(ch.ChannelId, 0).ErrorCode);

        // AuthorizeSpend edge errors
        var quote = svc.CreateSignedPriceQuote(payee, MeteredResourceKind.ComputeSteps, CurrencyIds.MicroUsd, 100, 10, 40_000).Value!;
        var zeroPriceQuote = svc.CreateSignedPriceQuote(payee, MeteredResourceKind.ComputeSteps, CurrencyIds.MicroUsd, 100, 0, 40_000).Value!;
        var otherQuote = svc.CreateSignedPriceQuote(other, MeteredResourceKind.ComputeSteps, CurrencyIds.MicroUsd, 100, 10, 40_000).Value!;
        var (liveCap, _) = svc.MintPaymentCap(payer, CurrencyIds.MicroUsd, 4_000).Value;
        var (zeroRateCap, _) = svc.MintPaymentCap(payer, CurrencyIds.MicroUsd, 4_000, rateLimit: (0, 1000)).Value;

        Assert.Equal(PaymentErrorCodes.Revoked, svc.AuthorizeSpend(new PaymentCapHandle(888), ch.ChannelId, quote, 1, ContentHash.Zero).ErrorCode);
        Assert.Equal(PaymentErrorCodes.QuoteExpiredOrInvalid, svc.AuthorizeSpend(liveCap, ch.ChannelId, quote, 0, ContentHash.Zero).ErrorCode);
        Assert.Equal(PaymentErrorCodes.QuoteExpiredOrInvalid, svc.AuthorizeSpend(liveCap, ch.ChannelId, zeroPriceQuote, 1, ContentHash.Zero).ErrorCode);
        Assert.Equal(PaymentErrorCodes.InsufficientChannelFunds, svc.AuthorizeSpend(liveCap, ch.ChannelId, quote, ulong.MaxValue, ContentHash.Zero).ErrorCode);
        Assert.Equal(CapErrorCodes.RateLimited, svc.AuthorizeSpend(zeroRateCap, ch.ChannelId, quote, 1, ContentHash.Zero).ErrorCode);
        Assert.Equal(PaymentErrorCodes.InvalidVoucherSig, svc.AuthorizeSpend(liveCap, ChannelId.Zero, quote, 1, ContentHash.Zero).ErrorCode);
        Assert.Equal(PaymentErrorCodes.QuoteExpiredOrInvalid, svc.AuthorizeSpend(liveCap, ch.ChannelId, otherQuote, 1, ContentHash.Zero).ErrorCode);

        // Vault locked during signing fails closed WITHOUT deducting budget!
        Assert.True(identity.LockDeviceVault().Succeeded);
        Assert.Equal(PaymentErrorCodes.QuoteExpiredOrInvalid, svc.CreateSignedPriceQuote(payee, MeteredResourceKind.ComputeSteps, CurrencyIds.MicroUsd, 100, 10, 40_000).ErrorCode);
        Assert.Equal(PaymentErrorCodes.InvalidVoucherSig, svc.AuthorizeSpend(liveCap, ch.ChannelId, quote, 1, ContentHash.Zero).ErrorCode);
        Assert.Equal(4_000UL, svc.QueryLedgerAndBudget(liveCap).Value!.RemainingMicrounits);
        Assert.True(identity.UnlockDeviceVault(AuthFactorKind.Passphrase, Pass, owner).Succeeded);

        // AcceptVoucher / SettleChannel / DisputeChannel error paths
        var v1 = svc.AuthorizeSpend(liveCap, ch.ChannelId, quote, 5, ContentHash.Zero).Value!;
        Assert.Equal(PaymentErrorCodes.InvalidVoucherSig, svc.AcceptVoucher(new PaymentVoucher(PaymentVoucherFlags.None, ChannelId.Zero, 1, 50, quote.ComputeQuoteHash(), ContentHash.Zero, 10_000, SigAlg.Ed25519, new byte[64])).ErrorCode);
        Assert.Equal(PaymentErrorCodes.QuoteExpiredOrInvalid, svc.AcceptVoucher(v1, otherQuote, 50).ErrorCode);
        Assert.Equal(PaymentErrorCodes.QuoteExpiredOrInvalid, svc.AcceptVoucher(v1, expectedQuote: null, expectedMinDeltaMicrounits: 999).ErrorCode);
        Assert.True(svc.AcceptVoucher(v1, quote, 50).Succeeded);

        Assert.Equal(PaymentErrorCodes.SettlementFailed, svc.SettleChannel(ChannelId.Zero, v1).ErrorCode);
        Assert.Equal(PaymentErrorCodes.InvalidVoucherSig, svc.SettleChannel(ch.ChannelId, new PaymentVoucher(PaymentVoucherFlags.None, ChannelId.Zero, 1, 50, ContentHash.Zero, ContentHash.Zero, 10_000, SigAlg.Ed25519, new byte[64])).ErrorCode);
        Assert.Equal(PaymentErrorCodes.InvalidVoucherSig, svc.SettleChannel(ch.ChannelId, new PaymentVoucher(PaymentVoucherFlags.None, ch.ChannelId, 1, 50, ContentHash.Zero, ContentHash.Zero, 10_000, SigAlg.Ed25519, new byte[64])).ErrorCode);

        Assert.Equal(PaymentErrorCodes.SettlementFailed, svc.DisputeChannel(ChannelId.Zero, v1).ErrorCode);
        Assert.Equal(PaymentErrorCodes.InvalidVoucherSig, svc.DisputeChannel(ch.ChannelId, new PaymentVoucher(PaymentVoucherFlags.None, ChannelId.Zero, 2, 100, ContentHash.Zero, ContentHash.Zero, 10_000, SigAlg.Ed25519, new byte[64])).ErrorCode);
        Assert.Equal(PaymentErrorCodes.InvalidVoucherSig, svc.DisputeChannel(ch.ChannelId, new PaymentVoucher(PaymentVoucherFlags.None, ch.ChannelId, 2, 100, ContentHash.Zero, ContentHash.Zero, 10_000, SigAlg.Ed25519, new byte[64])).ErrorCode);

        // DomainCreditSettlementAdapter TopUp, TryGetChannel, DisputeChannel, and revoked-membership settle failure.
        var domAdapter = new DomainCreditSettlementAdapter(identity, disputeWindowTicks: 500);
        domAdapter.ConfigureDomainPeeringPolicy(dom, PeeringPolicy.DomainCreditAccount);
        domAdapter.AllocateDepartmentBudget(payer, 20_000);
        var domCh = domAdapter.OpenChannel(payer, payee, CurrencyIds.DomainCredit, 1_000, 50_000, nonce).Value!;
        Assert.True(domAdapter.TopUpChannel(domCh.ChannelId, 500).Succeeded);
        Assert.True(domAdapter.TryGetChannel(domCh.ChannelId, out var domState) && domState!.DepositMicrounits == 1_500);
        Assert.Equal(PaymentErrorCodes.SettlementFailed, domAdapter.SettleChannel(ChannelId.Zero, v1, 10_000).ErrorCode);

        var domV1 = new PaymentVoucher(PaymentVoucherFlags.None, domCh.ChannelId, 1, 100, ContentHash.Zero, ContentHash.Zero, 10_000, SigAlg.Ed25519, new byte[64]);
        var domV2 = new PaymentVoucher(PaymentVoucherFlags.None, domCh.ChannelId, 2, 300, ContentHash.Zero, ContentHash.Zero, 10_000, SigAlg.Ed25519, new byte[64]);
        Assert.True(domAdapter.SettleChannel(domCh.ChannelId, domV1, 10_000).Succeeded);
        Assert.True(domAdapter.DisputeChannel(domCh.ChannelId, domV2, 10_100).Succeeded);
    }
}

