using System.Collections.Immutable;
using System.Text;
using Hermjoll.Network.CacheEngine.Store;
using Hermjoll.Network.CacheEngine.Transport;
using Hermjoll.OS.IdentityPayments.Identity;
using Hermjoll.OS.Microkernel.Capabilities;
using Laeradr.Isa.Model;
using Laeradr.Simulator.Tile;
using Xunit;

namespace Hermjoll.OS.IdentityPayments.Tests;

public sealed class IdentityServiceTests
{
    private static readonly byte[] PassphraseA = "correct-horse-battery-staple"u8.ToArray();
    private static readonly byte[] PassphraseB = "second-user-passphrase-2026"u8.ToArray();
    private static readonly byte[] WrongPassphrase = "wrong-passphrase"u8.ToArray();

    private static (IdentityService Service, VirtualNetworkClock Clock, PrincipalId VaultOwner) CreateUnlockedService(
        ulong initialTicks = 10_000,
        ulong idleTimeoutTicks = 0)
    {
        var clock = new VirtualNetworkClock((long)initialTicks);
        var rng = new DeterministicNetworkRng(0x51A7_1234_ABCD_9876UL);
        var service = new IdentityService(clock, rng);
        var (owner, _) = service.InitializeLocalVault(PassphraseA, Argon2IdParameters.FastInteractive, idleTimeoutTicks: idleTimeoutTicks);
        var unlock = service.UnlockDeviceVault(AuthFactorKind.Passphrase, PassphraseA, owner);
        Assert.True(unlock.Succeeded);
        return (service, clock, owner);
    }

    private static NodeId MakeNodeId(byte seed)
    {
        Span<byte> raw = stackalloc byte[32];
        for (var i = 0; i < raw.Length; i++)
        {
            raw[i] = (byte)(seed + (i * 7));
        }

        return NodeId.FromBytes(raw);
    }

    [Fact]
    public void PrincipalId_Derive_IsDeterministic_DomainSeparated_AndFormatsShortBase32Fingerprint()
    {
        var pub = new byte[32];
        var nonce = new byte[16];
        for (var i = 0; i < pub.Length; i++)
        {
            pub[i] = (byte)(i + 1);
        }

        for (var i = 0; i < nonce.Length; i++)
        {
            nonce[i] = (byte)(0xA0 + i);
        }

        var d1 = PrincipalId.Derive(PrincipalKind.Domain, SigAlg.HybridEd25519MlDsa65, pub, nonce);
        var d2 = PrincipalId.Derive(PrincipalKind.Domain, SigAlg.HybridEd25519MlDsa65, pub, nonce);
        var p1 = PrincipalId.Derive(PrincipalKind.Persona, SigAlg.HybridEd25519MlDsa65, pub, nonce);
        var dEd = PrincipalId.Derive(PrincipalKind.Domain, SigAlg.Ed25519, pub, nonce);

        Assert.Equal(d1, d2);
        Assert.NotEqual(d1, p1);
        Assert.NotEqual(d1, dEd);
        Assert.False(d1.IsZero);
        Assert.True(PrincipalId.Zero.IsZero);

        Span<byte> buf = stackalloc byte[PrincipalId.ByteLength];
        d1.WriteTo(buf);
        Assert.Equal(d1, PrincipalId.FromBytes(buf));
        Assert.Equal(d1.ToHexString(), d1.ToString());

        var fp = d1.ToShortFingerprint();
        Assert.Equal(9, fp.Length);
        Assert.Equal('-', fp[4]);
        Assert.Equal(fp, d2.ToShortFingerprint());

        Assert.Throws<ArgumentOutOfRangeException>(() => PrincipalId.Derive(PrincipalKind.None, SigAlg.Ed25519, pub, nonce));
        Assert.Throws<ArgumentException>(() => PrincipalId.Derive(PrincipalKind.Domain, SigAlg.Ed25519, [], nonce));
        Assert.Throws<ArgumentException>(() => PrincipalId.Derive(PrincipalKind.Domain, SigAlg.Ed25519, pub, new byte[8]));
    }

