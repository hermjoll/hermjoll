using System.Buffers.Binary;
using System.Text;
using Hermjoll.Native.Identity;
using Hermjoll.Native.Payments;
using Laeradr.Isa.Model;
using Laeradr.Isa.Validator;
using Laeradr.Peripherals.Bus;
using Laeradr.Peripherals.Storage;
using Laeradr.Simulator;
using Laeradr.Simulator.Scaled;
using Laeradr.Simulator.Tile;
using Org.BouncyCastle.Crypto.Digests;
using Org.BouncyCastle.Crypto.Prng;
using Org.BouncyCastle.Security;
using Xunit;

namespace Hermjoll.Native.IdPay.Tests;

/// <summary>
/// Zero-mock on-chip tests executing pure native Verdandi three-tier identity (<c>id/hierarchy</c>),
/// <c>Argon2id</c> + <c>ChaCha20-Poly1305</c> Vault Gate (<c>id/vault_gate</c>), and online/offline
/// introductions (<c>id/introductions</c>) directly on <c>8x8</c> BSP <see cref="ChipSimulator"/>
/// against live <see cref="CryptoEdgeActor"/>, <see cref="EntropyEdgeActor"/>,
/// <see cref="DiskEdgeActor"/>, and <see cref="ClockEdgeActor"/> hardware edge tiles!
/// </summary>
public sealed class NativeIdentityAndVaultTests
{
    private static uint FindTemplate(LaeradrContainer container, string name)
    {
        for (var i = 0; i < container.Templates.Length; i++)
        {
            if (string.Equals(container.Templates[i].Name, name, StringComparison.Ordinal))
            {
                return (uint)i;
            }
        }

        throw new InvalidOperationException($"Template '{name}' not found.");
    }

    private static int PackTuple(TileEngine tile, ReadOnlySpan<int> slots)
    {
        var current = slots[^1];
        for (var i = slots.Length - 2; i >= 0; i--)
        {
            var con = tile.AllocateCombNode(0);
            tile.LinkPorts(PortValue.FromSlot(con, PortSlot.Aux0), PortValue.FromSlot(slots[i], PortSlot.Principal));
            tile.LinkPorts(PortValue.FromSlot(con, PortSlot.Aux1), PortValue.FromSlot(current, PortSlot.Principal));
            current = con;
        }

        return current;
    }

    private static SecureRandom CreateSeededRng(ulong seed)
    {
        var gen = new DigestRandomGenerator(new Sha256Digest());
        gen.AddSeedMaterial(unchecked((long)seed));
        return new SecureRandom(gen);
    }

    private static SimValue RunPureDriverOnChip(
        string driverSource,
        ChipProfileKind profile = ChipProfileKind.DesktopNative,
        bool parallelBsp = true,
        ulong maxSteps = 10_000_000)
    {
        var linked = NativeIdentityCatalog.CompileAndLinkWithIdentity(driverSource, "id_driver");
        var container = linked.Container!;

        var val = IsaValidator.Validate(container, new ValidationOptions(VerifyContentHashes: true, AllowPrivilegedCapConstruction: false));
        Assert.True(val.IsSuccess, string.Join("; ", val.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));

        var cfg = SimulatorConfig.FromProfile(profile, maxSteps: maxSteps, enableSpilling: false);
        var sim = new ChipSimulator(container, cfg);
        sim.LoadEntry();
        var simRes = parallelBsp
            ? sim.RunParallel(maxSteps: (long)maxSteps, epochBatchSize: 128)
            : sim.Run(maxSteps);
        Assert.True(simRes.ReachedNormalForm, $"ChipSimulator did not reach normal form (interactions={simRes.TotalInteractions}).");
        var entryTpl = container.Templates[(int)container.EntryTemplateIndex!.Value];
        var outVal = entryTpl.RootPortCount >= 2 ? sim.ReadRootValue(1) : simRes.NormalForm;
        Assert.NotEqual(SimValueKind.Err, outVal.Kind);
        return outVal;
    }

    [Fact]
    public void ThreeTierIdentity_Transfer_GuardianRecovery_DeviceRevocation_And_ZookoPetnames_On_8x8_Chip()
    {
        const string driver = """
            import id/hierarchy as idh

            func Main yields bool
                let reg = idh.NewIdentityRegistry()

                // 1. Three-tier hierarchy: Machine Domain -> Personal/Household/Corp Domains -> Personas.
                let (m_st, machine_dom) = reg.CreateMachineDomain(root_key_hash = 0x1000_0001u64)
                let (hh_st, household_dom) = reg.CreateDomain(
                    parent_domain_id = machine_dom,
                    tier = idh.DomainTierPersonal(),
                    root_key_hash = 0x2000_0002u64,
                    auto_intro = idh.AutoIntroAllowMembers(),
                    peering = idh.PeeringFreeWithinDomain())
                let (pers_st, personal_dom) = reg.CreateDomain(
                    parent_domain_id = machine_dom,
                    tier = idh.DomainTierPersonal(),
                    root_key_hash = 0x3000_0003u64,
                    auto_intro = idh.AutoIntroDisabled(),
                    peering = idh.PeeringStandard())
                let (corp_st, corp_dom) = reg.CreateDomain(
                    parent_domain_id = 0u32,
                    tier = idh.DomainTierOrg(),
                    root_key_hash = 0x4000_0004u64,
                    auto_intro = idh.AutoIntroAllowMembers(),
                    peering = idh.PeeringDomainCredit())
                let ok_doms = (((m_st == 0u16) and (hh_st == 0u16)) and ((pers_st == 0u16) and (corp_st == 0u16))) and (reg.DomainCount() == 4u32)

                // Negative control: Domain cycle A -> B -> A MUST fail closed with ErrDomainCycle (0x8284)!
                let cyc_self = reg.ReparentDomain(domain_id = household_dom, new_parent_id = household_dom)
                let cyc_up = reg.ReparentDomain(domain_id = machine_dom, new_parent_id = household_dom)
                let ok_cycle = (cyc_self == idh.ErrDomainCycle()) and (cyc_up == idh.ErrDomainCycle())

                // 2. Create Personas + Multi-Domain MembershipCert association.
                let (p1_st, child_p) = reg.CreatePersona(owner_domain_id = household_dom, root_key_hash = 0xAAA1u64, sig_alg = idh.SigAlgHybridDefault())
                let (p2_st, alice_p) = reg.CreatePersona(owner_domain_id = personal_dom, root_key_hash = 0xBBB2u64, sig_alg = idh.SigAlgHybridDefault())
                let mem_st = reg.IssueMembership(domain_id = corp_dom, persona_id = child_p, role_tag = 7u32, not_after_ticks = 10_000u64)
                let mem_st2 = reg.IssueMembership(domain_id = corp_dom, persona_id = alice_p, role_tag = 8u32, not_after_ticks = 10_000u64)
                let shared_auto = reg.SharesAutoIntroDomain(persona_a = child_p, persona_b = alice_p, now_ticks = 500u64)
                let ok_personas = ((((p1_st == 0u16) and (p2_st == 0u16)) and ((mem_st == 0u16) and (mem_st2 == 0u16))) and shared_auto) and (reg.GetPersonaOwnerDomain(persona_id = child_p) == household_dom)

                // 3. OwnershipTransferCert: unilateral transfers MUST fail with ErrInvalidTransfer (0x8283)!
                let old_sig = reg.SignTransferOffer(persona_id = child_p, from_domain_id = household_dom, to_domain_id = personal_dom, from_key_epoch = 1u32, not_after_ticks = 2000u64)
                let new_sig = reg.SignTransferAccept(persona_id = child_p, from_domain_id = household_dom, to_domain_id = personal_dom, from_key_epoch = 1u32, new_root_key_hash = 0xAAA2u64, not_after_ticks = 2000u64)

                let only_old = idh.OwnershipTransferCert with
                    persona_id = child_p
                    from_domain_id = household_dom
                    to_domain_id = personal_dom
                    from_key_epoch = 1u32
                    new_root_key_hash = 0xAAA2u64
                    not_after_ticks = 2000u64
                    old_domain_sig = old_sig
                    new_domain_sig = 0u64
                end
                let only_new = idh.OwnershipTransferCert with
                    persona_id = child_p
                    from_domain_id = household_dom
                    to_domain_id = personal_dom
                    from_key_epoch = 1u32
                    new_root_key_hash = 0xAAA2u64
                    not_after_ticks = 2000u64
                    old_domain_sig = 0u64
                    new_domain_sig = new_sig
                end
                let unilat1 = reg.TransferPersonaOwnership(cert = only_old, now_ticks = 1000u64)
                let unilat2 = reg.TransferPersonaOwnership(cert = only_new, now_ticks = 1000u64)

                // Valid dual-signed transfer preserves PrincipalId (child_p), updates owner_domain_id & bumps key_epoch!
                let dual_cert = idh.OwnershipTransferCert with
                    persona_id = child_p
                    from_domain_id = household_dom
                    to_domain_id = personal_dom
                    from_key_epoch = 1u32
                    new_root_key_hash = 0xAAA2u64
                    not_after_ticks = 2000u64
                    old_domain_sig = old_sig
                    new_domain_sig = new_sig
                end
                let xfer_ok = reg.TransferPersonaOwnership(cert = dual_cert, now_ticks = 1000u64)
                let ok_transfer = (((unilat1 == idh.ErrInvalidTransfer()) and (unilat2 == idh.ErrInvalidTransfer())) and ((xfer_ok == 0u16) and (reg.GetPersonaOwnerDomain(persona_id = child_p) == personal_dom))) and ((reg.GetPersonaKeyEpoch(persona_id = child_p) == 2u32) and (reg.GetPersonaRootKey(persona_id = child_p) == 0xAAA2u64))

                // 4. PersonaKeyResetCert: external member domain (corp_dom) MUST fail closed with ErrInvalidCertChain!
                let bad_reset_sig = reg.SignPersonaKeyReset(signer_domain_id = corp_dom, persona_id = child_p, expected_key_epoch = 2u32, new_root_key_hash = 0xEEE1u64, min_delay_ticks = 0u64, issued_ticks = 1100u64)
                let bad_reset = idh.PersonaKeyResetCert with
                    persona_id = child_p
                    signer_domain_id = corp_dom
                    expected_key_epoch = 2u32
                    new_root_key_hash = 0xEEE1u64
                    min_delay_ticks = 0u64
                    issued_ticks = 1100u64
                    owner_sig = bad_reset_sig
                end
                let bad_reset_st = reg.ResetOwnedPersonaKey(cert = bad_reset, now_ticks = 1100u64)

                // Current owner domain (personal_dom) succeeds after min_delay_ticks!
                let good_reset_sig = reg.SignPersonaKeyReset(signer_domain_id = personal_dom, persona_id = child_p, expected_key_epoch = 2u32, new_root_key_hash = 0xAAA3u64, min_delay_ticks = 50u64, issued_ticks = 1200u64)
                let good_reset = idh.PersonaKeyResetCert with
                    persona_id = child_p
                    signer_domain_id = personal_dom
                    expected_key_epoch = 2u32
                    new_root_key_hash = 0xAAA3u64
                    min_delay_ticks = 50u64
                    issued_ticks = 1200u64
                    owner_sig = good_reset_sig
                end
                let too_early_st = reg.ResetOwnedPersonaKey(cert = good_reset, now_ticks = 1210u64)
                let good_reset_st = reg.ResetOwnedPersonaKey(cert = good_reset, now_ticks = 1260u64)
                let ok_reset = (((bad_reset_st == idh.ErrInvalidCertChain()) and (too_early_st == idh.ErrRecoveryThresholdNotMet())) and (good_reset_st == 0u16)) and (reg.GetPersonaRootKey(persona_id = child_p) == 0xAAA3u64)

                // 5. Per-device DeviceSubkey revocation isolation: revoking Device B keeps Device A valid!
                let (d1_st, dev_a) = reg.EnrollDeviceSubkey(persona_id = child_p, node_id = 101u64, subkey_hash = 0xD111u64, not_after_ticks = 5000u64)
                let (d2_st, dev_b) = reg.EnrollDeviceSubkey(persona_id = child_p, node_id = 102u64, subkey_hash = 0xD222u64, not_after_ticks = 5000u64)
                let rev_b_st = reg.RevokeDeviceSubkey(device_slot = dev_b)
                let val_a = reg.ValidateDeviceSubkey(device_slot = dev_a, persona_id = child_p, now_ticks = 1300u64)
                let val_b = reg.ValidateDeviceSubkey(device_slot = dev_b, persona_id = child_p, now_ticks = 1300u64)
                let ok_dev = (((d1_st == 0u16) and (d2_st == 0u16)) and ((rev_b_st == 0u16) and (val_a == 0u16))) and (val_b == idh.ErrDeviceRevoked())

                // 6. M-of-N Guardian Recovery (2-of-3): rejects non-guardian, duplicate vote, < M threshold, and active timelock!
                let cfg_rec = reg.ConfigureRecoveryPolicy(domain_id = personal_dom, threshold_m = 2u8, timelock_delay_ticks = 100u64, g0 = 10u32, g1 = 20u32, g2 = 30u32, g3 = 0u32, guardian_count = 3u8)
                let p_non_g = idh.ComputeGuardianVoteProof(domain_id = personal_dom, guardian_id = 99u32, proposed_new_key = 0x9999u64, domain_key_epoch = 1u32)
                let p_g10 = idh.ComputeGuardianVoteProof(domain_id = personal_dom, guardian_id = 10u32, proposed_new_key = 0x9999u64, domain_key_epoch = 1u32)
                let p_g20 = idh.ComputeGuardianVoteProof(domain_id = personal_dom, guardian_id = 20u32, proposed_new_key = 0x9999u64, domain_key_epoch = 1u32)
                let non_g = reg.SubmitGuardianRecoveryVote(guardian_id = 99u32, proposed_new_key = 0x9999u64, vote_proof = p_non_g, now_ticks = 2000u64)
                let v1 = reg.SubmitGuardianRecoveryVote(guardian_id = 10u32, proposed_new_key = 0x9999u64, vote_proof = p_g10, now_ticks = 2000u64)
                let dup_v = reg.SubmitGuardianRecoveryVote(guardian_id = 10u32, proposed_new_key = 0x9999u64, vote_proof = p_g10, now_ticks = 2001u64)
                let insuff = reg.FinalizeGuardianRecovery(now_ticks = 2500u64)
                let v2 = reg.SubmitGuardianRecoveryVote(guardian_id = 20u32, proposed_new_key = 0x9999u64, vote_proof = p_g20, now_ticks = 2005u64)
                let locked_tl = reg.FinalizeGuardianRecovery(now_ticks = 2050u64)
                let fin_ok = reg.FinalizeGuardianRecovery(now_ticks = 2150u64)
                let ok_rec = ((((cfg_rec == 0u16) and (non_g == idh.ErrInvalidCertChain())) and ((v1 == 0u16) and (dup_v == idh.ErrDuplicateGuardian()))) and (((insuff == idh.ErrRecoveryThresholdNotMet()) and (v2 == 0u16)) and ((locked_tl == idh.ErrRecoveryThresholdNotMet()) and (fin_ok == 0u16)))) and ((reg.GetDomainRootKey(domain_id = personal_dom) == 0x9999u64) and (reg.GetDomainKeyEpoch(domain_id = personal_dom) == 2u32))

                // 7. Zooko-safe PetnameBook & Domain Directory anti-spoofing!
                let _ = reg.SetPetname(target_principal = alice_p, petname_hash = 0xAAAA_1111u64)
                let _ = reg.RegisterDirectoryEntry(domain_id = corp_dom, target_principal = child_p, name_hash = 0xCCCC_2222u64)
                let disp_pet = reg.ResolveDisplayIdentity(target_principal = alice_p, trusted_domain_id = corp_dom, introducer_id = 0u32, self_claim_hash = 0x9999u64)
                let disp_dir = reg.ResolveDisplayIdentity(target_principal = child_p, trusted_domain_id = corp_dom, introducer_id = 0u32, self_claim_hash = 0x1111u64)
                // Stranger claiming Alice's exact local Petname hash MUST stay Unverified AND raise is_spoof_flagged!
                let disp_spoof = reg.ResolveDisplayIdentity(target_principal = 9u32, trusted_domain_id = corp_dom, introducer_id = 0u32, self_claim_hash = 0xAAAA_1111u64)
                let ok_zooko = (((disp_pet.trust_layer == idh.NameSourceLocalPetname()) and (disp_pet.resolved_name_hash == 0xAAAA_1111u64)) and ((disp_dir.trust_layer == idh.NameSourceDomainDir()) and (disp_dir.resolved_name_hash == 0xCCCC_2222u64))) and ((disp_spoof.trust_layer == idh.NameSourceUnverified()) and disp_spoof.is_spoof_flagged)

                ret (((ok_doms and ok_cycle) and (ok_personas and ok_transfer)) and ((ok_reset and ok_dev) and (ok_rec and ok_zooko)))
            end
            """;

        var result = RunPureDriverOnChip(driver, ChipProfileKind.DesktopNative, parallelBsp: true);
        Assert.True(result.AsBool());
    }

