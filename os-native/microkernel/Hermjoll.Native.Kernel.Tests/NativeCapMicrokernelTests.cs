using Hermjoll.Native.Microkernel;
using Hermjoll.Native.Tcb;
using Laeradr.Isa.Model;
using Laeradr.Isa.Validator;
using Laeradr.Peripherals.Bus;
using Laeradr.Simulator;
using Laeradr.Simulator.Scaled;
using Laeradr.Simulator.Tile;
using Verdandi.Frontend;
using Verdandi.Interpreter;
using Verdandi.Interpreter.Eval;
using Verdandi.Interpreter.Ir;
using Verdandi.Stdlib;
using Xunit;

namespace Hermjoll.Native.Kernel.Tests;

/// <summary>
/// Zero-mock on-chip verification of the pure native Verdandi capability microkernel
/// (<c>kernel/cap_table</c>, <c>kernel/scheduler</c>, <c>kernel/compartment</c>,
/// <c>kernel/supervisor</c>, <c>kernel/boot</c>) running directly on <c>4x4</c> and <c>8x8</c>
/// BSP <see cref="ChipSimulator"/>, plus cross-grid determinism, security regression controls,
/// and mechanical assembly-boundary audit.
/// </summary>
public sealed class NativeCapMicrokernelTests
{
    private static SimValue RunDriverOnChip(
        string driverSource,
        ChipProfileKind profile = ChipProfileKind.DesktopNative,
        bool parallelBsp = true,
        ulong maxSteps = 5_000_000)
    {
        var linked = NativeMicrokernelCatalog.CompileAndLinkWithKernel(driverSource, "driver");
        var container = linked.Container!;

        // Every native Verdandi microkernel + driver container MUST validate unprivileged!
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

    private static VerdandiValue RunDriverOnInterpreter(string driverSource)
    {
        var nsSources = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [VerdandiStdlibCatalog.BytesNamespace] = VerdandiStdlibCatalog.BytesSource,
            [VerdandiStdlibCatalog.CodecNamespace] = VerdandiStdlibCatalog.CodecSource,
            [VerdandiStdlibCatalog.CollectionsNamespace] = VerdandiStdlibCatalog.CollectionsSource,
            [VerdandiStdlibCatalog.MathNamespace] = VerdandiStdlibCatalog.MathSource,
            [VerdandiStdlibCatalog.IoNamespace] = VerdandiStdlibCatalog.IoSource,
            [NativeMicrokernelCatalog.CapTableNamespace] = NativeMicrokernelCatalog.CapTableSource,
            [NativeMicrokernelCatalog.SchedulerNamespace] = NativeMicrokernelCatalog.SchedulerSource,
            [NativeMicrokernelCatalog.CompartmentNamespace] = NativeMicrokernelCatalog.CompartmentSource,
            [NativeMicrokernelCatalog.SupervisorNamespace] = NativeMicrokernelCatalog.SupervisorSource,
            [NativeMicrokernelCatalog.BootServiceNamespace] = NativeMicrokernelCatalog.BootServiceSource,
            ["driver"] = driverSource,
        };
        var allowExtern = new HashSet<string>(StringComparer.Ordinal) { VerdandiStdlibCatalog.IoNamespace };
        var fe = FrontendPipeline.CompileMultiNamespace(nsSources, "driver", new FrontendOptions("driver", ComputeHashes: false), allowExtern);
        Assert.False(fe.HasErrors, string.Join("; ", fe.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));
        var ir = IrLowerer.Lower(fe);
        var eval = VerdandiEvaluator.Evaluate(ir, "Main", options: new InterpreterOptions(MaxSteps: 5_000_000));
        Assert.True(eval.Succeeded, eval.RuntimeError ?? eval.UnhandledEffect?.ToCanonicalString() ?? "Interpreter failed");
        return eval.Value!;
    }

