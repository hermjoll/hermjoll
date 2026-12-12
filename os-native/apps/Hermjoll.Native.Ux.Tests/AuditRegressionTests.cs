using System.Text;
using Hermjoll.Native.Apps;
using Hermjoll.Native.UxShell;
using Laeradr.Isa.Model;
using Laeradr.Peripherals.Bus;
using Laeradr.Simulator;
using Laeradr.Simulator.Observability;
using Laeradr.Simulator.Scaled;
using Laeradr.Simulator.Tile;
using Xunit;

namespace Hermjoll.Native.Ux.Tests;

/// <summary>
/// Dedicated zero-mock on-chip regression tests covering all 13 independent V-model audit findings
/// across <c>Hermjoll.Native.UxShell</c> and <c>Hermjoll.Native.Apps</c> on <c>8x8</c> BSP <see cref="ChipSimulator"/>.
/// </summary>
public sealed class AuditRegressionTests
{
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Hermjoll.slnx")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new InvalidOperationException("Could not locate Hermjoll repository root.");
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
    public void Finding01_02_03_05_MiniCompilerValidatorHardening_And_LexerOverflow_On_8x8_Chip()
    {
        const string driver = """
            import ux/hw_bridge as hw
            import apps/verdandi_mini_compiler as mc

            func RunValidatorAuditSuite
                src_cap : u64
                src_id : u32
                src_gen : u32
                good_len : u32
                ovf_off : u32
                ovf_len : u32
                dup_len : u32
                out_cap : u64
                out_id : u32
                out_gen : u32
            yields u64
                let sbuf = hw.MakeUxDmaBuf(
                    cap_handle = src_cap, buffer_id = src_id, generation = src_gen,
                    byte_length = 4096u32, permissions = 24u16, owner_actor_id = 0u32)
                let obuf = hw.MakeUxDmaBuf(
                    cap_handle = out_cap, buffer_id = out_id, generation = out_gen,
                    byte_length = 8192u32, permissions = 24u16, owner_actor_id = 0u32)

                // Finding #5: Lexer integer literal > i32.MaxValue MUST return ErrSyntax (NEVER trap Overflow!).
                let ovf_res = mc.CompileVerdandiToLbc(
                    src_buf = sbuf, src_offset = ovf_off, src_len = ovf_len,
                    out_buf = obuf, out_offset = 0u32, out_cap = 8192u32)
                if ovf_res.status != mc.ErrSyntax() then
                    ret 5u64
                end

                // Compile a clean baseline .lbc at offset 0 and keep an unmodified golden copy at offset 4096!
                let base_res = mc.CompileVerdandiToLbc(
                    src_buf = sbuf, src_offset = 0u32, src_len = good_len,
                    out_buf = obuf, out_offset = 0u32, out_cap = 4096u32)
                if base_res.status != mc.CompOk() then
                    ret 10u64
                end
                let blen = base_res.lbc_byte_len
                let cp_tok = obuf.CopyRange(dst_offset = 4096u32, src_offset = 0u32, length = blen)
                if cp_tok != 0u64 then ret 11u64 end

                // Finding #3a: Tampering 1 byte of template SHA-256 (tp+0 = offset 80) MUST fail!
                let t1 = obuf.StoreU8(offset = 80u32, value = obuf.LoadU8(offset = 80u32).BitXor(other = 0xFFu8))
                if t1 != 0u64 then ret 12u64 end
                let st_sha = mc.ValidateLbcUnprivileged(buf = obuf, offset = 0u32, byte_len = blen)
                if st_sha == mc.CompOk() then ret 31u64 end

                // Finding #3b: Tampering OpInt sub-op to invalid 99 + recomputing SHA-256 MUST fail ErrBadNodeOrArity!
                let r1 = obuf.CopyRange(dst_offset = 0u32, src_offset = 4096u32, length = blen)
                if r1 != 0u64 then ret 13u64 end
                // In `ret 40 + 2`, node 2 (offset 80 + 64 + 32 = 176) is OpInt; sub-op is at +2 = 178.
                let t2 = obuf.StoreU16Le(offset = 178u32, value = 99u16)
                if t2 != 0u64 then ret 14u64 end
                let tpl_len = obuf.LoadU32(offset = 68u32)
                let canon_len = (tpl_len - 4u32) - 36u32
                let sh2 = mc.ComputeSha256IntoDma(buf = obuf, msg_offset = 116u32, msg_len = canon_len, digest_offset = 80u32)
                if sh2 != 0u64 then ret 15u64 end
                let st_sub = mc.ValidateLbcUnprivileged(buf = obuf, offset = 0u32, byte_len = blen)
                if st_sub != mc.ErrBadNodeOrArity() then ret 32u64 end

                // Finding #3c: Non-zero wire reserved bytes (LBC022) + recomputed SHA-256 MUST fail ErrBadWireLinearity!
                let r2 = obuf.CopyRange(dst_offset = 0u32, src_offset = 4096u32, length = blen)
                if r2 != 0u64 then ret 16u64 end
                // Wire 0 starts at 80 + 64 + (3 * 16) = 192; reserved u16 at 194.
                let t3 = obuf.StoreU16Le(offset = 194u32, value = 7u16)
                if t3 != 0u64 then ret 17u64 end
                let sh3 = mc.ComputeSha256IntoDma(buf = obuf, msg_offset = 116u32, msg_len = canon_len, digest_offset = 80u32)
                if sh3 != 0u64 then ret 18u64 end
                let st_wrsv = mc.ValidateLbcUnprivileged(buf = obuf, offset = 0u32, byte_len = blen)
                if st_wrsv != mc.ErrBadWireLinearity() then ret 33u64 end

                // Finding #2a: Out-of-bounds wire node index (aidx = 99 >= 64) MUST return ErrBadWireLinearity (NEVER crash OOB!).
                let r3 = obuf.CopyRange(dst_offset = 0u32, src_offset = 4096u32, length = blen)
                if r3 != 0u64 then ret 19u64 end
                let t4 = obuf.StoreU32(offset = 196u32, value = 99u32)
                if t4 != 0u64 then ret 20u64 end
                let sh4 = mc.ComputeSha256IntoDma(buf = obuf, msg_offset = 116u32, msg_len = canon_len, digest_offset = 80u32)
                if sh4 != 0u64 then ret 21u64 end
                let st_oob = mc.ValidateLbcUnprivileged(buf = obuf, offset = 0u32, byte_len = blen)
                if st_oob != mc.ErrBadWireLinearity() then ret 22u64 end

                // Finding #2b: Extreme name_len = 0xFFFF_FFFD MUST return ErrBadSectionLayout (NEVER trap u32 overflow!).
                let r4 = obuf.CopyRange(dst_offset = 0u32, src_offset = 4096u32, length = blen)
                if r4 != 0u64 then ret 23u64 end
                let t5 = obuf.StoreU32(offset = 112u32, value = 0xFFFF_FFFDu32)
                if t5 != 0u64 then ret 24u64 end
                let st_nlen = mc.ValidateLbcUnprivileged(buf = obuf, offset = 0u32, byte_len = blen)
                if st_nlen != mc.ErrBadSectionLayout() then ret 25u64 end

                // Finding #1: Oversized n_cnt = 65 MUST fail closed with ErrCapacity (NEVER bypass wire validation!).
                let r5 = obuf.CopyRange(dst_offset = 0u32, src_offset = 4096u32, length = blen)
                if r5 != 0u64 then ret 26u64 end
                // Build a structurally sized 65-node empty-wire template at offset 0 (payload = 64 + 65*16 = 1104; total = 1216 aligned 64).
                let z5 = obuf.FillZero(offset = 0u32, length = 1216u32)
                if z5 != 0u64 then ret 27u64 end
                var b5 : u64 = 0u64
                b5 = b5 + obuf.StoreU32(offset = 0u32, value = mc.LbcMagicLo())
                b5 = b5 + obuf.StoreU32(offset = 4u32, value = mc.LbcMagicHi())
                b5 = b5 + obuf.StoreU32(offset = 8u32, value = mc.LbcVersion1())
                b5 = b5 + obuf.StoreU32(offset = 20u32, value = 1u32)
                b5 = b5 + obuf.StoreU32(offset = 28u32, value = 0u32)
                b5 = b5 + obuf.StoreU32(offset = 32u32, value = 64u32)
                b5 = b5 + obuf.StoreU32(offset = 36u32, value = 64u32)
                b5 = b5 + obuf.StoreU32(offset = 40u32, value = 80u32)
                b5 = b5 + obuf.StoreU32(offset = 44u32, value = 1184u32)
                b5 = b5 + obuf.StoreU32(offset = 48u32, value = 1184u32)
                b5 = b5 + obuf.StoreU32(offset = 52u32, value = 1216u32)
                b5 = b5 + obuf.StoreU64(offset = 56u32, value = 1216u64)
                b5 = b5 + obuf.StoreU32(offset = 64u32, value = 80u32)
                b5 = b5 + obuf.StoreU32(offset = 68u32, value = 1104u32)
                b5 = b5 + obuf.StoreU32(offset = 116u32, value = 1u32) // r_cnt = 1
                b5 = b5 + obuf.StoreU32(offset = 120u32, value = 65u32) // n_cnt = 65 (> 64!)
                if b5 != 0u64 then ret 28u64 end
                let st_over = mc.ValidateLbcUnprivileged(buf = obuf, offset = 0u32, byte_len = 1216u32)
                if st_over != mc.ErrCapacity() then ret 29u64 end

                // Finding #3d: Invalid seam PlacementHint (9) MUST fail ErrBadSectionLayout!
                let r6 = obuf.CopyRange(dst_offset = 0u32, src_offset = 4096u32, length = blen)
                if r6 != 0u64 then ret 34u64 end
                let t6 = obuf.StoreU8(offset = 134u32, value = 9u8) // tp + 54 = 134
                if t6 != 0u64 then ret 35u64 end
                let st_seam = mc.ValidateLbcUnprivileged(buf = obuf, offset = 0u32, byte_len = blen)
                if st_seam != mc.ErrBadSectionLayout() then ret 36u64 end

                // Finding #3e: Non-zero importCount = 1 MUST fail closed with ErrBadSectionLayout!
                let r7 = obuf.CopyRange(dst_offset = 0u32, src_offset = 4096u32, length = blen)
                if r7 != 0u64 then ret 37u64 end
                let t7 = obuf.StoreU32(offset = 16u32, value = 1u32)
                if t7 != 0u64 then ret 38u64 end
                let st_imp = mc.ValidateLbcUnprivileged(buf = obuf, offset = 0u32, byte_len = blen)
                if st_imp != mc.ErrBadSectionLayout() then ret 39u64 end

                // Finding #3f: Duplicate active pair (b, a) mirroring (a, b) + recomputed SHA-256 MUST fail ErrBadWireLinearity (VAL032)!
                let dap_res = mc.CompileVerdandiToLbc(
                    src_buf = sbuf, src_offset = 512u32, src_len = dup_len,
                    out_buf = obuf, out_offset = 0u32, out_cap = 4096u32)
                if (dap_res.status != mc.CompOk()) or (dap_res.active_pair_count < 2u32) then
                    ret 40u64
                end
                let dap_blen = dap_res.lbc_byte_len
                let dap_tpl_len = obuf.LoadU32(offset = 68u32)
                let dap_canon_len = (dap_tpl_len - 4u32) - 36u32
                let ap_off = ((80u32 + 64u32) + (dap_res.node_count * 16u32)) + (dap_res.wire_count * 16u32)
                let ap0_a = obuf.LoadU32(offset = ap_off)
                let ap0_b = obuf.LoadU32(offset = ap_off + 4u32)
                // Overwrite active pair 1 with reversed (ap0_b, ap0_a) to verify canonical duplicate pair rejection!
                let td1 = obuf.StoreU32(offset = ap_off + 8u32, value = ap0_b)
                let td2 = obuf.StoreU32(offset = ap_off + 12u32, value = ap0_a)
                if (td1 + td2) != 0u64 then ret 41u64 end
                let sh_dap = mc.ComputeSha256IntoDma(buf = obuf, msg_offset = 116u32, msg_len = dap_canon_len, digest_offset = 80u32)
                if sh_dap != 0u64 then ret 42u64 end
                let st_dap = mc.ValidateLbcUnprivileged(buf = obuf, offset = 0u32, byte_len = dap_blen)
                if st_dap != mc.ErrBadActivePair() then ret 43u64 end

                ret 1u64
            end

            func Main yields u64
                ret 0u64
            end
            """;

        var linked = NativeAppsCatalog.CompileAndLinkWithApps(
            driver,
            driverNamespace: "audit_mc",
            extraRootTemplates: ["Main", "RunValidatorAuditSuite"]);
        var container = linked.Container!;
        var tplIdx = FindTemplate(container, "RunValidatorAuditSuite");

        var cfg = SimulatorConfig.FromProfile(ChipProfileKind.DesktopNative, maxSteps: 30_000_000, enableSpilling: false);
        var sim = new ChipSimulator(container, cfg);
        var bus = new PeripheralBus(sim, enableReplayRecording: false);
        Assert.True(bus.Buffers.TryAllocate(0, 4096, CapPermissions.Read | CapPermissions.Write, 65536, out var srcCap, out _));
        Assert.True(bus.Buffers.TryAllocate(0, 8192, CapPermissions.Read | CapPermissions.Write, 65536, out var outCap, out _));

        var goodBytes = Encoding.UTF8.GetBytes("func Main yields i32 ret 40 + 2 end");
        var ovfBytes = Encoding.UTF8.GetBytes("func Main yields i32 ret 99999999999999 end");
        var dupApBytes = Encoding.UTF8.GetBytes("func Main yields i32 ret (40 + 2) + (10 + 1) end");
        Assert.True(bus.Buffers.TryWriteComputeBytes(srcCap, 0, goodBytes, out _));
        Assert.True(bus.Buffers.TryWriteComputeBytes(srcCap, 256, ovfBytes, out _));
        Assert.True(bus.Buffers.TryWriteComputeBytes(srcCap, 512, dupApBytes, out _));

        var tile0 = sim.GetTile(0);
        var args = PackTuple(tile0, [
            sim.CreateBufferCapability(0, srcCap.BufferId, srcCap.Generation, CapPermissions.Read | CapPermissions.Write),
            tile0.AllocateImmU32Node(srcCap.BufferId),
            tile0.AllocateImmU32Node(srcCap.Generation),
            tile0.AllocateImmU32Node((uint)goodBytes.Length),
            tile0.AllocateImmU32Node(256u),
            tile0.AllocateImmU32Node((uint)ovfBytes.Length),
            tile0.AllocateImmU32Node((uint)dupApBytes.Length),
            sim.CreateBufferCapability(0, outCap.BufferId, outCap.Generation, CapPermissions.Read | CapPermissions.Write),
            tile0.AllocateImmU32Node(outCap.BufferId),
            tile0.AllocateImmU32Node(outCap.Generation),
        ]);
        tile0.LoadTemplateWithRoots(tplIdx, [PortValue.FromSlot(args, PortSlot.Principal), PortValue.FromRoot(0)]);

        var res = sim.RunParallel(maxSteps: 30_000_000, epochBatchSize: 128);
        Assert.True(res.ReachedNormalForm);
        var val = sim.ReadRootValue(0);
        Assert.True(val.Kind == SimValueKind.U64, $"Expected U64, got {val}");
        Assert.Equal(1UL, val.AsU64());
    }

