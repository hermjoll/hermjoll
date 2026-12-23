using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Hermjoll.Native.Identity;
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
/// Zero-mock on-chip verification of <c>id/compliance_epoch</c> (<c>SPEC-GOV-LEGAL-PROCESS</c>, Option A):
///   - Option A <c>DomainComplianceAnchor</c> registry (forbids Personal Domains, forbids <c>&lt; 3-of-5</c>,
///     forbids zero transparency log / anchor ID / duplicate or zero custodian public keys).
///   - Independent <c>7-day</c> (and <c>1-day</c>) <c>StorageEpochKey(e)</c> rotation via live
///     <see cref="EntropyEdgeActor"/> + <see cref="CryptoEdgeActor"/> ChaCha20-Poly1305 AEAD,
///     proving epoch <c>e</c> key mathematically CANNOT decrypt epoch <c>e - 1</c> or <c>e + 1</c> objects!
///   - Automatic post-expiry <c>ForcePostExpiryEpochRotation</c> preventing expired keys from decrypting
///     post-expiry writes and wiping scratch buffers cleanly.
/// ZERO private keys are committed or hardcoded — all test keys are generated ephemerally at runtime!
/// </summary>
public sealed class R905EpochKeyAndAnchorTests
{
    private const ushort LegalOk = 0x0000;
    private const ushort ErrLegalCryptoFailed = 0x850B;

    private static SecureRandom CreateEphemeralRng()
    {
        var seed = RandomNumberGenerator.GetBytes(32);
        var gen = new DigestRandomGenerator(new Sha256Digest());
        gen.AddSeedMaterial(seed);
        return new SecureRandom(gen);
    }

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

    [Fact]
    public void ComplianceEpochModule_IsPureUnprivilegedVerdandi()
    {
        var mod = NativeIdentityCatalog.IdentityModules.Single(
            static m => m.NamespaceName == NativeIdentityCatalog.ComplianceEpochNamespace);
        Assert.False(mod.AllowExternLasm);
    }

