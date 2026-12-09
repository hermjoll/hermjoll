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

/// <summary>
/// Dedicated regression suite permanently locking all 10 security, cryptographic, and accounting
/// defects identified in the Pass-1 independent audit of R4-04.
/// </summary>
public sealed class AuditRegressionTests
{
    private static readonly byte[] PassA = "audit-user-a-passphrase"u8.ToArray();
    private static readonly byte[] PassB = "audit-user-b-passphrase"u8.ToArray();

    private static NodeId MakeNodeId(byte seed)
    {
        Span<byte> raw = stackalloc byte[32];
        for (var i = 0; i < raw.Length; i++)
        {
            raw[i] = (byte)(seed + (i * 11));
        }

        return NodeId.FromBytes(raw);
    }

    [Fact]
    public void Defect1_MultiUserVaultIsolation_BlocksCrossVaultPrivilegedOpcodesAndAllowsCrossVaultTwoPartyTransfer()
    {
        var clock = new VirtualNetworkClock(10_000);
        using var svc = new IdentityService(clock, new DeterministicNetworkRng(101));
        var (ownerA, _) = svc.InitializeLocalVault(PassA, Argon2IdParameters.FastInteractive);
        var (ownerB, _) = svc.InitializeLocalVault(PassB, Argon2IdParameters.FastInteractive);

        Assert.True(svc.UnlockDeviceVault(AuthFactorKind.Passphrase, PassA, ownerA).Succeeded);
        Assert.True(svc.UnlockDeviceVault(AuthFactorKind.Passphrase, PassB, ownerB).Succeeded);

        var domA = svc.CreateDomain(sigAlg: SigAlg.Ed25519, vaultOwner: ownerA).Value!.DomainId;
        var domB = svc.CreateDomain(autoIntroPolicy: AutoIntroPolicy.AllowMembersToContact, sigAlg: SigAlg.Ed25519, vaultOwner: ownerB).Value!.DomainId;
        var personaA = svc.CreatePersona(domA, sigAlg: SigAlg.Ed25519, vaultOwner: ownerA).Value!.PersonaId;
        var personaB = svc.CreatePersona(domB, sigAlg: SigAlg.Ed25519, vaultOwner: ownerB).Value!.PersonaId;
        var personaB2 = svc.CreatePersona(domB, sigAlg: SigAlg.Ed25519, vaultOwner: ownerB).Value!.PersonaId;
        var nodeB = MakeNodeId(1);
        Assert.True(svc.EnrollDevice(personaB, nodeB, 50_000, 50_000, SigAlg.Ed25519, vaultOwner: ownerB).Succeeded);

        // Prepare a valid vouch from personaB introducing personaA to personaB2 for AcceptIntroduction / DeclineIntroduction cross-vault tests.
        Assert.True(svc.GrantDirectIntroduction(personaB, personaA, IntroductionCapKind.ContactCap, vaultOwner: ownerB).Succeeded);
        var req = svc.RequestIntroduction(personaA, personaB, personaB2, "hi", vaultOwner: ownerA).Value!;
        var vouch = svc.VouchIntroduction(req, "vouch", vaultOwner: ownerB).Value!;

        // Lock User B while User A remains unlocked!
        Assert.True(svc.LockDeviceVault(ownerB).Succeeded);

        // Unlocked User A MUST NOT be able to sign, mutate, or administer User B's domains or personas!
        Assert.Equal(IdentityErrorCodes.VaultLocked, svc.CreateDomain(parentDomainId: domB, sigAlg: SigAlg.Ed25519, vaultOwner: ownerA).ErrorCode);
        Assert.Equal(IdentityErrorCodes.VaultLocked, svc.SetDomainParent(domB, domA, vaultOwner: ownerA).ErrorCode);
        Assert.Equal(IdentityErrorCodes.VaultLocked, svc.SetDomainParent(domA, domB, vaultOwner: ownerA).ErrorCode);
        Assert.Equal(IdentityErrorCodes.VaultLocked, svc.CreatePersona(domB, sigAlg: SigAlg.Ed25519, vaultOwner: ownerA).ErrorCode);
        Assert.Equal(IdentityErrorCodes.VaultLocked, svc.CreateTransferOffer(personaB, domB, domA, 50_000, vaultOwner: ownerA).ErrorCode);
        Assert.Equal(IdentityErrorCodes.VaultLocked, svc.IssueMembershipCert(domB, personaA, vaultOwner: ownerA).ErrorCode);
        Assert.Equal(IdentityErrorCodes.VaultLocked, svc.RevokeMembership(domB, personaA, vaultOwner: ownerA).ErrorCode);
        Assert.Equal(IdentityErrorCodes.VaultLocked, svc.EnrollDevice(personaB, MakeNodeId(2), 50_000, 50_000, SigAlg.Ed25519, vaultOwner: ownerA).ErrorCode);
        Assert.Equal(IdentityErrorCodes.VaultLocked, svc.RevokeDevice(personaB, nodeB, vaultOwner: ownerA).ErrorCode);
        Assert.Equal(IdentityErrorCodes.VaultLocked, svc.RenewSigningSubkey(personaB, nodeB, 10_000, vaultOwner: ownerA).ErrorCode);
        Assert.Equal(IdentityErrorCodes.VaultLocked, svc.SignObject(personaB, ContentHash.Zero, [], 1, vaultOwner: ownerA).ErrorCode);
        Assert.Equal(IdentityErrorCodes.VaultLocked, svc.SignPayload(personaB, new byte[32], vaultOwner: ownerA).ErrorCode);
        Assert.Equal(IdentityErrorCodes.VaultLocked, svc.SignPayload(domB, new byte[32], vaultOwner: ownerA).ErrorCode);
        Assert.Equal(IdentityErrorCodes.VaultLocked, svc.MintCapToken(personaB, FlipAddr.Zero, CapPermissions.Send, 50_000, OsResourceKind.Actor, CapTokenFlags.None, ContentHash.Zero, vaultOwner: ownerA).ErrorCode);
        Assert.Equal(IdentityErrorCodes.VaultLocked, svc.GrantDirectIntroduction(personaB, personaA, IntroductionCapKind.ContactCap, vaultOwner: ownerA).ErrorCode);
        Assert.Equal(IdentityErrorCodes.VaultLocked, svc.RequestIntroduction(personaB, personaA, personaA, "spoof", vaultOwner: ownerA).ErrorCode);
        Assert.Equal(IdentityErrorCodes.VaultLocked, svc.VouchIntroduction(req, "spoof", vaultOwner: ownerA).ErrorCode);
        Assert.Equal(IdentityErrorCodes.VaultLocked, svc.AcceptIntroduction(vouch, vaultOwner: ownerA).ErrorCode);
        Assert.Equal(IdentityErrorCodes.VaultLocked, svc.DeclineIntroduction(vouch, vaultOwner: ownerA).ErrorCode);
        Assert.Equal(IdentityErrorCodes.VaultLocked, svc.SetPetname(personaB, personaA, "Spoof", vaultOwner: ownerA).ErrorCode);
        Assert.Equal(IdentityErrorCodes.VaultLocked, svc.RegisterDomainDirectoryEntry(domB, personaA, "spoof", vaultOwner: ownerA).ErrorCode);
        Assert.Equal(IdentityErrorCodes.VaultLocked, svc.SetSelfClaimName(personaB, "SpoofedName", vaultOwner: ownerA).ErrorCode);
        Assert.Equal(IdentityErrorCodes.VaultLocked, svc.ResetOwnedPersonaKey(personaB, domB, MakeNodeId(3), 50_000, vaultOwner: ownerA).ErrorCode);
        Assert.Equal(IdentityErrorCodes.VaultLocked, svc.CancelOwnedPersonaKeyReset(personaB, vaultOwner: ownerA).ErrorCode);
        Assert.Equal(IdentityErrorCodes.VaultLocked, svc.FinalizeOwnedPersonaKeyReset(personaB, vaultOwner: ownerA).ErrorCode);
        Assert.Equal(IdentityErrorCodes.VaultLocked, svc.ConfigureRecoveryPolicy(domB, 2, [(personaA, new byte[32], new byte[1184]), (personaB, new byte[32], new byte[1184])], vaultOwner: ownerA).ErrorCode);
        Assert.Equal(IdentityErrorCodes.VaultLocked, svc.ConfigureRecoveryPolicy(personaB, 2, [(personaA, new byte[32], new byte[1184]), (personaB, new byte[32], new byte[1184])], vaultOwner: ownerA).ErrorCode);
        Assert.Equal(IdentityErrorCodes.VaultLocked, svc.CancelGuardianRecovery(domB, vaultOwner: ownerA).ErrorCode);
        Assert.Equal(IdentityErrorCodes.VaultLocked, svc.CancelGuardianRecovery(personaB, vaultOwner: ownerA).ErrorCode);

        // Cross-vault two-party ownership transfer: B unlocks to offer, A accepts & applies, and personaB's VaultOwner transitions to ownerA!
        Assert.True(svc.UnlockDeviceVault(AuthFactorKind.Passphrase, PassB, ownerB).Succeeded);
        var offer = svc.CreateTransferOffer(personaB, domB, domA, 50_000, vaultOwner: ownerB).Value!;
        Assert.Equal(IdentityErrorCodes.VaultLocked, svc.AcceptTransferOffer(offer, rotatePersonaRootKey: true, vaultOwner: ownerB).ErrorCode);
        var cert = svc.AcceptTransferOffer(offer, rotatePersonaRootKey: true, vaultOwner: ownerA).Value!;
        Assert.True(svc.ApplyOwnershipTransfer(cert, vaultOwner: ownerA).Succeeded);

        // Now ownerA owns personaB and can switch into it, while ownerB can no longer sign as personaB!
        Assert.True(svc.SwitchActivePersona(personaB, vaultOwner: ownerA).Succeeded);
        Assert.Equal(IdentityErrorCodes.VaultLocked, svc.SignPayload(personaB, new byte[32], vaultOwner: ownerB).ErrorCode);
    }