    [Fact]
    public void NativeCapTable_Enforces_Monotonic_Attenuation_Nested_Membranes_Sweep_And_Introspection_On_Chip()
    {
        const string driver = """
            import kernel/cap_table as caps

            func Main yields bool
                let tbl = caps.NewCapTable()
                let (m1_st, mem1) = tbl.CreateMembrane()
                let (m2_st, mem2) = tbl.CreateMembrane()
                let (m3_st, mem3) = tbl.CreateMembrane()
                if ((m1_st != 0u16) or (m2_st != 0u16)) or (m3_st != 0u16) then
                    ret false
                end

                // Allocate root cap wrapped inside mem1 with Send | Attenuate | Read (13 = 1 | 4 | 8).
                let (a_st, root_cap) = tbl.AllocateCap(
                    target_id = 42u32,
                    perm_mask = 13u16,
                    membrane_id = mem1,
                    caveat_mask = caps.CaveatNotAfter(),
                    resource_kind = 7u16)
                if a_st != 0u16 then
                    ret false
                end

                // 1. Nested membrane (Critical #4): attenuate root_cap (in mem1) into mem2 -> BOTH mem1 & mem2 tracked!
                let (n_st, nested_cap) = tbl.AttenuateCap(
                    cap = root_cap,
                    requested_perms = 13u16,
                    added_caveats = caps.CaveatMaxUses(),
                    attach_membrane_id = mem2)
                let ok_nested_meta = ((n_st == 0u16) and (nested_cap.membrane_id == mem1)) and (nested_cap.child_membrane_id == mem2)

                // 2. 3rd distinct membrane on already 2-deep cap MUST fail closed with ErrMembraneDepthExceeded (0x820A)!
                let (d3_st, _) = tbl.AttenuateCap(
                    cap = nested_cap,
                    requested_perms = 9u16,
                    added_caveats = 0u16,
                    attach_membrane_id = mem3)
                let ok_depth_reject = d3_st == caps.ErrMembraneDepthExceeded()

                // 3. Revoking CHILD membrane (mem2) invalidates nested_cap while root_cap (only in mem1) remains live!
                let rev_m2 = tbl.RevokeMembrane(membrane_id = mem2)
                let nested_after_m2 = tbl.ValidateAccess(cap = nested_cap, required_perm = 1u16)
                let root_still_live = tbl.ValidateAccess(cap = root_cap, required_perm = 9u16)
                let live_after_m2_sweep = tbl.LiveCount()
                let ok_child_rev = (((rev_m2 == 0u16) and (nested_after_m2 == caps.ErrCapRevoked())) and (root_still_live == 0u16)) and (live_after_m2_sweep == 1u32)

                // 4. Also verify revoking PARENT membrane (mem1) invalidates nested grandchild cap in a fresh membrane (mem3)!
                let (g_st, gc_cap) = tbl.AttenuateCap(
                    cap = root_cap,
                    requested_perms = 9u16,
                    added_caveats = caps.CaveatRateLimit(),
                    attach_membrane_id = mem3)
                let ok_gc_valid = (g_st == 0u16) and (tbl.ValidateAccess(cap = gc_cap, required_perm = 9u16) == 0u16)

                // 5. Privilege escalation MUST fail closed: requesting Write (16) not held in root_cap (13) -> ErrPermissionDenied (0x8200).
                let (esc_st, _) = tbl.AttenuateCap(
                    cap = root_cap,
                    requested_perms = 29u16,
                    added_caveats = 0u16,
                    attach_membrane_id = 0u32)
                let ok_no_esc = esc_st == caps.ErrPermissionDenied()

                // 6. Non-delegatable cap (gc_cap lacks PermAttenuate = 4) MUST fail with ErrNonDelegatable (0x8208).
                let (nd_st, _) = tbl.AttenuateCap(
                    cap = gc_cap,
                    requested_perms = 1u16,
                    added_caveats = 0u16,
                    attach_membrane_id = 0u32)
                let ok_non_deleg = nd_st == caps.ErrNonDelegatable()

                // 7. Truthful CapDescriptor introspection.
                let desc = tbl.InspectCap(cap = gc_cap)
                let ok_desc = ((desc.is_valid and (desc.resource_kind == 7u16)) and ((desc.effective_perms == 9u16) and (desc.membrane_id == mem1))) and (desc.child_membrane_id == mem3)

                // 8. O(1) Transitive Parent Membrane Revocation cuts BOTH root_cap AND nested gc_cap AND sweeps live_count -> 0!
                let rev_m1a = tbl.RevokeMembrane(membrane_id = mem1)
                let rev_m1b = tbl.RevokeMembrane(membrane_id = mem1) // double-revoke safe!
                let root_after = tbl.ValidateAccess(cap = root_cap, required_perm = 1u16)
                let gc_after = tbl.ValidateAccess(cap = gc_cap, required_perm = 1u16)
                let desc_after = tbl.InspectCap(cap = gc_cap)
                let live_after_m1_sweep = tbl.LiveCount()
                let ok_mem_rev = ((((rev_m1a == 0u16) and (rev_m1b == 0u16)) and ((root_after == caps.ErrCapRevoked()) and (gc_after == caps.ErrCapRevoked()))) and (not desc_after.is_valid)) and (live_after_m1_sweep == 0u32)

                // 9. Direct RevokeSlot + double-revoke safety + stale generation rejection after slot reuse!
                let (u_st, direct_cap) = tbl.AllocateCap(target_id = 99u32, perm_mask = 9u16, membrane_id = 0u32, caveat_mask = 0u16, resource_kind = 2u16)
                let r1 = tbl.RevokeSlot(slot_id = direct_cap.slot_id)
                let r2 = tbl.RevokeSlot(slot_id = direct_cap.slot_id)
                let (_, reused_cap) = tbl.AllocateCap(target_id = 100u32, perm_mask = 9u16, membrane_id = 0u32, caveat_mask = 0u16, resource_kind = 2u16)
                let stale_check = tbl.ValidateAccess(cap = direct_cap, required_perm = 1u16)
                let fresh_check = tbl.ValidateAccess(cap = reused_cap, required_perm = 1u16)
                let ok_slot_rev = (((u_st == 0u16) and ((r1 == 0u16) and (r2 == 0u16))) and ((stale_check == caps.ErrCapRevoked()) and (fresh_check == 0u16)))

                ret (((ok_nested_meta and ok_depth_reject) and (ok_child_rev and ok_gc_valid)) and ((ok_no_esc and ok_non_deleg) and (ok_desc and ok_mem_rev))) and ok_slot_rev
            end
            """;

        var result = RunDriverOnChip(driver, ChipProfileKind.DesktopNative, parallelBsp: true);
        Assert.True(result.AsBool());
    }