    [Fact]
    public void OptionA_DomainComplianceAnchor_RejectsPersonalDomain_AndEnforces3Of5ThresholdAndPubkeyUniqueness_OnChip()
    {
        const string driver = """
            import id/hw_bridge as hw
            import id/compliance_epoch as ce

            // DMA layout staged by test harness (ONLY public keys & public anchor/log hashes!):
            //   [0..32)     valid anchor_id
            //   [32..64)    valid transparency_log_id
            //   [64..96)    all-zero 32B
            //   [128..288)  5 distinct non-zero ephemeral Ed25519 custodian public keys
            //   [320..480)  5 pubkeys with duplicate custodian key (slot 3 == slot 1)
            //   [512..672)  5 pubkeys with all-zero custodian key at slot 2
            func RunAnchorRegistryTests
                buf_cap : u64
                buf_id : u32
                buf_gen : u32
            yields bool
                let dma = hw.MakeDmaBuf(
                    cap_handle = buf_cap,
                    buffer_id = buf_id,
                    generation = buf_gen,
                    byte_length = 1024u32,
                    permissions = 24u16,
                    owner_actor_id = 0u32)

                let reg = ce.NewComplianceAnchorRegistry()

                // 1. Personal Domain MUST ALWAYS FAIL CLOSED with ErrLegalPersonalDomainForbidden (0x8507)!
                let st_pers = reg.RegisterDomainComplianceAnchor(
                    domain_id = 10u32,
                    domain_kind = ce.DomainKindPersonal(),
                    threshold_m = 3u8,
                    total_n = 5u8,
                    anchor_dma = dma,
                    anchor_id_off = 0u32,
                    tlog_id_off = 32u32,
                    pubkeys_off = 128u32)
                let ok_pers = (st_pers == ce.ErrLegalPersonalDomainForbidden()) and (not reg.HasComplianceAnchor(domain_id = 10u32))

                // 2. 1-of-1, 2-of-3, 2-of-5, 3-of-4, 6-of-5, 3-of-17 MUST fail closed with ErrLegalThresholdNotMet (0x8503)!
                let st_1of1 = reg.RegisterDomainComplianceAnchor(domain_id = 20u32, domain_kind = ce.DomainKindOrgHosted(), threshold_m = 1u8, total_n = 1u8, anchor_dma = dma, anchor_id_off = 0u32, tlog_id_off = 32u32, pubkeys_off = 128u32)
                let st_2of3 = reg.RegisterDomainComplianceAnchor(domain_id = 20u32, domain_kind = ce.DomainKindOrgHosted(), threshold_m = 2u8, total_n = 3u8, anchor_dma = dma, anchor_id_off = 0u32, tlog_id_off = 32u32, pubkeys_off = 128u32)
                let st_2of5 = reg.RegisterDomainComplianceAnchor(domain_id = 20u32, domain_kind = ce.DomainKindOrgHosted(), threshold_m = 2u8, total_n = 5u8, anchor_dma = dma, anchor_id_off = 0u32, tlog_id_off = 32u32, pubkeys_off = 128u32)
                let st_3of4 = reg.RegisterDomainComplianceAnchor(domain_id = 20u32, domain_kind = ce.DomainKindOrgHosted(), threshold_m = 3u8, total_n = 4u8, anchor_dma = dma, anchor_id_off = 0u32, tlog_id_off = 32u32, pubkeys_off = 128u32)
                let st_6of5 = reg.RegisterDomainComplianceAnchor(domain_id = 20u32, domain_kind = ce.DomainKindOrgHosted(), threshold_m = 6u8, total_n = 5u8, anchor_dma = dma, anchor_id_off = 0u32, tlog_id_off = 32u32, pubkeys_off = 128u32)
                let st_3of17 = reg.RegisterDomainComplianceAnchor(domain_id = 20u32, domain_kind = ce.DomainKindOrgHosted(), threshold_m = 3u8, total_n = 17u8, anchor_dma = dma, anchor_id_off = 0u32, tlog_id_off = 32u32, pubkeys_off = 128u32)
                let ok_thresh = (((st_1of1 == ce.ErrLegalThresholdNotMet()) and (st_2of3 == ce.ErrLegalThresholdNotMet())) and ((st_2of5 == ce.ErrLegalThresholdNotMet()) and (st_3of4 == ce.ErrLegalThresholdNotMet()))) and ((st_6of5 == ce.ErrLegalThresholdNotMet()) and (st_3of17 == ce.ErrLegalThresholdNotMet()))

                // 3. Zero transparency_log_id -> 0x8505, zero anchor_id -> 0x8506, zero domain_id -> 0x8501!
                let st_ztlog = reg.RegisterDomainComplianceAnchor(domain_id = 20u32, domain_kind = ce.DomainKindOrgHosted(), threshold_m = 3u8, total_n = 5u8, anchor_dma = dma, anchor_id_off = 0u32, tlog_id_off = 64u32, pubkeys_off = 128u32)
                let st_zanc = reg.RegisterDomainComplianceAnchor(domain_id = 20u32, domain_kind = ce.DomainKindOrgHosted(), threshold_m = 3u8, total_n = 5u8, anchor_dma = dma, anchor_id_off = 64u32, tlog_id_off = 32u32, pubkeys_off = 128u32)
                let st_zdom = reg.RegisterDomainComplianceAnchor(domain_id = 0u32, domain_kind = ce.DomainKindOrgHosted(), threshold_m = 3u8, total_n = 5u8, anchor_dma = dma, anchor_id_off = 0u32, tlog_id_off = 32u32, pubkeys_off = 128u32)
                let ok_zeros = ((st_ztlog == ce.ErrLegalMissingTransparencyLog()) and (st_zanc == ce.ErrLegalAnchorMismatch())) and (st_zdom == ce.ErrLegalWildcardForbidden())

                // 4. Duplicate custodian public key and all-zero custodian public key -> 0x8503!
                let st_dup_pk = reg.RegisterDomainComplianceAnchor(domain_id = 20u32, domain_kind = ce.DomainKindOrgHosted(), threshold_m = 3u8, total_n = 5u8, anchor_dma = dma, anchor_id_off = 0u32, tlog_id_off = 32u32, pubkeys_off = 320u32)
                let st_zero_pk = reg.RegisterDomainComplianceAnchor(domain_id = 20u32, domain_kind = ce.DomainKindOrgHosted(), threshold_m = 3u8, total_n = 5u8, anchor_dma = dma, anchor_id_off = 0u32, tlog_id_off = 32u32, pubkeys_off = 512u32)
                let ok_pks = (st_dup_pk == ce.ErrLegalThresholdNotMet()) and (st_zero_pk == ce.ErrLegalThresholdNotMet())

                // 5. Valid 3-of-5 Org Hosted Domain anchor registers cleanly and blocks silent overwrite!
                let st_ok = reg.RegisterDomainComplianceAnchor(domain_id = 42u32, domain_kind = ce.DomainKindOrgHosted(), threshold_m = 3u8, total_n = 5u8, anchor_dma = dma, anchor_id_off = 0u32, tlog_id_off = 32u32, pubkeys_off = 128u32)
                let st_overwrite = reg.RegisterDomainComplianceAnchor(domain_id = 42u32, domain_kind = ce.DomainKindOrgHosted(), threshold_m = 3u8, total_n = 5u8, anchor_dma = dma, anchor_id_off = 0u32, tlog_id_off = 32u32, pubkeys_off = 128u32)
                let (found, m, n, a0, t0) = reg.GetAnchorSummary(domain_id = 42u32)
                let ok_reg = ((((st_ok == ce.LegalOk()) and (st_overwrite == ce.ErrLegalAnchorMismatch())) and (reg.AnchorCount() == 1u32)) and ((found and (m == 3u8)) and (n == 5u8))) and ((a0 != 0u64) and (t0 != 0u64))

                // 6. Epoch ID calculation check (7-day default & 1-day minimum; invalid 0 & 8 fail closed).
                let ep7 = ce.ComputeStorageEpochId(julian_day = 2_461_033u64, epoch_len_days = 7u32)
                let (ep1_st, ep1) = ce.ComputeStorageEpochIdStrict(julian_day = 2_461_033u64, epoch_len_days = 1u32)
                let (ep0_st, _) = ce.ComputeStorageEpochIdStrict(julian_day = 2_461_033u64, epoch_len_days = 0u32)
                let (ep8_st, _) = ce.ComputeStorageEpochIdStrict(julian_day = 2_461_033u64, epoch_len_days = 8u32)
                let ok_ep = (((ep7 == (2_461_033u64 / 7u64)) and (ep1_st == ce.LegalOk())) and (ep1 == 2_461_033u64)) and ((ep0_st == ce.ErrLegalInvalidArgument()) and (ep8_st == ce.ErrLegalInvalidArgument()))

                ret (((ok_pers and ok_thresh) and (ok_zeros and ok_pks)) and ok_reg) and ok_ep
            end

            func Main yields bool ret true end
            """;

        var linked = NativeIdentityCatalog.CompileAndLinkWithIdentity(
            driver,
            driverNamespace: "r905_anchor_driver",
            extraRootTemplates: ["Main", "RunAnchorRegistryTests"]);
        var container = linked.Container!;
        Assert.True(IsaValidator.Validate(container, new ValidationOptions(VerifyContentHashes: true, AllowPrivilegedCapConstruction: false)).IsSuccess);

        var cfg = SimulatorConfig.FromProfile(ChipProfileKind.DesktopNative, maxSteps: 5_000_000, enableSpilling: false);
        var sim = new ChipSimulator(container, cfg);
        var bus = new PeripheralBus(sim);
        var crypto = new CryptoEdgeActor(bus.Directory.AllocatePeripheralActorId(), bus.Buffers, secureRandom: CreateEphemeralRng());
        var cDesc = bus.AttachPeripheral(crypto);
        Assert.True(bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, cDesc.DeviceId).Succeeded);
        var cryptoCap = new CapabilityToken(crypto.ActorId, crypto.Generation, CapPermissions.All, IsCapabilityTagged: true);