    [Fact]
    public void LocalVaultGate_BootsLocked_EnforcesArgon2IdPassphrase_ZeroizesOnLock_AndIsolatesMultiUserVaults()
    {
        var clock = new VirtualNetworkClock(1_000);
        using var service = new IdentityService(clock, new DeterministicNetworkRng(42));

        // Before any vault is initialized or unlocked, privileged ops fail closed with VaultLocked.
        Assert.Equal(VaultLockState.Locked, service.GetVaultLockState());
        Assert.Equal(IdentityErrorCodes.VaultLocked, service.CreateDomain(sigAlg: SigAlg.Ed25519).ErrorCode);

        var (ownerA, blobA) = service.InitializeLocalVault(PassphraseA, Argon2IdParameters.FastInteractive, idleTimeoutTicks: 500);
        var (ownerB, blobB) = service.InitializeLocalVault(PassphraseB, Argon2IdParameters.FastInteractive);

        // SealedVaultBlob canonical encode/decode round-trip and negative tamper checks.
        var encodedA = blobA.Encode();
        Assert.True(SealedVaultBlob.TryDecode(encodedA, out var decodedA));
        Assert.Equal(ownerA, decodedA.VaultOwner);
        Assert.Equal(AuthFactorKind.Passphrase, decodedA.FactorKind);
        Assert.Equal(Argon2IdParameters.FastInteractive, decodedA.Argon2Parameters);

        Assert.False(SealedVaultBlob.TryDecode(encodedA.AsSpan(0, 10), out _));
        var badMagic = (byte[])encodedA.Clone();
        badMagic[0] ^= 0xFF;
        Assert.False(SealedVaultBlob.TryDecode(badMagic, out _));

        // Newly sealed vaults ALWAYS boot Locked.
        Assert.Equal(VaultLockState.Locked, service.GetVaultLockState(ownerA));
        Assert.Equal(VaultLockState.Locked, service.GetVaultLockState(ownerB));

        // Wrong passphrase & reserved auth factors fail closed with VaultLocked.
        Assert.Equal(IdentityErrorCodes.VaultLocked, service.UnlockDeviceVault(AuthFactorKind.Passphrase, WrongPassphrase, ownerA).ErrorCode);
        Assert.Equal(IdentityErrorCodes.VaultLocked, service.UnlockDeviceVault(AuthFactorKind.HardwareToken, PassphraseA, ownerA).ErrorCode);
        Assert.Equal(IdentityErrorCodes.VaultLocked, service.UnlockDeviceVault(AuthFactorKind.BiometricGate, PassphraseA, ownerA).ErrorCode);

        // Unlocking User A succeeds without unlocking User B.
        Assert.True(service.UnlockDeviceVault(AuthFactorKind.Passphrase, PassphraseA, ownerA).Succeeded);
        Assert.Equal(VaultLockState.Unlocked, service.GetVaultLockState(ownerA));
        Assert.Equal(VaultLockState.Locked, service.GetVaultLockState(ownerB));

        var domA = service.CreateDomain(sigAlg: SigAlg.Ed25519, vaultOwner: ownerA).Value!;
        var personaA = service.CreatePersona(domA.DomainId, sigAlg: SigAlg.Ed25519, vaultOwner: ownerA).Value!;
        var targetHash = ContentHash.ComputeSha256("payload"u8);

        // User B is still locked -> cannot create domain or sign.
        Assert.Equal(IdentityErrorCodes.VaultLocked, service.CreateDomain(sigAlg: SigAlg.Ed25519, vaultOwner: ownerB).ErrorCode);

        // Unlock User B and create User B's persona.
        Assert.True(service.UnlockDeviceVault(AuthFactorKind.Passphrase, PassphraseB, ownerB).Succeeded);
        var domB = service.CreateDomain(sigAlg: SigAlg.Ed25519, vaultOwner: ownerB).Value!;
        var personaB = service.CreatePersona(domB.DomainId, sigAlg: SigAlg.Ed25519, vaultOwner: ownerB).Value!;

        // Multi-user vault isolation: User A cannot switch active persona to User B's persona!
        Assert.Equal(IdentityErrorCodes.VaultLocked, service.SwitchActivePersona(personaB.PersonaId, ownerA).ErrorCode);
        Assert.True(service.SwitchActivePersona(personaA.PersonaId, ownerA).Succeeded);
        Assert.Equal(personaA.PersonaId, service.GetActivePersona(ownerA));

        // Private keys NEVER leave IdentityService.
        var exportAttempt = service.TryExportPrivateKey(personaA.PersonaId);
        Assert.False(exportAttempt.Succeeded);
        Assert.Equal(IdentityErrorCodes.KeyIsolationViolation, exportAttempt.ErrorCode);

        // Lock User A -> SignObject, MintCapToken, and SwitchActivePersona fail closed with VaultLocked.
        Assert.True(service.LockDeviceVault(ownerA).Succeeded);
        Assert.Equal(VaultLockState.Locked, service.GetVaultLockState(ownerA));
        Assert.Equal(IdentityErrorCodes.VaultLocked, service.SignObject(personaA.PersonaId, targetHash, [], 1, vaultOwner: ownerA).ErrorCode);
        Assert.Equal(IdentityErrorCodes.VaultLocked, service.MintCapToken(personaA.PersonaId, FlipAddr.Zero, CapPermissions.Send, 50_000, OsResourceKind.Actor, CapTokenFlags.None, ContentHash.Zero, vaultOwner: ownerA).ErrorCode);
        Assert.Equal(IdentityErrorCodes.VaultLocked, service.SwitchActivePersona(personaA.PersonaId, ownerA).ErrorCode);

        // Re-unlock User A, advance clock past idleTimeoutTicks (500) -> auto-locks and rejects signing.
        Assert.True(service.UnlockDeviceVault(AuthFactorKind.Passphrase, PassphraseA, ownerA).Succeeded);
        Assert.True(service.SignObject(personaA.PersonaId, targetHash, [], 1, vaultOwner: ownerA).Succeeded);
        clock.AdvanceMilliseconds(600);
        Assert.Equal(VaultLockState.Locked, service.GetVaultLockState(ownerA));
        Assert.Equal(IdentityErrorCodes.VaultLocked, service.SignObject(personaA.PersonaId, targetHash, [], 2, vaultOwner: ownerA).ErrorCode);

        // Simulate reboot via InstallSealedVault.
        service.VaultGate.InstallSealedVault(blobB);
        Assert.Equal(VaultLockState.Locked, service.GetVaultLockState(ownerB));
        Assert.True(service.UnlockDeviceVault(AuthFactorKind.Passphrase, PassphraseB, ownerB).Succeeded);
        service.VaultGate.LockAll();
        Assert.Equal(VaultLockState.Locked, service.GetVaultLockState(ownerB));
    }