    [Fact]
    public void Defect2_IntroductionGrantForgery_RevocationEpochEnforcement_AndSymmetricAutoIntroMembershipCut()
    {
        var clock = new VirtualNetworkClock(10_000);
        using var svc = new IdentityService(clock, new DeterministicNetworkRng(202));
        var (owner, _) = svc.InitializeLocalVault(PassA, Argon2IdParameters.FastInteractive);
        Assert.True(svc.UnlockDeviceVault(AuthFactorKind.Passphrase, PassA, owner).Succeeded);

        var dom = svc.CreateDomain(autoIntroPolicy: AutoIntroPolicy.Deny, sigAlg: SigAlg.Ed25519).Value!.DomainId;
        var sharedDom = svc.CreateDomain(autoIntroPolicy: AutoIntroPolicy.AllowMembersToContactAndComment, sigAlg: SigAlg.Ed25519).Value!.DomainId;
        var alice = svc.CreatePersona(dom, ContactPolicy.AllowDirectAndSharedDomain, SigAlg.Ed25519).Value!.PersonaId;
        var bob = svc.CreatePersona(dom, ContactPolicy.AllowDirectAndSharedDomain, SigAlg.Ed25519).Value!.PersonaId;
        var charlie = svc.CreatePersona(dom, ContactPolicy.AllowDirectAndSharedDomain, SigAlg.Ed25519).Value!.PersonaId;

        // Alice grants Bob ContactCap ONLY.
        var realGrant = svc.GrantDirectIntroduction(alice, bob, IntroductionCapKind.ContactCap, namespacePrefix: "/pub/").Value!;

        // Forgery attempt 1: Charlie copies realGrant's GrantId & Token, rewriting Grantor/Recipient/GrantedCaps!
        var forgedForCharlie = realGrant with { RecipientId = charlie, GrantedCaps = IntroductionCapKind.Both };
        Assert.Equal(IdentityErrorCodes.IntroductionRequired, svc.AuthorizeContact(charlie, alice, forgedForCharlie).ErrorCode);

        // Forgery attempt 2: Bob escalates ContactCap -> CommentCap on his own copy of realGrant!
        var escalatedBob = realGrant with { GrantedCaps = IntroductionCapKind.Both };
        Assert.Equal(IdentityErrorCodes.IntroductionRequired, svc.AuthorizeComment(bob, alice, "/pub/post", escalatedBob).ErrorCode);

        // RevocationEpoch enforcement: revoking a device bumps Alice's RevocationEpoch -> old grant MUST be rejected!
        var dev = MakeNodeId(20);
        Assert.True(svc.EnrollDevice(alice, dev, 50_000, 50_000, SigAlg.Ed25519).Succeeded);
        Assert.True(svc.AuthorizeContact(bob, alice, realGrant).Succeeded);
        Assert.True(svc.RevokeDevice(alice, dev, bumpRevocationEpoch: true).Succeeded);
        Assert.Equal(IdentityErrorCodes.IntroductionRequired, svc.AuthorizeContact(bob, alice, realGrant).ErrorCode);

        // Shared-Domain auto-intro: revoking RECIPIENT's membership OR expiring MembershipCert MUST cut auto-intro!
        Assert.True(svc.IssueMembershipCert(sharedDom, alice, notAfterTicks: 20_000).Succeeded);
        Assert.True(svc.IssueMembershipCert(sharedDom, charlie, notAfterTicks: 20_000).Succeeded);
        Assert.True(svc.AuthorizeContact(alice, charlie).Succeeded);

        // Revoking charlie (the recipient!) cuts the auto-minted membrane immediately.
        Assert.True(svc.RevokeMembership(sharedDom, charlie).Succeeded);
        Assert.Equal(IdentityErrorCodes.IntroductionRequired, svc.AuthorizeContact(alice, charlie).ErrorCode);

        // Re-issue with expiry 20_000, auto-mint again, then advance clock past 20_000 -> auto-minted grant expires!
        Assert.True(svc.IssueMembershipCert(sharedDom, charlie, notAfterTicks: 20_000).Succeeded);
        Assert.True(svc.AuthorizeContact(alice, charlie).Succeeded);
        clock.AdvanceMilliseconds(15_000); // now 25_000 > 20_000
        Assert.Equal(IdentityErrorCodes.IntroductionRequired, svc.AuthorizeContact(alice, charlie).ErrorCode);
    }