    [Theory]
    [InlineData(2026, 12, 12, 8, 15, 42)]   // Morning (< 12:00 UTC, DayFractionNs > half-day!)
    [InlineData(2026, 12, 12, 17, 30, 5)]   // Afternoon (>= 12:00 UTC)
    [InlineData(2026, 1, 1, 0, 0, 1)]       // Midnight UTC boundary
    public void Finding04_ClockReadJulianNow_ExactHardwareRtcUtc_WithoutAdvancingTicks_On_8x8_Chip(
        int year,
        int month,
        int day,
        int hour,
        int minute,
        int second)
    {
        const string driver = """
            import std/math as math
            import ux/hw_bridge as hw

            func ReadExactRtcUtc
                clock_cap : u64
                exp_year : u32
                exp_month : u32
                exp_day : u32
                exp_hour : u32
                exp_min : u32
                exp_sec : u32
            yields u64
                let (st, jd, ticks) = hw.ClockReadJulianNow(clock_cap = clock_cap)
                if st != 0u32 then
                    ret 10u64
                end
                let utc = math.JulianDateToGregorianUtc(jd = jd)
                if (((utc.year == exp_year.ToI64()) and (utc.month == exp_month.ToI32())) and ((utc.day == exp_day.ToI32()) and (utc.hour == exp_hour.ToI32()))) and ((utc.minute == exp_min.ToI32()) and (utc.second == exp_sec.ToI32())) then
                    ret ticks
                end
                ret 0u64
            end

            func Main yields u64
                ret 0u64
            end
            """;

        var linked = NativeUxShellCatalog.CompileAndLinkWithUxShell(
            driver,
            driverNamespace: "audit_clock",
            extraRootTemplates: ["Main", "ReadExactRtcUtc"]);
        var container = linked.Container!;
        var tplIdx = FindTemplate(container, "ReadExactRtcUtc");

        var cfg = SimulatorConfig.FromProfile(ChipProfileKind.DesktopNative, maxSteps: 10_000_000, enableSpilling: false);
        var sim = new ChipSimulator(container, cfg);
        var targetDt = new DateTimeOffset(year, month, day, hour, minute, second, TimeSpan.Zero);
        sim.ClockActor.SetUtcSource(() => JulianDate.FromDateTimeOffset(targetDt));
        var ticksBefore = sim.ClockActor.CurrentTicks;

        var tile0 = sim.GetTile(0);
        var args = PackTuple(tile0, [
            sim.CreateBootCapability(0, sim.ClockActor.ActorId, CapPermissions.All),
            tile0.AllocateImmU32Node((uint)year),
            tile0.AllocateImmU32Node((uint)month),
            tile0.AllocateImmU32Node((uint)day),
            tile0.AllocateImmU32Node((uint)hour),
            tile0.AllocateImmU32Node((uint)minute),
            tile0.AllocateImmU32Node((uint)second),
        ]);
        tile0.LoadTemplateWithRoots(tplIdx, [PortValue.FromSlot(args, PortSlot.Principal), PortValue.FromRoot(0)]);

        var res = sim.RunParallel(maxSteps: 10_000_000, epochBatchSize: 128);
        Assert.True(res.ReachedNormalForm);
        var val = sim.ReadRootValue(0);
        Assert.Equal(SimValueKind.U64, val.Kind);
        Assert.Equal(ticksBefore, val.AsU64());
        // Single CmdClockJulianNow MUST NOT advance monotonic ticks!
        Assert.Equal(ticksBefore, sim.ClockActor.CurrentTicks);
    }