    [Fact]
    public void DomainHierarchy_EnforcesAcyclicTree_MaxDepth16_AndRejectsCyclesAndDepth17()
    {
        var (service, _, _) = CreateUnlockedService();
        using var svc = service;

        // Build chain of exact depth 16 (levels 1..16).
        var current = service.CreateDomain(sigAlg: SigAlg.Ed25519).Value!;
        Assert.True(current.IsRootDomain);
        var rootId = current.DomainId;

        // Round-trip DomainManifest codec.
        var encodedDom = current.Encode();
        Assert.True(DomainManifest.TryDecode(encodedDom, out var decodedDom));
        Assert.Equal(current.DomainId, decodedDom.DomainId);

        var chain = new List<PrincipalId> { rootId };
        for (var depth = 2; depth <= SubDomainCert.MaxDomainDepth; depth++)
        {
            var childRes = service.CreateDomain(parentDomainId: current.DomainId, sigAlg: SigAlg.Ed25519);
            Assert.True(childRes.Succeeded, $"Depth {depth} should succeed.");
            current = childRes.Value!;
            chain.Add(current.DomainId);
        }

        Assert.True(service.IsDomainDescendantOrEqual(chain[^1], rootId));
        Assert.False(service.IsDomainDescendantOrEqual(rootId, chain[^1]));

        // Depth 17 MUST fail closed with ERR(DomainCycle)!
        var depth17 = service.CreateDomain(parentDomainId: current.DomainId, sigAlg: SigAlg.Ed25519);
        Assert.False(depth17.Succeeded);
        Assert.Equal(IdentityErrorCodes.DomainCycle, depth17.ErrorCode);

        // Cycle A -> B -> A MUST fail closed with ERR(DomainCycle)!
        var domA = service.CreateDomain(sigAlg: SigAlg.Ed25519).Value!.DomainId;
        var domB = service.CreateDomain(parentDomainId: domA, sigAlg: SigAlg.Ed25519).Value!.DomainId;

        var selfCycle = service.SetDomainParent(domA, domA);
        Assert.Equal(IdentityErrorCodes.DomainCycle, selfCycle.ErrorCode);

        var cycleAB = service.SetDomainParent(domA, domB);
        Assert.Equal(IdentityErrorCodes.DomainCycle, cycleAB.ErrorCode);

        // Detaching B to root succeeds.
        Assert.True(service.SetDomainParent(domB, PrincipalId.Zero).Succeeded);
        Assert.True(service.TryGetDomainManifest(domB, out var bMan));
        Assert.True(bMan!.IsRootDomain);
    }