    [Fact]
    public void LiveArgon2idVaultGate_SealPersist_ColdReboot_WrongPassphraseZeroExposure_UnlockSign_AndLockZeroes_On_8x8_Chip()
    {
        const string driver = """
            import id/hierarchy as idh
            import id/hw_bridge as hw
            import id/vault_gate as vg

            // Phase 1: Boot locked -> verify signing fails closed -> generate real Ed25519 keypair via CryptoEdgeActor
            //          -> seal "HVLT" with live Entropy + Argon2id + ChaCha20-Poly1305 -> write to DiskEdgeActor + FlushBarrier!
            func Phase1SealVault
                entropy_cap : u64
                crypto_cap : u64
                disk_cap : u64
                clock_cap : u64
                buf_cap : u64
                buf_id : u32
                buf_gen : u32
                pass_len : u32
            yields (u16, u16, bool)
                let dma = hw.MakeDmaBuf(
                    cap_handle = buf_cap,
                    buffer_id = buf_id,
                    generation = buf_gen,
                    byte_length = 8192u32,
                    permissions = 24u16,
                    owner_actor_id = 0u32)

                let gate = vg.NewVaultGate(
                    vault_disk_block = 2u64,
                    max_attempts_before_lockout = 2u32,
                    base_backoff_ticks = 500u64,
                    idle_lock_timeout_ticks = 0u64)

                // Must start strictly VaultLocked -> signing fails closed with ErrVaultLocked (0x8288)!
                let locked_sign_st = gate.SignWithUnlockedVault(
                    crypto_cap = crypto_cap,
                    clock_cap = clock_cap,
                    dma_buf = dma,
                    msg_len = 16u32)

                // Generate a real Ed25519 keypair (32B pub + 32B priv = 64B) directly into ActiveKeySlot (offset 5120)
                // using a 32B hardware entropy seed (strictly sequenced before keygen & seal!).
                let (e_st, _) = hw.EntropyFillDma(entropy_cap = entropy_cap, dst_buf = dma, dst_offset = 7680u32, byte_count = 32u32)
                if e_st != 0u32 then
                    ret (locked_sign_st, idh.ErrInvalidCertChain(), false)
                end
                let (kg_st, _) = hw.CryptoEd25519KeygenDma(crypto_cap = crypto_cap, buf = dma, seed_offset = 7680u32, seed_length = 32u32, out_offset = vg.OffsetActiveKeySlot())
                if kg_st != 0u32 then
                    ret (locked_sign_st, idh.ErrInvalidCertChain(), false)
                end
                let z_seed = dma.FillZero(offset = 7680u32, length = 64u32)
                if z_seed != 0u64 then
                    ret (locked_sign_st, idh.ErrInvalidCertChain(), false)
                end

                // Seal with real Argon2id (64 KiB, 1 iter, 1 lane for crisp test runtime) + ChaCha20-Poly1305 -> Disk block 2!
                let seal_st = gate.SealVaultToDisk(
                    entropy_cap = entropy_cap,
                    crypto_cap = crypto_cap,
                    disk_cap = disk_cap,
                    dma_buf = dma,
                    pass_len = pass_len,
                    payload_len = 64u32,
                    argon2_mem_kib = 64u32,
                    argon2_iters = 1u32,
                    argon2_parallelism = 1u32)

                ret (locked_sign_st, seal_st, gate.IsLocked())
            end

            // Phase 2 (after cold reboot on brand-new ChipSimulator!):
            //   - Attempt wrong passphrase -> fails closed with ErrVaultLocked, lockout_attempts == 1, active key slot == 0!
            //   - Attempt right passphrase -> unlocks -> signs message via live Ed25519 -> verifies signature via live Ed25519Verify!
            //   - LockVault -> zeroes active key slot!
            func Phase2ColdRebootWrongPass
                crypto_cap : u64
                disk_cap : u64
                clock_cap : u64
                buf_cap : u64
                buf_id : u32
                buf_gen : u32
                wrong_pass_len : u32
            yields (u16, u32, bool)
                let dma = hw.MakeDmaBuf(
                    cap_handle = buf_cap,
                    buffer_id = buf_id,
                    generation = buf_gen,
                    byte_length = 8192u32,
                    permissions = 24u16,
                    owner_actor_id = 0u32)

                let gate = vg.NewVaultGate(
                    vault_disk_block = 2u64,
                    max_attempts_before_lockout = 1u32,
                    base_backoff_ticks = 500u64,
                    idle_lock_timeout_ticks = 0u64)

                let st = gate.UnlockVaultFromDisk(
                    crypto_cap = crypto_cap,
                    disk_cap = disk_cap,
                    clock_cap = clock_cap,
                    dma_buf = dma,
                    auth_factor = vg.AuthFactorPassphrase(),
                    pass_len = wrong_pass_len,
                    default_persona_id = 1u32)

                // Immediately retrying while locked out (same clock tick) MUST also fail closed!
                let lockout_st = gate.UnlockVaultFromDisk(
                    crypto_cap = crypto_cap,
                    disk_cap = disk_cap,
                    clock_cap = clock_cap,
                    dma_buf = dma,
                    auth_factor = vg.AuthFactorPassphrase(),
                    pass_len = wrong_pass_len,
                    default_persona_id = 1u32)

                let locked_ok = gate.IsLocked() and (lockout_st == idh.ErrVaultLocked())
                ret (st, gate.FailedAttempts(), locked_ok)
            end

            func Phase3UnlockSignVerifyAndLock
                crypto_cap : u64
                disk_cap : u64
                clock_cap : u64
                buf_cap : u64
                buf_id : u32
                buf_gen : u32
                right_pass_len : u32
                msg_len : u32
            yields (u16, u16, u64, bool)
                let dma = hw.MakeDmaBuf(
                    cap_handle = buf_cap,
                    buffer_id = buf_id,
                    generation = buf_gen,
                    byte_length = 8192u32,
                    permissions = 24u16,
                    owner_actor_id = 0u32)

                let gate = vg.NewVaultGate(
                    vault_disk_block = 2u64,
                    max_attempts_before_lockout = 3u32,
                    base_backoff_ticks = 500u64,
                    idle_lock_timeout_ticks = 0u64)

                let unlock_st = gate.UnlockVaultFromDisk(
                    crypto_cap = crypto_cap,
                    disk_cap = disk_cap,
                    clock_cap = clock_cap,
                    dma_buf = dma,
                    auth_factor = vg.AuthFactorPassphrase(),
                    pass_len = right_pass_len,
                    default_persona_id = 7u32)
                if (unlock_st != 0u16) or (not gate.IsUnlocked()) then
                    ret (unlock_st, idh.ErrVaultLocked(), 0u64, false)
                end

                // Switch active persona while unlocked, then sign message already placed at offset 7712!
                let sw_st = gate.SwitchActivePersona(persona_id = 9u32, now_ticks = hw.ClockNow(clock_cap = clock_cap))
                let sign_st = gate.SignWithUnlockedVault(
                    crypto_cap = crypto_cap,
                    clock_cap = clock_cap,
                    dma_buf = dma,
                    msg_len = msg_len)
                if (sw_st != 0u16) or (sign_st != 0u16) then
                    ret (unlock_st, sign_st, 0u64, false)
                end

                // Verify live Ed25519 signature via CryptoEdgeActor.Ed25519Verify: pub(32) || sig(64) || msg(msg_len) at offset 6400!
                let v1 = dma.CopyRange(dst_offset = 6400u32, src_offset = vg.OffsetActiveKeySlot(), length = 32u32)
                let v2 = dma.CopyRange(dst_offset = 6432u32, src_offset = vg.OffsetSignOut(), length = 64u32)
                let v3 = dma.CopyRange(dst_offset = 6496u32, src_offset = 7712u32, length = msg_len)
                if ((v1 + v2) + v3) != 0u64 then
                    ret (unlock_st, sign_st, 0u64, false)
                end
                let (ver_st, ver_valid) = hw.CryptoEd25519VerifyDma(
                    crypto_cap = crypto_cap,
                    buf = dma,
                    in_offset = 6400u32,
                    in_length = 96u32 + msg_len,
                    out_offset = 6800u32)

                // Now lock the vault AFTER verification completes — MUST wipe active key slot (offset 4096..8192) to all zeros!
                if ver_st != 0u32 then
                    ret (unlock_st, sign_st, ver_valid, false)
                end
                let lock_st = gate.LockVault(dma_buf = dma)
                let post_lock_sign = gate.SignWithUnlockedVault(
                    crypto_cap = crypto_cap,
                    clock_cap = clock_cap,
                    dma_buf = dma,
                    msg_len = msg_len)
                let ok_lock = ((lock_st == 0u16) and gate.IsLocked()) and (post_lock_sign == idh.ErrVaultLocked())
                ret (unlock_st, sign_st, ver_valid, ok_lock)
            end

            func Main yields bool
                ret true
            end
            """;

        var linked = NativeIdentityCatalog.CompileAndLinkWithIdentity(
            driver,
            driverNamespace: "vault_driver",
            extraRootTemplates: ["Main", "Phase1SealVault", "Phase2ColdRebootWrongPass", "Phase3UnlockSignVerifyAndLock"]);
        var container = linked.Container!;

        var tempDiskPath = Path.Combine(Path.GetTempPath(), $"hermjoll_r706_vault_{Guid.NewGuid():N}.hdsk");
        try
        {
            var rightPass = "correct-horse-battery-hermjoll"u8.ToArray();
            var wrongPass = "wrong-passphrase-attempt"u8.ToArray();
            var message = "hermjoll-native-ed25519-signed-root"u8.ToArray();

            // ============ BOOT 1: Seal Vault with live Entropy + Argon2id + ChaCha20-Poly1305 -> Disk ============
            {
                var cfg = SimulatorConfig.FromProfile(ChipProfileKind.DesktopNative, maxSteps: 5_000_000, enableSpilling: false);
                var sim = new ChipSimulator(container, cfg);
                var bus = new PeripheralBus(sim);

                var entropy = new EntropyEdgeActor(bus.Directory.AllocatePeripheralActorId(), bus.Buffers, deterministicSeed: 0x0102_0304_0506_0708UL);
                var crypto = new CryptoEdgeActor(bus.Directory.AllocatePeripheralActorId(), bus.Buffers, secureRandom: CreateSeededRng(0xCAFE_BABEUL));
                using var disk = DiskEdgeActor.OpenFile(bus.Directory.AllocatePeripheralActorId(), bus.Buffers, tempDiskPath, blockCount: 32);

                var entDesc = bus.AttachPeripheral(entropy);
                var cryDesc = bus.AttachPeripheral(crypto);
                var dskDesc = bus.AttachPeripheral(disk);
                Assert.True(bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, entDesc.DeviceId).Succeeded);
                Assert.True(bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, cryDesc.DeviceId).Succeeded);
                Assert.True(bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, dskDesc.DeviceId).Succeeded);