    [Fact]
    public void Defect3_SettlementEscrowPreventsPayerFromDefeatingDispute_AndDomainCreditDisputeUpdatesDepartmentTotals()
    {
        var clock = new VirtualNetworkClock(10_000);
        using var identity = new IdentityService(clock, new DeterministicNetworkRng(303));
        var (owner, _) = identity.InitializeLocalVault(PassA, Argon2IdParameters.FastInteractive);
        Assert.True(identity.UnlockDeviceVault(AuthFactorKind.Passphrase, PassA, owner).Succeeded);

        var dom = identity.CreateDomain(autoIntroPolicy: AutoIntroPolicy.AllowMembersToContact, sigAlg: SigAlg.Ed25519).Value!.DomainId;
        var payer = identity.CreatePersona(dom, sigAlg: SigAlg.Ed25519).Value!.PersonaId;
        var payee = identity.CreatePersona(dom, sigAlg: SigAlg.Ed25519).Value!.PersonaId;
        var accomplice = identity.CreatePersona(dom, sigAlg: SigAlg.Ed25519).Value!.PersonaId;

        const ulong initialFunds = 10_000;
        var adapter = new InMemorySettlementAdapter(disputeWindowTicks: 5_000, staleCloseSlashMicrounits: 200);
        Assert.True(adapter.FundAccount(payer, CurrencyIds.MicroUsd, initialFunds).Succeeded);
        var payments = new PaymentService(identity, adapter, clock);

        var quote = payments.CreateSignedPriceQuote(payee, MeteredResourceKind.StoragePinEpoch, CurrencyIds.MicroUsd, 4096, 1_000, 100_000).Value!;
        var ch = payments.OpenChannel(payer, payee, CurrencyIds.MicroUsd, depositMicrounits: 10_000, expiryTicks: 100_000).Value!;
        var (cap, _) = payments.MintPaymentCap(payer, CurrencyIds.MicroUsd, 10_000).Value;

        var v1 = payments.AuthorizeSpend(cap, ch.ChannelId, quote, 1, ContentHash.ComputeSha256("1"u8)).Value!;
        var v2 = payments.AuthorizeSpend(cap, ch.ChannelId, quote, 5, ContentHash.ComputeSha256("2"u8)).Value!;

        // Payer attempts stale close with v1 (1_000); remaining 9_000 MUST stay escrowed (available == 0)!
        var settle = payments.SettleChannel(ch.ChannelId, v1).Value!;
        Assert.Equal(0UL, settle.RefundedToPayerMicrounits);
        Assert.Equal(0UL, adapter.GetAvailableBalance(payer, CurrencyIds.MicroUsd));
        Assert.Equal(9_000UL, adapter.GetConservationSnapshot(CurrencyIds.MicroUsd).TotalChannelLockedMicrounits);
        Assert.Equal(initialFunds, adapter.GetConservationSnapshot(CurrencyIds.MicroUsd).GrandTotalMicrounits);

        // Payer CANNOT lock the escrowed 9_000 into an accomplice channel to defeat DisputeChannel!
        Assert.Equal(PaymentErrorCodes.InsufficientChannelFunds, payments.OpenChannel(payer, accomplice, CurrencyIds.MicroUsd, 5_000, 100_000).ErrorCode);

        // FinalizeChannel before dispute window ends fails closed!
        Assert.Equal(PaymentErrorCodes.ChannelExpired, adapter.FinalizeChannel(ch.ChannelId, clock.NowTicks + 1_000).ErrorCode);

        // Dispute with same cumulative amount (<= SettledMicrounits) MUST fail with VoucherReplay!
        var fakeSameCumDigest = PaymentVoucher.ComputeSigningDigest(PaymentVoucherFlags.None, ch.ChannelId, seq: 3, cumulativeMicrounits: 1_000, quote.ComputeQuoteHash(), ContentHash.Zero, clock.NowTicks);
        var fakeSameCumSig = identity.SignPayload(payer, fakeSameCumDigest).Value!;
        var sameCumVoucher = new PaymentVoucher(PaymentVoucherFlags.None, ch.ChannelId, 3, 1_000, quote.ComputeQuoteHash(), ContentHash.Zero, clock.NowTicks, fakeSameCumSig.SigAlg, fakeSameCumSig.Signature);
        Assert.Equal(PaymentErrorCodes.VoucherReplay, payments.DisputeChannel(ch.ChannelId, sameCumVoucher).ErrorCode);

        // Valid DisputeChannel with v2 (6_000) succeeds directly from escrow + slash (200) and conserves exact initialFunds!
        var dispute = payments.DisputeChannel(ch.ChannelId, v2).Value!;
        Assert.True(dispute.WasDisputeResolution);
        Assert.Equal(6_000UL, dispute.SettledMicrounits);
        Assert.Equal(200UL, dispute.SlashPenaltyMicrounits);
        Assert.Equal(3_800UL, dispute.RefundedToPayerMicrounits);
        Assert.Equal(6_200UL, adapter.GetSettledBalance(payee, CurrencyIds.MicroUsd));
        Assert.Equal(3_800UL, adapter.GetAvailableBalance(payer, CurrencyIds.MicroUsd));
        Assert.Equal(initialFunds, adapter.GetConservationSnapshot(CurrencyIds.MicroUsd).GrandTotalMicrounits);

        // Overflow guard on nowTicks + disputeWindowTicks returns SettlementFailed cleanly (no OverflowException).
        var overflowAdapter = new InMemorySettlementAdapter(disputeWindowTicks: 100);
        Assert.True(overflowAdapter.FundAccount(payer, CurrencyIds.MicroUsd, 1_000).Succeeded);
        var ch2 = overflowAdapter.OpenChannel(payer, payee, CurrencyIds.MicroUsd, 1_000, ulong.MaxValue, new byte[16]).Value!;
        var vOverflow = new PaymentVoucher(PaymentVoucherFlags.None, ch2.ChannelId, 1, 100, ContentHash.Zero, ContentHash.Zero, 10, SigAlg.Ed25519, new byte[64]);
        Assert.Equal(PaymentErrorCodes.SettlementFailed, overflowAdapter.SettleChannel(ch2.ChannelId, vOverflow, ulong.MaxValue - 10).ErrorCode);

        // DomainCreditSettlementAdapter.DisputeChannel updates departmental settled totals!
        var domAdapter = new DomainCreditSettlementAdapter(identity, disputeWindowTicks: 5_000);
        domAdapter.ConfigureDomainPeeringPolicy(dom, PeeringPolicy.DomainCreditAccount);
        Assert.True(domAdapter.AllocateDepartmentBudget(payer, 10_000).Succeeded);
        var domPay = new PaymentService(identity, domAdapter, clock);
        var domQuote = domPay.CreateSignedPriceQuote(payee, MeteredResourceKind.ComputeSteps, CurrencyIds.DomainCredit, 100, 100, 100_000).Value!;
        var domCh = domPay.OpenChannel(payer, payee, CurrencyIds.DomainCredit, 5_000, 100_000).Value!;
        var (domCap, _) = domPay.MintPaymentCap(payer, CurrencyIds.DomainCredit, 5_000).Value;
        var dv1 = domPay.AuthorizeSpend(domCap, domCh.ChannelId, domQuote, 2, ContentHash.Zero).Value!;
        var dv2 = domPay.AuthorizeSpend(domCap, domCh.ChannelId, domQuote, 5, ContentHash.Zero).Value!;
        Assert.True(domPay.SettleChannel(domCh.ChannelId, dv1).Succeeded);
        Assert.Equal(200UL, domAdapter.GetDepartmentSettledTotal(dom));
        Assert.True(domPay.DisputeChannel(domCh.ChannelId, dv2).Succeeded);
        Assert.Equal(700UL, domAdapter.GetDepartmentSettledTotal(dom));
    }