    [Fact]
    public void OwnershipTransfer_PreservesPrincipalId_RejectsUnilateralTransfer_AndIsolatesMultiDomainMemberships()
    {
        var (service, clock, _) = CreateUnlockedService();
        using var svc = service;

        var household = service.CreateDomain(autoIntroPolicy: AutoIntroPolicy.AllowMembersToContact, sigAlg: SigAlg.Ed25519).Value!.DomainId;
        var childPersonal = service.CreateDomain(autoIntroPolicy: AutoIntroPolicy.Deny, sigAlg: SigAlg.Ed25519).Value!.DomainId;
        var school = service.CreateDomain(autoIntroPolicy: AutoIntroPolicy.AllowMembersToContact, sigAlg: SigAlg.Ed25519).Value!.DomainId;
        var club = service.CreateDomain(autoIntroPolicy: AutoIntroPolicy.AllowMembersToContact, sigAlg: SigAlg.Ed25519).Value!.DomainId;

        var childManifest = service.CreatePersona(household, sigAlg: SigAlg.HybridEd25519MlDsa65).Value!;
        var originalPrincipalId = childManifest.PersonaId;
        Assert.Equal(household, childManifest.OwnerDomainId);

        // Associate child's Persona with multiple external Domains.
        var schoolCert = service.IssueMembershipCert(school, originalPrincipalId, ["student"], 0x01, notAfterTicks: 500_000).Value!;
        var clubCert = service.IssueMembershipCert(club, originalPrincipalId, ["robotics"], 0x02, notAfterTicks: 500_000).Value!;
        Assert.True(MembershipCert.TryDecode(schoolCert.Encode(), out var decodedMem));
        Assert.Equal(school, decodedMem.DomainId);
        Assert.Equal("student", Assert.Single(decodedMem.RoleTags));

        Assert.True(service.HasActiveMembership(school, originalPrincipalId));
        Assert.True(service.HasActiveMembership(club, originalPrincipalId));

        // Negative control: unilateral transfer with only OldDomain offer (missing NewDomain accept) -> ERR(InvalidTransfer).
        var offer = service.CreateTransferOffer(originalPrincipalId, household, childPersonal, notAfterTicks: 50_000).Value!;
        var unilateralOfferOnly = new OwnershipTransferCert(offer, accept: null);
        Assert.Equal(IdentityErrorCodes.InvalidTransfer, service.ApplyOwnershipTransfer(unilateralOfferOnly).ErrorCode);

        // Negative control: unilateral transfer with missing offer -> ERR(InvalidTransfer).
        var validCert = service.AcceptTransferOffer(offer, rotatePersonaRootKey: true).Value!;
        var unilateralAcceptOnly = new OwnershipTransferCert(offer: null, accept: validCert.Accept);
        Assert.Equal(IdentityErrorCodes.InvalidTransfer, service.ApplyOwnershipTransfer(unilateralAcceptOnly).ErrorCode);

        // Round-trip OwnershipTransferCert binary codec.
        var encodedXfer = validCert.Encode();
        Assert.True(OwnershipTransferCert.TryDecode(encodedXfer, out var decodedXfer));

        // Execute valid dual-signed ownership transfer: Household -> Child's Personal Domain.
        var transferred = service.ApplyOwnershipTransfer(decodedXfer).Value!;
        Assert.Equal(originalPrincipalId, transferred.PersonaId);
        Assert.Equal(childPersonal, transferred.OwnerDomainId);
        Assert.Equal(2u, transferred.KeyEpoch);
        Assert.Equal(2UL, transferred.RevocationEpoch);

        // PersonaManifest binary codec round-trip.
        Assert.True(PersonaManifest.TryDecode(transferred.Encode(), out var decodedPersona));
        Assert.Equal(originalPrincipalId, decodedPersona.PersonaId);
        Assert.Equal(childPersonal, decodedPersona.OwnerDomainId);

        // Revoking school membership MUST NOT affect ownership or club membership!
        Assert.True(service.RevokeMembership(school, originalPrincipalId).Succeeded);
        Assert.False(service.HasActiveMembership(school, originalPrincipalId));
        Assert.True(service.HasActiveMembership(club, originalPrincipalId));
        Assert.True(service.TryGetPersonaManifest(originalPrincipalId, out var afterRevoke));
        Assert.Equal(childPersonal, afterRevoke!.OwnerDomainId);

        // Negative control: expired transfer offer fails with InvalidTransfer.
        var offer2 = service.CreateTransferOffer(originalPrincipalId, childPersonal, household, notAfterTicks: clock.NowTicks + 10).Value!;
        var cert2 = service.AcceptTransferOffer(offer2, rotatePersonaRootKey: false).Value!;
        clock.AdvanceMilliseconds(50);
        Assert.Equal(IdentityErrorCodes.InvalidTransfer, service.ApplyOwnershipTransfer(cert2).ErrorCode);
    }