        Assert.True(bus.Buffers.TryAllocate(0, 1024, CapPermissions.Read | CapPermissions.Write, 65536, out var dmaBuf, out _));

        // Generate 5 ephemeral custodian Ed25519 PUBLIC keys at runtime (never store private keys!).
        var pubs = new byte[5][];
        for (var i = 0; i < 5; i++)
        {
            var kg = bus.Send(cryptoCap, CryptoCommandIds.Ed25519Keygen, CryptoDispatchMode.Inline);
            Assert.True(kg.Succeeded);
            pubs[i] = kg.PayloadBytes.Span[..32].ToArray();
            Assert.True(bus.Buffers.TryWriteComputeBytes(dmaBuf, 128 + (i * 32), pubs[i], out _));
            Assert.True(bus.Buffers.TryWriteComputeBytes(dmaBuf, 320 + (i * 32), pubs[i], out _));
            Assert.True(bus.Buffers.TryWriteComputeBytes(dmaBuf, 512 + (i * 32), pubs[i], out _));
        }

        // Duplicate key at slot 3 == slot 1 in [320..480); zero key at slot 2 in [512..672).
        Assert.True(bus.Buffers.TryWriteComputeBytes(dmaBuf, 320 + (3 * 32), pubs[1], out _));
        Assert.True(bus.Buffers.TryWriteComputeBytes(dmaBuf, 512 + (2 * 32), new byte[32], out _));

        var anchorId = SHA256.HashData("acme-corp-3of5-anchor-id"u8);
        var tlogId = SHA256.HashData("acme-corp-transparency-log"u8);
        Assert.True(bus.Buffers.TryWriteComputeBytes(dmaBuf, 0, anchorId, out _));
        Assert.True(bus.Buffers.TryWriteComputeBytes(dmaBuf, 32, tlogId, out _));
        Assert.True(bus.Buffers.TryWriteComputeBytes(dmaBuf, 64, new byte[32], out _));

        var tile0 = sim.GetTile(0);
        var bufCap = sim.CreateBufferCapability(0, dmaBuf.BufferId, dmaBuf.Generation, CapPermissions.Read | CapPermissions.Write);
        var args = PackTuple(tile0, [bufCap, tile0.AllocateImmU32Node(dmaBuf.BufferId), tile0.AllocateImmU32Node(dmaBuf.Generation)]);
        tile0.LoadTemplateWithRoots(FindTemplate(container, "RunAnchorRegistryTests"), [PortValue.FromSlot(args, PortSlot.Principal), PortValue.FromRoot(0)]);

