using System.Collections.Immutable;
using System.Text;
using Hermjoll.Network.CacheEngine.Cache;
using Hermjoll.Network.CacheEngine.Store;
using Hermjoll.Network.CacheEngine.Transport;
using Hermjoll.OS.IdentityPayments.Identity;
using Hermjoll.OS.IdentityPayments.Payments;
using Hermjoll.OS.Integration.Tests.Cluster;
using Hermjoll.OS.Microkernel.Boot;
using Hermjoll.OS.Microkernel.Capabilities;
using Hermjoll.OS.Microkernel.Isolation;
using Hermjoll.OS.Persistence.Checkpoints;
using Hermjoll.OS.Persistence.ChipMem;
using Laeradr.Isa.Model;
using Laeradr.Peripherals.Audio.Core;
using Laeradr.Peripherals.Audio.Mixer;
using Laeradr.Peripherals.Bus;
using Laeradr.Simulator.Tile;
using Xunit;

namespace Hermjoll.OS.Integration.Tests.Security;

public sealed class CapabilityConfinementAndSecurityTests
{
    private const string WorkerSource = """
        func Main yields i32
            ret 123
        end
        """;

    [Fact]
    public async Task UnprivilegedCompartment_CannotForgeOsCap_CrossCompartmentPersistence_BudgetCap_OrAudioTap()
    {
        using var cluster = new VirtualOsCluster(nodeCount: 2, shareIdentityService: true);
        var node = cluster[0];

        var (codeHash, entryIdx, _) = node.CompileAndStoreVerdandi(WorkerSource);
        var budget = new BudgetSlice(8_192, 2_048, 256 * 1024, 4, 16, PriorityClass.Interactive, TilePlacement.AutoSpread);

        var spVictim = node.Microkernel.SpawnCompartment(new SpawnRequest(
            CompartmentManager.RootCompartmentId, codeHash, entryIdx, budget, RestartPolicy.OneForOne, [], "VictimApp")).Value!;
        var spAttacker = node.Microkernel.SpawnCompartment(new SpawnRequest(
            CompartmentManager.RootCompartmentId, codeHash, entryIdx, budget, RestartPolicy.OneForOne, [], "AttackerApp")).Value!;

        Assert.True(node.Microkernel.TryGetCompartment(spVictim.CompartmentId, out var victimComp));
        Assert.True(node.Microkernel.TryGetCompartment(spAttacker.CompartmentId, out var attackerComp));

        // 1. POLA confinement: non-root compartment CANNOT conjure raw OsCaps when spawning a child!
        var forgedHwCap = OsCap.FromHardware(spVictim.ControlCap, OsResourceKind.Actor, "ForgedControl");
        var forgeSpawn = node.Microkernel.SpawnCompartment(new SpawnRequest(
            spAttacker.CompartmentId,
            codeHash,
            entryIdx,
            budget with { StepsPerEpoch = 2_048, MaxNodeSlots = 512, MaxBufferBytes = 32 * 1024, MaxActors = 1 },
            RestartPolicy.TerminateSilent,
            InitialCaps: [forgedHwCap],
            Label: "ForgedChild",
            LoadIntoSimulator: false));
        Assert.False(forgeSpawn.Succeeded);
        Assert.Equal(CapErrorCodes.PermissionDenied, forgeSpawn.ErrorCode);

        // Attacker also cannot use untagged forged CapabilityToken to control Victim or open Victim's InspectPort.
        var untaggedToken = new CapabilityToken(victimComp!.ControlActorId, victimComp.Generation, CapPermissions.All, IsCapabilityTagged: false);
        Assert.Equal(CapErrorCodes.Revoked, node.Microkernel.FreezeCompartment(untaggedToken, victimComp.Id).ErrorCode);
        Assert.Equal(CapErrorCodes.ScopeViolation, node.Microkernel.OpenInspectPort(spAttacker.InspectCap, victimComp.Id).ErrorCode);

        // 2. Cross-compartment persistence isolation: Attacker's persist_cap CANNOT trigger/list/restore Victim's checkpoints!
        node.Persistence.RegisterMicrokernelCompartment(victimComp, spVictim.ControlCap, encryptRegions: true);
        node.Persistence.RegisterMicrokernelCompartment(attackerComp!, spAttacker.ControlCap, encryptRegions: true);
        node.Pager.RegisterRegion(victimComp.Id, 0, 0, 8, PinClass.HotChip, isResidentT0: true, isDirty: true, liveImage: MultiNodeOsClusterTests.CreateTestRegionImage(0, 10));
        var victimChk = await node.Persistence.TriggerCheckpointAsync(victimComp.Id);
        Assert.True(victimChk.Succeeded);

        var attackerPersistCap = node.Persistence.MintCompartmentCapability(attackerComp!.Id);
        var crossList = await node.Persistence.DispatchAbiCommandAsync(
            attackerPersistCap,
            new PersistenceAbiRequest(PersistenceCommandIds.ListCheckpointHistory, CompartmentId: victimComp.Id));
        Assert.False(crossList.Succeeded);
        Assert.Equal(CapErrorCodes.ScopeViolation, crossList.ErrorCode);

        var crossRestore = await node.Persistence.DispatchAbiCommandAsync(
            attackerPersistCap,
            new PersistenceAbiRequest(PersistenceCommandIds.RestoreCheckpoint, CompartmentId: victimComp.Id, TargetCheckpointHash: victimChk.Value!.CheckpointHash));
        Assert.False(crossRestore.Succeeded);
        Assert.Equal(CapErrorCodes.ScopeViolation, crossRestore.ErrorCode);

        // 3. Cross-compartment BudgetCap isolation: Attacker cannot spend Victim's BudgetCap or forge a PaymentCapHandle!
        var adapter = (InMemorySettlementAdapter)node.SettlementAdapter;
        var victimPrincipal = node.DefaultPersonaId;
        var providerPrincipal = cluster[1].DefaultPersonaId;
        Assert.True(adapter.FundAccount(victimPrincipal, CurrencyIds.EnergyCredit, 10_000).Succeeded);
        var chan = node.Payments.OpenChannel(victimPrincipal, providerPrincipal, CurrencyIds.EnergyCredit, 5_000, node.NetworkClock.NowTicks + 100_000).Value!;
        var quote = node.Payments.CreateSignedPriceQuote(providerPrincipal, MeteredResourceKind.StoragePinEpoch, CurrencyIds.EnergyCredit, 4096, 100, node.NetworkClock.NowTicks + 100_000).Value!;

        var forgedPayHandle = new PaymentCapHandle(999_999);
        var forgedSpend = node.Payments.AuthorizeSpend(forgedPayHandle, chan.ChannelId, quote, units: 1, ContentHash.ComputeSha256("r"u8));
        Assert.False(forgedSpend.Succeeded);
        Assert.Equal(PaymentErrorCodes.Revoked, forgedSpend.ErrorCode);

        // Attacker's own PaymentCap bound to Attacker's principal cannot spend from Victim's channel!
        var attackerPersona = node.Identity.CreatePersona(node.DefaultDomainId, sigAlg: SigAlg.Ed25519).Value!.PersonaId;
        var (attackerPayCap, _) = node.Payments.MintPaymentCap(attackerPersona, CurrencyIds.EnergyCredit, 5_000).Value;
        var stolenChannelSpend = node.Payments.AuthorizeSpend(attackerPayCap, chan.ChannelId, quote, units: 1, ContentHash.ComputeSha256("r"u8));
        Assert.False(stolenChannelSpend.Succeeded);
        Assert.Equal(PaymentErrorCodes.QuoteExpiredOrInvalid, stolenChannelSpend.ErrorCode);

        // 4. Audio DSP confinement: Attacker's AudioInputCap / AudioTapCap CANNOT submit or tap another node!
        var (_, inA, inB, tapInfo, capA, _, tapCap) = MultiNodeOsClusterTests.SetupMultiStreamAudioGraph(node);
        const uint frames = AudioDspConstants.DefaultQuantumFrames;
        Assert.True(BufferCap.TryReadFrom(capA.AllocAudioBuffer(frames, 2, SampleFormat.Float32Planar).PayloadBytes.Span, out var bufA));
        Assert.True(BufferCap.TryReadFrom(tapCap.AllocAudioBuffer(frames, 2, SampleFormat.Float32Planar).PayloadBytes.Span, out var tapBuf));

        // Submitting to Victim's InputStream (inB) using Attacker's AudioInputCap (bound to inA) fails PermissionDenied!
        var crossSubmit = capA.SubmitInputBufferForNode(new AudioBufferSubmission(bufA, inB.NodeId, frames, 2, SampleFormat.Float32Planar));
        Assert.False(crossSubmit.Succeeded);
        Assert.Equal(HardwareErrorCodes.PermissionDenied, crossSubmit.ErrorCode);

        // Tapping another node via AudioTapCap fails PermissionDenied!
        var crossTap = tapCap.PostTapBufferForNode(new AudioBufferSubmission(tapBuf, inB.NodeId, frames, 2, SampleFormat.Float32Planar));
        Assert.False(crossTap.Succeeded);
        Assert.Equal(HardwareErrorCodes.PermissionDenied, crossTap.ErrorCode);
        Assert.NotEqual(inB.NodeId, tapInfo.NodeId);
    }

