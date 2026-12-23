using Hermjoll.Native.Persistence;
using Laeradr.Isa.Validator;
using Laeradr.Simulator;
using Laeradr.Simulator.Scaled;
using Laeradr.Simulator.Tile;
using Verdandi.Frontend;
using Verdandi.Interpreter;
using Verdandi.Interpreter.Eval;
using Verdandi.Interpreter.Ir;
using Verdandi.Stdlib;
using Xunit;

namespace Hermjoll.Native.NetPersist.Tests;

/// <summary>
/// Zero-mock on-chip &amp; differential tests for <c>R9-04</c> trust-scoped <c>PinAdmissionPolicy</c>
/// (<c>persist/pin_policy</c>) and unconditional zero-penalty local <c>UnpinAndEvict</c>
/// (<c>persist/pin_policy</c> + <c>persist/s3fifo_cache</c>).
/// </summary>
public sealed class R904PinAdmissionTests
{
    private static SimValue RunPersistenceDriverOnChip(
        string driverSource,
        string driverNamespace = "r904_pin_driver",
        ulong maxSteps = 10_000_000)
    {
        var linked = NativePersistenceCatalog.CompileAndLinkWithPersistence(driverSource, driverNamespace);
        var container = linked.Container!;

        var val = IsaValidator.Validate(container, new ValidationOptions(VerifyContentHashes: true, AllowPrivilegedCapConstruction: false));
        Assert.True(val.IsSuccess, string.Join("; ", val.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));

        var cfg = SimulatorConfig.FromProfile(ChipProfileKind.DesktopNative, maxSteps: maxSteps, enableSpilling: false);
        var sim = new ChipSimulator(container, cfg);
        sim.LoadEntry();
        var simRes = sim.RunParallel(maxSteps: (long)maxSteps, epochBatchSize: 128);
        Assert.True(simRes.ReachedNormalForm, $"ChipSimulator did not reach normal form (interactions={simRes.TotalInteractions}).");
        var entryTpl = container.Templates[(int)container.EntryTemplateIndex!.Value];
        var outVal = entryTpl.RootPortCount >= 2 ? sim.ReadRootValue(1) : simRes.NormalForm;
        Assert.NotEqual(SimValueKind.Err, outVal.Kind);
        return outVal;
    }