    [Fact]
    public void Finding06_08_09_11_NonFiniteFloats_AttenuationKeyTrap_VaultLockDragRestore_And_PersonaFocusClear_On_8x8_Chip()
    {
        const string driver = """
            import ux/hw_bridge as hw
            import ux/scene_graph as sg
            import ux/input_router as ir
            import apps/core_shell as apps

            func RunUxSecurityAudit
                hgal_cap : u64
                hgal_id : u32
                hgal_gen : u32
            yields u64
                let hgal_buf = hw.MakeUxDmaBuf(
                    cap_handle = hgal_cap, buffer_id = hgal_id, generation = hgal_gen,
                    byte_length = 4096u32, permissions = 24u16, owner_actor_id = 0u32)

                // Finding #6: NaN, +Inf, -Inf, and huge finite 1e40 handling across F64ToF32Bits, WrapDeg180, ClampF64, A11y, HitTest, RegisterControl!
                let z = 0.0
                let nan_v = z / z
                let inf_v = 1.0 / z
                let neg_inf = (-1.0) / z
                let ok_f32 = (((not hw.IsFiniteF64(v = nan_v)) and (not hw.IsFiniteF64(v = inf_v))) and ((hw.F64ToF32Bits(val = nan_v) == 0u32) and (hw.F64ToF32Bits(val = 1.0e40) == 0x7F7F_FFFFu32)))
                let ok_wrap = ((sg.WrapDeg180(deg = inf_v) == 0.0) and (sg.WrapDeg180(deg = neg_inf) == 0.0)) and ((sg.ClampF64(v = nan_v, lo = 24.0, hi = 118.0) == 24.0) and (ir.MakeAccessibilitySettings(high_contrast = false, reduced_motion = false, text_scale = nan_v).text_scale == 1.0))

                var ctrls = ir.NewContentControlTable()
                let nan_ctrl = ctrls.RegisterControl(owner_comp_id = 1u64, control_id = 1u32, kind = ir.CtrlButton(), rect_u = nan_v, rect_v = 0.2, rect_w = 0.3, rect_h = 0.1)
                let ok_nan_ctrl = nan_ctrl == sg.ErrInvalidArgument()

                // Finding #8: Modal AttenuationCard keyboard trap!
                var scene = sg.NewGalleryScene()
                let _ = scene.PlaceCompartment(new_comp_id = 10u64, gallery_id = 0u32, persona_id_val = 1u32, app_kind = 5u8, col = 0, row = 1, title_hash = 1u64)
                let _ = scene.PlaceCompartment(new_comp_id = 20u64, gallery_id = 0u32, persona_id_val = 2u32, app_kind = 6u8, col = 1, row = 1, title_hash = 2u64)
                scene.focused_comp_id = 10u64
                let nan_hit = ir.HitTestScreen(scene = borrow! scene, screen_x = nan_v, screen_y = 100.0, vp_w = 1280, vp_h = 720)
                scene.attenuation_card_active = true
                let trap_alt = ir.RouteKeyEvent(scene = borrow! scene, key_code = ir.KeyAlt(), modifiers = ir.ModAlt())
                let trap_ctrln = ir.RouteKeyEvent(scene = borrow! scene, key_code = ir.KeyN(), modifiers = ir.ModCtrl())
                let trap_esc = ir.RouteKeyEvent(scene = borrow! scene, key_code = ir.KeyEscape(), modifiers = ir.ModNone())
                let ok_att_trap = ((((not nan_hit.hit) and (trap_alt.action == ir.KeyActionAttenuationCard())) and ((trap_ctrln.action == ir.KeyActionAttenuationCard()) and (not scene.semantic_overlay_active))) and (((scene.ActiveSheetCount() == 0) and (trap_esc.action == ir.KeyActionCancelEsc())) and (not scene.attenuation_card_active)))

                // Finding #9a: Locking vault MID-DRAG restores BOTH dragged compartment & displaced neighbor!
                let _ = scene.BeginDrag(target_comp_id = 10u64)
                let _ = scene.PreviewDrag(dest_col = 1, dest_row = 1)
                scene.SetVaultLocked(locked = true)
                let (_, c10_after_lock, _) = scene.GetCompartmentSlot(target_comp_id = 10u64)
                let (_, c20_after_lock, _) = scene.GetCompartmentSlot(target_comp_id = 20u64)

                // Finding #9b: While vault_locked, camera pan/zoom/switch/center MUST be blocked!
                let yaw_locked = scene.camera_yaw_deg
                let fov_locked = scene.camera_fov_deg
                scene.MiddleDragOrbitPan(dx_px = 100.0, dy_px = 50.0)
                let _ = scene.WheelFovZoom(delta_deg = 20.0)
                let sw_locked = scene.SwitchGallery(next_gallery_id = 1u32)
                let cen_locked = scene.CenterOnCompartment(target_comp_id = 10u64)
                let ok_lock_iso = ((((c10_after_lock == 0) and (c20_after_lock == 1)) and ((scene.camera_yaw_deg == yaw_locked) and (scene.camera_fov_deg == fov_locked))) and ((sw_locked == sg.ErrVaultLocked()) and (cen_locked == sg.ErrVaultLocked())))

                // Finding #11 + Pass-2 #1: Hiding focused Persona clears focus, semantic overlay & Layer 2 sheets;
                // rejects pid==0 & domain_id==0; ALSO hiding a persona with focused_comp_id==0 and an open global
                // SheetKindSystemLog (parent_comp_id==0) MUST NOT OOB-crash and MUST preserve the global sheet!
                scene.SetVaultLocked(locked = false)
                scene.focused_comp_id = 10u64
                scene.semantic_overlay_active = true
                let (_, _) = scene.OpenCompanionSheet(parent_comp_id = 10u64, kind = sg.SheetKindNotes(), dock = sg.SheetDockBesideRight(), x = 100, y = 100, w = 200, h = 200)
                let (_, _) = scene.OpenCompanionSheet(parent_comp_id = 0u64, kind = sg.SheetKindSystemLog(), dock = sg.SheetDockOverParent(), x = 120, y = 120, w = 260, h = 220)
                let bad_pid0 = scene.SetPersonaFilter(pid = 0u32, visible = true, audio_muted = false)
                let _ = scene.SetPersonaFilter(pid = 1u32, visible = false, audio_muted = false)
                // Hide persona 2 while focused_comp_id == 0 and global SystemLog sheet (parent_comp_id == 0) is still active!
                let st_hide_p2 = scene.SetPersonaFilter(pid = 2u32, visible = false, audio_muted = false)
                var picker = apps.NewPersonaPickerApp(machine_dom = 1u32, personal_dom = 2u32)
                let (bad_dom0, _) = picker.CreatePersona(domain_id = 0u32, initial_uj = 100u64, scene = borrow! scene)
                let ok_f11 = ((((bad_pid0 == sg.ErrInvalidArgument()) and (bad_dom0 == sg.ErrInvalidArgument())) and ((scene.focused_comp_id == 0u64) and (not scene.semantic_overlay_active))) and ((st_hide_p2 == sg.UxOk()) and (scene.ActiveSheetCount() == 1)))

                // Finding #9c: HGAL decode rejects nonexistent focused_comp_id & out-of-range gallery_id!
                let _ = scene.SetPersonaFilter(pid = 1u32, visible = true, audio_muted = false)
                scene.focused_comp_id = 10u64
                let (enc_st, enc_len) = scene.EncodeHgalSnapshot(buf = hgal_buf, offset = 0u32)
                // Tamper focused_comp_id at offset 32 to nonexistent 9999u64!
                var ok_hgal_neg : bool = false
                if enc_st == sg.UxOk() then
                    let t_foc = hgal_buf.StoreU64(offset = 32u32, value = 9999u64)
                    if t_foc == 0u64 then
                        let (bad_foc, _) = sg.DecodeHgalSnapshot(buf = hgal_buf, offset = 0u32, byte_len = enc_len)
                        ok_hgal_neg = bad_foc == sg.ErrInvalidArgument()
                    end
                end

                var mask : u64 = 0u64
                if ok_f32 then mask = mask + 1u64 end
                if ok_wrap then mask = mask + 2u64 end
                if ok_nan_ctrl then mask = mask + 4u64 end
                if ok_att_trap then mask = mask + 8u64 end
                if ok_lock_iso then mask = mask + 16u64 end
                if ok_f11 then mask = mask + 32u64 end
                if ok_hgal_neg then mask = mask + 64u64 end
                ret mask
            end

            func Main yields u64
                ret 0u64
            end
            """;

        var linked = NativeAppsCatalog.CompileAndLinkWithApps(
            driver,
            driverNamespace: "audit_ux_sec",
            extraRootTemplates: ["Main", "RunUxSecurityAudit"]);
        var container = linked.Container!;
        var tplIdx = FindTemplate(container, "RunUxSecurityAudit");

        var cfg = SimulatorConfig.FromProfile(ChipProfileKind.DesktopNative, maxSteps: 20_000_000, enableSpilling: false);
        var sim = new ChipSimulator(container, cfg);
        var bus = new PeripheralBus(sim, enableReplayRecording: false);
        Assert.True(bus.Buffers.TryAllocate(0, 4096, CapPermissions.Read | CapPermissions.Write, 65536, out var hgalCap, out _));

        var tile0 = sim.GetTile(0);
        var args = PackTuple(tile0, [
            sim.CreateBufferCapability(0, hgalCap.BufferId, hgalCap.Generation, CapPermissions.Read | CapPermissions.Write),
            tile0.AllocateImmU32Node(hgalCap.BufferId),
            tile0.AllocateImmU32Node(hgalCap.Generation),
        ]);
        tile0.LoadTemplateWithRoots(tplIdx, [PortValue.FromSlot(args, PortSlot.Principal), PortValue.FromRoot(0)]);

        var res = sim.RunParallel(maxSteps: 20_000_000, epochBatchSize: 128);
        Assert.True(res.ReachedNormalForm);
        var val = sim.ReadRootValue(0);
        Assert.Equal(SimValueKind.U64, val.Kind);
        Assert.Equal(127UL, val.AsU64());
    }