    [Fact]
    public async Task SingleMembraneRevoke_TransitivelySevers_Ipc_Persistence_PaymentBudget_AndAudioTapSimultaneously()
    {
        using var cluster = new VirtualOsCluster(nodeCount: 2, shareIdentityService: true);
        var node = cluster[0];

        var (codeHash, entryIdx, _) = node.CompileAndStoreVerdandi(WorkerSource);
        var budget = new BudgetSlice(8_192, 2_048, 256 * 1024, 4, 16, PriorityClass.Interactive, TilePlacement.AutoSpread);
        var sp = node.Microkernel.SpawnCompartment(new SpawnRequest(
            CompartmentManager.RootCompartmentId, codeHash, entryIdx, budget, RestartPolicy.OneForOne, [], "GuestCompartment")).Value!;
        Assert.True(node.Microkernel.TryGetCompartment(sp.CompartmentId, out var comp));

        // 1. Cross-compartment IPC handle
        var ipcTargetActor = node.Microkernel.SpawnActorInCompartment(sp.CompartmentId).Value;
        var ipcCap = OsCap.FromHardware(new CapabilityToken(ipcTargetActor, 1, CapPermissions.Send | CapPermissions.Read | CapPermissions.Write | CapPermissions.Attenuate), OsResourceKind.Actor, "PeerIPC");

        // 2. Persistence ABI handle
        node.Persistence.RegisterMicrokernelCompartment(comp!, sp.ControlCap, encryptRegions: true);
        node.Pager.RegisterRegion(comp!.Id, 0, 0, 4, PinClass.HotChip, isResidentT0: true, isDirty: true, liveImage: MultiNodeOsClusterTests.CreateTestRegionImage(0, 77, 4));
        var persistCap = node.Persistence.MintCompartmentCapability(comp.Id);
        var persistOsCap = OsCap.FromHardware(new CapabilityToken(comp.PrimaryActorId, comp.Generation, CapPermissions.Send | CapPermissions.Read | CapPermissions.Write | CapPermissions.Attenuate), OsResourceKind.StorageScope, "PersistABI");

        // 3. Payment BudgetCap handle
        var adapter = (InMemorySettlementAdapter)node.SettlementAdapter;
        var payer = node.DefaultPersonaId;
        var payee = cluster[1].DefaultPersonaId;
        Assert.True(adapter.FundAccount(payer, CurrencyIds.EnergyCredit, 5_000).Succeeded);
        var chan = node.Payments.OpenChannel(payer, payee, CurrencyIds.EnergyCredit, 2_000, node.NetworkClock.NowTicks + 100_000).Value!;
        var quote = node.Payments.CreateSignedPriceQuote(payee, MeteredResourceKind.ComputeSteps, CurrencyIds.EnergyCredit, 1_000, 100, node.NetworkClock.NowTicks + 100_000).Value!;
        var (payHandle, payRevoke) = node.Payments.MintPaymentCap(payer, CurrencyIds.EnergyCredit, 1_000).Value;
        var payOsCap = OsCap.FromHardware(new CapabilityToken(comp.PrimaryActorId, comp.Generation, CapPermissions.Send | CapPermissions.Write | CapPermissions.Attenuate), OsResourceKind.PaymentChannel, "BudgetCap");

        // 4. AudioTapCap handle
        var (_, _, _, _, _, _, tapCap) = MultiNodeOsClusterTests.SetupMultiStreamAudioGraph(node);
        var audioOsCap = OsCap.FromHardware(new CapabilityToken(tapCap.TargetActorId, node.AudioDsp.Generation, CapPermissions.Send | CapPermissions.Receive | CapPermissions.Write | CapPermissions.Attenuate), OsResourceKind.Device, "AudioTap");

        // Wrap ALL FOUR capabilities inside ONE shared Membrane!
        var table = comp.Capabilities;
        var hIpc = table.Insert(ipcCap);
        var hPersist = table.Insert(persistOsCap);
        var hPay = table.Insert(payOsCap);
        var hAudio = table.Insert(audioOsCap);

        var wrapped = table.WrapInMembrane([hIpc, hPersist, hPay, hAudio]);
        Assert.True(wrapped.Succeeded);
        var (handles, membraneRevoke, membrane) = wrapped.Value;
        var (mIpc, mPersist, mPay, mAudio) = (handles[0], handles[1], handles[2], handles[3]);

        // Also derive a transitive child capability through mIpc!
        var ctx = new CaveatEvaluationContext(ClockTicks: node.NetworkClock.NowTicks);
        var derived = table.AuthorizeAndInvoke(mIpc, CapPermissions.Send, ctx, _ => CapResult.Ok(
            new CapInvocationResponse(
                ReadOnlyMemory<byte>.Empty,
                OsCap.FromHardware(new CapabilityToken(ipcTargetActor, 1, CapPermissions.Send), OsResourceKind.Actor, "TransitiveChild"))));
        Assert.True(derived.Succeeded);
        var transitiveChildHandle = derived.Value.ReturnedCapHandle!.Value;

        // Before revocation: all 4 subsystems operate cleanly through the Membrane!
        Assert.Equal(CapErrorCodes.None, table.Authorize(mIpc, CapPermissions.Send, ctx));
        Assert.Equal(CapErrorCodes.None, table.Authorize(transitiveChildHandle, CapPermissions.Send, ctx));

        var persistBefore = table.AuthorizeAndInvoke(mPersist, CapPermissions.Send | CapPermissions.Write, ctx, _ =>
        {
            var r = node.Persistence.DispatchAbiCommandAsync(persistCap, new PersistenceAbiRequest(PersistenceCommandIds.TriggerCheckpoint, CompartmentId: comp.Id)).GetAwaiter().GetResult();
            return r.Succeeded ? CapResult.Ok(new CapInvocationResponse(ReadOnlyMemory<byte>.Empty)) : CapResult.Fail<CapInvocationResponse>(r.ErrorCode);
        });
        Assert.True(persistBefore.Succeeded);

        var payBefore = table.AuthorizeAndInvoke(mPay, CapPermissions.Send | CapPermissions.Write, ctx, _ =>
        {
            var r = node.Payments.AuthorizeSpend(payHandle, chan.ChannelId, quote, 1, ContentHash.ComputeSha256("ok"u8));
            return r.Succeeded ? CapResult.Ok(new CapInvocationResponse(r.Value!.Encode())) : CapResult.Fail<CapInvocationResponse>(r.ErrorCode);
        });
        Assert.True(payBefore.Succeeded);

        var audioBefore = table.AuthorizeAndInvoke(mAudio, CapPermissions.Send | CapPermissions.Receive, ctx, _ =>
        {
            var r = tapCap.ConfigureMetering(intervalQuanta: 1, includeSpectrum: false);
            return r.Succeeded ? CapResult.Ok(new CapInvocationResponse(ReadOnlyMemory<byte>.Empty)) : CapResult.Fail<CapInvocationResponse>(r.ErrorCode);
        });
        Assert.True(audioBefore.Succeeded);

        // Single atomic O(1) Membrane revocation cascade!
        Assert.True(membraneRevoke.Revoke());
        Assert.True(membrane.IsRevoked);
        Assert.False(membraneRevoke.Revoke()); // Linear RevokeHandle cannot fire twice.

        // IMMEDIATELY after single Membrane revocation (BEFORE any separate native revocation hooks!),
        // EVERY membrane-wrapped handle AND transitive child fails closed with Revoked!
        Assert.Equal(CapErrorCodes.Revoked, table.Authorize(mIpc, CapPermissions.Send, ctx));
        Assert.Equal(CapErrorCodes.Revoked, table.Authorize(transitiveChildHandle, CapPermissions.Send, ctx));
        Assert.Equal(CapErrorCodes.Revoked, table.Authorize(mPersist, CapPermissions.Send | CapPermissions.Write, ctx));
        Assert.Equal(CapErrorCodes.Revoked, table.Authorize(mPay, CapPermissions.Send | CapPermissions.Write, ctx));
        Assert.Equal(CapErrorCodes.Revoked, table.Authorize(mAudio, CapPermissions.Send | CapPermissions.Receive, ctx));

        // Now propagate revocation into native caretaker handles to verify direct subsystem handles also enforce Revoked.
        node.Persistence.RevokeCapability(persistCap.CapId);
        payRevoke.Revoke();
        tapCap.Revoke();

        var directPersistAfter = await node.Persistence.DispatchAbiCommandAsync(
            persistCap,
            new PersistenceAbiRequest(PersistenceCommandIds.ListCheckpointHistory, CompartmentId: comp.Id));
        Assert.Equal(CapErrorCodes.Revoked, directPersistAfter.ErrorCode);

        var directPayAfter = node.Payments.AuthorizeSpend(payHandle, chan.ChannelId, quote, 1, ContentHash.ComputeSha256("after"u8));
        Assert.Equal(PaymentErrorCodes.Revoked, directPayAfter.ErrorCode);

        Assert.False(tapCap.IsLive);
        Assert.Equal(HardwareErrorCodes.Revoked, tapCap.ConfigureMetering(1).ErrorCode);
    }