    [Theory]
    [InlineData(SigAlg.HybridEd25519MlDsa65)]
    [InlineData(SigAlg.Ed25519)]
    [InlineData(SigAlg.MlDsa65)]
    public void ThreeTierPqKeyHierarchy_CrossDeviceRevocationIsolation_AndExpiryEnforcement(SigAlg sigAlg)
    {
        var (service, clock, _) = CreateUnlockedService();
        using var svc = service;

        var domain = service.CreateDomain(sigAlg: sigAlg).Value!.DomainId;
        var persona = service.CreatePersona(domain, sigAlg: sigAlg).Value!.PersonaId;

        var nodeA = MakeNodeId(1);
        var nodeB = MakeNodeId(2);
        using var kemA = HybridKemKeyPair.Generate();
        using var kemB = HybridKemKeyPair.Generate();

        var devA = service.EnrollDevice(persona, nodeA, deviceLeaseTicks: 100_000, signingSubkeyLeaseTicks: 50_000, sigAlg, kemA).Value!;
        var devB = service.EnrollDevice(persona, nodeB, deviceLeaseTicks: 100_000, signingSubkeyLeaseTicks: 50_000, sigAlg, kemB).Value!;

        // Round-trip binary codecs for DeviceDelegationCert & SigningSubkeyCert.
        Assert.True(DeviceDelegationCert.TryDecode(devA.DeviceCert.Encode(), out var decodedDevA));
        Assert.True(SigningSubkeyCert.TryDecode(devA.SigningCert.Encode(), out var decodedSignA));

        // Both devices verify and sign cleanly before revocation.
        Assert.True(service.VerifyThreeTierChain(persona, decodedDevA, decodedSignA).Succeeded);
        var signedByA = service.SignObject(persona, ContentHash.ComputeSha256("docA"u8), [], 1, nodeA);
        var signedByB = service.SignObject(persona, ContentHash.ComputeSha256("docB"u8), [], 2, nodeB);
        Assert.True(signedByA.Succeeded);
        Assert.True(signedByB.Succeeded);
        Assert.True(service.TryGetPrincipalByDeviceNodeId(nodeA, out var resolvedPersona) && resolvedPersona == persona);

        // Both Device A and Device B can open their initial vault key slots.
        Assert.True(kemA.TryOpen(devA.VaultKeySlot.WrappedVaultRootKey.Span, default, out var vaultKeyEpoch1A));
        Assert.True(kemB.TryOpen(devB.VaultKeySlot.WrappedVaultRootKey.Span, default, out var vaultKeyEpoch1B));
        Assert.Equal(vaultKeyEpoch1A, vaultKeyEpoch1B);

        // Revoke stolen Device B!
        Assert.True(service.RevokeDevice(persona, nodeB).Succeeded);

        // Device B MUST fail with ERR(DeviceRevoked) on signing, minting, renewal, and verification.
        Assert.Equal(IdentityErrorCodes.DeviceRevoked, service.SignObject(persona, ContentHash.ComputeSha256("stolen"u8), [], 3, nodeB).ErrorCode);
        Assert.Equal(IdentityErrorCodes.DeviceRevoked, service.MintCapToken(persona, FlipAddr.Zero, CapPermissions.Send, 50_000, OsResourceKind.Actor, CapTokenFlags.None, ContentHash.Zero, deviceNodeId: nodeB).ErrorCode);
        Assert.Equal(IdentityErrorCodes.DeviceRevoked, service.RenewSigningSubkey(persona, nodeB, 10_000).ErrorCode);
        Assert.Equal(IdentityErrorCodes.DeviceRevoked, service.VerifyThreeTierChain(persona, devB.DeviceCert, devB.SigningCert).ErrorCode);

        // Device A stays fully operational AND receives rotated vault epoch key that Device B cannot decrypt!
        var capByA = service.MintCapToken(persona, FlipAddr.Zero, CapPermissions.Send | CapPermissions.Read, clock.NowTicks + 20_000, OsResourceKind.StorageScope, CapTokenFlags.Delegatable, ContentHash.Zero, deviceNodeId: nodeA);
        Assert.True(capByA.Succeeded);
        Assert.True(service.TryGetDeviceInfo(persona, nodeA, out var refreshedA));
        Assert.Equal(2u, refreshedA!.VaultKeySlot.VaultEpoch);
        Assert.True(kemA.TryOpen(refreshedA.VaultKeySlot.WrappedVaultRootKey.Span, default, out var vaultKeyEpoch2A));
        Assert.NotEqual(vaultKeyEpoch1A, vaultKeyEpoch2A);
        Assert.False(kemB.TryOpen(refreshedA.VaultKeySlot.WrappedVaultRootKey.Span, default, out _));

        // Renew Device A's SigningSubkey while DeviceDelegationCert is valid -> succeeds.
        Assert.True(service.RenewSigningSubkey(persona, nodeA, 25_000).Succeeded);

        // Advance clock past Device A's DeviceDelegationCert expiry -> fails closed with ERR(InvalidCertChain)!
        clock.AdvanceMilliseconds(200_000);
        Assert.Equal(IdentityErrorCodes.InvalidCertChain, service.SignObject(persona, ContentHash.ComputeSha256("expired"u8), [], 4, nodeA).ErrorCode);
        Assert.Equal(IdentityErrorCodes.InvalidCertChain, service.VerifyThreeTierChain(persona, devA.DeviceCert, devA.SigningCert).ErrorCode);
    }