    [Fact]
    public void Finding07_12_HvgfFullValidation_BidiPresentationForms_ChainedMarks_And_Rfc3629Utf8_On_8x8_Chip()
    {
        var hvgfPath = Path.Combine(FindRepoRoot(), "os", "ux-shell", "Hermjoll.OS.UxShell", "Assets", "NotoSans-Hermjoll.hvgf");
        var hvgfBytes = File.ReadAllBytes(hvgfPath);

        const string driver = """
            import ux/hw_bridge as hw
            import ux/scene_graph as sg
            import ux/hvgf_typography as typo

            func RunTypographyAudit
                font_cap : u64
                font_id : u32
                font_gen : u32
                font_len : u32
                utf_cap : u64
                utf_id : u32
                utf_gen : u32
            yields u64
                let fbuf = hw.MakeUxDmaBuf(
                    cap_handle = font_cap, buffer_id = font_id, generation = font_gen,
                    byte_length = ((font_len + 63u32) / 64u32) * 64u32, permissions = 24u16, owner_actor_id = 0u32)
                let ubuf = hw.MakeUxDmaBuf(
                    cap_handle = utf_cap, buffer_id = utf_id, generation = utf_gen,
                    byte_length = 4096u32, permissions = 24u16, owner_actor_id = 0u32)

                // Finding #7a: Real NotoSans-Hermjoll.hvgf passes FULL table validation (all cmap/glyphs/contours/shaping)!
                let (pst, font) = typo.ParseHvgfContainer(buf = fbuf, base_offset = 0u32, byte_len = font_len)
                // Finding #7b: ShapeCodepoints safely rejects oversized cp_count = 100 and negative cp_count = -1!
                var empty_cps : Array[64, u32] = mut [0u32; 64]
                let ov_run = typo.ShapeCodepoints(buf = fbuf, font = font, cps = empty_cps, cp_count = 100, max_width_fu = 0)
                let neg_run = typo.ShapeCodepoints(buf = fbuf, font = font, cps = empty_cps, cp_count = -1, max_width_fu = 0)
                let ok_f7_bounds = ((pst == sg.UxOk()) and (ov_run.glyph_count == 0)) and (neg_run.glyph_count == 0)

                // Finding #12a: Arabic Presentation Forms (U+FEFB Lam-Alef, U+FB50) classify as BidiAL!
                let ok_bidi_pf = (typo.ClassifyBidi(cp = 0xFEFBu32) == typo.BidiAL()) and (typo.ClassifyBidi(cp = 0xFB50u32) == typo.BidiAL())

                // Finding #12c: Chained combining marks ('e' + U+0301 + U+0308) attach BOTH marks to base 'e' (`last_base_gid`)!
                var chain_cps : Array[64, u32] = mut [0u32; 64]
                chain_cps[0] = 0x0065u32
                chain_cps[1] = 0x0301u32
                chain_cps[2] = 0x0308u32
                let chain_run = typo.ShapeCodepoints(buf = fbuf, font = font, cps = chain_cps, cp_count = 3, max_width_fu = 0)
                let ok_chain_marks = (((chain_run.glyph_count == 3) and (chain_run.is_mark[0] == 0u8)) and ((chain_run.is_mark[1] == 1u8) and (chain_run.is_mark[2] == 1u8))) and (((chain_run.x_advances[1] == 0) and (chain_run.x_advances[2] == 0)) and ((chain_run.mark_dy[1] > 0) and (chain_run.mark_dy[2] > 0)))

                // Finding #12b: RFC 3629 UTF-8 decoder rejects overlong (0xC0 0xAF), surrogate (0xED 0xA0 0x80),
                // >U+10FFFF (0xF4 0x90 0x80 0x80), and bad continuation (0xC2 'A') WITHOUT swallowing 'A'!
                let (uc1, cps1) = typo.DecodeUtf8FromDma(buf = ubuf, offset = 0u32, byte_len = 2u32)   // 0xC0 0xAF -> U+FFFD, U+FFFD
                let (uc2, cps2) = typo.DecodeUtf8FromDma(buf = ubuf, offset = 16u32, byte_len = 3u32)  // 0xED 0xA0 0x80 -> U+FFFD...
                let (uc3, cps3) = typo.DecodeUtf8FromDma(buf = ubuf, offset = 32u32, byte_len = 4u32)  // 0xF4 0x90 0x80 0x80 -> U+FFFD...
                let (uc4, cps4) = typo.DecodeUtf8FromDma(buf = ubuf, offset = 48u32, byte_len = 2u32)  // 0xC2 'A' -> U+FFFD, 'A'(65)
                let ok_utf8 = ((((uc1 == 2) and (cps1[0] == 0xFFFDu32)) and ((uc2 >= 1) and (cps2[0] == 0xFFFDu32))) and (((uc3 >= 1) and (cps3[0] == 0xFFFDu32)) and ((uc4 == 2) and ((cps4[0] == 0xFFFDu32) and (cps4[1] == 65u32)))))

                // Finding #7c: Tamper middle cmap entry (unsorted) -> ParseHvgfContainer MUST reject!
                // Cmap starts at offset 40; entry 10 is at 40 + 80 = 120; set cp = 1u32 (< entry 9).
                var ok_f7_cmap : bool = false
                if (pst == sg.UxOk()) and ok_chain_marks then
                    let orig_cp = fbuf.LoadU32(offset = 120u32)
                    if orig_cp > 1u32 then
                        let tc = fbuf.StoreU32(offset = 120u32, value = 1u32)
                        if tc == 0u64 then
                            let (bad_cmap, _) = typo.ParseHvgfContainer(buf = fbuf, base_offset = 0u32, byte_len = font_len)
                            if bad_cmap == sg.ErrInvalidArgument() then
                                let rc = fbuf.StoreU32(offset = 120u32, value = orig_cp)
                                if rc == 0u64 then
                                    ok_f7_cmap = true
                                end
                            end
                        end
                    end
                end

                // Finding #7d: Tamper contour command kind to 99 -> ParseHvgfContainer MUST reject!
                var ok_f7_contour : bool = false
                if ok_f7_cmap then
                    let coff = font.contours_offset
                    let orig_k = fbuf.LoadU8(offset = coff)
                    if orig_k != 99u8 then
                        let tk = fbuf.StoreU8(offset = coff, value = 99u8)
                        if tk == 0u64 then
                            let (bad_k, _) = typo.ParseHvgfContainer(buf = fbuf, base_offset = 0u32, byte_len = font_len)
                            if bad_k == sg.ErrInvalidArgument() then
                                let rk = fbuf.StoreU8(offset = coff, value = orig_k)
                                if rk == 0u64 then
                                    ok_f7_contour = true
                                end
                            end
                        end
                    end
                end

                // Pass-2 #2: RasterizeHvgfGlyphSdf with contour_start = -1, contour_count = 1 MUST fall back cleanly (NEVER UAddChecked overflow trap!).
                var ok_neg_contour : bool = false
                if ok_f7_contour then
                    let g0_off = font.glyphs_offset
                    let orig_cs = fbuf.LoadU32(offset = g0_off + 16u32)
                    let orig_cc = fbuf.LoadU32(offset = g0_off + 20u32)
                    let ts1 = fbuf.StoreU32(offset = g0_off + 16u32, value = 0xFFFF_FFFFu32)
                    let ts2 = fbuf.StoreU32(offset = g0_off + 20u32, value = 1u32)
                    if (ts1 + ts2) == 0u64 then
                        let written = typo.RasterizeHvgfGlyphSdf(
                            font_buf = fbuf, font = font, glyph_id = 0u32,
                            dst_buf = ubuf, dst_offset = 1024u32, tile_w = 8, tile_h = 8)
                        if written == 64u32 then
                            let rs1 = fbuf.StoreU32(offset = g0_off + 16u32, value = orig_cs)
                            let rs2 = fbuf.StoreU32(offset = g0_off + 20u32, value = orig_cc)
                            if (rs1 + rs2) == 0u64 then
                                ok_neg_contour = true
                            end
                        end
                    end
                end

                var mask : u64 = 0u64
                if ok_f7_bounds then mask = mask + 1u64 end
                if ok_bidi_pf then mask = mask + 2u64 end
                if ok_utf8 then mask = mask + 4u64 end
                if ok_f7_cmap then mask = mask + 8u64 end
                if ok_f7_contour then mask = mask + 16u64 end
                if ok_chain_marks then mask = mask + 32u64 end
                if ok_neg_contour then mask = mask + 64u64 end
                ret mask
            end

            func Main yields u64
                ret 0u64
            end
            """;

        var linked = NativeUxShellCatalog.CompileAndLinkWithUxShell(
            driver,
            driverNamespace: "audit_typo",
            extraRootTemplates: ["Main", "RunTypographyAudit"]);
        var container = linked.Container!;
        var tplIdx = FindTemplate(container, "RunTypographyAudit");

        var cfg = SimulatorConfig.FromProfile(ChipProfileKind.DesktopNative, maxSteps: 50_000_000, enableSpilling: false);
        var sim = new ChipSimulator(container, cfg);
        var bus = new PeripheralBus(sim, enableReplayRecording: false);
        Assert.True(bus.Buffers.TryAllocate(0, (ulong)hvgfBytes.Length, CapPermissions.Read | CapPermissions.Write, 2 * 1024 * 1024, out var fontCap, out _));
        Assert.True(bus.Buffers.TryWriteComputeBytes(fontCap, 0, hvgfBytes, out _));
        Assert.True(bus.Buffers.TryAllocate(0, 4096, CapPermissions.Read | CapPermissions.Write, 2 * 1024 * 1024, out var utfCap, out _));
        // Stage RFC 3629 invalid UTF-8 test vectors.
        Assert.True(bus.Buffers.TryWriteComputeBytes(utfCap, 0, [0xC0, 0xAF], out _));
        Assert.True(bus.Buffers.TryWriteComputeBytes(utfCap, 16, [0xED, 0xA0, 0x80], out _));
        Assert.True(bus.Buffers.TryWriteComputeBytes(utfCap, 32, [0xF4, 0x90, 0x80, 0x80], out _));
        Assert.True(bus.Buffers.TryWriteComputeBytes(utfCap, 48, [0xC2, (byte)'A'], out _));

        var tile0 = sim.GetTile(0);
        var args = PackTuple(tile0, [
            sim.CreateBufferCapability(0, fontCap.BufferId, fontCap.Generation, CapPermissions.Read | CapPermissions.Write),
            tile0.AllocateImmU32Node(fontCap.BufferId),
            tile0.AllocateImmU32Node(fontCap.Generation),
            tile0.AllocateImmU32Node((uint)hvgfBytes.Length),
            sim.CreateBufferCapability(0, utfCap.BufferId, utfCap.Generation, CapPermissions.Read | CapPermissions.Write),
            tile0.AllocateImmU32Node(utfCap.BufferId),
            tile0.AllocateImmU32Node(utfCap.Generation),
        ]);
        tile0.LoadTemplateWithRoots(tplIdx, [PortValue.FromSlot(args, PortSlot.Principal), PortValue.FromRoot(0)]);

        var res = sim.RunParallel(maxSteps: 50_000_000, epochBatchSize: 128);
        Assert.True(res.ReachedNormalForm, $"Typography audit did not reach normal form (interactions={res.TotalInteractions}).");
        var val = sim.ReadRootValue(0);
        Assert.True(val.Kind == SimValueKind.U64, $"Expected U64, got {val}");
        Assert.Equal(127UL, val.AsU64());
    }