    [Fact]
    public void LocalArgon2VaultGate_BlocksUntilUnlock_AndOwnershipTransferAndKeyResetRevokeOldKeys()
    {
        var clock = new VirtualNetworkClock(initialMilliseconds: 20_000);
        var rng = new DeterministicNetworkRng(0xBEEF_1234UL);
        using var identity = new IdentityService(clock, rng);

        var pass = "strong-local-vault-passphrase"u8;
        var wrongPass = "wrong-passphrase"u8;
        var (vaultOwner, _) = identity.InitializeLocalVault(pass, Argon2IdParameters.FastInteractive);

        // 1. Boots strictly Locked; signing, Domain creation, and private key export are blocked!
        Assert.Equal(VaultLockState.Locked, identity.GetVaultLockState(vaultOwner));
        Assert.Equal(IdentityErrorCodes.VaultLocked, identity.CreateDomain(vaultOwner: vaultOwner).ErrorCode);
        Assert.Equal(IdentityErrorCodes.VaultLocked, identity.UnlockDeviceVault(AuthFactorKind.Passphrase, wrongPass, vaultOwner).ErrorCode);
        Assert.Equal(IdentityErrorCodes.KeyIsolationViolation, identity.TryExportPrivateKey(vaultOwner).ErrorCode);

        // Unlock with valid Argon2id passphrase succeeds.
        Assert.True(identity.UnlockDeviceVault(AuthFactorKind.Passphrase, pass, vaultOwner).Succeeded);
        Assert.Equal(VaultLockState.Unlocked, identity.GetVaultLockState(vaultOwner));

        // 2. Create two Domains, a Persona, enroll a device, and verify 3-tier PQ chain + Shamir recovery policy.
        var familyDomain = identity.CreateDomain(autoIntroPolicy: AutoIntroPolicy.AllowMembersToContact, sigAlg: SigAlg.HybridEd25519MlDsa65, vaultOwner: vaultOwner).Value!.DomainId;
        var personalDomain = identity.CreateDomain(autoIntroPolicy: AutoIntroPolicy.Deny, sigAlg: SigAlg.HybridEd25519MlDsa65, vaultOwner: vaultOwner).Value!.DomainId;
        var persona = identity.CreatePersona(familyDomain, ContactPolicy.RequireIntroduction, SigAlg.HybridEd25519MlDsa65, "Alice", vaultOwner).Value!;
        var guardian1 = identity.CreatePersona(familyDomain, sigAlg: SigAlg.Ed25519, selfClaimName: "Guardian1", vaultOwner: vaultOwner).Value!.PersonaId;
        var guardian2 = identity.CreatePersona(familyDomain, sigAlg: SigAlg.Ed25519, selfClaimName: "Guardian2", vaultOwner: vaultOwner).Value!.PersonaId;

        var oldNodeId = NodeId.Derive(SigAlg.Ed25519, SigningKeyPair.Generate(SigAlg.Ed25519).PublicKey.Span);
        var enrolled = identity.EnrollDevice(persona.PersonaId, oldNodeId, deviceLeaseTicks: 1_000_000, signingSubkeyLeaseTicks: 500_000, sigAlg: SigAlg.Ed25519, vaultOwner: vaultOwner).Value!;

        var digest = ContentHash.ComputeSha256("important-os-payload"u8);
        var digestBytes = new byte[ContentHash.ByteLength];
        digest.WriteTo(digestBytes);

        // Sign while unlocked succeeds and verifies via 3-tier cert chain!
        var sigBefore = identity.SignPayload(persona.PersonaId, digestBytes, oldNodeId, vaultOwner).Value!;
        Assert.True(identity.VerifyThreeTierChain(persona.PersonaId, enrolled.DeviceCert, enrolled.SigningCert, digestBytes, sigBefore.Signature.Span, clock.NowTicks).Succeeded);

        // Re-lock vault -> signing fails closed with VaultLocked!
        Assert.True(identity.LockDeviceVault(vaultOwner).Succeeded);
        Assert.Equal(IdentityErrorCodes.VaultLocked, identity.SignPayload(persona.PersonaId, digestBytes, oldNodeId, vaultOwner).ErrorCode);

        // Unlock again to perform Persona ownership transfer + PersonaKeyResetCert!
        Assert.True(identity.UnlockDeviceVault(AuthFactorKind.Passphrase, pass, vaultOwner).Succeeded);

        // Configure 2-of-2 Shamir/guardian recovery policy + Introduction/Petname Zooko resolution.
        using var g1Kem = HybridKemKeyPair.Generate();
        using var g2Kem = HybridKemKeyPair.Generate();
        var recPolicy = identity.ConfigureRecoveryPolicy(
            persona.PersonaId,
            thresholdM: 2,
            guardians: [(guardian1, g1Kem.X25519PublicKey, g1Kem.MlKemPublicKey), (guardian2, g2Kem.X25519PublicKey, g2Kem.MlKemPublicKey)],
            timeLockDelayTicks: 500,
            vaultOwner: vaultOwner);
        Assert.True(recPolicy.Succeeded);
        Assert.True(identity.SetPetname(guardian1, persona.PersonaId, "Sister Alice", vaultOwner).Succeeded);
        var dispId = identity.ResolveDisplayIdentity(guardian1, persona.PersonaId);
        Assert.True(dispId.Succeeded);
        Assert.Equal(DisplayIdentityLayer.LocalPetname, dispId.Value!.Layer);
        Assert.Equal("Sister Alice", dispId.Value.DisplayText);

        // Step A: Persona ownership transfer (FamilyDomain -> PersonalDomain) preserves immutable PrincipalId and rotates root key!
        var transfer = identity.TransferPersonaOwnership(
            persona.PersonaId,
            familyDomain,
            personalDomain,
            notAfterTicks: clock.NowTicks + 60_000,
            rotateRootKey: true,
            vaultOwner: vaultOwner);
        Assert.True(transfer.Succeeded);
        Assert.Equal(persona.PersonaId, transfer.Value!.PersonaId);
        Assert.Equal(personalDomain, transfer.Value.OwnerDomainId);

        // Old device cert signed by the previous root key is now invalid against the rotated Persona root key!
        Assert.False(identity.VerifyThreeTierChain(persona.PersonaId, enrolled.DeviceCert, enrolled.SigningCert, digestBytes, sigBefore.Signature.Span, clock.NowTicks).Succeeded);

        // Step B: Owned-Persona key reset (PersonaKeyResetCert) by new owning Domain revokes all prior devices after timelock!
        var newDeviceNodeId = NodeId.Derive(SigAlg.Ed25519, SigningKeyPair.Generate(SigAlg.Ed25519).PublicKey.Span);
        var resetInit = identity.ResetOwnedPersonaKey(
            persona.PersonaId,
            personalDomain,
            newDeviceNodeId,
            newDeviceLeaseTicks: 1_000_000,
            minDelayTicks: 1_000,
            newSigAlg: SigAlg.Ed25519,
            vaultOwner: vaultOwner);
        Assert.True(resetInit.Succeeded);

        // Advance past timelock and finalize!
        clock.AdvanceMilliseconds(1_500);
        var finalized = identity.FinalizeOwnedPersonaKeyReset(persona.PersonaId, vaultOwner);
        Assert.True(finalized.Succeeded);

        // Old device cannot sign or verify; new device signs & verifies cleanly!
        Assert.Equal(IdentityErrorCodes.DeviceRevoked, identity.SignPayload(persona.PersonaId, digestBytes, oldNodeId, vaultOwner).ErrorCode);
        Assert.False(identity.VerifyPrincipalSignature(persona.PersonaId, sigBefore.SigAlg, digestBytes, sigBefore.Signature.Span, clock.NowTicks));

        var sigAfter = identity.SignPayload(persona.PersonaId, digestBytes, newDeviceNodeId, vaultOwner);
        Assert.True(sigAfter.Succeeded);
        Assert.True(identity.VerifyPrincipalSignature(persona.PersonaId, sigAfter.Value!.SigAlg, digestBytes, sigAfter.Value.Signature.Span, clock.NowTicks));
    }