    [Fact]
    public void NativeCompartmentAndScheduler_Enforce_Confinement_TileMaskHi_CapAuth_Rollback_And_Fairness_On_Chip()
    {
        const string driver = """
            import kernel/scheduler as sched
            import kernel/compartment as comp

            func Main yields bool
                let root_b = sched.MakeBudget(
                    steps_per_epoch = 100_000u64,
                    max_node_slots = 8192u32,
                    max_buffer_bytes = 1_048_576u64,
                    max_actors = 32u32,
                    max_mailbox_msgs = 64u32,
                    priority_class = sched.PriorityRealtimeUi(),
                    tile_placement = sched.PlacementTileMask(),
                    tile_mask = 0x0000_0000_0000_FFFFu64,
                    tile_mask_hi = 0u64)
                let mgr = comp.NewCompartmentManager(root_budget = root_b, root_code_hash = 0xAAA1u64)

                // 1. Confinement invariant: spawning with delegated_cap_count = 0 grants ZERO ambient capabilities.
                let child_b = sched.MakeBudget(
                    steps_per_epoch = 40_000u64,
                    max_node_slots = 4096u32,
                    max_buffer_bytes = 524_288u64,
                    max_actors = 16u32,
                    max_mailbox_msgs = 32u32,
                    priority_class = sched.PriorityBackground(),
                    tile_placement = sched.PlacementTileMask(),
                    tile_mask = 0x0000_0000_0000_000Fu64,
                    tile_mask_hi = 0u64)
                let c1 = mgr.SpawnCompartment(parent_id = 0u32, code_hash = 0xBBB1u64, budget = child_b, delegated_cap_count = 0u32)
                let ok_confine = ((c1.status == 0u16) and (c1.initial_cap_count == 0u32)) and ((c1.log_cap_handle != 0u64) and (c1.inspect_cap_handle != 0u64))

                // 2. Critical #5: Tile-mask escape checks (upper-half escape, lower-half escape, (0, 0) wildcard escape)!
                let upper_escape_b = sched.MakeBudget(
                    steps_per_epoch = 5_000u64, max_node_slots = 256u32, max_buffer_bytes = 32_768u64,
                    max_actors = 2u32, max_mailbox_msgs = 8u32,
                    priority_class = sched.PriorityBackground(), tile_placement = sched.PlacementTileMask(),
                    tile_mask = 0x0003u64, tile_mask_hi = 1u64) // parent has tile_mask_hi == 0!
                let upper_res = mgr.SpawnCompartment(parent_id = c1.compartment_id, code_hash = 0xC1u64, budget = upper_escape_b, delegated_cap_count = 0u32)

                let wildcard_escape_b = sched.MakeBudget(
                    steps_per_epoch = 5_000u64, max_node_slots = 256u32, max_buffer_bytes = 32_768u64,
                    max_actors = 2u32, max_mailbox_msgs = 8u32,
                    priority_class = sched.PriorityBackground(), tile_placement = sched.PlacementAutoSpread(),
                    tile_mask = 0u64, tile_mask_hi = 0u64) // (0, 0) wildcard escape from restricted parent!
                let wild_res = mgr.SpawnCompartment(parent_id = c1.compartment_id, code_hash = 0xC2u64, budget = wildcard_escape_b, delegated_cap_count = 0u32)

                let hi_only_parent = sched.MakeBudget(
                    steps_per_epoch = 10_000u64, max_node_slots = 256u32, max_buffer_bytes = 32_768u64,
                    max_actors = 2u32, max_mailbox_msgs = 16u32,
                    priority_class = sched.PriorityInteractive(), tile_placement = sched.PlacementTileMask(),
                    tile_mask = 0u64, tile_mask_hi = 0x00FFu64)
                let lo_escape_child = sched.MakeBudget(
                    steps_per_epoch = 2_000u64, max_node_slots = 128u32, max_buffer_bytes = 16_384u64,
                    max_actors = 1u32, max_mailbox_msgs = 8u32,
                    priority_class = sched.PriorityInteractive(), tile_placement = sched.PlacementTileMask(),
                    tile_mask = 1u64, tile_mask_hi = 0x000Fu64) // parent has tile_mask == 0!
                let lo_escape_st = sched.ValidateChildBudget(parent = hi_only_parent, child = lo_escape_child)
                let ok_mask_escapes = ((upper_res.status == comp.ErrCompInvalidBudget()) and (wild_res.status == comp.ErrCompInvalidBudget())) and (lo_escape_st == sched.ErrSchedInvalidBudget())

                // 3. Important #2: steps_per_epoch == 0 normalized to 1024 (cannot conjure steps from < 1024 headroom) + max_mailbox_msgs checked!
                let tiny_parent = sched.MakeBudget(
                    steps_per_epoch = 500u64, max_node_slots = 256u32, max_buffer_bytes = 32_768u64,
                    max_actors = 2u32, max_mailbox_msgs = 16u32,
                    priority_class = sched.PriorityInteractive(), tile_placement = sched.PlacementAutoSpread(),
                    tile_mask = 0u64, tile_mask_hi = 0u64)
                let zero_steps_child = sched.MakeBudget(
                    steps_per_epoch = 0u64, max_node_slots = 64u32, max_buffer_bytes = 4096u64,
                    max_actors = 1u32, max_mailbox_msgs = 8u32,
                    priority_class = sched.PriorityInteractive(), tile_placement = sched.PlacementAutoSpread(),
                    tile_mask = 0u64, tile_mask_hi = 0u64)
                let zero_steps_st = sched.ValidateChildBudget(parent = tiny_parent, child = zero_steps_child)

                let over_mbox_child = sched.MakeBudget(
                    steps_per_epoch = 100u64, max_node_slots = 64u32, max_buffer_bytes = 4096u64,
                    max_actors = 1u32, max_mailbox_msgs = 32u32, // > parent 16!
                    priority_class = sched.PriorityInteractive(), tile_placement = sched.PlacementAutoSpread(),
                    tile_mask = 0u64, tile_mask_hi = 0u64)
                let over_mbox_st = sched.ValidateChildBudget(parent = tiny_parent, child = over_mbox_child)
                let zero_mbox_child = sched.MakeBudget(
                    steps_per_epoch = 100u64, max_node_slots = 64u32, max_buffer_bytes = 4096u64,
                    max_actors = 1u32, max_mailbox_msgs = 0u32,
                    priority_class = sched.PriorityInteractive(), tile_placement = sched.PlacementAutoSpread(),
                    tile_mask = 0u64, tile_mask_hi = 0u64)
                let zero_mbox_st = sched.ValidateChildBudget(parent = tiny_parent, child = zero_mbox_child)
                let ok_budget_cons = ((zero_steps_st == sched.ErrSchedQuotaExceeded()) and (over_mbox_st == sched.ErrSchedQuotaExceeded())) and (zero_mbox_st == sched.ErrSchedInvalidBudget())

                // 4. Priority escalation & quota exceeded rejections.
                let bad_prio_b = sched.MakeBudget(
                    steps_per_epoch = 10_000u64, max_node_slots = 512u32, max_buffer_bytes = 65_536u64,
                    max_actors = 4u32, max_mailbox_msgs = 8u32,
                    priority_class = sched.PriorityRealtimeUi(), tile_placement = sched.PlacementTileMask(),
                    tile_mask = 0x0003u64, tile_mask_hi = 0u64)
                let bad_prio = mgr.SpawnCompartment(parent_id = c1.compartment_id, code_hash = 0xCCC1u64, budget = bad_prio_b, delegated_cap_count = 0u32)
                let over_b = sched.MakeBudget(
                    steps_per_epoch = 10_000u64, max_node_slots = 512u32, max_buffer_bytes = 900_000u64,
                    max_actors = 4u32, max_mailbox_msgs = 8u32,
                    priority_class = sched.PriorityBackground(), tile_placement = sched.PlacementTileMask(),
                    tile_mask = 0x0003u64, tile_mask_hi = 0u64)
                let over_res = mgr.SpawnCompartment(parent_id = c1.compartment_id, code_hash = 0xCCC3u64, budget = over_b, delegated_cap_count = 0u32)
                let ok_prio_quota = (bad_prio.status == comp.ErrCompInvalidBudget()) and (over_res.status == comp.ErrCompQuotaExceeded())

                // 5. Valid grandchild spawn (with normalized steps_per_epoch = 0 -> 1024) + strict conservation!
                let gc_b = sched.MakeBudget(
                    steps_per_epoch = 0u64, max_node_slots = 1024u32, max_buffer_bytes = 131_072u64,
                    max_actors = 4u32, max_mailbox_msgs = 8u32,
                    priority_class = sched.PriorityBackground(), tile_placement = sched.PlacementTileMask(),
                    tile_mask = 0x0003u64, tile_mask_hi = 0u64)
                let gc = mgr.SpawnCompartment(parent_id = c1.compartment_id, code_hash = 0xCCC4u64, budget = gc_b, delegated_cap_count = 1u32)
                let c1_after_gc = mgr.GetAvailableBudget(comp_id = c1.compartment_id)
                let oob_budget = mgr.GetAvailableBudget(comp_id = 99u32)
                let ok_gc = (((gc.status == 0u16) and (c1_after_gc.steps_per_epoch == 38_976u64)) and (oob_budget.steps_per_epoch == 0u64)) and (mgr.CheckBudgetConservation(parent_id = 0u32) and mgr.CheckBudgetConservation(parent_id = c1.compartment_id))

                // 6. Important #4: ControlCap authorization + Root freeze rejection + double-freeze 0x8244 + Resume!
                let freeze_root = mgr.FreezeCompartment(comp_id = 0u32, control_cap_handle = c1.control_cap_handle)
                let freeze_bad_cap = mgr.FreezeCompartment(comp_id = c1.compartment_id, control_cap_handle = 0xDEADu64)
                let f_st = mgr.FreezeCompartment(comp_id = c1.compartment_id, control_cap_handle = c1.control_cap_handle)
                let f_again = mgr.FreezeCompartment(comp_id = c1.compartment_id, control_cap_handle = c1.control_cap_handle)
                let frozen_spawn = mgr.SpawnCompartment(parent_id = c1.compartment_id, code_hash = 0xCCC5u64, budget = gc_b, delegated_cap_count = 0u32)
                let r_bad_cap = mgr.ResumeCompartment(comp_id = c1.compartment_id, control_cap_handle = 0xDEADu64)
                let r_st = mgr.ResumeCompartment(comp_id = c1.compartment_id, control_cap_handle = c1.control_cap_handle)
                let ok_freeze = (((freeze_root == comp.ErrCompPermissionDenied()) and (freeze_bad_cap == comp.ErrCompPermissionDenied())) and ((f_st == 0u16) and (f_again == comp.ErrCompartmentFrozen()))) and (((frozen_spawn.status == comp.ErrCompartmentFrozen()) and (r_bad_cap == comp.ErrCompPermissionDenied())) and (r_st == 0u16))

                // 7. Important #4: UpgradeCap authorization + UpgradeCode + strict 1-step RollbackCode (double-rollback fails closed)!
                let (bad_upg_cap, _, _) = mgr.UpgradeCode(comp_id = c1.compartment_id, new_code_hash = 0xBBB2u64, upgrade_cap_handle = 0xDEADu64)
                let (bad_upg_hash, _, _) = mgr.UpgradeCode(comp_id = c1.compartment_id, new_code_hash = 0u64, upgrade_cap_handle = c1.upgrade_cap_handle)
                let (upg_st, prev_h, rev2) = mgr.UpgradeCode(comp_id = c1.compartment_id, new_code_hash = 0xBBB2u64, upgrade_cap_handle = c1.upgrade_cap_handle)
                let (rb_bad_cap, _, _) = mgr.RollbackCode(comp_id = c1.compartment_id, upgrade_cap_handle = 0xDEADu64)
                let (rb_st, rb_h, rev3) = mgr.RollbackCode(comp_id = c1.compartment_id, upgrade_cap_handle = c1.upgrade_cap_handle)
                let (rb_double, _, _) = mgr.RollbackCode(comp_id = c1.compartment_id, upgrade_cap_handle = c1.upgrade_cap_handle)
                let ok_upg = ((((bad_upg_cap == comp.ErrCompPermissionDenied()) and (bad_upg_hash == comp.ErrCompInvalidCodeBundle())) and ((upg_st == 0u16) and (prev_h == 0xBBB1u64))) and ((rev2 == 2u32) and (rb_bad_cap == comp.ErrCompPermissionDenied()))) and (((rb_st == 0u16) and (rb_h == 0xBBB1u64)) and ((rev3 == 3u32) and (rb_double == comp.ErrCompInvalidCodeBundle())))

                // 8. Subtree termination requires valid control_cap_handle & reclaims 100% of carved budget back to Root (0)!
                let term_bad_cap = mgr.TerminateCompartment(comp_id = c1.compartment_id, control_cap_handle = 0xDEADu64)
                let term_st = mgr.TerminateCompartment(comp_id = c1.compartment_id, control_cap_handle = c1.control_cap_handle)
                let root_after = mgr.GetAvailableBudget(comp_id = 0u32)
                let ok_reclaim = (((term_bad_cap == comp.ErrCompPermissionDenied()) and (term_st == 0u16)) and ((mgr.LiveCount() == 1u32) and (mgr.GetState(comp_id = gc.compartment_id) == comp.CompTerminated()))) and (((root_after.steps_per_epoch == 100_000u64) and (root_after.max_buffer_bytes == 1_048_576u64)) and mgr.CheckBudgetConservation(parent_id = 0u32))

                // 9. Minor #2: FairScheduler rejects priority > 2 & duplicate comp_id enqueue, plus 3-tier priority dispatch & preemption!
                let sc = sched.NewFairScheduler()
                let _ = sc.RegisterQuota(comp_id = 1u32, steps_per_epoch = 500u64)
                let _ = sc.RegisterQuota(comp_id = 2u32, steps_per_epoch = 1000u64)
                let _ = sc.RegisterQuota(comp_id = 3u32, steps_per_epoch = 2000u64)
                let bad_prio_enq = sc.Enqueue(comp_id = 1u32, priority_class = 9u8)
                let enq1 = sc.Enqueue(comp_id = 1u32, priority_class = sched.PriorityBackground())
                let dup_enq1 = sc.Enqueue(comp_id = 1u32, priority_class = sched.PriorityBackground())
                let enq2 = sc.Enqueue(comp_id = 2u32, priority_class = sched.PriorityInteractive())
                let enq3 = sc.Enqueue(comp_id = 3u32, priority_class = sched.PriorityRealtimeUi())
                let (d1, id1, p1) = sc.DispatchNext()
                let (d2, id2, p2) = sc.DispatchNext()
                let (d3, id3, p3) = sc.DispatchNext()
                let ch_ok = sc.ChargeSteps(comp_id = 1u32, steps = 400u64)
                let ch_preempt = sc.ChargeSteps(comp_id = 1u32, steps = 200u64)
                let ui_still_ok = sc.ChargeSteps(comp_id = 3u32, steps = 1500u64)
                let ep1 = sc.BeginNextEpoch()
                let after_refill = sc.ChargeSteps(comp_id = 1u32, steps = 400u64)
                let ok_sched_a = ((((not bad_prio_enq) and enq1) and ((not dup_enq1) and (enq2 and enq3))) and ((d1 and ((id1 == 3u32) and (p1 == 0u8))) and (d2 and ((id2 == 2u32) and (p2 == 1u8))))) and (d3 and ((id3 == 1u32) and (p3 == 2u8)))
                // Re-enqueue comp 1 after dispatch must succeed!
                let reenq1 = sc.Enqueue(comp_id = 1u32, priority_class = sched.PriorityInteractive())
                let (d4, id4, p4) = sc.DispatchNext()
                let ok_reenq = reenq1 and (d4 and ((id4 == 1u32) and (p4 == 1u8)))
                let ok_sched_b = (((ch_ok == 0u16) and (ch_preempt == sched.ErrSchedQuotaExceeded())) and (ui_still_ok == 0u16)) and ((ep1 == 1u64) and (after_refill == 0u16))

                ret ((((ok_confine and ok_mask_escapes) and (ok_budget_cons and ok_prio_quota)) and ((ok_gc and ok_freeze) and (ok_upg and ok_reclaim))) and ((ok_sched_a and ok_reenq) and ok_sched_b))
            end
            """;

        var result = RunDriverOnChip(driver, ChipProfileKind.DesktopNative, parallelBsp: true);
        Assert.True(result.AsBool());
    }