    [Fact]
    public void Defect4_PrincipalIdBinding_RevokedDeviceNodeRemoval_PostRotationRevocation_AndDeviceFallback()
    {
        var clock = new VirtualNetworkClock(10_000);
        using var svc = new IdentityService(clock, new DeterministicNetworkRng(404));
        var (owner, _) = svc.InitializeLocalVault(PassA, Argon2IdParameters.FastInteractive);
        Assert.True(svc.UnlockDeviceVault(AuthFactorKind.Passphrase, PassA, owner).Succeeded);

        var dom = svc.CreateDomain(autoIntroPolicy: AutoIntroPolicy.AllowMembersToContact, sigAlg: SigAlg.Ed25519).Value!.DomainId;
        var alice = svc.CreatePersona(dom, sigAlg: SigAlg.Ed25519).Value!.PersonaId;
        var bob = svc.CreatePersona(dom, sigAlg: SigAlg.Ed25519).Value!.PersonaId;

        var nodeA1 = MakeNodeId(41);
        var nodeA2 = MakeNodeId(42);
        var devA1 = svc.EnrollDevice(alice, nodeA1, deviceLeaseTicks: 1_000, signingSubkeyLeaseTicks: 1_000, SigAlg.Ed25519).Value!;
        var devA2 = svc.EnrollDevice(alice, nodeA2, deviceLeaseTicks: 50_000, signingSubkeyLeaseTicks: 50_000, SigAlg.Ed25519).Value!;

        // VerifyThreeTierChain MUST reject Alice's device cert when presented for Bob!
        Assert.Equal(IdentityErrorCodes.InvalidCertChain, svc.VerifyThreeTierChain(bob, devA1.DeviceCert, devA1.SigningCert).ErrorCode);

        // When primary device A1 expires, ResolveActiveSigningKeyLocked falls back to valid device A2!
        clock.AdvanceMilliseconds(2_000);
        var fallbackSigned = svc.SignPayload(alice, new byte[32]);
        Assert.True(fallbackSigned.Succeeded);
        Assert.Equal(nodeA2, fallbackSigned.Value!.DeviceCert!.DeviceNodeId);

        // Revoking device A2 immediately removes nodeA2 from TryGetPrincipalByDeviceNodeId (blocking FreeWithinDomain peering!).
        Assert.True(svc.TryGetPrincipalByDeviceNodeId(nodeA2, out var found) && found == alice);
        Assert.True(svc.RevokeDevice(alice, nodeA2).Succeeded);
        Assert.False(svc.TryGetPrincipalByDeviceNodeId(nodeA2, out _));
    }