                Assert.True(bus.Buffers.TryAllocate(0, 8192, CapPermissions.Read | CapPermissions.Write, 65536, out var dmaBuf, out _));
                Assert.True(bus.Buffers.TryWriteComputeBytes(dmaBuf, 4096, rightPass, out _));

                var tile0 = sim.GetTile(0);
                var entCap = sim.CreateBootCapability(0, entropy.ActorId, CapPermissions.All);
                var cryCap = sim.CreateBootCapability(0, crypto.ActorId, CapPermissions.All);
                var dskCap = sim.CreateBootCapability(0, disk.ActorId, CapPermissions.All);
                var clkCap = sim.CreateBootCapability(0, DeviceDirectoryEdgeActor.ClockActorId, CapPermissions.Send | CapPermissions.Read);
                var bufCap = sim.CreateBufferCapability(0, dmaBuf.BufferId, dmaBuf.Generation, CapPermissions.Read | CapPermissions.Write);

                var args = PackTuple(tile0, [
                    entCap,
                    cryCap,
                    dskCap,
                    clkCap,
                    bufCap,
                    tile0.AllocateImmU32Node(dmaBuf.BufferId),
                    tile0.AllocateImmU32Node(dmaBuf.Generation),
                    tile0.AllocateImmU32Node((uint)rightPass.Length),
                ]);

                tile0.LoadTemplateWithRoots(FindTemplate(container, "Phase1SealVault"), [PortValue.FromSlot(args, PortSlot.Principal), PortValue.FromRoot(0)]);
                var res = sim.RunParallel(maxSteps: 5_000_000, epochBatchSize: 128);
                Assert.True(res.ReachedNormalForm, "Phase1SealVault did not reach normal form.");

                var outVal = sim.ReadRootValue(0);
                Assert.Equal(SimValueKind.Comb, outVal.Kind);
                var lockedSignSt = outVal.Left!.AsU16();
                var sealSt = outVal.Right!.Left!.AsU16();
                var staysLocked = outVal.Right.Right!.AsBool();

                Assert.Equal(0x8288, lockedSignSt); // ErrVaultLocked before unlock!
                var replay = res.ReplayLog;
                var ioSummary = string.Join(", ", replay.IoReplies.Select(static r => $"tile={r.EdgeTileId} ok={r.Succeeded} err=0x{r.ErrorCode:X4} sc={r.ScalarResult} len={r.PayloadBytes.Length}"));
                Assert.True(sealSt == 0, $"Unexpected sealSt=0x{sealSt:X4} (lockedSignSt=0x{lockedSignSt:X4}, staysLocked={staysLocked}) cryptoOps={crypto.TotalOperations} entBytes={entropy.TotalBytesGenerated} io=[{ioSummary}]");
                Assert.True(staysLocked);
                Assert.True(disk.TotalBlocksWritten >= 1UL);
                Assert.True(disk.FlushGeneration >= 1UL);
                Assert.True(crypto.TotalOperations >= 3UL); // Ed25519Keygen + Argon2id + ChaCha20Poly1305Seal!
                Assert.True(entropy.TotalBytesGenerated >= 60UL);