    [Fact]
    public void NativeSupervisor_DeviceBinding_OneShotAdmin_And_Hardened_TcbHotSwap_Execute_On_Chip()
    {
        const string driver = """
            import kernel/supervisor as sup

            func Main yields bool
                // 1. Important #3: SupervisorTable rejects comp_id==0, self-cycles, unbound faults, and handles clock_ticks == 0 accurately!
                let st = sup.NewSupervisorTable(max_restarts = 2u16, window_ticks = 1000u64)
                let bad_bind_root = st.BindPolicy(comp_id = 0u32, parent_id = 0u32, policy = sup.PolicyOneForOne())
                let bad_bind_cycle = st.BindPolicy(comp_id = 4u32, parent_id = 4u32, policy = sup.PolicyOneForOne())
                let (unbound_st, _, _) = st.HandleFault(report = sup.FaultReport with compartment_id = 5u32, fault_code = 1u16, clock_ticks = 0u64, code_hash = 1u64 end)

                let _ = st.BindPolicy(comp_id = 1u32, parent_id = 0u32, policy = sup.PolicyOneForOne())
                let _ = st.BindPolicy(comp_id = 2u32, parent_id = 0u32, policy = sup.PolicyEscalate())
                let _ = st.BindPolicy(comp_id = 3u32, parent_id = 0u32, policy = sup.PolicyFreezeForDebug())

                // Faults starting at clock_ticks == 0 MUST NOT reset window_start on each tick!
                let f1 = sup.FaultReport with compartment_id = 1u32, fault_code = 3u16, clock_ticks = 0u64, code_hash = 1u64 end
                let f2 = sup.FaultReport with compartment_id = 1u32, fault_code = 3u16, clock_ticks = 0u64, code_hash = 1u64 end
                let f3 = sup.FaultReport with compartment_id = 1u32, fault_code = 3u16, clock_ticks = 0u64, code_hash = 1u64 end
                let (s1, a1, _) = st.HandleFault(report = f1)
                let (s2, a2, _) = st.HandleFault(report = f2)
                let (s3, a3, t3) = st.HandleFault(report = f3) // 3rd fault at t=0 exceeds max_restarts (2) -> escalate!

                let fe = sup.FaultReport with compartment_id = 2u32, fault_code = 4u16, clock_ticks = 400u64, code_hash = 2u64 end
                let (se, ae, te) = st.HandleFault(report = fe)

                let ff = sup.FaultReport with compartment_id = 3u32, fault_code = 4u16, clock_ticks = 500u64, code_hash = 3u64 end
                let (sf, af, _) = st.HandleFault(report = ff)

                let ok_sup_guards = ((not bad_bind_root) and (not bad_bind_cycle)) and (unbound_st == sup.ErrSupCompartmentNotFound())
                let ok_sup_a = (((s1 == 0u16) and (a1 == sup.ActionRestarted())) and ((s2 == 0u16) and (a2 == sup.ActionRestarted()))) and ((s3 == sup.ErrRestartLimitExceeded()) and ((a3 == sup.ActionEscalated()) and (t3 == 0u32)))
                let ok_sup_b = (((se == 0u16) and (ae == sup.ActionEscalated())) and (te == 0u32)) and ((sf == 0u16) and (af == sup.ActionFrozenForDebug()))

                // 2. Critical #7: DeviceBindingTable single-claim + ReclaimAndReset rejects non-admin callers!
                let dev = sup.NewDeviceBindingTable()
                let (c1_st, g1) = dev.ClaimDevice(device_id = 4u32, driver_comp_id = 1u32)
                let (c2_st, _) = dev.ClaimDevice(device_id = 4u32, driver_comp_id = 2u32)
                let (unauth_rec, _) = dev.ReclaimAndReset(device_id = 4u32, new_driver_comp_id = 2u32, caller_is_root_admin = false)
                let (rec_st, g2) = dev.ReclaimAndReset(device_id = 4u32, new_driver_comp_id = 2u32, caller_is_root_admin = true)
                let stale_driver = dev.ValidateDriverAccess(device_id = 4u32, driver_comp_id = 1u32, cap_gen = g1)
                let new_driver = dev.ValidateDriverAccess(device_id = 4u32, driver_comp_id = 2u32, cap_gen = g2)
                let ok_dev = ((((c1_st == 0u16) and (c2_st == sup.ErrAlreadyClaimed())) and (unauth_rec == sup.ErrSupPermissionDenied())) and ((rec_st == 0u16) and (g2 > g1))) and ((stale_driver == sup.ErrSupRevoked()) and (new_driver == 0u16))

                // 3. Critical #7: One-shot MachineAdminTable rejects zero owner/epoch, rejects repeat mint, enforces Attenuate!
                let admin_tbl = sup.NewMachineAdminTable()
                let (bad_owner_st, _) = admin_tbl.MintFirstBoot(persona_id = 0u64, epoch = 1u32)
                let (bad_epoch_st, _) = admin_tbl.MintFirstBoot(persona_id = 42u64, epoch = 0u32)
                let (mint1_st, admin) = admin_tbl.MintFirstBoot(persona_id = 0x1234_5678u64, epoch = 1u32)
                let (mint2_st, _) = admin_tbl.MintFirstBoot(persona_id = 0x9999u64, epoch = 2u32)
                let (ro_st, ro_log) = admin.DeriveSystemLogReadCap()
                let unminted = sup.EmptyMachineAdminCapSet()
                let (unminted_ro_st, _) = unminted.DeriveSystemLogReadCap()
                let ro_perms = ro_log.BitAnd(other = 63u64)
                let ok_admin = ((((bad_owner_st == sup.ErrSupPermissionDenied()) and (bad_epoch_st == sup.ErrSupPermissionDenied())) and ((mint1_st == 0u16) and (mint2_st == sup.ErrAlreadyMinted()))) and ((ro_st == 0u16) and (ro_perms == 9u64))) and (unminted_ro_st == sup.ErrSupPermissionDenied())

                // 4. Critical #6: TcbHotSwapState blocks pending-commit overwrite, TOCTOU hash mismatch, timeout==0, & clock regression!
                let hs_zero = sup.NewTcbHotSwapState(initial_tcb_hash = 0x1111u64, watchdog_timeout_ticks = 0u64)
                let _ = hs_zero.StageAndPreview(candidate_hash = 0x2222u64, sandbox_verified = true)
                let zero_to_st = hs_zero.BeginCommit(expected_tcb_hash = 0x2222u64, now_ticks = 100u64)

                let hs = sup.NewTcbHotSwapState(initial_tcb_hash = 0x1111u64, watchdog_timeout_ticks = sup.DefaultWatchdogTimeoutNs())
                let bad_prev = hs.StageAndPreview(candidate_hash = 0x2222u64, sandbox_verified = false)
                let ok_prev1 = hs.StageAndPreview(candidate_hash = 0x2222u64, sandbox_verified = true)
                // TOCTOU mismatch rejected!
                let toctou_st = hs.BeginCommit(expected_tcb_hash = 0x9999u64, now_ticks = 1_000_000_000u64)
                let com1 = hs.BeginCommit(expected_tcb_hash = 0x2222u64, now_ticks = 1_000_000_000u64)
                let slot_during = hs.active_slot
                // Pending-commit overwrite blocked!
                let overwrite_stage = hs.StageAndPreview(candidate_hash = 0x4444u64, sandbox_verified = true)
                let overwrite_commit = hs.BeginCommit(expected_tcb_hash = 0x2222u64, now_ticks = 2_000_000_000u64)
                // Clock regression (now_ticks < commit_started_ticks) fails closed in BOTH ConfirmHealthy and TickWatchdog (does NOT commit)!
                let reg_conf = hs.ConfirmHealthy(now_ticks = 500_000_000u64)
                let (reg_tick_st, reg_rb) = hs.TickWatchdog(now_ticks = 500_000_000u64)
                let still_pending = hs.commit_pending
                // Watchdog ticks at +15 seconds -> automatic rollback to Slot A (0) and hash 0x1111!
                let (tick_ok_st, rolled_back) = hs.TickWatchdog(now_ticks = 16_000_000_000u64)
                let slot_after_rb = hs.active_slot
                let hash_after_rb = hs.active_tcb_hash

                // Second attempt confirms healthy within 5 seconds -> permanently commits Slot B (1)!
                let ok_prev2 = hs.StageAndPreview(candidate_hash = 0x3333u64, sandbox_verified = true)
                let com2 = hs.BeginCommit(expected_tcb_hash = 0x3333u64, now_ticks = 20_000_000_000u64)
                let conf2 = hs.ConfirmHealthy(now_ticks = 25_000_000_000u64)

                let ok_hs_guards = ((((zero_to_st == sup.ErrSupInvalidBudget()) and (toctou_st == sup.ErrSupInvalidCodeBundle())) and ((overwrite_stage == sup.ErrSupPendingCommit()) and (overwrite_commit == sup.ErrSupPendingCommit()))) and ((reg_conf == sup.ErrSupBootVerifyFailed()) and ((reg_tick_st == sup.ErrSupBootVerifyFailed()) and (not reg_rb)))) and still_pending
                let ok_hs_a = ((((bad_prev == sup.ErrSupInvalidCodeBundle()) and (ok_prev1 == 0u16)) and ((com1 == 0u16) and (slot_during == 1u8))) and ((tick_ok_st == 0u16) and rolled_back)) and ((slot_after_rb == 0u8) and (hash_after_rb == 0x1111u64))
                let ok_hs_b = (((ok_prev2 == 0u16) and (com2 == 0u16)) and ((conf2 == 0u16) and (hs.active_slot == 1u8))) and ((hs.active_tcb_hash == 0x3333u64) and ((hs.commit_count == 1u32) and (hs.rollback_count == 1u32)))

                ret (((ok_sup_guards and ok_sup_a) and (ok_sup_b and ok_dev)) and (ok_admin and ok_hs_guards)) and (ok_hs_a and ok_hs_b)
            end
            """;

        var result = RunDriverOnChip(driver, ChipProfileKind.DesktopNative, parallelBsp: true);
        Assert.True(result.AsBool());
    }