    [Fact]
    public void Defect5_RenewSigningSubkeyPreservesValidityOfUnsettledVouchersWhileRevokeDeviceInvalidatesThem()
    {
        var clock = new VirtualNetworkClock(10_000);
        using var identity = new IdentityService(clock, new DeterministicNetworkRng(505));
        var (owner, _) = identity.InitializeLocalVault(PassA, Argon2IdParameters.FastInteractive);
        Assert.True(identity.UnlockDeviceVault(AuthFactorKind.Passphrase, PassA, owner).Succeeded);

        var dom = identity.CreateDomain(sigAlg: SigAlg.Ed25519).Value!.DomainId;
        var payer = identity.CreatePersona(dom, sigAlg: SigAlg.Ed25519).Value!.PersonaId;
        var payee = identity.CreatePersona(dom, sigAlg: SigAlg.Ed25519).Value!.PersonaId;

        var payerNode = MakeNodeId(51);
        Assert.True(identity.EnrollDevice(payer, payerNode, deviceLeaseTicks: 200_000, signingSubkeyLeaseTicks: 5_000, SigAlg.Ed25519).Succeeded);

        var adapter = new InMemorySettlementAdapter(disputeWindowTicks: 10_000);
        Assert.True(adapter.FundAccount(payer, CurrencyIds.MicroUsd, 50_000).Succeeded);
        var payments = new PaymentService(identity, adapter, clock);

        var quote = payments.CreateSignedPriceQuote(payee, MeteredResourceKind.ComputeSteps, CurrencyIds.MicroUsd, 100, 100, 200_000).Value!;
        var ch = payments.OpenChannel(payer, payee, CurrencyIds.MicroUsd, 10_000, 200_000).Value!;
        var (cap, _) = payments.MintPaymentCap(payer, CurrencyIds.MicroUsd, 10_000).Value;

        // Issue v1 & v2 under SigningSubkey #1 (valid 10_000..15_000).
        var v1 = payments.AuthorizeSpend(cap, ch.ChannelId, quote, 1, ContentHash.ComputeSha256("a"u8)).Value!;
        var v2 = payments.AuthorizeSpend(cap, ch.ChannelId, quote, 2, ContentHash.ComputeSha256("b"u8)).Value!;

        // Routine SigningSubkey renewal + advance clock past SigningSubkey #1's expiry (15_000).
        clock.AdvanceMilliseconds(6_000); // now 16_000
        Assert.True(identity.RenewSigningSubkey(payer, payerNode, 20_000).Succeeded);

        // Unsettled v1 & v2 issued at 10_000 MUST still settle and dispute cleanly!
        Assert.True(payments.SettleChannel(ch.ChannelId, v1).Succeeded);
        var dispute = payments.DisputeChannel(ch.ChannelId, v2);
        Assert.True(dispute.Succeeded);
        Assert.Equal(300UL, dispute.Value!.SettledMicrounits);

        // Conversely, revoking a compromised device MUST immediately reject its historical subkeys!
        var ch2 = payments.OpenChannel(payer, payee, CurrencyIds.MicroUsd, 10_000, 200_000).Value!;
        var vComp = payments.AuthorizeSpend(cap, ch2.ChannelId, quote, 1, ContentHash.Zero).Value!;
        Assert.True(identity.RevokeDevice(payer, payerNode).Succeeded);
        Assert.Equal(PaymentErrorCodes.InvalidVoucherSig, payments.SettleChannel(ch2.ChannelId, vComp).ErrorCode);
    }