        var res = sim.RunParallel(maxSteps: 5_000_000, epochBatchSize: 128);
        Assert.True(res.ReachedNormalForm);
        Assert.True(sim.ReadRootValue(0).AsBool());
    }

    [Fact]
    public void Independent_7Day_StorageEpochKey_AeadIsolation_And_PostExpiryRotation_On_8x8_Chip()
    {
        const string driver = """
            import id/hw_bridge as hw
            import id/compliance_epoch as ce

            // DMA workspace (8192 bytes):
            //   [0..32)       key_prev   (StorageEpochKey(e - 1))
            //   [32..64)      key_curr   (StorageEpochKey(e))
            //   [64..96)      key_next   (StorageEpochKey(e + 1))
            //   [96..128)     key_saved_expired (copy of key_curr BEFORE ForcePostExpiryEpochRotation)
            //   [256..320)    plaintext_prev (32B)
            //   [320..384)    plaintext_curr (32B)
            //   [384..448)    plaintext_next (32B)
            //   [448..512)    plaintext_post (32B, written AFTER warrant expiry rotation!)
            //   [512..640)    sealed_prev (60B = 12B nonce + 32B ct + 16B tag)
            //   [640..768)    sealed_curr (60B)
            //   [768..896)    sealed_next (60B)
            //   [896..1024)   sealed_post (60B)
            //   [1024..1152)  out_pt_curr (32B decrypted valid)
            //   [1152..1280)  out_pt_fail_prev (MUST stay all-zero on failed decrypt!)
            //   [1280..1408)  out_pt_fail_next (MUST stay all-zero on failed decrypt!)
            //   [1408..1536)  out_pt_fail_post (MUST stay all-zero on failed decrypt with expired key!)
            //   [1536..1664)  out_pt_ok_post   (32B decrypted with post-expiry rotated key!)
            //   [4096..5632)  scratch (1536B, MUST be zeroed after every Seal/Open!)
            func RunEpochIsolationSuite
                entropy_cap : u64
                crypto_cap : u64
                buf_cap : u64
                buf_id : u32
                buf_gen : u32
            yields (bool, u16, u16, u16, u16, u32)
                let dma = hw.MakeDmaBuf(
                    cap_handle = buf_cap,
                    buffer_id = buf_id,
                    generation = buf_gen,
                    byte_length = 8192u32,
                    permissions = 24u16,
                    owner_actor_id = 0u32)

                let principal_lo = 0x1111_2222_3333_4444u64
                let domain_lo = 0xAAAA_BBBB_CCCC_DDDDu64
                let ep_prev = ce.ComputeStorageEpochId(julian_day = 2_461_026u64, epoch_len_days = 7u32)
                let ep_curr = ep_prev + 1u64
                let ep_next = ep_prev + 2u64

                let st = ce.NewStorageEpochKeyState(
                    principal_id_lo = principal_lo,
                    domain_id_lo = domain_lo,
                    epoch_len_days = 7u32)

                // 1. Rotate 3 cryptographically independent keys for epochs (e-1, e, e+1) via live EntropyEdgeActor!
                let r1 = st.RotateStorageEpochKey(entropy_cap = entropy_cap, key_dma = dma, key_off = 0u32, epoch_id = ep_prev, generation = 1u32)
                if r1 != ce.LegalOk() then
                    ret (false, r1, 0u16, 0u16, 0u16, 0u32)
                end
                let (s_prev_st, s_prev_len) = st.SealActiveEpochObject(
                    crypto_cap = crypto_cap, entropy_cap = entropy_cap, dma = dma,
                    key_off = 0u32, pt_off = 256u32, pt_len = 32u32, out_off = 512u32, scratch_off = 4096u32)
                if (s_prev_st != ce.LegalOk()) or (s_prev_len != 60u32) then
                    ret (false, s_prev_st, 0u16, 0u16, 0u16, 0u32)
                end

                let r2 = st.RotateStorageEpochKey(entropy_cap = entropy_cap, key_dma = dma, key_off = 32u32, epoch_id = ep_curr, generation = 1u32)
                if r2 != ce.LegalOk() then
                    ret (false, r2, 0u16, 0u16, 0u16, 0u32)
                end
                // Save copy of epoch `e` (gen 1) key into offset 96 before later post-expiry rotation!
                let cp_exp = dma.CopyRange(dst_offset = 96u32, src_offset = 32u32, length = 32u32)
                if cp_exp != 0u64 then
                    ret (false, ce.ErrLegalCryptoFailed(), 0u16, 0u16, 0u16, 0u32)
                end
                let (s_curr_st, s_curr_len) = st.SealActiveEpochObject(
                    crypto_cap = crypto_cap, entropy_cap = entropy_cap, dma = dma,
                    key_off = 32u32, pt_off = 320u32, pt_len = 32u32, out_off = 640u32, scratch_off = 4096u32)
                if (s_curr_st != ce.LegalOk()) or (s_curr_len != 60u32) then
                    ret (false, s_curr_st, 0u16, 0u16, 0u16, 0u32)
                end

                // Seal an object in epoch `e+1` using its own independent key at offset 64!
                let k_next_st = ce.DrawIndependentEpochKeyDma(entropy_cap = entropy_cap, key_dma = dma, key_off = 64u32)
                if k_next_st != ce.LegalOk() then
                    ret (false, k_next_st, 0u16, 0u16, 0u16, 0u32)
                end
                let (s_next_st, s_next_len) = ce.SealEpochObject(
                    crypto_cap = crypto_cap, entropy_cap = entropy_cap, dma = dma,
                    key_off = 64u32, pt_off = 384u32, pt_len = 32u32, out_off = 768u32, scratch_off = 4096u32,
                    principal_id_lo = principal_lo, domain_id_lo = domain_lo, epoch_id = ep_next, key_gen = 1u32)
                if (s_next_st != ce.LegalOk()) or (s_next_len != 60u32) then
                    ret (false, s_next_st, 0u16, 0u16, 0u16, 0u32)
                end

                // 2. Valid decrypt of epoch `e` object using StorageEpochKey(e) MUST succeed!
                let (open_curr_st, open_curr_len) = ce.OpenEpochObject(
                    crypto_cap = crypto_cap, dma = dma,
                    key_off = 32u32, sealed_off = 640u32, sealed_len = 60u32,
                    pt_out_off = 1024u32, scratch_off = 4096u32,
                    expected_principal_id_lo = principal_lo, expected_domain_id_lo = domain_lo,
                    expected_epoch_id = ep_curr, expected_key_gen = 1u32)
                if (open_curr_st != ce.LegalOk()) or (open_curr_len != 32u32) then
                    ret (false, open_curr_st, 0u16, 0u16, 0u16, 0u32)
                end

                // 3. NEGATIVE CONTROL: Holding StorageEpochKey(e) MUST FAIL AEAD on epoch (e-1) object!
                //    (Strict SWI barriers sequence each CryptoEdgeActor DMA call sharing scratch_off = 4096!)
                let (fail_prev_a, _) = ce.OpenEpochObject(
                    crypto_cap = crypto_cap, dma = dma,
                    key_off = 32u32, sealed_off = 512u32, sealed_len = 60u32,
                    pt_out_off = 1152u32, scratch_off = 4096u32,
                    expected_principal_id_lo = principal_lo, expected_domain_id_lo = domain_lo,
                    expected_epoch_id = ep_prev, expected_key_gen = 1u32)
                if fail_prev_a != ce.ErrLegalCryptoFailed() then
                    ret (false, fail_prev_a, 0u16, 0u16, 0u16, st.ActiveKeyGen())
                end
                let (fail_prev_b, _) = ce.OpenEpochObject(
                    crypto_cap = crypto_cap, dma = dma,
                    key_off = 32u32, sealed_off = 512u32, sealed_len = 60u32,
                    pt_out_off = 1152u32, scratch_off = 4096u32,
                    expected_principal_id_lo = principal_lo, expected_domain_id_lo = domain_lo,
                    expected_epoch_id = ep_curr, expected_key_gen = 1u32)
                if fail_prev_b != ce.ErrLegalCryptoFailed() then
                    ret (false, fail_prev_b, 0u16, 0u16, 0u16, st.ActiveKeyGen())
                end

                // 4. NEGATIVE CONTROL: Holding StorageEpochKey(e) MUST FAIL AEAD on epoch (e+1) object!
                let (fail_next_a, _) = ce.OpenEpochObject(
                    crypto_cap = crypto_cap, dma = dma,
                    key_off = 32u32, sealed_off = 768u32, sealed_len = 60u32,
                    pt_out_off = 1280u32, scratch_off = 4096u32,
                    expected_principal_id_lo = principal_lo, expected_domain_id_lo = domain_lo,
                    expected_epoch_id = ep_next, expected_key_gen = 1u32)
                if fail_next_a != ce.ErrLegalCryptoFailed() then
                    ret (false, fail_prev_a, fail_next_a, 0u16, 0u16, st.ActiveKeyGen())
                end
                let (fail_next_b, _) = ce.OpenEpochObject(
                    crypto_cap = crypto_cap, dma = dma,
                    key_off = 32u32, sealed_off = 768u32, sealed_len = 60u32,
                    pt_out_off = 1280u32, scratch_off = 4096u32,
                    expected_principal_id_lo = principal_lo, expected_domain_id_lo = domain_lo,
                    expected_epoch_id = ep_curr, expected_key_gen = 1u32)
                if fail_next_b != ce.ErrLegalCryptoFailed() then
                    ret (false, fail_prev_a, fail_next_b, 0u16, 0u16, st.ActiveKeyGen())
                end

                // 5. NEGATIVE CONTROL: Same key_curr + wrong domain_id in AAD MUST FAIL AEAD!
                let (fail_wrong_dom, _) = ce.OpenEpochObject(
                    crypto_cap = crypto_cap, dma = dma,
                    key_off = 32u32, sealed_off = 640u32, sealed_len = 60u32,
                    pt_out_off = 1280u32, scratch_off = 4096u32,
                    expected_principal_id_lo = principal_lo, expected_domain_id_lo = domain_lo + 1u64,
                    expected_epoch_id = ep_curr, expected_key_gen = 1u32)
                if fail_wrong_dom != ce.ErrLegalCryptoFailed() then
                    ret (false, fail_prev_a, fail_next_a, fail_wrong_dom, 0u16, st.ActiveKeyGen())
                end

                // 6. ForcePostExpiryEpochRotation: rejects before expiry, rotates & bumps key_gen after expiry!
                let warrant_not_after = 5_000_000_000u64
                let rot_early = st.ForcePostExpiryEpochRotation(
                    entropy_cap = entropy_cap, key_dma = dma, key_off = 32u32,
                    warrant_not_after_ticks = warrant_not_after, now_ticks = warrant_not_after, new_epoch_id = ep_curr)
                if rot_early != ce.ErrLegalWindowInvalidOrExpired() then
                    ret (false, rot_early, 0u16, 0u16, 0u16, st.ActiveKeyGen())
                end
                let rot_post = st.ForcePostExpiryEpochRotation(
                    entropy_cap = entropy_cap, key_dma = dma, key_off = 32u32,
                    warrant_not_after_ticks = warrant_not_after, now_ticks = warrant_not_after + 1u64, new_epoch_id = ep_curr)
                if rot_post != ce.LegalOk() then
                    ret (false, rot_early, rot_post, 0u16, 0u16, st.ActiveKeyGen())
                end

                // Seal a post-expiry write under the rotated key (epoch e, gen 2)!
                let (s_post_st, s_post_len) = st.SealActiveEpochObject(
                    crypto_cap = crypto_cap, entropy_cap = entropy_cap, dma = dma,
                    key_off = 32u32, pt_off = 448u32, pt_len = 32u32, out_off = 896u32, scratch_off = 4096u32)
                if (s_post_st != ce.LegalOk()) or (s_post_len != 60u32) then
                    ret (false, s_post_st, 0u16, 0u16, 0u16, st.ActiveKeyGen())
                end

                // 7. NEGATIVE CONTROL: Saved expired key (offset 96) MUST FAIL to decrypt post-expiry write!
                let (fail_exp_g1, _) = ce.OpenEpochObject(
                    crypto_cap = crypto_cap, dma = dma,
                    key_off = 96u32, sealed_off = 896u32, sealed_len = 60u32,
                    pt_out_off = 1408u32, scratch_off = 4096u32,
                    expected_principal_id_lo = principal_lo, expected_domain_id_lo = domain_lo,
                    expected_epoch_id = ep_curr, expected_key_gen = 1u32)
                if fail_exp_g1 != ce.ErrLegalCryptoFailed() then
                    ret (false, fail_prev_a, fail_next_a, fail_exp_g1, 0u16, st.ActiveKeyGen())
                end
                let (fail_exp_g2, _) = ce.OpenEpochObject(
                    crypto_cap = crypto_cap, dma = dma,
                    key_off = 96u32, sealed_off = 896u32, sealed_len = 60u32,
                    pt_out_off = 1408u32, scratch_off = 4096u32,
                    expected_principal_id_lo = principal_lo, expected_domain_id_lo = domain_lo,
                    expected_epoch_id = ep_curr, expected_key_gen = 2u32)
                if fail_exp_g2 != ce.ErrLegalCryptoFailed() then
                    ret (false, fail_prev_a, fail_next_a, fail_exp_g2, 0u16, st.ActiveKeyGen())
                end

                // 8. Live rotated key (offset 32, gen 2) decrypts post-expiry write cleanly!
                let (open_post_st, open_post_len) = st.OpenActiveEpochObject(
                    crypto_cap = crypto_cap, dma = dma,
                    key_off = 32u32, sealed_off = 896u32, sealed_len = 60u32,
                    pt_out_off = 1536u32, scratch_off = 4096u32)
                if (open_post_st != ce.LegalOk()) or (open_post_len != 32u32) then
                    ret (false, fail_prev_a, fail_next_a, fail_exp_g2, open_post_st, st.ActiveKeyGen())
                end

                ret (true, fail_prev_a, fail_next_a, fail_exp_g2, open_post_st, st.ActiveKeyGen())
            end

            func Main yields bool ret true end
            """;

        var linked = NativeIdentityCatalog.CompileAndLinkWithIdentity(
            driver,
            driverNamespace: "r905_epoch_driver",
            extraRootTemplates: ["Main", "RunEpochIsolationSuite"]);
        var container = linked.Container!;
        Assert.True(IsaValidator.Validate(container, new ValidationOptions(VerifyContentHashes: true, AllowPrivilegedCapConstruction: false)).IsSuccess);

        var cfg = SimulatorConfig.FromProfile(ChipProfileKind.DesktopNative, maxSteps: 10_000_000, enableSpilling: false);
        var sim = new ChipSimulator(container, cfg);
        var bus = new PeripheralBus(sim);

        var entropy = new EntropyEdgeActor(bus.Directory.AllocatePeripheralActorId(), bus.Buffers);
        var crypto = new CryptoEdgeActor(bus.Directory.AllocatePeripheralActorId(), bus.Buffers, secureRandom: CreateEphemeralRng());
        var eDesc = bus.AttachPeripheral(entropy);
        var cDesc = bus.AttachPeripheral(crypto);
        Assert.True(bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, eDesc.DeviceId).Succeeded);
        Assert.True(bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, cDesc.DeviceId).Succeeded);

        Assert.True(bus.Buffers.TryAllocate(0, 8192, CapPermissions.Read | CapPermissions.Write, 65536, out var dmaBuf, out _));

        var ptPrev = Encoding.ASCII.GetBytes("EPOCH-MINUS-1-SECRET-OBJECT-0001");
        var ptCurr = Encoding.ASCII.GetBytes("EPOCH-CURRENT-WARRANT-SCOPE-0002");
        var ptNext = Encoding.ASCII.GetBytes("EPOCH-PLUS-1-FUTURE-OBJECT--0003");
        var ptPost = Encoding.ASCII.GetBytes("POST-EXPIRY-ROTATED-WRITE---0004");
        Assert.Equal(32, ptPrev.Length);
        Assert.Equal(32, ptCurr.Length);
        Assert.Equal(32, ptNext.Length);
        Assert.Equal(32, ptPost.Length);

        Assert.True(bus.Buffers.TryWriteComputeBytes(dmaBuf, 256, ptPrev, out _));
        Assert.True(bus.Buffers.TryWriteComputeBytes(dmaBuf, 320, ptCurr, out _));
        Assert.True(bus.Buffers.TryWriteComputeBytes(dmaBuf, 384, ptNext, out _));
        Assert.True(bus.Buffers.TryWriteComputeBytes(dmaBuf, 448, ptPost, out _));

        var tile0 = sim.GetTile(0);
        var entCap = sim.CreateBootCapability(0, entropy.ActorId, CapPermissions.All);
        var cryCap = sim.CreateBootCapability(0, crypto.ActorId, CapPermissions.All);
        var bufCap = sim.CreateBufferCapability(0, dmaBuf.BufferId, dmaBuf.Generation, CapPermissions.Read | CapPermissions.Write);
        var args = PackTuple(tile0, [entCap, cryCap, bufCap, tile0.AllocateImmU32Node(dmaBuf.BufferId), tile0.AllocateImmU32Node(dmaBuf.Generation)]);
        tile0.LoadTemplateWithRoots(FindTemplate(container, "RunEpochIsolationSuite"), [PortValue.FromSlot(args, PortSlot.Principal), PortValue.FromRoot(0)]);

        var res = sim.RunParallel(maxSteps: 10_000_000, epochBatchSize: 128);
        Assert.True(res.ReachedNormalForm, $"RunEpochIsolationSuite did not reach normal form (interactions={res.TotalInteractions}).");

        var outVal = sim.ReadRootValue(0);
        var allOk = outVal.Left!.AsBool();
        var failPrev = outVal.Right!.Left!.AsU16();
        var failNext = outVal.Right.Right!.Left!.AsU16();
        var failExp = outVal.Right.Right.Right!.Left!.AsU16();
        var openPost = outVal.Right.Right.Right.Right!.Left!.AsU16();
        var activeGen = outVal.Right.Right.Right.Right.Right!.AsU32();

        Assert.True(allOk, $"Epoch isolation failed: failPrev=0x{failPrev:X4}, failNext=0x{failNext:X4}, failExp=0x{failExp:X4}, openPost=0x{openPost:X4}, gen={activeGen}");
        Assert.Equal(ErrLegalCryptoFailed, failPrev);
        Assert.Equal(ErrLegalCryptoFailed, failNext);
        Assert.Equal(ErrLegalCryptoFailed, failExp);
        Assert.Equal(LegalOk, openPost);
        Assert.Equal(2u, activeGen);

        // Verify live hardware peripherals were genuinely exercised!
        Assert.True(entropy.TotalBytesGenerated >= (4 * 32) + (4 * 12)); // 4 independent keys + 4 nonces!
        Assert.True(crypto.TotalOperations >= 13UL); // 4 seals + 9 opens (2 ok + 7 negative controls)!

        // Verify decrypted plaintexts match verbatim and failed output buffers + scratch were wiped to zero!
        var decCurr = new byte[32];
        var decPost = new byte[32];
        var failBufPrev = new byte[32];
        var failBufNext = new byte[32];
        var failBufPost = new byte[32];
        var scratchArea = new byte[1536];
        var keyPrev = new byte[32];
        var keyRotated = new byte[32];
        var keyNext = new byte[32];
        var keyExpired = new byte[32];

        Assert.True(bus.Buffers.TryReadComputeBytes(dmaBuf, 0, keyPrev, out _));
        Assert.True(bus.Buffers.TryReadComputeBytes(dmaBuf, 32, keyRotated, out _));
        Assert.True(bus.Buffers.TryReadComputeBytes(dmaBuf, 64, keyNext, out _));
        Assert.True(bus.Buffers.TryReadComputeBytes(dmaBuf, 96, keyExpired, out _));
        Assert.True(bus.Buffers.TryReadComputeBytes(dmaBuf, 1024, decCurr, out _));
        Assert.True(bus.Buffers.TryReadComputeBytes(dmaBuf, 1152, failBufPrev, out _));
        Assert.True(bus.Buffers.TryReadComputeBytes(dmaBuf, 1280, failBufNext, out _));
        Assert.True(bus.Buffers.TryReadComputeBytes(dmaBuf, 1408, failBufPost, out _));
        Assert.True(bus.Buffers.TryReadComputeBytes(dmaBuf, 1536, decPost, out _));
        Assert.True(bus.Buffers.TryReadComputeBytes(dmaBuf, 4096, scratchArea, out _));

        // All 4 epoch/rotated keys MUST be pairwise distinct!
        Assert.NotEqual(keyPrev, keyExpired);
        Assert.NotEqual(keyExpired, keyNext);
        Assert.NotEqual(keyPrev, keyNext);
        Assert.NotEqual(keyExpired, keyRotated);

        Assert.Equal(ptCurr, decCurr);
        Assert.Equal(ptPost, decPost);
        Assert.All(failBufPrev, static b => Assert.Equal((byte)0, b));
        Assert.All(failBufNext, static b => Assert.Equal((byte)0, b));
        Assert.All(failBufPost, static b => Assert.Equal((byte)0, b));
        Assert.All(scratchArea, static b => Assert.Equal((byte)0, b));

        // Independent .NET ChaCha20-Poly1305 cross-check verifying exact 50-byte AAD wire format:
        //   "HERMJOLL-EPOCH-OBJ-V1\0" (22B) || principal_id_lo (8B) || domain_id_lo (8B) || epoch_id (8B) || key_gen (4B)!
        var sealedCurr = new byte[60];
        Assert.True(bus.Buffers.TryReadComputeBytes(dmaBuf, 640, sealedCurr, out _));
        var expectedAad = new byte[50];
        Encoding.ASCII.GetBytes("HERMJOLL-EPOCH-OBJ-V1\0").CopyTo(expectedAad, 0);
        BinaryPrimitives.WriteUInt64LittleEndian(expectedAad.AsSpan(22, 8), 0x1111_2222_3333_4444UL);
        BinaryPrimitives.WriteUInt64LittleEndian(expectedAad.AsSpan(30, 8), 0xAAAA_BBBB_CCCC_DDDDUL);
        BinaryPrimitives.WriteUInt64LittleEndian(expectedAad.AsSpan(38, 8), (2_461_026UL / 7UL) + 1UL);
        BinaryPrimitives.WriteUInt32LittleEndian(expectedAad.AsSpan(46, 4), 1u);
        var hostDecrypted = new byte[32];
        using (var chacha = new ChaCha20Poly1305(keyExpired))
        {
            chacha.Decrypt(
                sealedCurr.AsSpan(0, 12),
                sealedCurr.AsSpan(12, 32),
                sealedCurr.AsSpan(44, 16),
                hostDecrypted,
                expectedAad);
        }

        Assert.Equal(ptCurr, hostDecrypted);
    }

    [Fact]
    public void AuditRegressions_MaxKeyGenSaturation_And_FailedRotationClearsKeyLoaded_On_8x8_Chip()
    {
        const string driver = """
            import id/hw_bridge as hw
            import id/compliance_epoch as ce

            func RunAuditRegressions
                entropy_cap : u64
                buf_cap : u64
                buf_id : u32
                buf_gen : u32
            yields (bool, u16, u16, bool)
                let dma = hw.MakeDmaBuf(
                    cap_handle = buf_cap,
                    buffer_id = buf_id,
                    generation = buf_gen,
                    byte_length = 1024u32,
                    permissions = 24u16,
                    owner_actor_id = 0u32)
                // Wire descriptor lacking Write permission (8 = Read only): FillZero on compute-side RW cap
                // wipes the prior key, then EntropyEdgeActor DMA transfer rejects Write -> PermissionDenied!
                let dma_ro_desc = hw.MakeDmaBuf(
                    cap_handle = buf_cap,
                    buffer_id = buf_id,
                    generation = buf_gen,
                    byte_length = 1024u32,
                    permissions = 8u16,
                    owner_actor_id = 0u32)

                // Verify disjoint LegalError codes (0x850A, 0x850B, 0x850C)!
                let ok_codes = ((ce.ErrLegalTableFull() == 0x850Au16) and (ce.ErrLegalCryptoFailed() == 0x850Bu16)) and (ce.ErrLegalInvalidArgument() == 0x850Cu16)

                // 1. Audit #1: Rotating to generation = u32.MaxValue (0xFFFF_FFFF) and then calling
                //    ForcePostExpiryEpochRotation MUST return ErrLegalWindowInvalidOrExpired (0x8504) cleanly without UAddChecked trap!
                let st = ce.NewStorageEpochKeyState(
                    principal_id_lo = 0x1234u64,
                    domain_id_lo = 0x5678u64,
                    epoch_len_days = 7u32)
                let r_max = st.RotateStorageEpochKey(
                    entropy_cap = entropy_cap, key_dma = dma, key_off = 0u32,
                    epoch_id = 100u64, generation = 0xFFFF_FFFFu32)
                if r_max != ce.LegalOk() then
                    ret (false, r_max, 0u16, st.IsKeyLoaded())
                end
                let rot_sat = st.ForcePostExpiryEpochRotation(
                    entropy_cap = entropy_cap, key_dma = dma, key_off = 0u32,
                    warrant_not_after_ticks = 500u64, now_ticks = 501u64, new_epoch_id = 101u64)

                // 2. Audit #6: When EntropyEdgeActor fails mid-rotation after wiping the key slot,
                //    key_loaded MUST transition to false so state never claims a wiped all-zero key is still loaded!
                let st2 = ce.NewStorageEpochKeyState(
                    principal_id_lo = 0x1234u64,
                    domain_id_lo = 0x5678u64,
                    epoch_len_days = 7u32)
                let r_ok = st2.RotateStorageEpochKey(
                    entropy_cap = entropy_cap, key_dma = dma, key_off = 32u32,
                    epoch_id = 100u64, generation = 1u32)
                if (r_ok != ce.LegalOk()) or (not st2.IsKeyLoaded()) then
                    ret (false, rot_sat, r_ok, st2.IsKeyLoaded())
                end
                let r_fail = st2.ForcePostExpiryEpochRotation(
                    entropy_cap = entropy_cap, key_dma = dma_ro_desc, key_off = 32u32,
                    warrant_not_after_ticks = 500u64, now_ticks = 501u64, new_epoch_id = 101u64)
                let loaded_after_fail = st2.IsKeyLoaded()

                let all_ok = ((ok_codes and (rot_sat == ce.ErrLegalWindowInvalidOrExpired())) and (r_fail == ce.ErrLegalCryptoFailed())) and (not loaded_after_fail)
                ret (all_ok, rot_sat, r_fail, loaded_after_fail)
            end

            func Main yields bool ret true end
            """;

        var linked = NativeIdentityCatalog.CompileAndLinkWithIdentity(
            driver,
            driverNamespace: "r905_audit_reg_driver",
            extraRootTemplates: ["Main", "RunAuditRegressions"]);
        var container = linked.Container!;
        Assert.True(IsaValidator.Validate(container, new ValidationOptions(VerifyContentHashes: true, AllowPrivilegedCapConstruction: false)).IsSuccess);

        var cfg = SimulatorConfig.FromProfile(ChipProfileKind.DesktopNative, maxSteps: 5_000_000, enableSpilling: false);
        var sim = new ChipSimulator(container, cfg);
        var bus = new PeripheralBus(sim);
        var entropy = new EntropyEdgeActor(bus.Directory.AllocatePeripheralActorId(), bus.Buffers);
        var eDesc = bus.AttachPeripheral(entropy);
        Assert.True(bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, eDesc.DeviceId).Succeeded);
        Assert.True(bus.Buffers.TryAllocate(0, 1024, CapPermissions.Read | CapPermissions.Write, 65536, out var dmaBuf, out _));

        var tile0 = sim.GetTile(0);
        var entCap = sim.CreateBootCapability(0, entropy.ActorId, CapPermissions.Send | CapPermissions.Read);
        var bufCap = sim.CreateBufferCapability(0, dmaBuf.BufferId, dmaBuf.Generation, CapPermissions.Read | CapPermissions.Write);
        var args = PackTuple(tile0, [entCap, bufCap, tile0.AllocateImmU32Node(dmaBuf.BufferId), tile0.AllocateImmU32Node(dmaBuf.Generation)]);
        tile0.LoadTemplateWithRoots(FindTemplate(container, "RunAuditRegressions"), [PortValue.FromSlot(args, PortSlot.Principal), PortValue.FromRoot(0)]);

        var res = sim.RunParallel(maxSteps: 5_000_000, epochBatchSize: 128);
        Assert.True(res.ReachedNormalForm, "RunAuditRegressions did not reach normal form.");

        var v = sim.ReadRootValue(0);
        var rotSat = v.Right!.Left!.AsU16();
        var rFail = v.Right.Right!.Left!.AsU16();
        var loadedAfterFail = v.Right.Right.Right!.AsBool();
        Assert.True(v.Left!.AsBool(), $"AuditRegressions failed: rotSat=0x{rotSat:X4}, rFail=0x{rFail:X4}, loadedAfterFail={loadedAfterFail}");
        Assert.Equal((ushort)0x8504, rotSat);
        Assert.Equal(ErrLegalCryptoFailed, rFail);
        Assert.False(loadedAfterFail);

        // Verify key slot at offset 32 was wiped to all zeros on failed rotation!
        var wipedSlot = new byte[32];
        Assert.True(bus.Buffers.TryReadComputeBytes(dmaBuf, 32, wipedSlot, out _));
        Assert.All(wipedSlot, static b => Assert.Equal((byte)0, b));
    }
}