    [Fact]
    public void CrossGridDeterminism_NativeMicrokernel_Matches_BitIdentically_Across_Evaluator_4x4_And_8x8_Bsp()
    {
        const string driver = """
            import kernel/boot as kboot
            import kernel/cap_table as caps
            import kernel/supervisor as sup

            func Main yields u64
                let (st, live, conserved) = kboot.RunStage2ServiceBringUp(
                    root_steps = 1_000_000u64,
                    root_slots = 32_768u32,
                    root_bytes = 67_108_864u64)

                let tbl = caps.NewCapTable()
                let (_, m) = tbl.CreateMembrane()
                let (_, c0) = tbl.AllocateCap(target_id = 7u32, perm_mask = 63u16, membrane_id = m, caveat_mask = 1u16, resource_kind = 1u16)
                let (_, c1) = tbl.AttenuateCap(cap = c0, requested_perms = 9u16, added_caveats = 2u16, attach_membrane_id = 0u32)
                let _ = tbl.RevokeMembrane(membrane_id = m)
                let rev_code = tbl.ValidateAccess(cap = c1, required_perm = 1u16)

                let admin_tbl = sup.NewMachineAdminTable()
                let (_, admin) = admin_tbl.MintFirstBoot(persona_id = 42u64, epoch = 3u32)
                let (_, ro_log) = admin.DeriveSystemLogReadCap()

                var acc : u64 = 0u64
                if (st == 0u16) and conserved then
                    acc = acc.AddWrap(other = live.ToU64().Shl(bits = 32u32))
                end
                acc = acc.AddWrap(other = rev_code.ToU64().Shl(bits = 16u32))
                acc = acc.AddWrap(other = ro_log.BitAnd(other = 63u64))
                ret acc
            end
            """;

        var interpVal = Assert.IsType<UIntValue>(RunDriverOnInterpreter(driver)).Value;
        var chip4x4Seq = RunDriverOnChip(driver, ChipProfileKind.CompactTest, parallelBsp: false).AsU64();
        var chip8x8Bsp = RunDriverOnChip(driver, ChipProfileKind.DesktopNative, parallelBsp: true).AsU64();

        // Stage 2 brings up Root + 4 core services = 5 live compartments (with 14 verified CapTable entries),
        // rev_code = 0x0004, ro_log perms = 9.
        const ulong expected = (5UL << 32) | (4UL << 16) | 9UL;
        Assert.Equal(expected, interpVal);
        Assert.Equal(interpVal, chip4x4Seq);
        Assert.Equal(interpVal, chip8x8Bsp);
    }