    [Fact]
    public void OwnedPersonaKeyReset_AndGuardianMOfNRecovery_EnforceOwnership_Thresholds_AndCancelableTimeLocks()
    {
        var (service, clock, _) = CreateUnlockedService();
        using var svc = service;

        var ownerDomain = service.CreateDomain(sigAlg: SigAlg.Ed25519).Value!.DomainId;
        var externalDomain = service.CreateDomain(sigAlg: SigAlg.Ed25519).Value!.DomainId;
        var persona = service.CreatePersona(ownerDomain, sigAlg: SigAlg.Ed25519).Value!.PersonaId;
        Assert.True(service.IssueMembershipCert(externalDomain, persona, ["guest"]).Succeeded);

        var oldNode = MakeNodeId(10);
        var recoveryNode = MakeNodeId(11);
        service.EnrollDevice(persona, oldNode, 50_000, 25_000, SigAlg.Ed25519);

        // Negative control: external non-owning Domain attempting PersonaKeyResetCert -> ERR(InvalidCertChain)!
        var unauthorizedReset = service.ResetOwnedPersonaKey(persona, externalDomain, recoveryNode, 50_000, minDelayTicks: 0);
        Assert.False(unauthorizedReset.Succeeded);
        Assert.Equal(IdentityErrorCodes.InvalidCertChain, unauthorizedReset.ErrorCode);

        // Time-locked reset by owning Domain -> early finalize fails, prior key can cancel!
        var timedReset = service.ResetOwnedPersonaKey(persona, ownerDomain, recoveryNode, 50_000, minDelayTicks: 1_000);
        Assert.True(timedReset.Succeeded);
        Assert.Equal(IdentityErrorCodes.RecoveryThresholdNotMet, service.FinalizeOwnedPersonaKeyReset(persona).ErrorCode);

        var cancel = service.CancelOwnedPersonaKeyReset(persona);
        Assert.True(cancel.Succeeded);
        Assert.Equal(IdentityErrorCodes.InvalidCertChain, service.FinalizeOwnedPersonaKeyReset(persona).ErrorCode);

        // Second time-locked reset: let time-lock elapse -> finalize rotates root key & preserves PrincipalId!
        var timedReset2 = service.ResetOwnedPersonaKey(persona, ownerDomain, recoveryNode, 50_000, minDelayTicks: 1_000);
        Assert.True(timedReset2.Succeeded);
        clock.AdvanceMilliseconds(1_500);
        var finalizedReset = service.FinalizeOwnedPersonaKeyReset(persona);
        Assert.True(finalizedReset.Succeeded);
        Assert.Equal(persona, finalizedReset.Value!.PersonaId);
        Assert.Equal(2u, finalizedReset.Value.KeyEpoch);
        Assert.Equal(IdentityErrorCodes.DeviceRevoked, service.SignObject(persona, ContentHash.ComputeSha256("old"u8), [], 1, oldNode).ErrorCode);
        Assert.True(service.SignObject(persona, ContentHash.ComputeSha256("recovered"u8), [], 2, recoveryNode).Succeeded);

        // M-of-N (3-of-5) Shamir + Hybrid X25519 + ML-KEM-768 Guardian Recovery for Domain root.
        using var g1 = HybridKemKeyPair.Generate();
        using var g2 = HybridKemKeyPair.Generate();
        using var g3 = HybridKemKeyPair.Generate();
        using var g4 = HybridKemKeyPair.Generate();
        using var g5 = HybridKemKeyPair.Generate();
        var guardians = new List<(PrincipalId, ReadOnlyMemory<byte>, ReadOnlyMemory<byte>)>
        {
            (service.CreatePersona(ownerDomain, sigAlg: SigAlg.Ed25519).Value!.PersonaId, g1.X25519PublicKey, g1.MlKemPublicKey),
            (service.CreatePersona(ownerDomain, sigAlg: SigAlg.Ed25519).Value!.PersonaId, g2.X25519PublicKey, g2.MlKemPublicKey),
            (service.CreatePersona(ownerDomain, sigAlg: SigAlg.Ed25519).Value!.PersonaId, g3.X25519PublicKey, g3.MlKemPublicKey),
            (service.CreatePersona(ownerDomain, sigAlg: SigAlg.Ed25519).Value!.PersonaId, g4.X25519PublicKey, g4.MlKemPublicKey),
            (service.CreatePersona(ownerDomain, sigAlg: SigAlg.Ed25519).Value!.PersonaId, g5.X25519PublicKey, g5.MlKemPublicKey),
        };

        var policy = service.ConfigureRecoveryPolicy(ownerDomain, thresholdM: 3, guardians, timeLockDelayTicks: 2_000).Value!;
        Assert.True(policy.TryDecryptGuardianShare(policy.EncryptedShares[0], g1, out var s1));
        Assert.True(policy.TryDecryptGuardianShare(policy.EncryptedShares[2], g3, out var s3));
        Assert.True(policy.TryDecryptGuardianShare(policy.EncryptedShares[4], g5, out var s5));
        // Wrong guardian key cannot open share 0.
        Assert.False(policy.TryDecryptGuardianShare(policy.EncryptedShares[0], g2, out _));

        // M - 1 (2) shares MUST fail with ERR(RecoveryThresholdNotMet)!
        Assert.Equal(IdentityErrorCodes.RecoveryThresholdNotMet, service.InitiateGuardianRecovery(ownerDomain, [s1, s3]).ErrorCode);

        // Corrupted share fails commitment check -> ERR(RecoveryThresholdNotMet)!
        var badData = s5.Data.ToArray();
        badData[0] ^= 0xAA;
        var badShare = new ShamirShare(s5.Index, badData);
        Assert.Equal(IdentityErrorCodes.RecoveryThresholdNotMet, service.InitiateGuardianRecovery(ownerDomain, [s1, s3, badShare]).ErrorCode);

        // M (3) valid shares initiate time-locked rotation; early finalize fails; cancel blocks coerced attempt!
        var rotAttempt = service.InitiateGuardianRecovery(ownerDomain, [s1, s3, s5]);
        Assert.True(rotAttempt.Succeeded);
        Assert.Equal(IdentityErrorCodes.RecoveryThresholdNotMet, service.FinalizeGuardianRecovery(ownerDomain).ErrorCode);
        Assert.True(service.CancelGuardianRecovery(ownerDomain).Succeeded);
        Assert.Equal(IdentityErrorCodes.RecoveryThresholdNotMet, service.FinalizeGuardianRecovery(ownerDomain).ErrorCode);

        // Re-initiate and allow time-lock delay to elapse -> finalizes cleanly preserving Domain PrincipalId!
        Assert.True(service.InitiateGuardianRecovery(ownerDomain, [s1, s3, s5]).Succeeded);
        clock.AdvanceMilliseconds(2_500);
        var finalizedRot = service.FinalizeGuardianRecovery(ownerDomain);
        Assert.True(finalizedRot.Succeeded);
        Assert.True(finalizedRot.Value!.IsFinalized);
        Assert.True(service.TryGetDomainManifest(ownerDomain, out var rotatedDom));
        Assert.Equal(ownerDomain, rotatedDom!.DomainId);
        Assert.Equal(2u, rotatedDom.KeyEpoch);
    }