    [Fact]
    public void Defect6_RejectsUnknownVoucherFlags_BadQuoteProvider_ZeroSeq_AndCrossPayeeVoucherDiversion()
    {
        var clock = new VirtualNetworkClock(10_000);
        using var identity = new IdentityService(clock, new DeterministicNetworkRng(606));
        var (owner, _) = identity.InitializeLocalVault(PassA, Argon2IdParameters.FastInteractive);
        Assert.True(identity.UnlockDeviceVault(AuthFactorKind.Passphrase, PassA, owner).Succeeded);

        var dom = identity.CreateDomain(sigAlg: SigAlg.Ed25519).Value!.DomainId;
        var payer = identity.CreatePersona(dom, sigAlg: SigAlg.Ed25519).Value!.PersonaId;
        var providerA = identity.CreatePersona(dom, sigAlg: SigAlg.Ed25519).Value!.PersonaId;
        var providerB = identity.CreatePersona(dom, sigAlg: SigAlg.Ed25519).Value!.PersonaId;

        var adapter = new InMemorySettlementAdapter(disputeWindowTicks: 5_000);
        Assert.True(adapter.FundAccount(payer, CurrencyIds.MicroUsd, 50_000).Succeeded);
        var payments = new PaymentService(identity, adapter, clock);

        var quoteA = payments.CreateSignedPriceQuote(providerA, MeteredResourceKind.StoragePinEpoch, CurrencyIds.MicroUsd, 4096, 50, 100_000).Value!;
        var quoteB = payments.CreateSignedPriceQuote(providerB, MeteredResourceKind.StoragePinEpoch, CurrencyIds.MicroUsd, 4096, 50, 100_000).Value!;

        // Policy constructor rejects mismatched quote provider!
        Assert.Throws<ArgumentException>(() => new MicropaymentStorageQuotaPolicy(providerA, identity, payments, quoteB));
        Assert.Throws<ArgumentException>(() => new MicropaymentStorageQuotaPolicy(providerA, identity, payments, quoteA, bandwidthBlockQuote: quoteB));

        // Cross-payee voucher diversion: payer pays providerB, then submits that voucher to providerA's quota policy -> PaymentRequired!
        var chB = payments.OpenChannel(payer, providerB, CurrencyIds.MicroUsd, 5_000, 100_000).Value!;
        var (cap, _) = payments.MintPaymentCap(payer, CurrencyIds.MicroUsd, 5_000).Value;
        var voucherForB = payments.AuthorizeSpend(cap, chB.ChannelId, quoteB, 2, ContentHash.Zero).Value!;

        var policyA = new MicropaymentStorageQuotaPolicy(providerA, identity, payments, quoteA, bandwidthBlockQuote: quoteA);
        Assert.Equal(QuotaDecisionKind.PaymentRequired, policyA.AdmitPush(MakeNodeId(61), ContentHash.Zero, 8192, 10_000, voucherForB.Encode()).Kind);
        Assert.Equal(QuotaDecisionKind.PaymentRequired, policyA.AdmitFetch(MakeNodeId(61), ContentHash.Zero, 8192, voucherForB.Encode()).Kind);

        // Unknown PaymentVoucherFlags & seq == 0 & IssuedTicks > expiry fail closed in AcceptVoucher, SettleChannel, DisputeChannel!
        var badFlagsVoucher = new PaymentVoucher((PaymentVoucherFlags)0x0004, chB.ChannelId, 1, 100, quoteB.ComputeQuoteHash(), ContentHash.Zero, 10_000, SigAlg.Ed25519, new byte[64]);
        Assert.Equal(PaymentErrorCodes.InvalidVoucherSig, payments.AcceptVoucher(badFlagsVoucher).ErrorCode);
        Assert.Equal(PaymentErrorCodes.InvalidVoucherSig, payments.SettleChannel(chB.ChannelId, badFlagsVoucher).ErrorCode);
        Assert.Equal(PaymentErrorCodes.InvalidVoucherSig, payments.DisputeChannel(chB.ChannelId, badFlagsVoucher).ErrorCode);

        var zeroSeqVoucher = new PaymentVoucher(PaymentVoucherFlags.None, chB.ChannelId, 0, 100, quoteB.ComputeQuoteHash(), ContentHash.Zero, 10_000, SigAlg.Ed25519, new byte[64]);
        Assert.Equal(PaymentErrorCodes.InvalidVoucherSig, payments.SettleChannel(chB.ChannelId, zeroSeqVoucher).ErrorCode);
        Assert.Equal(PaymentErrorCodes.InvalidVoucherSig, payments.DisputeChannel(chB.ChannelId, zeroSeqVoucher).ErrorCode);

        var postExpiryVoucher = new PaymentVoucher(PaymentVoucherFlags.None, chB.ChannelId, 1, 100, quoteB.ComputeQuoteHash(), ContentHash.Zero, 200_000, SigAlg.Ed25519, new byte[64]);
        Assert.Equal(PaymentErrorCodes.ChannelExpired, payments.SettleChannel(chB.ChannelId, postExpiryVoucher).ErrorCode);
        Assert.Equal(PaymentErrorCodes.ChannelExpired, payments.DisputeChannel(chB.ChannelId, postExpiryVoucher).ErrorCode);

        // Forged PriceQuote signature rejected in AcceptVoucher!
        var forgedQuoteB = new PriceQuote(MeteredResourceKind.StoragePinEpoch, providerB, CurrencyIds.MicroUsd, 4096, 50, 100_000, SigAlg.Ed25519, new byte[64]);
        Assert.Equal(PaymentErrorCodes.QuoteExpiredOrInvalid, payments.AcceptVoucher(voucherForB, forgedQuoteB, 100).ErrorCode);
    }