                // Verify secret DMA area (4096..8192) was zeroed by @tcb_extmem_fill_zero after sealing!
                var secretArea = new byte[4096];
                Assert.True(bus.Buffers.TryReadComputeBytes(dmaBuf, 4096, secretArea, out _));
                Assert.All(secretArea, static b => Assert.Equal((byte)0, b));
            }

            // ============ BOOT 2 (COLD REBOOT): Brand-new ChipSimulator -> Wrong passphrase -> ZERO key exposure! ============
            {
                var cfg = SimulatorConfig.FromProfile(ChipProfileKind.DesktopNative, maxSteps: 5_000_000, enableSpilling: false);
                var sim = new ChipSimulator(container, cfg);
                var bus = new PeripheralBus(sim);

                var crypto = new CryptoEdgeActor(bus.Directory.AllocatePeripheralActorId(), bus.Buffers, secureRandom: CreateSeededRng(0xDEAD_BEEFUL));
                using var disk = DiskEdgeActor.OpenFile(bus.Directory.AllocatePeripheralActorId(), bus.Buffers, tempDiskPath, blockCount: 32);
                var cryDesc = bus.AttachPeripheral(crypto);
                var dskDesc = bus.AttachPeripheral(disk);
                Assert.True(bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, cryDesc.DeviceId).Succeeded);
                Assert.True(bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, dskDesc.DeviceId).Succeeded);

                Assert.True(bus.Buffers.TryAllocate(0, 8192, CapPermissions.Read | CapPermissions.Write, 65536, out var dmaBuf, out _));
                Assert.True(bus.Buffers.TryWriteComputeBytes(dmaBuf, 4096, wrongPass, out _));

                var tile0 = sim.GetTile(0);
                var args = PackTuple(tile0, [
                    sim.CreateBootCapability(0, crypto.ActorId, CapPermissions.All),
                    sim.CreateBootCapability(0, disk.ActorId, CapPermissions.All),
                    sim.CreateBootCapability(0, DeviceDirectoryEdgeActor.ClockActorId, CapPermissions.Send | CapPermissions.Read),
                    sim.CreateBufferCapability(0, dmaBuf.BufferId, dmaBuf.Generation, CapPermissions.Read | CapPermissions.Write),
                    tile0.AllocateImmU32Node(dmaBuf.BufferId),
                    tile0.AllocateImmU32Node(dmaBuf.Generation),
                    tile0.AllocateImmU32Node((uint)wrongPass.Length),
                ]);

                tile0.LoadTemplateWithRoots(FindTemplate(container, "Phase2ColdRebootWrongPass"), [PortValue.FromSlot(args, PortSlot.Principal), PortValue.FromRoot(0)]);
                var res = sim.RunParallel(maxSteps: 5_000_000, epochBatchSize: 128);
                Assert.True(res.ReachedNormalForm, "Phase2ColdRebootWrongPass did not reach normal form.");

                var outVal = sim.ReadRootValue(0);
                Assert.Equal(SimValueKind.Comb, outVal.Kind);
                Assert.Equal(0x8288, outVal.Left!.AsU16()); // ErrVaultLocked on wrong passphrase!
                Assert.Equal(1u, outVal.Right!.Left!.AsU32()); // failed_attempts == 1
                Assert.True(outVal.Right.Right!.AsBool()); // stays strictly Locked & lockout rejected retry!

                // ZERO plaintext key leakage in ActiveKeySlot & secret DMA memory!
                var wiped = new byte[4096];
                Assert.True(bus.Buffers.TryReadComputeBytes(dmaBuf, 4096, wiped, out _));
                Assert.All(wiped, static b => Assert.Equal((byte)0, b));

                // ============ PHASE 3: Right passphrase -> Unlock -> Ed25519 Sign & Verify -> Lock zeroes key slot! ============
                tile0.ResetTileGraph();
                Assert.True(bus.Buffers.TryWriteComputeBytes(dmaBuf, 4096, rightPass, out _));
                Assert.True(bus.Buffers.TryWriteComputeBytes(dmaBuf, 7712, message, out _));

                var args3 = PackTuple(tile0, [
                    sim.CreateBootCapability(0, crypto.ActorId, CapPermissions.All),
                    sim.CreateBootCapability(0, disk.ActorId, CapPermissions.All),
                    sim.CreateBootCapability(0, DeviceDirectoryEdgeActor.ClockActorId, CapPermissions.Send | CapPermissions.Read),
                    sim.CreateBufferCapability(0, dmaBuf.BufferId, dmaBuf.Generation, CapPermissions.Read | CapPermissions.Write),
                    tile0.AllocateImmU32Node(dmaBuf.BufferId),
                    tile0.AllocateImmU32Node(dmaBuf.Generation),
                    tile0.AllocateImmU32Node((uint)rightPass.Length),
                    tile0.AllocateImmU32Node((uint)message.Length),
                ]);

                tile0.LoadTemplateWithRoots(FindTemplate(container, "Phase3UnlockSignVerifyAndLock"), [PortValue.FromSlot(args3, PortSlot.Principal), PortValue.FromRoot(0)]);
                var res3 = sim.RunParallel(maxSteps: 5_000_000, epochBatchSize: 128);
                Assert.True(res3.ReachedNormalForm, "Phase3UnlockSignVerifyAndLock did not reach normal form.");

                var out3 = sim.ReadRootValue(0);
                Assert.Equal(SimValueKind.Comb, out3.Kind);
                Assert.Equal(0, out3.Left!.AsU16()); // unlock_st == IdOk
                Assert.Equal(0, out3.Right!.Left!.AsU16()); // sign_st == IdOk
                Assert.Equal(1UL, out3.Right.Right!.Left!.AsU64()); // Ed25519Verify == 1 (valid!)
                Assert.True(out3.Right.Right.Right!.AsBool()); // LockVault re-locked & blocked subsequent sign!

                // Verify LockVault zeroed ALL 4096 secret DMA bytes (passphrase + active key slot + sign scratch)!
                var postLock = new byte[4096];
                Assert.True(bus.Buffers.TryReadComputeBytes(dmaBuf, 4096, postLock, out _));
                Assert.All(postLock, static b => Assert.Equal((byte)0, b));
            }
        }
        finally
        {
            if (File.Exists(tempDiskPath))
            {
                File.Delete(tempDiskPath);
            }
        }
    }

    [Fact]
    public void OnlineAndOfflineIntroductions_Enforce_SingleUseBurn_Expiry_And_HardwareSha256_On_8x8_Chip()
    {
        const string driver = """
            import id/hierarchy as idh
            import id/hw_bridge as hw
            import id/introductions as intro

            func RunIntroductionSuite
                entropy_cap : u64
                crypto_cap : u64
                buf_cap : u64
                buf_id : u32
                buf_gen : u32
            yields bool
                let dma = hw.MakeDmaBuf(
                    cap_handle = buf_cap,
                    buffer_id = buf_id,
                    generation = buf_gen,
                    byte_length = 4096u32,
                    permissions = 24u16,
                    owner_actor_id = 0u32)

                let led = intro.NewIntroductionLedger()

                // 1. Unintroduced stranger MUST fail closed with ErrIntroductionRequired (0x8285)!
                let stranger_st = led.CheckCapability(sender = 1u32, recipient = 3u32, required_cap = intro.IntroCapContact(), now_ticks = 100u64, shared_auto_intro = false)
                let auto_ok = led.CheckCapability(sender = 1u32, recipient = 3u32, required_cap = intro.IntroCapContact(), now_ticks = 100u64, shared_auto_intro = true)

                // 2. Online 3-step Mutual-Acquaintance Introduction (Alice=1 -> Bob=2 -> Charlie=3):
                let _ = led.GrantDirectCap(from_persona = 1u32, to_persona = 2u32, cap_mask = intro.IntroCapContact(), not_after_ticks = 5000u64)
                let _ = led.GrantDirectCap(from_persona = 2u32, to_persona = 3u32, cap_mask = intro.IntroCapContact(), not_after_ticks = 5000u64)

                let (r1_st, req_id) = led.RequestOnlineIntroduction(
                    requester = 1u32, introducer = 2u32, target = 3u32,
                    requested_caps = intro.IntroCapBoth(), nonce = 0x1122_3344u64,
                    not_after_ticks = 1000u64, now_ticks = 100u64)
                // Replaying same online nonce MUST fail with ErrIntroReplay!
                let (rep_st, _) = led.RequestOnlineIntroduction(
                    requester = 1u32, introducer = 2u32, target = 3u32,
                    requested_caps = intro.IntroCapContact(), nonce = 0x1122_3344u64,
                    not_after_ticks = 1000u64, now_ticks = 101u64)
                let v_st = led.VouchOnlineIntroduction(intro_id = req_id, introducer = 2u32, now_ticks = 120u64)
                let a_st = led.ResolveOnlineIntroduction(intro_id = req_id, target = 3u32, accept = true, grant_duration_ticks = 2000u64, now_ticks = 130u64)
                let can_contact = led.CheckCapability(sender = 1u32, recipient = 3u32, required_cap = intro.IntroCapBoth(), now_ticks = 200u64, shared_auto_intro = false)
                let ok_online = ((((stranger_st == idh.ErrIntroductionRequired()) and (auto_ok == 0u16)) and ((r1_st == 0u16) and (rep_st == intro.ErrIntroReplay()))) and ((v_st == 0u16) and (a_st == 0u16))) and (can_contact == 0u16)

                // 3. Offline Single-Use Nonce-Passphrase Introduction over live EntropyEdgeActor + CryptoEdgeActor.Sha256!
                let (c_st, tok_id) = led.CreateOfflineIntroHardware(
                    entropy_cap = entropy_cap,
                    crypto_cap = crypto_cap,
                    dma_buf = dma,
                    scratch_offset = 0u32,
                    issuer_persona = 4u32,
                    offered_caps = intro.IntroCapBoth(),
                    passphrase_hash = 0x5EED_CAFE_1234_5678u64,
                    not_after_ticks = 1000u64)

                // Wrong passphrase MUST fail with ErrIntroBadPassphrase (without burning token!).
                let bad_pass_st = led.RedeemOfflineIntroHardware(
                    crypto_cap = crypto_cap, dma_buf = dma, scratch_offset = 256u32,
                    token_id = tok_id, redeemer_persona = 5u32,
                    passphrase_hash = 0xDEAD_BEEF_0000_0000u64,
                    now_ticks = 500u64, grant_duration_ticks = 2000u64)

                // Expired timestamp MUST fail with ErrIntroExpired!
                let exp_st = led.RedeemOfflineIntroHardware(
                    crypto_cap = crypto_cap, dma_buf = dma, scratch_offset = 256u32,
                    token_id = tok_id, redeemer_persona = 5u32,
                    passphrase_hash = 0x5EED_CAFE_1234_5678u64,
                    now_ticks = 1001u64, grant_duration_ticks = 2000u64)

                // Valid redemption burns single-use nonce and mints reciprocal ContactCap|CommentCap!
                let ok_redeem_st = led.RedeemOfflineIntroHardware(
                    crypto_cap = crypto_cap, dma_buf = dma, scratch_offset = 256u32,
                    token_id = tok_id, redeemer_persona = 5u32,
                    passphrase_hash = 0x5EED_CAFE_1234_5678u64,
                    now_ticks = 500u64, grant_duration_ticks = 2000u64)

                // Replay of burned offline token MUST fail closed with ErrIntroReplay!
                let replay_off_st = led.RedeemOfflineIntroHardware(
                    crypto_cap = crypto_cap, dma_buf = dma, scratch_offset = 256u32,
                    token_id = tok_id, redeemer_persona = 6u32,
                    passphrase_hash = 0x5EED_CAFE_1234_5678u64,
                    now_ticks = 501u64, grant_duration_ticks = 2000u64)

                let recip_a = led.CheckCapability(sender = 5u32, recipient = 4u32, required_cap = intro.IntroCapBoth(), now_ticks = 600u64, shared_auto_intro = false)
                let recip_b = led.CheckCapability(sender = 4u32, recipient = 5u32, required_cap = intro.IntroCapBoth(), now_ticks = 600u64, shared_auto_intro = false)
                let no_stranger6 = led.CheckCapability(sender = 6u32, recipient = 4u32, required_cap = intro.IntroCapContact(), now_ticks = 600u64, shared_auto_intro = false)

                let ok_offline = ((((c_st == 0u16) and (bad_pass_st == intro.ErrIntroBadPassphrase())) and ((exp_st == intro.ErrIntroExpired()) and (ok_redeem_st == 0u16))) and ((replay_off_st == intro.ErrIntroReplay()) and (recip_a == 0u16))) and ((recip_b == 0u16) and (no_stranger6 == idh.ErrIntroductionRequired()))
                ret ok_online and ok_offline
            end

            func Main yields bool
                ret true
            end
            """;

        var linked = NativeIdentityCatalog.CompileAndLinkWithIdentity(
            driver,
            driverNamespace: "intro_driver",
            extraRootTemplates: ["Main", "RunIntroductionSuite"]);
        var container = linked.Container!;

        var cfg = SimulatorConfig.FromProfile(ChipProfileKind.DesktopNative, maxSteps: 5_000_000, enableSpilling: false);
        var sim = new ChipSimulator(container, cfg);
        var bus = new PeripheralBus(sim);

        var entropy = new EntropyEdgeActor(bus.Directory.AllocatePeripheralActorId(), bus.Buffers, deterministicSeed: 0xABCD_1234UL);
        var crypto = new CryptoEdgeActor(bus.Directory.AllocatePeripheralActorId(), bus.Buffers, secureRandom: CreateSeededRng(0x5555UL));
        var entDesc = bus.AttachPeripheral(entropy);
        var cryDesc = bus.AttachPeripheral(crypto);
        Assert.True(bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, entDesc.DeviceId).Succeeded);
        Assert.True(bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, cryDesc.DeviceId).Succeeded);

        Assert.True(bus.Buffers.TryAllocate(0, 4096, CapPermissions.Read | CapPermissions.Write, 65536, out var dmaBuf, out _));

        var tile0 = sim.GetTile(0);
        var args = PackTuple(tile0, [
            sim.CreateBootCapability(0, entropy.ActorId, CapPermissions.All),
            sim.CreateBootCapability(0, crypto.ActorId, CapPermissions.All),
            sim.CreateBufferCapability(0, dmaBuf.BufferId, dmaBuf.Generation, CapPermissions.Read | CapPermissions.Write),
            tile0.AllocateImmU32Node(dmaBuf.BufferId),
            tile0.AllocateImmU32Node(dmaBuf.Generation),
        ]);

        tile0.LoadTemplateWithRoots(FindTemplate(container, "RunIntroductionSuite"), [PortValue.FromSlot(args, PortSlot.Principal), PortValue.FromRoot(0)]);
        var res = sim.RunParallel(maxSteps: 5_000_000, epochBatchSize: 128);
        Assert.True(res.ReachedNormalForm, "RunIntroductionSuite did not reach normal form.");

        var outVal = sim.ReadRootValue(0);
        Assert.Equal(SimValueKind.Bool, outVal.Kind);
        Assert.True(outVal.AsBool());
        Assert.True(crypto.TotalOperations >= 3UL); // Live hardware SHA-256 invoked for Create + BadPass + Redeem!
        Assert.True(entropy.TotalBytesGenerated >= 16UL);

        // Audit Important #9: Verify DMA scratch regions (0..160 and 256..384) were wiped to all zeros!
        var scratchAll = new byte[512];
        Assert.True(bus.Buffers.TryReadComputeBytes(dmaBuf, 0, scratchAll, out _));
        Assert.All(scratchAll, static b => Assert.Equal((byte)0, b));
    }

    [Fact]
    public void VaultGate_TamperedHvltOnDisk_And_IdleTimeoutAutoLock_FailClosedWithZeroKeyLeakage()
    {
        const string driver = """
            import id/hierarchy as idh
            import id/hw_bridge as hw
            import id/vault_gate as vg

            func SealAndCorruptAndUnlock
                entropy_cap : u64
                crypto_cap : u64
                disk_cap : u64
                clock_cap : u64
                buf_cap : u64
                buf_id : u32
                buf_gen : u32
                pass_len : u32
            yields (u16, u16, u16, bool)
                let dma = hw.MakeDmaBuf(
                    cap_handle = buf_cap, buffer_id = buf_id, generation = buf_gen,
                    byte_length = 8192u32, permissions = 24u16, owner_actor_id = 0u32)

                let gate = vg.NewVaultGate(
                    vault_disk_block = 4u64,
                    max_attempts_before_lockout = 5u32,
                    base_backoff_ticks = 100u64,
                    idle_lock_timeout_ticks = 500u64)

                // Write 64B secret key into ActiveKeySlot (5120) and seal to disk block 4.
                let k0 = dma.StoreU64(offset = vg.OffsetActiveKeySlot(), value = 0x1122_3344_5566_7788u64)
                let k1 = dma.StoreU64(offset = vg.OffsetActiveKeySlot() + 8u32, value = 0x99AA_BBCC_DDEE_FF00u64)
                if (k0 + k1) != 0u64 then
                    ret (idh.ErrInvalidCertChain(), idh.ErrVaultLocked(), idh.ErrVaultLocked(), false)
                end

                let seal_st = gate.SealVaultToDisk(
                    entropy_cap = entropy_cap, crypto_cap = crypto_cap, disk_cap = disk_cap,
                    dma_buf = dma, pass_len = pass_len, payload_len = 64u32,
                    argon2_mem_kib = 64u32, argon2_iters = 1u32, argon2_parallelism = 1u32)
                if seal_st != 0u16 then
                    ret (seal_st, idh.ErrVaultLocked(), idh.ErrVaultLocked(), false)
                end

                // Tamper 1 bit in persisted ciphertext on disk block 4 (offset 72) and write back!
                let (rd_st, _) = hw.DiskReadBlocksDma(disk_cap = disk_cap, dst_buf = dma, start_block = 4u64, block_count = 1u32, buf_offset = 0u32)
                if rd_st != 0u32 then
                    ret (seal_st, idh.ErrInvalidCertChain(), idh.ErrVaultLocked(), false)
                end
                let orig_b = dma.LoadU8(offset = 72u32)
                let tw = dma.StoreU8(offset = 72u32, value = orig_b.BitXor(other = 1u8))
                if tw != 0u64 then
                    ret (seal_st, idh.ErrInvalidCertChain(), idh.ErrVaultLocked(), false)
                end
                let (wr_st, _) = hw.DiskWriteBlocksDma(disk_cap = disk_cap, src_buf = dma, start_block = 4u64, block_count = 1u32, buf_offset = 0u32)
                if wr_st != 0u32 then
                    ret (seal_st, idh.ErrInvalidCertChain(), idh.ErrVaultLocked(), false)
                end

                // Restore passphrase bytes at offset 4096 from backup at offset 3072 (still in block staging? No — caller placed backup in disk block 5!).
                let (rb_st, _) = hw.DiskReadBlocksDma(disk_cap = disk_cap, dst_buf = dma, start_block = 5u64, block_count = 1u32, buf_offset = 0u32)
                if rb_st != 0u32 then
                    ret (seal_st, idh.ErrInvalidCertChain(), idh.ErrVaultLocked(), false)
                end
                let cp_p = dma.CopyRange(dst_offset = vg.OffsetPassphrase(), src_offset = 0u32, length = pass_len)
                if cp_p != 0u64 then
                    ret (seal_st, idh.ErrInvalidCertChain(), idh.ErrVaultLocked(), false)
                end

                // Attempt unlock with RIGHT passphrase against TAMPERED ciphertext -> MUST fail closed with ErrVaultLocked!
                let tamper_unlock_st = gate.UnlockVaultFromDisk(
                    crypto_cap = crypto_cap, disk_cap = disk_cap, clock_cap = clock_cap,
                    dma_buf = dma, auth_factor = vg.AuthFactorPassphrase(),
                    pass_len = pass_len, default_persona_id = 1u32)
                if tamper_unlock_st != idh.ErrVaultLocked() then
                    ret (seal_st, tamper_unlock_st, idh.ErrInvalidCertChain(), false)
                end

                // Now restore untampered byte, unlock cleanly, then verify RequireUnlocked fails once idle timeout expires!
                let (rd2_st, _) = hw.DiskReadBlocksDma(disk_cap = disk_cap, dst_buf = dma, start_block = 4u64, block_count = 1u32, buf_offset = 0u32)
                if rd2_st != 0u32 then
                    ret (seal_st, tamper_unlock_st, idh.ErrInvalidCertChain(), false)
                end
                let fix_b = dma.StoreU8(offset = 72u32, value = orig_b)
                if fix_b != 0u64 then
                    ret (seal_st, tamper_unlock_st, idh.ErrInvalidCertChain(), false)
                end
                let (wr2_st, _) = hw.DiskWriteBlocksDma(disk_cap = disk_cap, src_buf = dma, start_block = 4u64, block_count = 1u32, buf_offset = 0u32)
                if wr2_st != 0u32 then
                    ret (seal_st, tamper_unlock_st, idh.ErrInvalidCertChain(), false)
                end
                let (rb2_st, _) = hw.DiskReadBlocksDma(disk_cap = disk_cap, dst_buf = dma, start_block = 5u64, block_count = 1u32, buf_offset = 0u32)
                if rb2_st != 0u32 then
                    ret (seal_st, tamper_unlock_st, idh.ErrInvalidCertChain(), false)
                end
                let cp_p2 = dma.CopyRange(dst_offset = vg.OffsetPassphrase(), src_offset = 0u32, length = pass_len)
                if cp_p2 != 0u64 then
                    ret (seal_st, tamper_unlock_st, idh.ErrInvalidCertChain(), false)
                end

                let clean_unlock_st = gate.UnlockVaultFromDisk(
                    crypto_cap = crypto_cap, disk_cap = disk_cap, clock_cap = clock_cap,
                    dma_buf = dma, auth_factor = vg.AuthFactorPassphrase(),
                    pass_len = pass_len, default_persona_id = 3u32)

                // Check idle timeout guard: at now + 600 (>= 500 timeout), RequireUnlocked MUST fail with ErrVaultLocked!
                if clean_unlock_st != 0u16 then
                    ret (seal_st, tamper_unlock_st, clean_unlock_st, false)
                end
                let now = hw.ClockNow(clock_cap = clock_cap)
                let ok_now = gate.RequireUnlocked(now_ticks = now + 100u64) == 0u16
                let idle_expired = gate.RequireUnlocked(now_ticks = now + 600u64) == idh.ErrVaultLocked()
                let lock_st = gate.LockVault(dma_buf = dma)
                ret (seal_st, tamper_unlock_st, clean_unlock_st, ((ok_now and idle_expired) and (lock_st == 0u16)) and gate.IsLocked())
            end

            func Main yields bool
                ret true
            end
            """;

        var linked = NativeIdentityCatalog.CompileAndLinkWithIdentity(
            driver,
            driverNamespace: "tamper_driver",
            extraRootTemplates: ["Main", "SealAndCorruptAndUnlock"]);
        var container = linked.Container!;

        var cfg = SimulatorConfig.FromProfile(ChipProfileKind.DesktopNative, maxSteps: 5_000_000, enableSpilling: false);
        var sim = new ChipSimulator(container, cfg);
        var bus = new PeripheralBus(sim);

        var entropy = new EntropyEdgeActor(bus.Directory.AllocatePeripheralActorId(), bus.Buffers, deterministicSeed: 0x7777UL);
        var crypto = new CryptoEdgeActor(bus.Directory.AllocatePeripheralActorId(), bus.Buffers, secureRandom: CreateSeededRng(0x8888UL));
        using var disk = new DiskEdgeActor(bus.Directory.AllocatePeripheralActorId(), bus.Buffers, blockCount: 16);

        var entDesc = bus.AttachPeripheral(entropy);
        var cryDesc = bus.AttachPeripheral(crypto);
        var dskDesc = bus.AttachPeripheral(disk);
        Assert.True(bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, entDesc.DeviceId).Succeeded);
        Assert.True(bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, cryDesc.DeviceId).Succeeded);
        var diskClaim = bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, dskDesc.DeviceId);
        Assert.True(CapabilityToken.TryReadFrom(diskClaim.PayloadBytes.Span, out var diskTok));

        Assert.True(bus.Buffers.TryAllocate(0, 8192, CapPermissions.Read | CapPermissions.Write, 65536, out var dmaBuf, out _));
        var pass = "hermjoll-tamper-check-pass"u8.ToArray();
        Assert.True(bus.Buffers.TryWriteComputeBytes(dmaBuf, 4096, pass, out _));
        // Store passphrase copy on test block 5 so the single native call can reload it after LockVault wipes 4096..8192.
        Assert.True(bus.Buffers.TryWriteComputeBytes(dmaBuf, 0, pass, out _));
        Assert.True(bus.Send(diskTok, DiskCommandIds.WriteBlocks, payload: new DiskBlockIoRequest(dmaBuf, StartBlock: 5, BlockCount: 1).Encode()).Succeeded);

        var tile0 = sim.GetTile(0);
        var args = PackTuple(tile0, [
            sim.CreateBootCapability(0, entropy.ActorId, CapPermissions.All),
            sim.CreateBootCapability(0, crypto.ActorId, CapPermissions.All),
            sim.CreateBootCapability(0, disk.ActorId, CapPermissions.All),
            sim.CreateBootCapability(0, DeviceDirectoryEdgeActor.ClockActorId, CapPermissions.Send | CapPermissions.Read),
            sim.CreateBufferCapability(0, dmaBuf.BufferId, dmaBuf.Generation, CapPermissions.Read | CapPermissions.Write),
            tile0.AllocateImmU32Node(dmaBuf.BufferId),
            tile0.AllocateImmU32Node(dmaBuf.Generation),
            tile0.AllocateImmU32Node((uint)pass.Length),
        ]);

        tile0.LoadTemplateWithRoots(FindTemplate(container, "SealAndCorruptAndUnlock"), [PortValue.FromSlot(args, PortSlot.Principal), PortValue.FromRoot(0)]);
        var res = sim.RunParallel(maxSteps: 5_000_000, epochBatchSize: 128);
        Assert.True(res.ReachedNormalForm);

        var outVal = sim.ReadRootValue(0);
        Assert.Equal(SimValueKind.Comb, outVal.Kind);
        Assert.Equal(0, outVal.Left!.AsU16()); // seal_st == IdOk
        Assert.Equal(0x8288, outVal.Right!.Left!.AsU16()); // tampered ciphertext -> ErrVaultLocked!
        Assert.Equal(0, outVal.Right.Right!.Left!.AsU16()); // restored ciphertext -> IdOk!
        Assert.True(outVal.Right.Right.Right!.AsBool()); // idle timeout + final LockVault verified!

        var wiped = new byte[4096];
        Assert.True(bus.Buffers.TryReadComputeBytes(dmaBuf, 4096, wiped, out _));
        Assert.All(wiped, static b => Assert.Equal((byte)0, b));
    }

    [Fact]
    public void IdentityHierarchy_GuardianRecoveryCancel_And_NameConflictControls_On_8x8_Chip()
    {
        const string driver = """
            import id/hierarchy as idh

            func Main yields bool
                let reg = idh.NewIdentityRegistry()
                let (_, mdom) = reg.CreateMachineDomain(root_key_hash = 0x1111u64)
                let (_, dom) = reg.CreateDomain(parent_domain_id = mdom, tier = idh.DomainTierPersonal(), root_key_hash = 0x2222u64, auto_intro = idh.AutoIntroDisabled(), peering = idh.PeeringStandard())
                let (_, p1) = reg.CreatePersona(owner_domain_id = dom, root_key_hash = 0x3333u64, sig_alg = idh.SigAlgHybridDefault())
                let (_, p2) = reg.CreatePersona(owner_domain_id = dom, root_key_hash = 0x4444u64, sig_alg = idh.SigAlgHybridDefault())

                // Invalid M < 2 recovery policy MUST fail closed!
                let bad_m = reg.ConfigureRecoveryPolicy(domain_id = dom, threshold_m = 1u8, timelock_delay_ticks = 500u64, g0 = 1u32, g1 = 2u32, g2 = 0u32, g3 = 0u32, guardian_count = 2u8)
                let ok_cfg = reg.ConfigureRecoveryPolicy(domain_id = dom, threshold_m = 2u8, timelock_delay_ticks = 500u64, g0 = 10u32, g1 = 20u32, g2 = 30u32, g3 = 0u32, guardian_count = 3u8)

                // Coerced recovery started by guardians, then cancelled by live root key before timelock!
                let pg10 = idh.ComputeGuardianVoteProof(domain_id = dom, guardian_id = 10u32, proposed_new_key = 0xDEADu64, domain_key_epoch = 1u32)
                let pg20 = idh.ComputeGuardianVoteProof(domain_id = dom, guardian_id = 20u32, proposed_new_key = 0xDEADu64, domain_key_epoch = 1u32)
                let v1 = reg.SubmitGuardianRecoveryVote(guardian_id = 10u32, proposed_new_key = 0xDEADu64, vote_proof = pg10, now_ticks = 100u64)
                let v2 = reg.SubmitGuardianRecoveryVote(guardian_id = 20u32, proposed_new_key = 0xDEADu64, vote_proof = pg20, now_ticks = 110u64)
                let bad_cancel = reg.CancelGuardianRecovery(domain_id = dom, root_key_proof = 0x9999u64)
                let good_cancel = reg.CancelGuardianRecovery(domain_id = dom, root_key_proof = 0x2222u64)
                let post_cancel_fin = reg.FinalizeGuardianRecovery(now_ticks = 900u64)

                // Petname & Domain Directory duplicate-name conflict protection (anti-confusion)!
                let pet1 = reg.SetPetname(target_principal = p1, petname_hash = 0xABCDu64)
                let pet_dup = reg.SetPetname(target_principal = p2, petname_hash = 0xABCDu64)
                let dir1 = reg.RegisterDirectoryEntry(domain_id = dom, target_principal = p1, name_hash = 0x7777u64)
                let dir_dup = reg.RegisterDirectoryEntry(domain_id = dom, target_principal = p2, name_hash = 0x7777u64)

                let ok_cancel = ((((bad_m == idh.ErrRecoveryThresholdNotMet()) and (ok_cfg == 0u16)) and ((v1 == 0u16) and (v2 == 0u16))) and ((bad_cancel == idh.ErrInvalidCertChain()) and (good_cancel == 0u16))) and ((post_cancel_fin == idh.ErrRecoveryThresholdNotMet()) and (reg.GetDomainRootKey(domain_id = dom) == 0x2222u64))
                let ok_names = ((pet1 == 0u16) and (pet_dup == idh.ErrNameConflict())) and ((dir1 == 0u16) and (dir_dup == idh.ErrNameConflict()))
                ret ok_cancel and ok_names
            end
            """;

        var result = RunPureDriverOnChip(driver, ChipProfileKind.DesktopNative, parallelBsp: true);
        Assert.True(result.AsBool());
    }

    [Fact]
    public void IdentityAudit_CertAntiReplay_DelayedResetCancel_And_QuorumAnchoredGuardianRecovery_On_8x8_Chip()
    {
        const string driver = """
            import id/hierarchy as idh

            func Main yields bool
                let reg = idh.NewIdentityRegistry()
                let (_, mdom) = reg.CreateMachineDomain(root_key_hash = 0x1001u64)
                let (_, d1) = reg.CreateDomain(parent_domain_id = mdom, tier = idh.DomainTierPersonal(), root_key_hash = 0x2002u64, auto_intro = idh.AutoIntroDisabled(), peering = idh.PeeringStandard())
                let (_, d2) = reg.CreateDomain(parent_domain_id = mdom, tier = idh.DomainTierPersonal(), root_key_hash = 0x3003u64, auto_intro = idh.AutoIntroDisabled(), peering = idh.PeeringStandard())
                let (_, p1) = reg.CreatePersona(owner_domain_id = d1, root_key_hash = 0x4004u64, sig_alg = idh.SigAlgHybridDefault())

                // 1. Audit Important #8: OwnershipTransferCert binds from_key_epoch so replay after transfer-back fails closed!
                let s1_old = reg.SignTransferOffer(persona_id = p1, from_domain_id = d1, to_domain_id = d2, from_key_epoch = 1u32, not_after_ticks = 9000u64)
                let s1_new = reg.SignTransferAccept(persona_id = p1, from_domain_id = d1, to_domain_id = d2, from_key_epoch = 1u32, new_root_key_hash = 0x4005u64, not_after_ticks = 9000u64)
                let xfer1 = idh.OwnershipTransferCert with
                    persona_id = p1, from_domain_id = d1, to_domain_id = d2,
                    from_key_epoch = 1u32, new_root_key_hash = 0x4005u64, not_after_ticks = 9000u64,
                    old_domain_sig = s1_old, new_domain_sig = s1_new
                end
                let st_x1 = reg.TransferPersonaOwnership(cert = xfer1, now_ticks = 100u64) // epoch 1 -> 2, owner d2

                // Transfer back d2 -> d1 at epoch 2 -> 3
                let s2_old = reg.SignTransferOffer(persona_id = p1, from_domain_id = d2, to_domain_id = d1, from_key_epoch = 2u32, not_after_ticks = 9000u64)
                let s2_new = reg.SignTransferAccept(persona_id = p1, from_domain_id = d2, to_domain_id = d1, from_key_epoch = 2u32, new_root_key_hash = 0x4006u64, not_after_ticks = 9000u64)
                let xfer2 = idh.OwnershipTransferCert with
                    persona_id = p1, from_domain_id = d2, to_domain_id = d1,
                    from_key_epoch = 2u32, new_root_key_hash = 0x4006u64, not_after_ticks = 9000u64,
                    old_domain_sig = s2_old, new_domain_sig = s2_new
                end
                let st_x2 = reg.TransferPersonaOwnership(cert = xfer2, now_ticks = 200u64) // epoch 2 -> 3, owner d1

                // Replaying xfer1 now that owner is d1 again MUST FAIL because persona is at epoch 3 != 1!
                let st_replay_x1 = reg.TransferPersonaOwnership(cert = xfer1, now_ticks = 300u64)
                let ok_xfer_replay = (((st_x1 == 0u16) and (st_x2 == 0u16)) and (st_replay_x1 == idh.ErrInvalidTransfer())) and (reg.GetPersonaOwnerDomain(persona_id = p1) == d1)

                // 2. Audit Critical #3: PersonaKeyResetCert binds min_delay_ticks + expected_key_epoch AND supports pending cancel!
                let r_sig = reg.SignPersonaKeyReset(signer_domain_id = d1, persona_id = p1, expected_key_epoch = 3u32, new_root_key_hash = 0x5555u64, min_delay_ticks = 200u64, issued_ticks = 400u64)
                // Tamper min_delay_ticks from 200 -> 0 while reusing r_sig -> MUST fail closed!
                let tampered_delay = idh.PersonaKeyResetCert with
                    persona_id = p1, signer_domain_id = d1, expected_key_epoch = 3u32,
                    new_root_key_hash = 0x5555u64, min_delay_ticks = 0u64, issued_ticks = 400u64,
                    owner_sig = r_sig
                end
                let st_tamper_delay = reg.ResetOwnedPersonaKey(cert = tampered_delay, now_ticks = 400u64)

                // Schedule pending delayed reset -> active root key (0x4006) cancels it -> Finalize MUST fail!
                let valid_reset = idh.PersonaKeyResetCert with
                    persona_id = p1, signer_domain_id = d1, expected_key_epoch = 3u32,
                    new_root_key_hash = 0x5555u64, min_delay_ticks = 200u64, issued_ticks = 400u64,
                    owner_sig = r_sig
                end
                let st_sched = reg.SchedulePersonaKeyReset(cert = valid_reset, now_ticks = 410u64)
                let st_cancel_bad = reg.CancelPersonaKeyReset(persona_id = p1, active_root_key_proof = 0xBADu64)
                let st_cancel_ok = reg.CancelPersonaKeyReset(persona_id = p1, active_root_key_proof = 0x4006u64)
                let st_fin_cancelled = reg.FinalizePersonaKeyReset(persona_id = p1, now_ticks = 700u64)

                // Apply valid reset once (epoch 3 -> 4), then replay same cert -> MUST fail closed (epoch mismatch)!
                let st_reset_ok = reg.ResetOwnedPersonaKey(cert = valid_reset, now_ticks = 600u64)
                let st_reset_replay = reg.ResetOwnedPersonaKey(cert = valid_reset, now_ticks = 700u64)
                let ok_reset_hard = ((((st_tamper_delay == idh.ErrInvalidCertChain()) and (st_sched == 0u16)) and ((st_cancel_bad == idh.ErrInvalidCertChain()) and (st_cancel_ok == 0u16))) and (((st_fin_cancelled == idh.ErrRecoveryThresholdNotMet()) and (st_reset_ok == 0u16)) and (st_reset_replay == idh.ErrInvalidCertChain()))) and (reg.GetPersonaKeyEpoch(persona_id = p1) == 4u32)

                // 3. Audit Critical #4: Guardian recovery rejects 0/duplicate guardians, requires bound proof, and anchors timelock at QUORUM!
                let bad_zero_g = reg.ConfigureRecoveryPolicy(domain_id = d1, threshold_m = 2u8, timelock_delay_ticks = 100u64, g0 = 10u32, g1 = 0u32, g2 = 20u32, g3 = 0u32, guardian_count = 3u8)
                let bad_dup_g = reg.ConfigureRecoveryPolicy(domain_id = d1, threshold_m = 2u8, timelock_delay_ticks = 100u64, g0 = 10u32, g1 = 20u32, g2 = 10u32, g3 = 0u32, guardian_count = 3u8)
                let good_pol = reg.ConfigureRecoveryPolicy(domain_id = d1, threshold_m = 2u8, timelock_delay_ticks = 100u64, g0 = 10u32, g1 = 20u32, g2 = 30u32, g3 = 0u32, guardian_count = 3u8)

                // Forged vote_proof rejected!
                let forged_v = reg.SubmitGuardianRecoveryVote(guardian_id = 10u32, proposed_new_key = 0x7777u64, vote_proof = 0x1234u64, now_ticks = 1000u64)
                let p10 = idh.ComputeGuardianVoteProof(domain_id = d1, guardian_id = 10u32, proposed_new_key = 0x7777u64, domain_key_epoch = 1u32)
                let p20 = idh.ComputeGuardianVoteProof(domain_id = d1, guardian_id = 20u32, proposed_new_key = 0x7777u64, domain_key_epoch = 1u32)
                let gv1 = reg.SubmitGuardianRecoveryVote(guardian_id = 10u32, proposed_new_key = 0x7777u64, vote_proof = p10, now_ticks = 1000u64)
                // Clock regression on second vote (999 < 1000) rejected!
                let gv_reg = reg.SubmitGuardianRecoveryVote(guardian_id = 20u32, proposed_new_key = 0x7777u64, vote_proof = p20, now_ticks = 999u64)
                // Quorum reached at t = 1080 -> policy delay 100 => unlock at t = 1180 (NOT t = 1100 from vote 1)!
                let gv2 = reg.SubmitGuardianRecoveryVote(guardian_id = 20u32, proposed_new_key = 0x7777u64, vote_proof = p20, now_ticks = 1080u64)
                let fin_too_early = reg.FinalizeGuardianRecovery(now_ticks = 1150u64)
                let fin_ok = reg.FinalizeGuardianRecovery(now_ticks = 1180u64)
                // Post-finalize transient state MUST be cleared so second finalize fails!
                let fin_second = reg.FinalizeGuardianRecovery(now_ticks = 2000u64)
                let ok_guard = ((((bad_zero_g == idh.ErrInvalidCertChain()) and (bad_dup_g == idh.ErrDuplicateGuardian())) and ((good_pol == 0u16) and (forged_v == idh.ErrInvalidCertChain()))) and (((gv1 == 0u16) and (gv_reg == idh.ErrInvalidCertChain())) and ((gv2 == 0u16) and (fin_too_early == idh.ErrRecoveryThresholdNotMet())))) and ((fin_ok == 0u16) and (fin_second == idh.ErrRecoveryThresholdNotMet()))

                // 4. Audit Minor: Inactive domain signing returns 0; inactive persona ResolveDisplayIdentity does not read inactive per_fingerprint and stays Unverified without Petname!
                let inactive_sig = reg.SignTransferOffer(persona_id = p1, from_domain_id = 15u32, to_domain_id = d2, from_key_epoch = 1u32, not_after_ticks = 9000u64)
                let disp_inactive = reg.ResolveDisplayIdentity(target_principal = 14u32, trusted_domain_id = d1, introducer_id = 0u32, self_claim_hash = 0x1111u64)
                let ok_minor = (inactive_sig == 0u64) and ((disp_inactive.trust_layer == idh.NameSourceUnverified()) and (disp_inactive.fingerprint_lo == 14u32))

                ret ((ok_xfer_replay and ok_reset_hard) and (ok_guard and ok_minor))
            end
            """;

        var result = RunPureDriverOnChip(driver, ChipProfileKind.DesktopNative, parallelBsp: true);
        Assert.True(result.AsBool());
    }

    [Fact]
    public void VaultGateAudit_HeaderAadTamper_IdleTimeoutSignAutoLockWipe_UnlockFailureWhileUnlocked_And_DiskFlushErrorWipe_On_8x8_Chip()
    {
        const string driver = """
            import id/hierarchy as idh
            import id/hw_bridge as hw
            import id/vault_gate as vg

            // Part A: Seal vault -> tamper 1 bit in "HVLT" header (AAD offset 8 = argon2_mem_kib or offset 24 = salt) -> unlock fails closed & wipes DMA!
            //         Then restore header -> unlock cleanly -> verify UnlockVaultFromDisk early failure while previously unlocked
            //         (default_persona_id = 0) IMMEDIATELY transitions to Locked & wipes DMA secrets!
            func AuditHeaderAadAndRelockOnFailure
                entropy_cap : u64
                crypto_cap : u64
                disk_cap : u64
                clock_cap : u64
                buf_cap : u64
                buf_id : u32
                buf_gen : u32
                pass_len : u32
            yields (u16, u16, u16, bool)
                let dma = hw.MakeDmaBuf(
                    cap_handle = buf_cap, buffer_id = buf_id, generation = buf_gen,
                    byte_length = 8192u32, permissions = 24u16, owner_actor_id = 0u32)

                let gate = vg.NewVaultGate(
                    vault_disk_block = 2u64,
                    max_attempts_before_lockout = 5u32,
                    base_backoff_ticks = 100u64,
                    idle_lock_timeout_ticks = 500u64)

                // Place 64B real Ed25519 key material into ActiveKeySlot and seal to disk block 2.
                let k0 = dma.StoreU64(offset = vg.OffsetActiveKeySlot(), value = 0xCAFE_1111_2222_3333u64)
                let k1 = dma.StoreU64(offset = vg.OffsetActiveKeySlot() + 8u32, value = 0xBEEF_4444_5555_6666u64)
                if (k0 + k1) != 0u64 then
                    ret (idh.ErrInvalidCertChain(), idh.ErrVaultLocked(), idh.ErrVaultLocked(), false)
                end
                let seal_st = gate.SealVaultToDisk(
                    entropy_cap = entropy_cap, crypto_cap = crypto_cap, disk_cap = disk_cap,
                    dma_buf = dma, pass_len = pass_len, payload_len = 64u32,
                    argon2_mem_kib = 64u32, argon2_iters = 1u32, argon2_parallelism = 1u32)
                if seal_st != 0u16 then
                    ret (seal_st, idh.ErrVaultLocked(), idh.ErrVaultLocked(), false)
                end

                // Flip 1 bit in "HVLT" header AAD (offset 44 = inside 12-byte nonce, covered by 52B AAD!).
                let (rd_st, _) = hw.DiskReadBlocksDma(disk_cap = disk_cap, dst_buf = dma, start_block = 2u64, block_count = 1u32, buf_offset = 0u32)
                if rd_st != 0u32 then
                    ret (seal_st, idh.ErrInvalidCertChain(), idh.ErrVaultLocked(), false)
                end
                let orig_aad_byte = dma.LoadU8(offset = 44u32)
                let tw = dma.StoreU8(offset = 44u32, value = orig_aad_byte.BitXor(other = 1u8))
                if tw != 0u64 then
                    ret (seal_st, idh.ErrInvalidCertChain(), idh.ErrVaultLocked(), false)
                end
                let (wr_st, _) = hw.DiskWriteBlocksDma(disk_cap = disk_cap, src_buf = dma, start_block = 2u64, block_count = 1u32, buf_offset = 0u32)
                if wr_st != 0u32 then
                    ret (seal_st, idh.ErrInvalidCertChain(), idh.ErrVaultLocked(), false)
                end

                // Reload passphrase from backup block 5 and attempt unlock against AAD-tampered "HVLT"!
                let (rb_st, _) = hw.DiskReadBlocksDma(disk_cap = disk_cap, dst_buf = dma, start_block = 5u64, block_count = 1u32, buf_offset = 0u32)
                if rb_st != 0u32 then
                    ret (seal_st, idh.ErrInvalidCertChain(), idh.ErrVaultLocked(), false)
                end
                let cp1 = dma.CopyRange(dst_offset = vg.OffsetPassphrase(), src_offset = 0u32, length = pass_len)
                if cp1 != 0u64 then
                    ret (seal_st, idh.ErrInvalidCertChain(), idh.ErrVaultLocked(), false)
                end
                let aad_tamper_st = gate.UnlockVaultFromDisk(
                    crypto_cap = crypto_cap, disk_cap = disk_cap, clock_cap = clock_cap,
                    dma_buf = dma, auth_factor = vg.AuthFactorPassphrase(),
                    pass_len = pass_len, default_persona_id = 1u32)
                if aad_tamper_st != idh.ErrVaultLocked() then
                    ret (seal_st, aad_tamper_st, idh.ErrInvalidCertChain(), false)
                end

                // Restore AAD byte, reload passphrase, unlock cleanly!
                let (rd2_st, _) = hw.DiskReadBlocksDma(disk_cap = disk_cap, dst_buf = dma, start_block = 2u64, block_count = 1u32, buf_offset = 0u32)
                if rd2_st != 0u32 then
                    ret (seal_st, aad_tamper_st, idh.ErrInvalidCertChain(), false)
                end
                let fix = dma.StoreU8(offset = 44u32, value = orig_aad_byte)
                if fix != 0u64 then
                    ret (seal_st, aad_tamper_st, idh.ErrInvalidCertChain(), false)
                end
                let (wr2_st, _) = hw.DiskWriteBlocksDma(disk_cap = disk_cap, src_buf = dma, start_block = 2u64, block_count = 1u32, buf_offset = 0u32)
                if wr2_st != 0u32 then
                    ret (seal_st, aad_tamper_st, idh.ErrInvalidCertChain(), false)
                end
                let (rb2_st, _) = hw.DiskReadBlocksDma(disk_cap = disk_cap, dst_buf = dma, start_block = 5u64, block_count = 1u32, buf_offset = 0u32)
                if rb2_st != 0u32 then
                    ret (seal_st, aad_tamper_st, idh.ErrInvalidCertChain(), false)
                end
                let cp2 = dma.CopyRange(dst_offset = vg.OffsetPassphrase(), src_offset = 0u32, length = pass_len)
                if cp2 != 0u64 then
                    ret (seal_st, aad_tamper_st, idh.ErrInvalidCertChain(), false)
                end
                let clean_st = gate.UnlockVaultFromDisk(
                    crypto_cap = crypto_cap, disk_cap = disk_cap, clock_cap = clock_cap,
                    dma_buf = dma, auth_factor = vg.AuthFactorPassphrase(),
                    pass_len = pass_len, default_persona_id = 7u32)
                if clean_st != 0u16 then
                    ret (seal_st, aad_tamper_st, clean_st, false)
                end
                let was_unlocked = gate.IsUnlocked() and (gate.ActivePersonaId() == 7u32)

                // Audit Critical #5 + Minor: Early failure (default_persona_id = 0) while previously unlocked MUST immediately lock & wipe DMA!
                let fail_relock_st = gate.UnlockVaultFromDisk(
                    crypto_cap = crypto_cap, disk_cap = disk_cap, clock_cap = clock_cap,
                    dma_buf = dma, auth_factor = vg.AuthFactorPassphrase(),
                    pass_len = pass_len, default_persona_id = 0u32)
                let relocked = (fail_relock_st == idh.ErrVaultLocked()) and (gate.IsLocked() and (gate.ActivePersonaId() == 0u32))

                ret (seal_st, aad_tamper_st, clean_st, was_unlocked and relocked)
            end

            // Part B: Unlock vault cleanly, then invoke SignWithUnlockedVault AFTER idle timeout expires -> MUST auto-lock AND wipe 4096B DMA!
            func AuditIdleTimeoutSignWipe
                crypto_cap : u64
                disk_cap : u64
                clock_cap : u64
                buf_cap : u64
                buf_id : u32
                buf_gen : u32
                pass_len : u32
            yields (u16, u16, bool)
                let dma = hw.MakeDmaBuf(
                    cap_handle = buf_cap, buffer_id = buf_id, generation = buf_gen,
                    byte_length = 8192u32, permissions = 24u16, owner_actor_id = 0u32)

                // idle_lock_timeout_ticks = 5: ClockEdgeActor advances by +10 ticks per ClockNow read,
                // so SignWithUnlockedVault IMMEDIATELY observes now >= last_activity_ticks + 5,
                // auto-locks, returns ErrVaultLocked, AND wipes all 4096 secret DMA bytes!
                let gate = vg.NewVaultGate(
                    vault_disk_block = 2u64,
                    max_attempts_before_lockout = 5u32,
                    base_backoff_ticks = 100u64,
                    idle_lock_timeout_ticks = 5u64)

                let unlock_st = gate.UnlockVaultFromDisk(
                    crypto_cap = crypto_cap, disk_cap = disk_cap, clock_cap = clock_cap,
                    dma_buf = dma, auth_factor = vg.AuthFactorPassphrase(),
                    pass_len = pass_len, default_persona_id = 3u32)
                if (unlock_st != 0u16) or (not gate.IsUnlocked()) then
                    ret (unlock_st, idh.ErrInvalidCertChain(), false)
                end

                // Directly call SignWithUnlockedVault after idle timeout expires -> MUST auto-lock & wipe 4096B DMA!
                let sign_after_exp = gate.SignWithUnlockedVault(
                    crypto_cap = crypto_cap, clock_cap = clock_cap, dma_buf = dma, msg_len = 8u32)
                ret (unlock_st, sign_after_exp, gate.IsLocked() and (gate.ActivePersonaId() == 0u32))
            end

            // Part C: SealVaultToDisk with failing DiskEdgeActor (SimulatedIoErrorCode) MUST fail cleanly without trapping AND wipe 4096B DMA!
            func AuditDiskErrorSealWipe
                entropy_cap : u64
                crypto_cap : u64
                disk_cap : u64
                buf_cap : u64
                buf_id : u32
                buf_gen : u32
                pass_len : u32
            yields (u16, bool)
                let dma = hw.MakeDmaBuf(
                    cap_handle = buf_cap, buffer_id = buf_id, generation = buf_gen,
                    byte_length = 8192u32, permissions = 24u16, owner_actor_id = 0u32)
                let gate = vg.NewVaultGate(
                    vault_disk_block = 2u64,
                    max_attempts_before_lockout = 5u32,
                    base_backoff_ticks = 100u64,
                    idle_lock_timeout_ticks = 500u64)
                let k0 = dma.StoreU64(offset = vg.OffsetActiveKeySlot(), value = 0x5EC4_E700_1122_3344u64)
                if k0 != 0u64 then
                    ret (idh.ErrInvalidCertChain(), false)
                end
                let seal_st = gate.SealVaultToDisk(
                    entropy_cap = entropy_cap, crypto_cap = crypto_cap, disk_cap = disk_cap,
                    dma_buf = dma, pass_len = pass_len, payload_len = 64u32,
                    argon2_mem_kib = 64u32, argon2_iters = 1u32, argon2_parallelism = 1u32)
                ret (seal_st, gate.IsLocked())
            end

            func Main yields bool
                ret true
            end
            """;

        var linked = NativeIdentityCatalog.CompileAndLinkWithIdentity(
            driver,
            driverNamespace: "vault_audit_driver",
            extraRootTemplates: ["Main", "AuditHeaderAadAndRelockOnFailure", "AuditIdleTimeoutSignWipe", "AuditDiskErrorSealWipe"]);
        var container = linked.Container!;

        var cfg = SimulatorConfig.FromProfile(ChipProfileKind.DesktopNative, maxSteps: 5_000_000, enableSpilling: false);
        var sim = new ChipSimulator(container, cfg);
        var bus = new PeripheralBus(sim);

        var entropy = new EntropyEdgeActor(bus.Directory.AllocatePeripheralActorId(), bus.Buffers, deterministicSeed: 0xAA11UL);
        var crypto = new CryptoEdgeActor(bus.Directory.AllocatePeripheralActorId(), bus.Buffers, secureRandom: CreateSeededRng(0xBB22UL));
        using var disk = new DiskEdgeActor(bus.Directory.AllocatePeripheralActorId(), bus.Buffers, blockCount: 16);

        var entDesc = bus.AttachPeripheral(entropy);
        var cryDesc = bus.AttachPeripheral(crypto);
        var dskDesc = bus.AttachPeripheral(disk);
        Assert.True(bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, entDesc.DeviceId).Succeeded);
        Assert.True(bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, cryDesc.DeviceId).Succeeded);
        var diskClaim = bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, dskDesc.DeviceId);
        Assert.True(CapabilityToken.TryReadFrom(diskClaim.PayloadBytes.Span, out var diskTok));

        Assert.True(bus.Buffers.TryAllocate(0, 8192, CapPermissions.Read | CapPermissions.Write, 65536, out var dmaBuf, out _));
        var pass = "audit-vault-aad-and-wipe-pass"u8.ToArray();
        Assert.True(bus.Buffers.TryWriteComputeBytes(dmaBuf, 4096, pass, out _));
        Assert.True(bus.Buffers.TryWriteComputeBytes(dmaBuf, 0, pass, out _));
        Assert.True(bus.Send(diskTok, DiskCommandIds.WriteBlocks, payload: new DiskBlockIoRequest(dmaBuf, StartBlock: 5, BlockCount: 1).Encode()).Succeeded);

        var tile0 = sim.GetTile(0);

        // --- Part A: Header AAD tamper + early unlock failure while unlocked -> Locked + DMA wiped ---
        {
            var args = PackTuple(tile0, [
                sim.CreateBootCapability(0, entropy.ActorId, CapPermissions.All),
                sim.CreateBootCapability(0, crypto.ActorId, CapPermissions.All),
                sim.CreateBootCapability(0, disk.ActorId, CapPermissions.All),
                sim.CreateBootCapability(0, DeviceDirectoryEdgeActor.ClockActorId, CapPermissions.Send | CapPermissions.Read),
                sim.CreateBufferCapability(0, dmaBuf.BufferId, dmaBuf.Generation, CapPermissions.Read | CapPermissions.Write),
                tile0.AllocateImmU32Node(dmaBuf.BufferId),
                tile0.AllocateImmU32Node(dmaBuf.Generation),
                tile0.AllocateImmU32Node((uint)pass.Length),
            ]);
            tile0.LoadTemplateWithRoots(FindTemplate(container, "AuditHeaderAadAndRelockOnFailure"), [PortValue.FromSlot(args, PortSlot.Principal), PortValue.FromRoot(0)]);
            var res = sim.RunParallel(maxSteps: 5_000_000, epochBatchSize: 128);
            Assert.True(res.ReachedNormalForm);

            var outVal = sim.ReadRootValue(0);
            Assert.Equal(SimValueKind.Comb, outVal.Kind);
            Assert.Equal(0, outVal.Left!.AsU16()); // seal_st
            Assert.Equal(0x8288, outVal.Right!.Left!.AsU16()); // AAD tamper -> ErrVaultLocked
            Assert.Equal(0, outVal.Right.Right!.Left!.AsU16()); // restored unlock -> IdOk
            Assert.True(outVal.Right.Right.Right!.AsBool()); // early failure while unlocked transitioned back to Locked!

            var wiped = new byte[4096];
            Assert.True(bus.Buffers.TryReadComputeBytes(dmaBuf, 4096, wiped, out _));
            Assert.All(wiped, static b => Assert.Equal((byte)0, b));
        }

        // --- Part B: Idle timeout expiry auto-locks AND wipes all 4096 secret DMA bytes ---
        {
            tile0.ResetTileGraph();
            Assert.True(bus.Buffers.TryWriteComputeBytes(dmaBuf, 4096, pass, out _));
            var args = PackTuple(tile0, [
                sim.CreateBootCapability(0, crypto.ActorId, CapPermissions.All),
                sim.CreateBootCapability(0, disk.ActorId, CapPermissions.All),
                sim.CreateBootCapability(0, DeviceDirectoryEdgeActor.ClockActorId, CapPermissions.Send | CapPermissions.Read),
                sim.CreateBufferCapability(0, dmaBuf.BufferId, dmaBuf.Generation, CapPermissions.Read | CapPermissions.Write),
                tile0.AllocateImmU32Node(dmaBuf.BufferId),
                tile0.AllocateImmU32Node(dmaBuf.Generation),
                tile0.AllocateImmU32Node((uint)pass.Length),
            ]);
            tile0.LoadTemplateWithRoots(FindTemplate(container, "AuditIdleTimeoutSignWipe"), [PortValue.FromSlot(args, PortSlot.Principal), PortValue.FromRoot(0)]);
            var res = sim.RunParallel(maxSteps: 5_000_000, epochBatchSize: 128);
            Assert.True(res.ReachedNormalForm);

            var outVal = sim.ReadRootValue(0);
            Assert.Equal(SimValueKind.Comb, outVal.Kind);
            Assert.Equal(0, outVal.Left!.AsU16()); // unlock_st
            Assert.Equal(0x8288, outVal.Right!.Left!.AsU16()); // post-timeout sign -> ErrVaultLocked
            Assert.True(outVal.Right.Right!.AsBool());

            var wiped = new byte[4096];
            Assert.True(bus.Buffers.TryReadComputeBytes(dmaBuf, 4096, wiped, out _));
            Assert.All(wiped, static b => Assert.Equal((byte)0, b));
        }

        // --- Part C: Disk I/O error during SealVaultToDisk MUST NOT trap and MUST wipe all 4096 secret DMA bytes ---
        {
            tile0.ResetTileGraph();
            disk.SimulatedIoErrorCode = HardwareErrorCodes.DeviceReset;
            Assert.True(bus.Buffers.TryWriteComputeBytes(dmaBuf, 4096, pass, out _));
            var args = PackTuple(tile0, [
                sim.CreateBootCapability(0, entropy.ActorId, CapPermissions.All),
                sim.CreateBootCapability(0, crypto.ActorId, CapPermissions.All),
                sim.CreateBootCapability(0, disk.ActorId, CapPermissions.All),
                sim.CreateBufferCapability(0, dmaBuf.BufferId, dmaBuf.Generation, CapPermissions.Read | CapPermissions.Write),
                tile0.AllocateImmU32Node(dmaBuf.BufferId),
                tile0.AllocateImmU32Node(dmaBuf.Generation),
                tile0.AllocateImmU32Node((uint)pass.Length),
            ]);
            tile0.LoadTemplateWithRoots(FindTemplate(container, "AuditDiskErrorSealWipe"), [PortValue.FromSlot(args, PortSlot.Principal), PortValue.FromRoot(0)]);
            var res = sim.RunParallel(maxSteps: 5_000_000, epochBatchSize: 128);
            Assert.True(res.ReachedNormalForm);

            var outVal = sim.ReadRootValue(0);
            Assert.Equal(SimValueKind.Comb, outVal.Kind);
            Assert.Equal(0x8288, outVal.Left!.AsU16()); // ErrVaultLocked (no trap!)
            Assert.True(outVal.Right!.AsBool());

            var wiped = new byte[4096];
            Assert.True(bus.Buffers.TryReadComputeBytes(dmaBuf, 4096, wiped, out _));
            Assert.All(wiped, static b => Assert.Equal((byte)0, b));
        }
    }

    [Fact]
    public void IntroductionsAudit_BruteForceBurn_AtomicGrantCapacity_And_InputValidation_On_8x8_Chip()
    {
        const string driver = """
            import id/hierarchy as idh
            import id/introductions as intro

            func Main yields bool
                let led = intro.NewIntroductionLedger()

                // 1. Audit Minor: CheckCapability rejects required_cap == 0; RequestOnlineIntroduction rejects invalid principals/caps!
                let _ = led.GrantDirectCap(from_persona = 1u32, to_persona = 2u32, cap_mask = intro.IntroCapBoth(), not_after_ticks = 9000u64)
                let _ = led.GrantDirectCap(from_persona = 2u32, to_persona = 3u32, cap_mask = intro.IntroCapBoth(), not_after_ticks = 9000u64)
                let bad_zero_cap = led.CheckCapability(sender = 1u32, recipient = 2u32, required_cap = 0u8, now_ticks = 100u64, shared_auto_intro = false)
                let (bad_target0, _) = led.RequestOnlineIntroduction(requester = 1u32, introducer = 2u32, target = 0u32, requested_caps = 1u8, nonce = 1u64, not_after_ticks = 500u64, now_ticks = 100u64)
                let (bad_same, _) = led.RequestOnlineIntroduction(requester = 1u32, introducer = 1u32, target = 3u32, requested_caps = 1u8, nonce = 2u64, not_after_ticks = 500u64, now_ticks = 100u64)
                let (bad_caps0, _) = led.RequestOnlineIntroduction(requester = 1u32, introducer = 2u32, target = 3u32, requested_caps = 0u8, nonce = 3u64, not_after_ticks = 500u64, now_ticks = 100u64)
                let (bad_caps4, _) = led.RequestOnlineIntroduction(requester = 1u32, introducer = 2u32, target = 3u32, requested_caps = 4u8, nonce = 4u64, not_after_ticks = 500u64, now_ticks = 100u64)
                let ok_val = (((bad_zero_cap == idh.ErrIntroductionRequired()) and (bad_target0 == idh.ErrUnknownPrincipal())) and ((bad_same == intro.ErrIntroInvalidState()) and (bad_caps0 == idh.ErrIntroductionRequired()))) and (bad_caps4 == idh.ErrIntroductionRequired())

                // 2. Audit Important #9: Offline token burns after MaxOfflineFailedAttempts (5) bad passphrases!
                let (c_lo, c_hi) = intro.ComputeOfflineCommitmentPure(issuer_id = 4u32, nonce_lo = 10u64, nonce_hi = 20u64, passphrase_hash = 0xAA55u64)
                let (ct_st, tok_bf) = led.CreateOfflineIntro(issuer_persona = 4u32, offered_caps = intro.IntroCapBoth(), nonce_lo = 10u64, nonce_hi = 20u64, commit_lo = c_lo, commit_hi = c_hi, not_after_ticks = 5000u64)
                let f1 = led.RedeemOfflineIntroPure(token_id = tok_bf, redeemer_persona = 5u32, passphrase_hash = 1u64, now_ticks = 100u64, grant_duration_ticks = 1000u64)
                let f2 = led.RedeemOfflineIntroPure(token_id = tok_bf, redeemer_persona = 5u32, passphrase_hash = 2u64, now_ticks = 101u64, grant_duration_ticks = 1000u64)
                let f3 = led.RedeemOfflineIntroPure(token_id = tok_bf, redeemer_persona = 5u32, passphrase_hash = 3u64, now_ticks = 102u64, grant_duration_ticks = 1000u64)
                let f4 = led.RedeemOfflineIntroPure(token_id = tok_bf, redeemer_persona = 5u32, passphrase_hash = 4u64, now_ticks = 103u64, grant_duration_ticks = 1000u64)
                let f5 = led.RedeemOfflineIntroPure(token_id = tok_bf, redeemer_persona = 5u32, passphrase_hash = 5u64, now_ticks = 104u64, grant_duration_ticks = 1000u64)
                // 6th attempt with the RIGHT passphrase MUST now fail with ErrIntroReplay because token was burned on 5th bad guess!
                let f6_burned = led.RedeemOfflineIntroPure(token_id = tok_bf, redeemer_persona = 5u32, passphrase_hash = 0xAA55u64, now_ticks = 105u64, grant_duration_ticks = 1000u64)
                let ok_bf = ((((ct_st == 0u16) and (f1 == intro.ErrIntroBadPassphrase())) and ((f2 == intro.ErrIntroBadPassphrase()) and (f3 == intro.ErrIntroBadPassphrase()))) and ((f4 == intro.ErrIntroBadPassphrase()) and (f5 == intro.ErrIntroBadPassphrase()))) and (f6_burned == intro.ErrIntroReplay())

                // 3. Audit Important #9: Atomic capacity pre-check — fill 15 of 16 grant slots (2 already used above -> add 13 more).
                var k : u32 = 10u32
                while k < 23u32 do
                    let _ = led.GrantDirectCap(from_persona = k, to_persona = k + 100u32, cap_mask = intro.IntroCapContact(), not_after_ticks = 9000u64)
                    k = k + 1u32
                end
                // Only 1 free grant slot remains; redeeming offline intro for brand-new pair (7, 8) requires 2 slots!
                // MUST fail with ErrIdTableFull WITHOUT burning tok_at AND WITHOUT inserting a half-grant!
                let (a_lo, a_hi) = intro.ComputeOfflineCommitmentPure(issuer_id = 7u32, nonce_lo = 30u64, nonce_hi = 40u64, passphrase_hash = 0xCC77u64)
                let (_, tok_at) = led.CreateOfflineIntro(issuer_persona = 7u32, offered_caps = intro.IntroCapBoth(), nonce_lo = 30u64, nonce_hi = 40u64, commit_lo = a_lo, commit_hi = a_hi, not_after_ticks = 5000u64)
                let full_st = led.RedeemOfflineIntroPure(token_id = tok_at, redeemer_persona = 8u32, passphrase_hash = 0xCC77u64, now_ticks = 200u64, grant_duration_ticks = 1000u64)
                let no_half_1 = led.CheckCapability(sender = 7u32, recipient = 8u32, required_cap = intro.IntroCapContact(), now_ticks = 200u64, shared_auto_intro = false)
                let no_half_2 = led.CheckCapability(sender = 8u32, recipient = 7u32, required_cap = intro.IntroCapContact(), now_ticks = 200u64, shared_auto_intro = false)

                // Now add 1 directional grant (7 -> 8) into the last free slot; redeeming tok_at for 8 still fails because 8 -> 7 needs 1 slot,
                // Wait: if instead we redeem with 1 -> 2? No, tok_at is issued by 7. Let's check tok_at was NOT burned by retrying and confirming ErrIdTableFull (not ErrIntroReplay!).
                let still_unburned = led.RedeemOfflineIntroPure(token_id = tok_at, redeemer_persona = 8u32, passphrase_hash = 0xCC77u64, now_ticks = 201u64, grant_duration_ticks = 1000u64)
                let ok_atomic = (((full_st == idh.ErrIdTableFull()) and (no_half_1 == idh.ErrIntroductionRequired())) and (no_half_2 == idh.ErrIntroductionRequired())) and (still_unburned == idh.ErrIdTableFull())

                ret (ok_val and ok_bf) and ok_atomic
            end
            """;

        var result = RunPureDriverOnChip(driver, ChipProfileKind.DesktopNative, parallelBsp: true);
        Assert.True(result.AsBool());
    }
}