    [Fact]
    public async Task UntrustedT3Pinner_StoresOnlyAeadCiphertext_AndWrongReadCapNeverDeletesIntactBlocks()
    {
        using var cluster = new VirtualOsCluster(nodeCount: 2);
        var sessions = await cluster.ConnectFullMeshAsync();
        var owner = cluster[0];
        var untrustedPinner = cluster[1];

        var secretMarker = Encoding.UTF8.GetBytes("TOP-SECRET-HERMJOLL-PLAINTEXT-KEY-MATERIAL-42");
        var plainLeaf = HermjollObject.CreateRawLeaf(secretMarker);

        var encRes = owner.RegionStore.StoreEncryptedObject(compartmentId: 1, plainLeaf);
        Assert.True(encRes.Succeeded);
        var cipherHash = encRes.Value.CiphertextHash;
        var validReadCap = encRes.Value.ReadCap;

        // Replicate encrypted block to untrusted T3 pinner over VirtualSwitchBackend + FLIP.
        Assert.True(owner.T2Store.TryGet(cipherHash, out var cipherObj));
        var pushRes = await cluster.RunWithDrainAsync(owner.FlipNode.PushBlockAsync(sessions[0][1], cipherObj!));
        Assert.Equal(QuotaDecisionKind.Allow, pushRes.Decision);

        // Verify the untrusted pinner holds ONLY ciphertext (zero plaintext bytes anywhere on disk/store!).
        Assert.True(untrustedPinner.T2Store.TryGet(cipherHash, out var pinnedRaw));
        Assert.True(pinnedRaw!.IsEncrypted);
        Assert.Equal(-1, pinnedRaw.RawEnvelope.Span.IndexOf(secretMarker));

        // Missing ReadCap -> fails closed without deleting or corrupting the intact T2 block!
        var noCapRead = await untrustedPinner.RegionStore.ReadVerifiedObjectAsync(cipherHash, readCap: null, FreshnessMode.CacheOnly);
        Assert.False(noCapRead.Succeeded);
        Assert.True(untrustedPinner.T2Store.Contains(cipherHash));

        // Forged/wrong ReadCap key -> AEAD authentication fails without deleting the intact block!
        var badKey = new byte[ReadCap.KeyByteLength];
        badKey[0] = 0xDE;
        badKey[1] = 0xAD;
        var wrongReadCap = ReadCap.FromKeyBytes(cipherHash, badKey, validReadCap.CipherId, validReadCap.KeyMode);
        var wrongCapRead = await untrustedPinner.RegionStore.ReadVerifiedObjectAsync(cipherHash, wrongReadCap, FreshnessMode.CacheOnly);
        Assert.False(wrongCapRead.Succeeded);
        Assert.True(untrustedPinner.T2Store.Contains(cipherHash));
        Assert.Equal(0L, untrustedPinner.RegionStore.T2CorruptionDetectedCount);

        // Authorized ReadCap decrypts the exact intact plaintext block cleanly!
        var validRead = await untrustedPinner.RegionStore.ReadVerifiedObjectAsync(cipherHash, validReadCap, FreshnessMode.CacheOnly);
        Assert.True(validRead.Succeeded);
        Assert.True(validRead.Value!.Payload.Span.SequenceEqual(secretMarker));
    }
}