    [Fact]
    public void Finding10_13_SecretRedactionPatterns_ContactsDragSafety_NonceHistory_BruteForceBurn_And_AppGuards_On_8x8_Chip()
    {
        const string driver = """
            import ux/scene_graph as sg
            import ux/input_router as ir
            import apps/core_shell as apps

            func Main yields bool
                var status = apps.NewSystemStatusApp()

                // Finding #10a: Oversized len=100 clamps cleanly to 32 (zero OOB crash!) AND "PASS=hunter2" is redacted!
                var m1 : Array[32, u8] = mut [32u8; 32]
                m1[0] = 80u8
                m1[1] = 65u8
                m1[2] = 83u8
                m1[3] = 83u8
                m1[4] = 61u8
                m1[5] = 104u8
                m1[6] = 117u8
                m1[7] = 110u8
                m1[8] = 116u8
                m1[9] = 101u8
                m1[10] = 114u8
                m1[11] = 50u8
                let (r1, o1) = status.RedactMessageBytes(msg = m1, len = 100)
                let ok_r1 = (r1 and (o1[5] == 42u8)) and (o1[11] == 42u8)

                // Finding #10b: "token=xyz" AND "secret=xyz" AND "passphrase: hi" ALL redacted!
                var m2 : Array[32, u8] = mut [32u8; 32]
                m2[0] = 116u8
                m2[1] = 111u8
                m2[2] = 107u8
                m2[3] = 101u8
                m2[4] = 110u8
                m2[5] = 61u8
                m2[6] = 120u8
                m2[7] = 121u8
                m2[8] = 122u8
                m2[9] = 32u8
                m2[10] = 115u8
                m2[11] = 101u8
                m2[12] = 99u8
                m2[13] = 114u8
                m2[14] = 101u8
                m2[15] = 116u8
                m2[16] = 61u8
                m2[17] = 97u8
                m2[18] = 98u8
                m2[19] = 99u8
                let (r2, o2) = status.RedactMessageBytes(msg = m2, len = 20)
                let ok_r2 = ((r2 and (o2[6] == 42u8)) and (o2[8] == 42u8)) and ((o2[17] == 42u8) and (o2[19] == 42u8))

                var m3 : Array[32, u8] = mut [32u8; 32]
                m3[0] = 112u8
                m3[1] = 97u8
                m3[2] = 115u8
                m3[3] = 115u8
                m3[4] = 112u8
                m3[5] = 104u8
                m3[6] = 114u8
                m3[7] = 97u8
                m3[8] = 115u8
                m3[9] = 101u8
                m3[10] = 58u8
                m3[11] = 32u8
                m3[12] = 104u8
                m3[13] = 105u8
                let (r3, o3) = status.RedactMessageBytes(msg = m3, len = 14)
                let ok_r3 = (r3 and (o3[12] == 42u8)) and (o3[13] == 42u8)

                // Finding #13a: ContactsIntroApp checks peer existence & introduced state BEFORE committing drag!
                var contacts = apps.NewContactsIntroApp()
                let _ = contacts.AddPeer(pid = 10u32, balance_uj = 500u64, introduced = false)
                let _ = contacts.AddPeer(pid = 20u32, balance_uj = 500u64, introduced = true)
                var drag = ir.NewTypedDragSession()
                let _ = drag.Begin(src_comp_id = 1u64, drag_tag = ir.DragTagCapabilityCard(), payload = 42u64)
                let drop_unintro = contacts.AcceptDroppedCapabilityCard(drag = borrow! drag, target_peer_id = 10u32)
                let still_active_1 = drag.active
                let drop_missing = contacts.AcceptDroppedCapabilityCard(drag = borrow! drag, target_peer_id = 99u32)
                let still_active_2 = drag.active
                let drop_good = contacts.AcceptDroppedCapabilityCard(drag = borrow! drag, target_peer_id = 20u32)
                let ok_drag_safe = ((((drop_unintro == sg.ErrPermissionDenied()) and still_active_1) and ((drop_missing == sg.ErrNotFound()) and still_active_2)) and ((drop_good == sg.UxOk()) and (not drag.active)))

                // Finding #13b: Multi-nonce burned history + 5-failure brute-force burn!
                let _ = contacts.CreateOfflineIntro(nonce = 1001u64, pass_hash = 0xAAu64)
                let _ = contacts.RedeemOfflineIntro(peer_id = 10u32, nonce = 1001u64, pass_hash = 0xAAu64)
                let _ = contacts.CreateOfflineIntro(nonce = 1002u64, pass_hash = 0xBBu64)
                let _ = contacts.RedeemOfflineIntro(peer_id = 10u32, nonce = 1002u64, pass_hash = 0xBBu64)
                // Reusing older nonce 1001 MUST still be rejected!
                let reuse_old = contacts.CreateOfflineIntro(nonce = 1001u64, pass_hash = 0xCCu64)
                // 5 wrong attempts on nonce 1003 MUST burn it so attempt 6 with right pass_hash fails!
                let _ = contacts.CreateOfflineIntro(nonce = 1003u64, pass_hash = 0xDDu64)
                let _ = contacts.RedeemOfflineIntro(peer_id = 10u32, nonce = 1003u64, pass_hash = 0x01u64)
                let _ = contacts.RedeemOfflineIntro(peer_id = 10u32, nonce = 1003u64, pass_hash = 0x02u64)
                let _ = contacts.RedeemOfflineIntro(peer_id = 10u32, nonce = 1003u64, pass_hash = 0x03u64)
                let _ = contacts.RedeemOfflineIntro(peer_id = 10u32, nonce = 1003u64, pass_hash = 0x04u64)
                let _ = contacts.RedeemOfflineIntro(peer_id = 10u32, nonce = 1003u64, pass_hash = 0x05u64)
                let after_burn = contacts.RedeemOfflineIntro(peer_id = 10u32, nonce = 1003u64, pass_hash = 0xDDu64)
                let ok_nonces = (reuse_old == sg.ErrInvalidArgument()) and (after_burn == sg.ErrPermissionDenied())

                // Finding #13c: GuideApp unprivileged ShowCallout clears guide_overlay_active; LiveVerdandiCode rejects invalid domain!
                var scene = sg.NewGalleryScene()
                scene.guide_overlay_active = true
                var g_unpriv = apps.NewGuideApp(granted_overlay_cap = false)
                let gst = g_unpriv.ShowCallout(scene = borrow! scene, step = 0)
                var code_app = apps.NewLiveVerdandiCodeApp()
                let bad_dom = code_app.SetCodeDomain(requested_domain = 99u8, has_viewer_upgrade_cap = true)
                let ok_guards = (((gst == sg.ErrPermissionDenied()) and (not scene.guide_overlay_active)) and (bad_dom == sg.ErrInvalidArgument()))

                ret ((ok_r1 and ok_r2) and (ok_r3 and ok_drag_safe)) and (ok_nonces and ok_guards)
            end
            """;

        var linked = NativeAppsCatalog.CompileAndLinkWithApps(driver, "audit_apps");
        var container = linked.Container!;

        var cfg = SimulatorConfig.FromProfile(ChipProfileKind.DesktopNative, maxSteps: 20_000_000, enableSpilling: false);
        var sim = new ChipSimulator(container, cfg);
        sim.LoadEntry();
        var simRes = sim.RunParallel(maxSteps: 20_000_000, epochBatchSize: 128);
        Assert.True(simRes.ReachedNormalForm);
        var entryTpl = container.Templates[(int)container.EntryTemplateIndex!.Value];
        var outVal = entryTpl.RootPortCount >= 2 ? sim.ReadRootValue(1) : simRes.NormalForm;
        Assert.True(outVal.AsBool());
    }
}