    [Fact]
    public void Defect7_ApplyOwnershipTransferFailsClosedOnMissingRotatedKey_AndTransferAcceptNormalizesAlgorithm()
    {
        var clock = new VirtualNetworkClock(10_000);
        using var svc = new IdentityService(clock, new DeterministicNetworkRng(707));
        var (owner, _) = svc.InitializeLocalVault(PassA, Argon2IdParameters.FastInteractive);
        Assert.True(svc.UnlockDeviceVault(AuthFactorKind.Passphrase, PassA, owner).Succeeded);

        var d1 = svc.CreateDomain(sigAlg: SigAlg.Ed25519).Value!.DomainId;
        var d2 = svc.CreateDomain(sigAlg: SigAlg.Ed25519).Value!.DomainId;
        var persona = svc.CreatePersona(d1, sigAlg: SigAlg.Ed25519).Value!.PersonaId;

        // TransferAccept.CreateSigned with empty key + non-None sigAlg MUST normalize sigAlg to None so Verify succeeds!
        var key1 = SigningKeyPair.Generate(SigAlg.Ed25519);
        var key2 = SigningKeyPair.Generate(SigAlg.Ed25519);
        var offerLocal = TransferOffer.CreateSigned(persona, d1, d2, 1, 50_000, key1);
        var acceptNormalized = TransferAccept.CreateSigned(offerLocal, key2, newRootSigAlg: SigAlg.Ed25519, newRootPublicKey: default);
        Assert.False(acceptNormalized.HasRotatedRootKey);
        Assert.Equal(SigAlg.None, acceptNormalized.NewRootSigAlg);
        Assert.True(acceptNormalized.Verify(offerLocal.ComputeHash(), SigAlg.Ed25519, key2.PublicKey.Span));

        // Inconsistent TransferAccept (HasRotatedRootKey=true with empty key, or false with non-None alg) fails Verify!
        var inconsistent1 = new TransferAccept(offerLocal.ComputeHash(), true, SigAlg.None, ReadOnlyMemory<byte>.Empty, SigAlg.Ed25519, key2.GetPublicKeyCopy(), new byte[64]);
        var inconsistent2 = new TransferAccept(offerLocal.ComputeHash(), false, SigAlg.Ed25519, ReadOnlyMemory<byte>.Empty, SigAlg.Ed25519, key2.GetPublicKeyCopy(), new byte[64]);
        Assert.False(inconsistent1.Verify(offerLocal.ComputeHash(), SigAlg.Ed25519, key2.PublicKey.Span));
        Assert.False(inconsistent2.Verify(offerLocal.ComputeHash(), SigAlg.Ed25519, key2.PublicKey.Span));

        // If AcceptTransferOffer is called twice for the same offer, the second call replaces the pending rotated key;
        // applying the first cert (valid dual signatures, but its rotated key is no longer backed) MUST fail closed
        // with InvalidTransfer instead of silently skipping key rotation!
        var offer = svc.CreateTransferOffer(persona, d1, d2, 50_000).Value!;
        var cert1 = svc.AcceptTransferOffer(offer, rotatePersonaRootKey: true).Value!;
        var cert2 = svc.AcceptTransferOffer(offer, rotatePersonaRootKey: true).Value!;
        Assert.Equal(IdentityErrorCodes.InvalidTransfer, svc.ApplyOwnershipTransfer(cert1).ErrorCode);
        Assert.True(svc.ApplyOwnershipTransfer(cert2).Succeeded);
        Assert.Equal(IdentityErrorCodes.InvalidTransfer, svc.ApplyOwnershipTransfer(cert2).ErrorCode);
    }

    [Fact]
    public void Defect8_AndDefect9_VaultParameterBounds_EnumBoolValidation_PersonaKeyResetDecode_AndOverflowGuards()
    {
        // Defect 8: Argon2id upper/parallelism bounds & SealedVaultBlob unknown AuthFactorKind rejection.
        Assert.False(new Argon2IdParameters(MemoryKiB: 2_000_000, Iterations: 2, Parallelism: 1).IsValid);
        Assert.False(new Argon2IdParameters(MemoryKiB: 1024, Iterations: 200, Parallelism: 1).IsValid);
        Assert.False(new Argon2IdParameters(MemoryKiB: 64, Iterations: 2, Parallelism: 16).IsValid); // 64 < 8*16

        using var gate = new LocalVaultGate(new DeterministicNetworkRng(808));
        var fakeOwner = PrincipalId.Derive(PrincipalKind.Domain, SigAlg.Ed25519, new byte[32], new byte[16]);
        var blob = gate.SealVault(fakeOwner, PassA, new byte[16], new byte[32], Argon2IdParameters.FastInteractive);
        var encodedBlob = blob.Encode();
        encodedBlob[5] = 0x7F; // invalid AuthFactorKind
        Assert.False(SealedVaultBlob.TryDecode(encodedBlob, out _));

        // Defect 9: PersonaKeyResetCert.TryDecode round-trip + invalid enum/bool byte rejections + overflow guards.
        var rootKey = SigningKeyPair.Generate(SigAlg.Ed25519);
        var devKey = SigningKeyPair.Generate(SigAlg.Ed25519);
        var domId = PrincipalId.Derive(PrincipalKind.Domain, SigAlg.Ed25519, rootKey.PublicKey.Span, new byte[16]);
        var pId = PrincipalId.Derive(PrincipalKind.Persona, SigAlg.Ed25519, devKey.PublicKey.Span, new byte[16]);
        var nodeId = MakeNodeId(91);
        var devCert = DeviceDelegationCert.CreateSigned(pId, nodeId, SigAlg.Ed25519, devKey.PublicKey.Span, 1, 100, 10_000, rootKey);
        var resetCert = PersonaKeyResetCert.CreateSigned(pId, domId, SigAlg.Ed25519, rootKey.PublicKey.Span, devCert, ulong.MaxValue, 1_000, rootKey);

        // Overflow in EffectiveAtTicks does NOT throw; TryGetEffectiveAtTicks returns false!
        Assert.False(resetCert.TryGetEffectiveAtTicks(out _));
        Assert.Equal(ulong.MaxValue, resetCert.EffectiveAtTicks);

        var encodedReset = resetCert.Encode();
        Assert.True(PersonaKeyResetCert.TryDecode(encodedReset, out var decodedReset));
        Assert.Equal(pId, decodedReset.PersonaId);
        Assert.Equal(domId, decodedReset.SignerDomainId);
        Assert.False(PersonaKeyResetCert.TryDecode(encodedReset.AsSpan(0, 10), out _));

        // Invalid boolean byte (> 1) in OwnershipTransferCert MUST fail TryDecode!
        var xfer = new OwnershipTransferCert(null, null);
        var badBoolXfer = xfer.Encode();
        badBoolXfer[5] = 2; // invalid bool byte
        Assert.False(OwnershipTransferCert.TryDecode(badBoolXfer, out _));

        // Invalid SigAlg byte in DeviceDelegationCert MUST fail TryDecode!
        var badAlgDev = devCert.Encode();
        badAlgDev[5 + 32 + 32] = 0x7F;
        Assert.False(DeviceDelegationCert.TryDecode(badAlgDev, out _));

        // Zero lease & timestamp overflow guards in IdentityService.
        var clock = new VirtualNetworkClock(10_000);
        using var svc = new IdentityService(clock, new DeterministicNetworkRng(909));
        var (owner, _) = svc.InitializeLocalVault(PassA, Argon2IdParameters.FastInteractive);
        Assert.True(svc.UnlockDeviceVault(AuthFactorKind.Passphrase, PassA, owner).Succeeded);
        var d = svc.CreateDomain(sigAlg: SigAlg.Ed25519).Value!.DomainId;
        var p = svc.CreatePersona(d, sigAlg: SigAlg.Ed25519).Value!.PersonaId;
        Assert.True(svc.EnrollDevice(p, nodeId, 50_000, 50_000, SigAlg.Ed25519).Succeeded);

        Assert.Equal(IdentityErrorCodes.InvalidCertChain, svc.EnrollDevice(p, MakeNodeId(92), ulong.MaxValue, 100, SigAlg.Ed25519).ErrorCode);
        Assert.Equal(IdentityErrorCodes.InvalidCertChain, svc.RenewSigningSubkey(p, nodeId, 0).ErrorCode);
        Assert.Equal(IdentityErrorCodes.InvalidCertChain, svc.RenewSigningSubkey(p, nodeId, ulong.MaxValue).ErrorCode);
        Assert.Equal(IdentityErrorCodes.InvalidCertChain, svc.ResetOwnedPersonaKey(p, d, nodeId, 0).ErrorCode);
        Assert.Equal(IdentityErrorCodes.InvalidCertChain, svc.ResetOwnedPersonaKey(p, d, nodeId, ulong.MaxValue).ErrorCode);
        Assert.Equal(IdentityErrorCodes.InvalidCertChain, svc.ResetOwnedPersonaKey(p, d, nodeId, 1_000, minDelayTicks: ulong.MaxValue).ErrorCode);
    }