    [Fact]
    public void IntroductionProtocol_AndZookoSafeDisplayIdentity_PreventSpamAndPetnameSpoofing()
    {
        var (service, _, _) = CreateUnlockedService();
        using var svc = service;

        var domA = service.CreateDomain(autoIntroPolicy: AutoIntroPolicy.Deny, sigAlg: SigAlg.Ed25519).Value!.DomainId;
        var domShared = service.CreateDomain(autoIntroPolicy: AutoIntroPolicy.AllowMembersToContactAndComment, sigAlg: SigAlg.Ed25519).Value!.DomainId;

        var alice = service.CreatePersona(domA, ContactPolicy.AllowDirectAndSharedDomain, SigAlg.Ed25519, selfClaimName: "Alice").Value!.PersonaId;
        var bob = service.CreatePersona(domA, ContactPolicy.AllowDirectAndSharedDomain, SigAlg.Ed25519, selfClaimName: "Bob").Value!.PersonaId;
        var charlie = service.CreatePersona(domA, ContactPolicy.AllowDirectAndSharedDomain, SigAlg.Ed25519, selfClaimName: "Charlie").Value!.PersonaId;
        var mallory = service.CreatePersona(domA, ContactPolicy.AllowDirectAndSharedDomain, SigAlg.Ed25519, selfClaimName: "Mom").Value!.PersonaId;
        var mom = service.CreatePersona(domA, ContactPolicy.AllowDirectAndSharedDomain, SigAlg.Ed25519, selfClaimName: "RealMom").Value!.PersonaId;

        // 1. Unintroduced global contact & comment MUST fail with ERR(IntroductionRequired)!
        Assert.Equal(IdentityErrorCodes.IntroductionRequired, service.AuthorizeContact(alice, charlie).ErrorCode);
        Assert.Equal(IdentityErrorCodes.IntroductionRequired, service.AuthorizeComment(alice, charlie, "/journal/post1").ErrorCode);
        Assert.Equal(IdentityErrorCodes.IntroductionRequired, service.RequestIntroduction(alice, bob, charlie, "hi").ErrorCode);

        // 2. Direct Grant: Bob -> Alice and Charlie -> Bob.
        var bobToAlice = service.GrantDirectIntroduction(bob, alice, IntroductionCapKind.ContactCap, rateLimit: (5, 10_000)).Value!;
        var charlieToBob = service.GrantDirectIntroduction(charlie, bob, IntroductionCapKind.ContactCap).Value!;
        Assert.True(service.AuthorizeContact(alice, bob, bobToAlice).Succeeded);
        Assert.True(service.AuthorizeContact(bob, charlie, charlieToBob).Succeeded);

        // 3. 3-step Mutual-Acquaintance Introduction: Alice -> Bob -> Charlie!
        Assert.True(service.SetPetname(charlie, bob, "Bob").Succeeded);
        var req = service.RequestIntroduction(alice, bob, charlie, "Collaborating on Hermjoll", IntroductionCapKind.Both).Value!;
        var vouch = service.VouchIntroduction(req, "Alice is my teammate").Value!;

        // Before Charlie petnames Alice, Zooko-safe DisplayIdentity shows Layer 3 Introduction Provenance!
        var layer3 = service.ResolveDisplayIdentity(charlie, alice).Value!;
        Assert.Equal(DisplayIdentityLayer.IntroductionProvenance, layer3.Layer);
        Assert.Equal("Alice (introduced by Bob)", layer3.DisplayText);

        // Charlie accepts introduction -> Alice gets ContactCap + CommentCap scoped to "/journal/".
        var grant = service.AcceptIntroduction(vouch, namespacePrefix: "/journal/").Value!;
        Assert.True(service.AuthorizeContact(alice, charlie, grant).Succeeded);
        Assert.True(service.AuthorizeComment(alice, charlie, "/journal/2026", grant).Succeeded);
        // Outside namespace prefix -> rejected!
        Assert.Equal(IdentityErrorCodes.IntroductionRequired, service.AuthorizeComment(alice, charlie, "/private/notes", grant).ErrorCode);

        // Revoking Membrane RevokeHandle cuts Alice's access in O(1)!
        Assert.True(grant.RevokeHandle!.Revoke());
        Assert.Equal(IdentityErrorCodes.IntroductionRequired, service.AuthorizeContact(alice, charlie, grant).ErrorCode);

        // DeclineIntroduction issues zero capability.
        var req2 = service.RequestIntroduction(alice, bob, charlie, "Second try").Value!;
        var vouch2 = service.VouchIntroduction(req2, "Again").Value!;
        Assert.True(service.DeclineIntroduction(vouch2).Succeeded);
        Assert.Equal(IdentityErrorCodes.IntroductionRequired, service.AuthorizeContact(alice, charlie).ErrorCode);

        // 4. Shared-Domain AutoIntroPolicy + membership revocation cut!
        Assert.True(service.IssueMembershipCert(domShared, alice).Succeeded);
        Assert.True(service.IssueMembershipCert(domShared, charlie).Succeeded);
        Assert.True(service.AuthorizeContact(alice, charlie).Succeeded);
        Assert.True(service.AuthorizeComment(alice, charlie, "/shared/topic").Succeeded);
        Assert.True(service.RevokeMembership(domShared, alice).Succeeded);
        Assert.Equal(IdentityErrorCodes.IntroductionRequired, service.AuthorizeContact(alice, charlie).ErrorCode);

        // 5. Zooko-Safe Naming & Petname Anti-Spoofing!
        Assert.True(service.SetPetname(alice, mom, "Mom").Succeeded);
        Assert.True(service.SetPetname(alice, domShared, "tisher-household").Succeeded);
        Assert.True(service.RegisterDomainDirectoryEntry(domShared, charlie, "charlie").Succeeded);
        Assert.True(service.IssueMembershipCert(domShared, alice).Succeeded);

        // Layer 1: Local Petname
        var momDisplay = service.ResolveDisplayIdentity(alice, mom).Value!;
        Assert.Equal(DisplayIdentityLayer.LocalPetname, momDisplay.Layer);
        Assert.Equal("Mom", momDisplay.DisplayText);

        // Layer 2: Domain Directory Entry
        var dirDisplay = service.ResolveDisplayIdentity(alice, charlie).Value!;
        Assert.Equal(DisplayIdentityLayer.DomainDirectory, dirDisplay.Layer);
        Assert.Equal("charlie@tisher-household", dirDisplay.DisplayText);

        // Layer 4 Anti-Spoofing: Mallory self-claims "Mom", MUST render as Layer 4 "~Mom [xxxx-xxxx]", NEVER Layer 1!
        var spoofDisplay = service.ResolveDisplayIdentity(alice, mallory).Value!;
        Assert.Equal(DisplayIdentityLayer.UnverifiedSelfClaim, spoofDisplay.Layer);
        Assert.Equal($"~Mom [{mallory.ToShortFingerprint()}]", spoofDisplay.DisplayText);
        Assert.NotEqual(momDisplay.DisplayText, spoofDisplay.DisplayText);
    }