    [Fact]
    public void MechanicalBoundaryAudit_NativeTcb_And_NativeMicrokernel_Have_Zero_CSharp_Os_References()
    {
        var forbiddenPrefixes = new[]
        {
            "Hermjoll.OS.",
            "Hermjoll.Network.",
        };

        var assembliesToAudit = new[]
        {
            typeof(NativeTcbCatalog).Assembly,
            typeof(NativeMicrokernelCatalog).Assembly,
        };

        foreach (var asm in assembliesToAudit)
        {
            var refs = asm.GetReferencedAssemblies().Select(static r => r.Name ?? string.Empty).ToArray();
            foreach (var prefix in forbiddenPrefixes)
            {
                Assert.DoesNotContain(refs, r => r.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
            }
        }

        // Minor #1: Verify CompileAndLinkWithKernel enforces AllowPrivilegedCapConstruction = false even when eliminateDeadTemplates == false!
        const string trivialDriver = """
            func Main yields u32
                ret 42u32
            end
            """;
        var unpruned = NativeMicrokernelCatalog.CompileAndLinkWithKernel(
            trivialDriver,
            driverNamespace: "unpruned_check",
            eliminateDeadTemplates: false);
        Assert.NotNull(unpruned.Container);
        var unprivVal = IsaValidator.Validate(
            unpruned.Container!,
            new ValidationOptions(VerifyContentHashes: true, AllowPrivilegedCapConstruction: false));
        Assert.True(unprivVal.IsSuccess);
    }

    [Fact]
    public void FullBootSequence_HnbiBootRom_Then_Spawns_Native_Verdandi_RootMicrokernel_On_8x8_Bsp()
    {
        var key = NativeBootSigningKeyPair.Generate();
        var compiled = NativeMicrokernelCatalog.BuildBootImage(key, bootRollbackEpoch: 11);
        var anchor = key.CreateTrustAnchor(lastSealedEpoch: 11);

        var cfg = SimulatorConfig.FromProfile(
            ChipProfileKind.DesktopNative,
            maxSteps: 1_000_000,
            enableSpilling: false,
            validateContainer: true,
            allowPrivilegedBootCaps: true);

        var sim = new ChipSimulator(NativeTcbCatalog.CoreBundle.Container, cfg);
        var bus = new PeripheralBus(sim);

        // Stage 1: Verified Hardware Boot ROM reset + @tcb_boot on Tile (0, 0).
        var boot = NativeBootRom.BootOnChip(sim, bus, compiled.SignedHnbiImage.Span, anchor, useParallelBsp: true);
        Assert.True(boot.Succeeded, boot.ErrorReason);
        Assert.Equal(11UL, boot.VerifiedTrustEpoch);

        // Stage 2: Spawn verified RootMicrokernel Verdandi service bundle onto Tile (1, 0) and run BootMain!
        var rootSvc = compiled.BootManifest.Services.First(static s => s.ServiceName == "RootMicrokernel");
        var rootBundle = compiled.LinkedSingleContainer.Container!;
        var bootMainIdx = (uint)rootBundle.Templates.Select((t, i) => (t.Name, i)).First(static x => x.Name == "BootMain").i;

        var actorId = sim.SpawnActorFromBundle(
            rootSvc.CodeBundleHash,
            bootMainIdx,
            initialTile: 1,
            regionId: 1,
            externalRoots: [PortValue.FromRoot(0), PortValue.FromRoot(1)]);
        Assert.True(actorId >= 65_536u);

        var stage2 = sim.RunParallel(maxSteps: 1_000_000, epochBatchSize: 128);
        Assert.True(stage2.ReachedNormalForm, "Stage 2 RootMicrokernel BootMain did not reach normal form.");

        // BootMain executes RunStage2ServiceBringUp (Root + 4 core services = 5 live compartments + 14 live CapTable entries).
        var liveCompartments = sim.ReadRootValue(1, tileId: 1);
        Assert.Equal(SimValueKind.U32, liveCompartments.Kind);
        Assert.Equal(5u, liveCompartments.AsU32());
    }

    [Fact]
    public void GenerationCounters_Saturate_And_Retire_Slots_Without_32Bit_WrapAround_On_Chip()
    {
        const string driver = """
            import kernel/cap_table as caps
            import kernel/compartment as comp
            import kernel/scheduler as sched
            import kernel/supervisor as sup

            func Main yields bool
                // 1. CapTable slot generation saturation: retire slot 0 at 0xFFFF_FFFE -> AllocateCap skips to slot 1!
                var cap_gens = mut [0u32; 16]
                cap_gens[0] = 0xFFFF_FFFEu32
                var mem_epochs = mut [0u32; 8]
                mem_epochs[1] = 0xFFFF_FFFEu32
                let tbl = mut caps.CapTable with
                    occupied = mut [0u8; 16]
                    generations = cap_gens
                    targets = mut [0u32; 16]
                    perms = mut [0u16; 16]
                    membranes = mut [0u32; 16]
                    membrane_gens = mut [0u32; 16]
                    child_membranes = mut [0u32; 16]
                    child_membrane_gens = mut [0u32; 16]
                    caveats = mut [0u16; 16]
                    resource_kinds = mut [0u16; 16]
                    mem_alive = mut [0u8; 8]
                    mem_epoch = mem_epochs
                    live_count = 0u32
                end
                let (m_st, m_id) = tbl.CreateMembrane()
                let (c_st, c_cap) = tbl.AllocateCap(target_id = 1u32, perm_mask = 9u16, membrane_id = m_id, caveat_mask = 0u16, resource_kind = 1u16)
                let ok_cap_retire = ((m_st == 0u16) and (m_id == 2u32)) and ((c_st == 0u16) and (c_cap.slot_id == 1u32))

                // 2. DeviceBindingTable generation saturation: refuses ClaimDevice at 0xFFFF_FFFE & ReclaimAndReset at 0xFFFF_FFFF!
                var dev_gens = mut [0u32; 16]
                dev_gens[0] = 0xFFFF_FFFEu32
                dev_gens[1] = 0xFFFF_FFFFu32
                let dev = mut sup.DeviceBindingTable with
                    claimed_flag = mut [0u8; 16]
                    claimed_owner = mut [0u32; 16]
                    device_gen = dev_gens
                end
                let (claim_sat, _) = dev.ClaimDevice(device_id = 0u32, driver_comp_id = 1u32)
                let (reclaim_sat, _) = dev.ReclaimAndReset(device_id = 1u32, new_driver_comp_id = 2u32, caller_is_root_admin = true)
                let ok_dev_sat = (claim_sat == sup.ErrSupTableFull()) and (reclaim_sat == sup.ErrSupTableFull())

                // 3. CompartmentManager skips slot 1 at 0xFFFF_FFFE and allocates slot 2!
                let root_b = sched.MakeBudget(
                    steps_per_epoch = 10_000u64, max_node_slots = 1024u32, max_buffer_bytes = 65_536u64,
                    max_actors = 8u32, max_mailbox_msgs = 16u32,
                    priority_class = sched.PriorityRealtimeUi(), tile_placement = sched.PlacementAutoSpread(),
                    tile_mask = 0u64, tile_mask_hi = 0u64)
                let mgr = comp.NewCompartmentManager(root_budget = root_b, root_code_hash = 0x1000u64)
                mgr.generations[1] = 0xFFFF_FFFEu32
                let child_b = sched.MakeBudget(
                    steps_per_epoch = 2_000u64, max_node_slots = 256u32, max_buffer_bytes = 8192u64,
                    max_actors = 2u32, max_mailbox_msgs = 8u32,
                    priority_class = sched.PriorityInteractive(), tile_placement = sched.PlacementAutoSpread(),
                    tile_mask = 0u64, tile_mask_hi = 0u64)
                let spawned = mgr.SpawnCompartment(parent_id = 0u32, code_hash = 0x2000u64, budget = child_b, delegated_cap_count = 0u32)
                let ok_comp_retire = (spawned.status == 0u16) and (spawned.compartment_id == 2u32)

                ret (ok_cap_retire and ok_dev_sat) and ok_comp_retire
            end
            """;

        var result = RunDriverOnChip(driver, ChipProfileKind.CompactTest, parallelBsp: true);
        Assert.True(result.AsBool());
    }
}