    [Fact]
    public void Defect10_QueryLedgerAndBudgetClampsToAncestorBounds_AndAttenuateEnforcesMaxDelegationDepth16()
    {
        var clock = new VirtualNetworkClock(10_000);
        using var identity = new IdentityService(clock, new DeterministicNetworkRng(1010));
        var (owner, _) = identity.InitializeLocalVault(PassA, Argon2IdParameters.FastInteractive);
        Assert.True(identity.UnlockDeviceVault(AuthFactorKind.Passphrase, PassA, owner).Succeeded);

        var dom = identity.CreateDomain(sigAlg: SigAlg.Ed25519).Value!.DomainId;
        var payer = identity.CreatePersona(dom, sigAlg: SigAlg.Ed25519).Value!.PersonaId;
        var payee = identity.CreatePersona(dom, sigAlg: SigAlg.Ed25519).Value!.PersonaId;

        var adapter = new InMemorySettlementAdapter(disputeWindowTicks: 0);
        Assert.True(adapter.FundAccount(payer, CurrencyIds.MicroUsd, 50_000).Succeeded);
        var payments = new PaymentService(identity, adapter, clock);

        var quote = payments.CreateSignedPriceQuote(payee, MeteredResourceKind.BandwidthBlock, CurrencyIds.MicroUsd, 1024, 100, 100_000).Value!;
        var ch = payments.OpenChannel(payer, payee, CurrencyIds.MicroUsd, 10_000, 100_000).Value!;

        // Parent has max=1000, NotAfter=50_000; Child has max=800 (no explicit NotAfter).
        var (parent, _) = payments.MintPaymentCap(payer, CurrencyIds.MicroUsd, 1_000, notAfterTicks: 50_000).Value;
        var (child, _) = payments.AttenuatePaymentCap(parent, 800).Value;

        // Spend 700 directly on parent -> parent remaining is now 300!
        Assert.True(payments.AuthorizeSpend(parent, ch.ChannelId, quote, 7, ContentHash.Zero).Succeeded);

        // QueryLedgerAndBudget on child MUST clamp RemainingMicrounits to parent's 300 (NOT child's local 800!) and NotAfter to 50_000!
        var childSnap = payments.QueryLedgerAndBudget(child).Value!;
        Assert.Equal(300UL, childSnap.RemainingMicrounits);
        Assert.Equal(50_000UL, childSnap.CapDescriptor.EffectiveNotAfterTicks);

        // Attenuating beyond CapToken.MaxDelegationDepth (16) MUST fail closed with CapErrorCodes.InvalidToken!
        var cur = parent; // depth = 1
        for (var d = 2; d <= CapToken.MaxDelegationDepth; d++)
        {
            var next = payments.AttenuatePaymentCap(cur, 500);
            Assert.True(next.Succeeded, $"Depth {d} should succeed.");
            cur = next.Value.ChildHandle;
        }

        var depth17 = payments.AttenuatePaymentCap(cur, 500);
        Assert.False(depth17.Succeeded);
        Assert.Equal(CapErrorCodes.InvalidToken, depth17.ErrorCode);
    }
}