    private static VerdandiValue RunPersistenceDriverOnInterpreter(
        string driverSource,
        string driverNamespace = "r904_pin_driver")
    {
        var nsSources = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [VerdandiStdlibCatalog.BytesNamespace] = VerdandiStdlibCatalog.BytesSource,
            [VerdandiStdlibCatalog.CodecNamespace] = VerdandiStdlibCatalog.CodecSource,
            [VerdandiStdlibCatalog.CollectionsNamespace] = VerdandiStdlibCatalog.CollectionsSource,
            [VerdandiStdlibCatalog.MathNamespace] = VerdandiStdlibCatalog.MathSource,
            [VerdandiStdlibCatalog.IoNamespace] = VerdandiStdlibCatalog.IoSource,
            [NativePersistenceCatalog.HjobStoreNamespace] = NativePersistenceCatalog.HjobStoreSource,
            [NativePersistenceCatalog.S3FifoCacheNamespace] = NativePersistenceCatalog.S3FifoCacheSource,
            [NativePersistenceCatalog.CheckpointNamespace] = NativePersistenceCatalog.CheckpointSource,
            [NativePersistenceCatalog.PinPolicyNamespace] = NativePersistenceCatalog.PinPolicySource,
            [driverNamespace] = driverSource,
        };
        var allowExtern = new HashSet<string>(StringComparer.Ordinal) { VerdandiStdlibCatalog.IoNamespace };
        var fe = FrontendPipeline.CompileMultiNamespace(nsSources, driverNamespace, new FrontendOptions(driverNamespace, ComputeHashes: false), allowExtern);
        Assert.False(fe.HasErrors, string.Join("; ", fe.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));
        var ir = IrLowerer.Lower(fe);
        var eval = VerdandiEvaluator.Evaluate(ir, "Main", options: new InterpreterOptions(MaxSteps: 10_000_000));
        Assert.True(eval.Succeeded, eval.RuntimeError ?? eval.UnhandledEffect?.ToCanonicalString() ?? "Interpreter failed");
        return eval.Value!;
    }

    [Fact]
    public void PinPolicyModule_IsRegisteredUnprivileged_WithZeroCSharpLogic()
    {
        var pinMod = Assert.Single(
            NativePersistenceCatalog.PersistenceModules,
            static m => m.NamespaceName == NativePersistenceCatalog.PinPolicyNamespace);
        Assert.False(pinMod.AllowExternLasm);
    }

    [Fact]
    public void PinAdmissionGate_DefaultContactsAndDomainsOnly_TrustAdmission_And_AdminFailClosed_On_8x8_Chip()
    {
        const string driver = """
            import persist/pin_policy as pp

            func Main yields bool
                let gate = pp.NewPinAdmissionGate(self_domain_id = 10u32, max_pinned_bytes = 10_000u64)

                // 1. Normative default MUST be PinPolicyContactsAndDomainsOnly (1u8).
                let ok_def = (gate.GetPolicy() == pp.PinPolicyContactsAndDomainsOnly()) and (gate.GetPolicy() == 1u8)

                // 2. Anonymous stranger (domain 999) MUST be rejected fail-closed!
                let st_stranger = gate.AdmitRemotePinManifest(
                    manifest_id = 1u64, counterparty_domain_id = 999u32,
                    byte_size = 1024u64, object_count = 4u32, expiry_ticks = 5000u64, now_ticks = 100u64)
                let ok_stranger_blocked = (st_stranger == pp.ErrPinUntrustedPeer()) and ((not gate.IsCounterpartyTrusted(domain_id = 999u32)) and (gate.GetTotalPinnedBytes() == 0u64))

                // 3. Own Domain (10), introduced Contact (20), and joined Domain (30) MUST be admitted!
                let st_self = gate.AdmitRemotePinManifest(
                    manifest_id = 10u64, counterparty_domain_id = 10u32,
                    byte_size = 1000u64, object_count = 2u32, expiry_ticks = 5000u64, now_ticks = 100u64)

                let add_c = gate.AddTrustedContact(domain_id = 20u32)
                let st_contact = gate.AdmitRemotePinManifest(
                    manifest_id = 20u64, counterparty_domain_id = 20u32,
                    byte_size = 2000u64, object_count = 5u32, expiry_ticks = 5000u64, now_ticks = 100u64)

                let add_d = gate.AddJoinedDomain(domain_id = 30u32)
                let st_joined = gate.AdmitRemotePinManifest(
                    manifest_id = 30u64, counterparty_domain_id = 30u32,
                    byte_size = 3000u64, object_count = 8u32, expiry_ticks = 5000u64, now_ticks = 100u64)

                let ok_trusted = (((((st_self == pp.PinOk()) and (add_c == pp.PinOk())) and ((st_contact == pp.PinOk()) and (add_d == pp.PinOk()))) and ((st_joined == pp.PinOk()) and (gate.GetTotalPinnedBytes() == 6000u64))) and ((gate.IsCounterpartyTrusted(domain_id = 10u32) and gate.IsCounterpartyTrusted(domain_id = 20u32)) and gate.IsCounterpartyTrusted(domain_id = 30u32)))

                // Removing a Contact revokes future admission immediately!
                let rem_c = gate.RemoveTrustedContact(domain_id = 20u32)
                let st_after_rem = gate.AdmitRemotePinManifest(
                    manifest_id = 21u64, counterparty_domain_id = 20u32,
                    byte_size = 500u64, object_count = 1u32, expiry_ticks = 5000u64, now_ticks = 100u64)
                let ok_rem = ((rem_c == pp.PinOk()) and (not gate.IsCounterpartyTrusted(domain_id = 20u32))) and (st_after_rem == pp.ErrPinUntrustedPeer())

                // 4. SelfDomainOnly (0u8) blocks even joined Domain (30), while still allowing own Domain (10).
                let st_set_self = gate.SetPolicy(new_policy = pp.PinPolicySelfDomainOnly(), has_machine_admin_cap = false)
                let st_joined_blocked = gate.AdmitRemotePinManifest(
                    manifest_id = 31u64, counterparty_domain_id = 30u32,
                    byte_size = 500u64, object_count = 1u32, expiry_ticks = 5000u64, now_ticks = 100u64)
                let st_self2 = gate.AdmitRemotePinManifest(
                    manifest_id = 11u64, counterparty_domain_id = 10u32,
                    byte_size = 500u64, object_count = 1u32, expiry_ticks = 5000u64, now_ticks = 100u64)
                let ok_self_only = ((st_set_self == pp.PinOk()) and (st_joined_blocked == pp.ErrPinUntrustedPeer())) and (st_self2 == pp.PinOk())

                // 5. Setting OpenPublicCache WITHOUT MachineAdmin cap MUST fail closed with ErrPinAdminRequired!
                let st_no_admin = gate.SetPolicy(new_policy = pp.PinPolicyOpenPublicCache(), has_machine_admin_cap = false)
                let still_self_only = gate.GetPolicy() == pp.PinPolicySelfDomainOnly()

                // 6. Explicit MachineAdmin opt-in enables OpenPublicCache -> stranger allowed up to remaining 3500 B quota!
                let st_admin_ok = gate.SetPolicy(new_policy = pp.PinPolicyOpenPublicCache(), has_machine_admin_cap = true)
                let st_pub_ok = gate.AdmitRemotePinManifest(
                    manifest_id = 99u64, counterparty_domain_id = 999u32,
                    byte_size = 3500u64, object_count = 3u32, expiry_ticks = 5000u64, now_ticks = 100u64)
                // 1 byte over 10_000 quota -> ErrPinQuotaExceeded!
                let st_pub_over = gate.AdmitRemotePinManifest(
                    manifest_id = 100u64, counterparty_domain_id = 999u32,
                    byte_size = 1u64, object_count = 1u32, expiry_ticks = 5000u64, now_ticks = 100u64)

                let ok_open = ((((st_no_admin == pp.ErrPinAdminRequired()) and still_self_only) and (st_admin_ok == pp.PinOk())) and ((st_pub_ok == pp.PinOk()) and (st_pub_over == pp.ErrPinQuotaExceeded()))) and (gate.GetTotalPinnedBytes() == 10_000u64)

                ret ((ok_def and ok_stranger_blocked) and (ok_trusted and ok_rem)) and (ok_self_only and ok_open)
            end
            """;

        var interpVal = RunPersistenceDriverOnInterpreter(driver, "pin_policy_test");
        Assert.True(Assert.IsType<BoolValue>(interpVal).Value);

        var chipVal = RunPersistenceDriverOnChip(driver, "pin_policy_test");
        Assert.True(chipVal.AsBool());
    }

    [Fact]
    public void PinAdmissionGate_Validation_Duplicate_Expiry_Overflow_ZeroPenaltyUnpinEvict_And_S3FifoEvict_On_8x8_Chip()
    {
        const string driver = """
            import persist/pin_policy as pp
            import persist/s3fifo_cache as s3

            func Main yields bool
                let gate = pp.NewPinAdmissionGate(self_domain_id = 10u32, max_pinned_bytes = 100_000u64)
                let _ = gate.AddTrustedContact(domain_id = 20u32)

                // 1. Invalid / zero / expired / overflow manifests MUST all fail closed!
                let st_z_id = gate.AdmitRemotePinManifest(manifest_id = 0u64, counterparty_domain_id = 20u32, byte_size = 100u64, object_count = 1u32, expiry_ticks = 500u64, now_ticks = 100u64)
                let st_z_dom = gate.AdmitRemotePinManifest(manifest_id = 1u64, counterparty_domain_id = 0u32, byte_size = 100u64, object_count = 1u32, expiry_ticks = 500u64, now_ticks = 100u64)
                let st_z_sz = gate.AdmitRemotePinManifest(manifest_id = 1u64, counterparty_domain_id = 20u32, byte_size = 0u64, object_count = 1u32, expiry_ticks = 500u64, now_ticks = 100u64)
                let st_z_obj = gate.AdmitRemotePinManifest(manifest_id = 1u64, counterparty_domain_id = 20u32, byte_size = 100u64, object_count = 0u32, expiry_ticks = 500u64, now_ticks = 100u64)
                let st_exp = gate.AdmitRemotePinManifest(manifest_id = 1u64, counterparty_domain_id = 20u32, byte_size = 100u64, object_count = 1u32, expiry_ticks = 100u64, now_ticks = 100u64)
                let st_ovf = gate.AdmitRemotePinManifest(manifest_id = 1u64, counterparty_domain_id = 20u32, byte_size = 18_446_744_073_709_551_615u64, object_count = 1u32, expiry_ticks = 500u64, now_ticks = 100u64)

                let ok_invalid = ((((st_z_id == pp.ErrPinInvalidManifest()) and (st_z_dom == pp.ErrPinInvalidManifest())) and ((st_z_sz == pp.ErrPinInvalidManifest()) and (st_z_obj == pp.ErrPinInvalidManifest()))) and ((st_exp == pp.ErrPinInvalidManifest()) and (st_ovf == pp.ErrPinQuotaExceeded())))

                // 2. Admit 2 manifests for Contact 20, reject duplicate manifest_id, check per-Domain aggregation!
                let st_a = gate.AdmitRemotePinManifest(manifest_id = 501u64, counterparty_domain_id = 20u32, byte_size = 40_000u64, object_count = 10u32, expiry_ticks = 1000u64, now_ticks = 100u64)
                let st_dup = gate.AdmitRemotePinManifest(manifest_id = 501u64, counterparty_domain_id = 20u32, byte_size = 1000u64, object_count = 1u32, expiry_ticks = 1000u64, now_ticks = 100u64)
                let st_b = gate.AdmitRemotePinManifest(manifest_id = 502u64, counterparty_domain_id = 20u32, byte_size = 30_000u64, object_count = 6u32, expiry_ticks = 200u64, now_ticks = 100u64)
                let ok_dup_agg = (((st_a == pp.PinOk()) and (st_dup == pp.ErrPinDuplicateManifest())) and ((st_b == pp.PinOk()) and (gate.GetPinnedBytesForDomain(domain_id = 20u32) == 70_000u64))) and (gate.GetActiveLeaseCount() == 2u32)

                // 3. Zero-penalty local UnpinAndEvict reclaims bytes & slot immediately!
                let (ev_st, ev_freed) = gate.UnpinAndEvict(manifest_id = 501u64)
                let (ev_miss, ev_miss_freed) = gate.UnpinAndEvict(manifest_id = 501u64)
                let ok_unpin = ((((ev_st == pp.PinOk()) and (ev_freed == 40_000u64)) and ((ev_miss == pp.ErrPinNotFound()) and (ev_miss_freed == 0u64))) and ((not gate.HasActiveManifest(manifest_id = 501u64)) and ((gate.GetTotalPinnedBytes() == 30_000u64) and (gate.GetActiveLeaseCount() == 1u32))))

                // 4. EvictExpiredLeases reclaims manifest 502 (expiry 200 <= now 250)!
                let (exp_cnt, exp_bytes) = gate.EvictExpiredLeases(now_ticks = 250u64)
                let ok_exp = ((exp_cnt == 1u32) and (exp_bytes == 30_000u64)) and ((gate.GetTotalPinnedBytes() == 0u64) and (gate.GetActiveLeaseCount() == 0u32))

                // 5. Fill all 32 lease slots -> 33rd fails with ErrPinTableFull -> evict 1 -> 33rd succeeds!
                var fill_ok : bool = true
                var idx : u64 = 1u64
                while idx <= 32u64 do
                    let st_f = gate.AdmitRemotePinManifest(
                        manifest_id = 1000u64 + idx, counterparty_domain_id = 20u32,
                        byte_size = 100u64, object_count = 1u32, expiry_ticks = 9000u64, now_ticks = 250u64)
                    if st_f != pp.PinOk() then
                        fill_ok = false
                    end
                    idx = idx + 1u64
                end
                let st_full = gate.AdmitRemotePinManifest(
                    manifest_id = 2000u64, counterparty_domain_id = 20u32,
                    byte_size = 100u64, object_count = 1u32, expiry_ticks = 9000u64, now_ticks = 250u64)
                let (st_ev32, _) = gate.UnpinAndEvict(manifest_id = 1001u64)
                let st_reuse = gate.AdmitRemotePinManifest(
                    manifest_id = 2000u64, counterparty_domain_id = 20u32,
                    byte_size = 100u64, object_count = 1u32, expiry_ticks = 9000u64, now_ticks = 250u64)
                let ok_cap32 = ((fill_ok and (st_full == pp.ErrPinTableFull())) and ((st_ev32 == pp.PinOk()) and (st_reuse == pp.PinOk()))) and (gate.GetActiveLeaseCount() == 32u32)

                // 6. S3FifoCache.UnpinAndEvict immediately evicts a pinned dirty T2 block with zero penalty!
                let cache = s3.NewS3FifoCache(max_total_bytes = 8192u32, max_small_bytes = 2048u32, ghost_cap = 8)
                let (ins_st, _, _) = cache.Insert(key = 777u64, byte_len = 2048u32, kind = 4u8, tier = s3.TierT2Disk(), is_pinned = true, is_dirty = true)
                let (c_ev_st, c_ev_sz) = cache.UnpinAndEvict(key = 777u64)
                let (c_ev_miss, _) = cache.UnpinAndEvict(key = 777u64)
                let ok_s3_evict = ((((ins_st == 0u16) and (c_ev_st == 0u16)) and (c_ev_sz == 2048u32)) and ((c_ev_miss == s3.ErrCacheNotFound()) and (not cache.Contains(key = 777u64)))) and ((cache.TotalBytes() == 0u32) and ((cache.pinned_bytes == 0u32) and (cache.t2_bytes == 0u32)))

                ret ((ok_invalid and ok_dup_agg) and (ok_unpin and ok_exp)) and (ok_cap32 and ok_s3_evict)
            end
            """;

        var interpVal = RunPersistenceDriverOnInterpreter(driver, "pin_evict_test");
        Assert.True(Assert.IsType<BoolValue>(interpVal).Value);

        var chipVal = RunPersistenceDriverOnChip(driver, "pin_evict_test");
        Assert.True(chipVal.AsBool());
    }

    [Fact]
    public void AuditPass1_Finding6_PinPolicyCapacityGuards_And_S3FifoMultiQueueRingCompaction_On_8x8_Chip()
    {
        const string driver = """
            import persist/pin_policy as pp
            import persist/s3fifo_cache as s3

            func Main yields bool
                // ===== PART A: PinAdmissionGate invalid policy, 17th Contact, 9th JoinedDomain, RemoveJoinedDomain =====
                let gate = pp.NewPinAdmissionGate(self_domain_id = 10u32, max_pinned_bytes = 1_000_000u64)

                // Invalid policy mode (3u8) even WITH admin cap -> ErrPinInvalidManifest and policy unchanged!
                let st_bad_pol = gate.SetPolicy(new_policy = 3u8, has_machine_admin_cap = true)
                let ok_bad_pol = (st_bad_pol == pp.ErrPinInvalidManifest()) and (gate.GetPolicy() == pp.PinPolicyContactsAndDomainsOnly())

                // Fill all 16 trusted Contact slots (101..116) + idempotent re-add -> 17th (117) returns ErrPinTableFull!
                var contacts_ok : bool = true
                var ci : u32 = 1u32
                while ci <= 16u32 do
                    if gate.AddTrustedContact(domain_id = 100u32 + ci) != pp.PinOk() then
                        contacts_ok = false
                    end
                    ci = ci + 1u32
                end
                let st_c_idem = gate.AddTrustedContact(domain_id = 101u32)
                let st_c_17th = gate.AddTrustedContact(domain_id = 117u32)
                let ok_contacts = (contacts_ok and (st_c_idem == pp.PinOk())) and (st_c_17th == pp.ErrPinTableFull())

                // Fill all 8 joined Domain slots (201..208) + idempotent re-add -> 9th (209) returns ErrPinTableFull!
                var domains_ok : bool = true
                var di : u32 = 1u32
                while di <= 8u32 do
                    if gate.AddJoinedDomain(domain_id = 200u32 + di) != pp.PinOk() then
                        domains_ok = false
                    end
                    di = di + 1u32
                end
                let st_d_idem = gate.AddJoinedDomain(domain_id = 201u32)
                let st_d_9th = gate.AddJoinedDomain(domain_id = 209u32)

                // RemoveJoinedDomain(201) succeeds, revokes trust, second remove returns ErrPinNotFound, and 209 now fits!
                let st_rem_d = gate.RemoveJoinedDomain(domain_id = 201u32)
                let d201_untrusted = not gate.IsCounterpartyTrusted(domain_id = 201u32)
                let st_rem_d2 = gate.RemoveJoinedDomain(domain_id = 201u32)
                let st_d_209_ok = gate.AddJoinedDomain(domain_id = 209u32)
                let ok_domains = ((((domains_ok and (st_d_idem == pp.PinOk())) and (st_d_9th == pp.ErrPinTableFull())) and ((st_rem_d == pp.PinOk()) and d201_untrusted)) and ((st_rem_d2 == pp.ErrPinNotFound()) and (st_d_209_ok == pp.PinOk())))

                // ===== PART B: S3FifoCache.UnpinAndEvict multi-entry Small & Main compaction, unpinned eviction, T0/T1/T3 =====
                // 1. Multi-entry Small-queue compaction preserving FIFO order (Small budget = 3072B = 3 x 1024B).
                let c_small = s3.NewS3FifoCache(max_total_bytes = 8192u32, max_small_bytes = 3072u32, ghost_cap = 8)
                let (_, q10, _) = c_small.Insert(key = 10u64, byte_len = 1024u32, kind = 1u8, tier = s3.TierT0Sram(), is_pinned = false, is_dirty = false)
                let (_, q20, _) = c_small.Insert(key = 20u64, byte_len = 1024u32, kind = 1u8, tier = s3.TierT1Ram(), is_pinned = true, is_dirty = false)
                let (_, q30, _) = c_small.Insert(key = 30u64, byte_len = 1024u32, kind = 1u8, tier = s3.TierT3Network(), is_pinned = false, is_dirty = false)
                // Evict middle pinned Small entry (key 20, T1) -> small_len drops 3 -> 2, pinned_bytes 1024 -> 0, t1_bytes -> 0!
                let (ev20_st, ev20_sz) = c_small.UnpinAndEvict(key = 20u64)
                let ok_sm_mid = (((((q10 == s3.QueueSmall()) and (q20 == s3.QueueSmall())) and (q30 == s3.QueueSmall())) and ((ev20_st == 0u16) and (ev20_sz == 1024u32))) and (((c_small.small_len == 2) and (c_small.small_bytes == 2048u32)) and ((c_small.pinned_bytes == 0u32) and (c_small.t1_bytes == 0u32))))
                // Insert 2 more Small blocks (40, 50) to exceed Small 3072B quota -> key 10 (oldest!) MUST evict before key 30!
                let (_, _, _) = c_small.Insert(key = 40u64, byte_len = 1024u32, kind = 1u8, tier = s3.TierT2Disk(), is_pinned = false, is_dirty = false)
                let (_, _, _) = c_small.Insert(key = 50u64, byte_len = 1024u32, kind = 1u8, tier = s3.TierT2Disk(), is_pinned = false, is_dirty = false)
                let ok_sm_fifo = ((not c_small.Contains(key = 10u64)) and c_small.Contains(key = 30u64)) and (c_small.small_len == 3)
                // Unpinned eviction on T3 (key 30) and insert+evict on T0 (key 60) -> verify T0/T3 counters decrement to 0!
                let (ev30_st, _) = c_small.UnpinAndEvict(key = 30u64)
                let (_, _, _) = c_small.Insert(key = 60u64, byte_len = 512u32, kind = 4u8, tier = s3.TierT0Sram(), is_pinned = false, is_dirty = false)
                let (ev60_st, ev60_sz) = c_small.UnpinAndEvict(key = 60u64)
                let ok_tiers = (((ev30_st == 0u16) and (c_small.t3_bytes == 0u32)) and ((ev60_st == 0u16) and (ev60_sz == 512u32))) and ((c_small.t0_bytes == 0u32) and (c_small.pinned_bytes == 0u32))

                // 2. Multi-entry Main-queue compaction preserving FIFO order (total budget = 3072B, 3 Main entries 100, 200, 300).
                let c_main = s3.NewS3FifoCache(max_total_bytes = 3072u32, max_small_bytes = 1024u32, ghost_cap = 8)
                let (_, q100, _) = c_main.Insert(key = 100u64, byte_len = 1024u32, kind = 4u8, tier = s3.TierT1Ram(), is_pinned = false, is_dirty = false)
                let (_, q200, _) = c_main.Insert(key = 200u64, byte_len = 1024u32, kind = 4u8, tier = s3.TierT1Ram(), is_pinned = true, is_dirty = false)
                let (_, q300, _) = c_main.Insert(key = 300u64, byte_len = 1024u32, kind = 4u8, tier = s3.TierT1Ram(), is_pinned = false, is_dirty = false)
                // Evict middle Main entry (200) -> main_len drops 3 -> 2, main_bytes -> 2048, pinned_bytes -> 0!
                let (ev200_st, ev200_sz) = c_main.UnpinAndEvict(key = 200u64)
                let ok_mn_mid = (((((q100 == s3.QueueMain()) and (q200 == s3.QueueMain())) and (q300 == s3.QueueMain())) and ((ev200_st == 0u16) and (ev200_sz == 1024u32))) and (((c_main.main_len == 2) and (c_main.main_bytes == 2048u32)) and (c_main.pinned_bytes == 0u32)))
                // Insert 2 more Main blocks (400, 500) -> key 100 (oldest!) MUST evict before key 300!
                let (_, _, _) = c_main.Insert(key = 400u64, byte_len = 1024u32, kind = 4u8, tier = s3.TierT1Ram(), is_pinned = false, is_dirty = false)
                let (_, _, _) = c_main.Insert(key = 500u64, byte_len = 1024u32, kind = 4u8, tier = s3.TierT1Ram(), is_pinned = false, is_dirty = false)
                let ok_mn_fifo = ((not c_main.Contains(key = 100u64)) and c_main.Contains(key = 300u64)) and (c_main.main_len == 3)

                ret ((ok_bad_pol and ok_contacts) and (ok_domains and ok_sm_mid)) and ((ok_sm_fifo and ok_tiers) and (ok_mn_mid and ok_mn_fifo))
            end
            """;

        var interpVal = RunPersistenceDriverOnInterpreter(driver, "pin_audit6_test");
        Assert.True(Assert.IsType<BoolValue>(interpVal).Value);

        var chipVal = RunPersistenceDriverOnChip(driver, "pin_audit6_test");
        Assert.True(chipVal.AsBool());
    }
}