    [Fact]
    public void ShamirSecretSharing_AndHybridKem_RoundTripAndValidateInputs()
    {
        var secret = Encoding.UTF8.GetBytes("0123456789abcdef0123456789abcdef");
        var shares = ShamirSecretSharing.Split(secret, thresholdM: 3, totalSharesN: 5, new DeterministicNetworkRng(99));
        Assert.Equal(5, shares.Length);

        var recoveredA = ShamirSecretSharing.Combine([shares[0], shares[1], shares[2]]);
        var recoveredB = ShamirSecretSharing.Combine([shares[1], shares[3], shares[4]]);
        Assert.Equal(secret, recoveredA);
        Assert.Equal(secret, recoveredB);

        Assert.Throws<ArgumentException>(() => ShamirSecretSharing.Split([], 2, 3));
        Assert.Throws<ArgumentOutOfRangeException>(() => ShamirSecretSharing.Split(secret, 4, 3));
        Assert.Throws<ArgumentException>(() => ShamirSecretSharing.Combine([]));
        Assert.Throws<ArgumentException>(() => ShamirSecretSharing.Combine([shares[0], shares[0]]));

        using var kem = HybridKemKeyPair.Generate();
        var aad = "aad-context"u8;
        var env = HybridKemKeyPair.Seal(kem.X25519PublicKey.Span, kem.MlKemPublicKey.Span, secret, aad);
        Assert.True(kem.TryOpen(env, aad, out var opened));
        Assert.Equal(secret, opened);
        Assert.False(kem.TryOpen(env, "wrong-aad"u8, out _));
        env[^1] ^= 0x01;
        Assert.False(kem.TryOpen(env, aad, out _));
    }
}
