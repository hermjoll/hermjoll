using System.Buffers.Binary;
using System.Reflection;
using System.Text;
using Hermjoll.Native.Apps;
using Hermjoll.Native.UxShell;
using Laeradr.Isa.Model;
using Laeradr.Isa.Validator;
using Laeradr.Peripherals.Bus;
using Laeradr.Peripherals.Display;
using Laeradr.Simulator;
using Laeradr.Simulator.Observability;
using Laeradr.Simulator.Scaled;
using Laeradr.Simulator.Tile;
using Xunit;

namespace Hermjoll.Native.Ux.Tests;

/// <summary>
/// Zero-mock on-chip tests executing pure native Verdandi 3D UX Shell (<c>ux/scene_graph</c>,
/// <c>ux/input_router</c>, <c>ux/hvgf_typography</c>, <c>ux/h3dc_compositor</c>) directly on
/// <c>8x8</c> BSP <see cref="ChipSimulator"/> against live <see cref="DisplayEdgeActor"/>
/// (<see cref="DisplayFeatures.CommandList"/>) and <see cref="ClockEdgeActor"/> hardware edge tiles
/// and the real <c>NotoSans-Hermjoll.hvgf</c> binary container!
/// </summary>
public sealed class NativeUxShellTests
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

    private static SimValue RunPureUxDriverOnChip(
        string driverSource,
        ChipProfileKind profile = ChipProfileKind.DesktopNative,
        ulong maxSteps = 20_000_000)
    {
        var linked = NativeUxShellCatalog.CompileAndLinkWithUxShell(driverSource, "ux_driver");
        var container = linked.Container!;

        var val = IsaValidator.Validate(container, new ValidationOptions(VerifyContentHashes: true, AllowPrivilegedCapConstruction: false));
        Assert.True(val.IsSuccess, string.Join("; ", val.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));

        var cfg = SimulatorConfig.FromProfile(profile, maxSteps: maxSteps, enableSpilling: false);
        var sim = new ChipSimulator(container, cfg);
        sim.LoadEntry();
        var simRes = sim.RunParallel(maxSteps: (long)maxSteps, epochBatchSize: 128);
        Assert.True(simRes.ReachedNormalForm, $"ChipSimulator did not reach normal form (interactions={simRes.TotalInteractions}).");
        var entryTpl = container.Templates[(int)container.EntryTemplateIndex!.Value];
        var outVal = entryTpl.RootPortCount >= 2 ? sim.ReadRootValue(1) : simRes.NormalForm;
        Assert.NotEqual(SimValueKind.Err, outVal.Kind);
        return outVal;
    }

    [Fact]
    public void ArchitectureBoundary_ZeroHostOsReferences_And_AllNativeModulesPassUnprivilegedIsaValidator()
    {
        Assembly[] assemblies =
        [
            typeof(NativeUxShellCatalog).Assembly,
            typeof(NativeAppsCatalog).Assembly,
            typeof(NativeUxShellTests).Assembly,
        ];

        foreach (var asm in assemblies)
        {
            var refs = asm.GetReferencedAssemblies().Select(static r => r.Name ?? string.Empty).ToArray();
            Assert.DoesNotContain(refs, static name => name.StartsWith("Hermjoll.OS.", StringComparison.Ordinal));
            Assert.DoesNotContain(refs, static name => name.StartsWith("Hermjoll.Network.", StringComparison.Ordinal));
        }

        // Also inspect all 4 new .csproj files directly for strict ADR-002 Section 3.2 compliance.
        var root = FindRepoRoot();
        string[] csprojPaths =
        [
            Path.Combine(root, "os-native", "ux-shell", "Hermjoll.Native.UxShell", "Hermjoll.Native.UxShell.csproj"),
            Path.Combine(root, "os-native", "apps", "Hermjoll.Native.Apps", "Hermjoll.Native.Apps.csproj"),
            Path.Combine(root, "os-native", "apps", "Hermjoll.Native.Ux.Tests", "Hermjoll.Native.Ux.Tests.csproj"),
            Path.Combine(root, "benchmarks", "os-native-ux", "Hermjoll.Native.Ux.Benchmarks", "Hermjoll.Native.Ux.Benchmarks.csproj"),
        ];

        foreach (var path in csprojPaths)
        {
            if (File.Exists(path))
            {
                var txt = File.ReadAllText(path);
                Assert.DoesNotContain("Hermjoll.OS.", txt, StringComparison.Ordinal);
                Assert.DoesNotContain("Hermjoll.Network.", txt, StringComparison.Ordinal);
            }
        }

        // Compile and strictly validate EVERY UX + Apps module with AllowPrivilegedCapConstruction = false!
        const string probe = """
            import ux/scene_graph as sg
            import ux/input_router as ir
            import ux/hvgf_typography as typo
            import ux/h3dc_compositor as comp
            import apps/verdandi_mini_compiler as mc
            import apps/core_shell as apps

            func Main yields bool
                let sc = sg.NewGalleryScene()
                let ct = ir.NewContentControlTable()
                let _ = typo.EmptyFontView()
                let _ = apps.NewVaultLockApp(pass_hash = 1u64, start_locked = true)
                ret (sc.CompartmentCount() == 0) and (mc.CompOk() == 0u16) and (comp.H3dcMagic() == 0x4344_3348u32) and (ct.HitTestLocal(target_comp_id = 1u64, local_u = 0.5, local_v = 0.5).hit == false)
            end
            """;

        var linked = NativeAppsCatalog.CompileAndLinkWithApps(probe, "boundary_probe", eliminateDeadTemplates: false);
        Assert.NotNull(linked.Container);
        var val = IsaValidator.Validate(linked.Container!, new ValidationOptions(VerifyContentHashes: true, AllowPrivilegedCapConstruction: false));
        Assert.True(val.IsSuccess, string.Join("; ", val.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void SceneGraph_InputRouter_DragSnapBack_HgalRoundTrip_And_SecurityInvariants_On_8x8_Chip()
    {
        const string driver = """
            import ux/hw_bridge as hw
            import ux/scene_graph as sg
            import ux/input_router as ir

            func RunSceneAndInputSuite
                hgal_cap : u64
                hgal_id : u32
                hgal_gen : u32
            yields u64
                let hgal_buf = hw.MakeUxDmaBuf(
                    cap_handle = hgal_cap,
                    buffer_id = hgal_id,
                    generation = hgal_gen,
                    byte_length = 4096u32,
                    permissions = 24u16,
                    owner_actor_id = 0u32)

                var scene = sg.NewGalleryScene()
                let ok_geom = ((sg.CylinderRadiusMeters() == 5.0) and (sg.SlotPitchDeg() == 16.0)) and ((sg.DefaultCameraFovDeg() == 48.0) and (sg.NominalSurfaceWidthPx() == 390))

                // 1. Non-clumping RememberedSlot placement + explicit overlap rejection!
                let p1 = scene.PlaceCompartment(new_comp_id = 10u64, gallery_id = 0u32, persona_id_val = 1u32, app_kind = 5u8, col = 0, row = 1, title_hash = 0x1111u64)
                let p2 = scene.PlaceCompartment(new_comp_id = 20u64, gallery_id = 0u32, persona_id_val = 1u32, app_kind = 6u8, col = 1, row = 1, title_hash = 0x2222u64)
                let p3 = scene.PlaceCompartment(new_comp_id = 30u64, gallery_id = 0u32, persona_id_val = 2u32, app_kind = 7u8, col = -1, row = 1, title_hash = 0x3333u64)
                let p_dup = scene.PlaceCompartment(new_comp_id = 40u64, gallery_id = 0u32, persona_id_val = 1u32, app_kind = 3u8, col = 1, row = 1, title_hash = 0x4444u64)
                let ok_place = (((p1 == sg.UxOk()) and (p2 == sg.UxOk())) and ((p3 == sg.UxOk()) and (p_dup == sg.ErrSlotOverlap())))

                // 2. Drag preview with neighbor displacement + exact snap-back when destination moves away + Esc cancel!
                let bd = scene.BeginDrag(target_comp_id = 10u64)
                // InputLockGuard MUST block pointer clicks and ordinary keys while dragging!
                let (lock_st, _) = ir.DispatchPointerClick(scene = borrow! scene, screen_x = 640.0, screen_y = 360.0, vp_w = 1280, vp_h = 720)
                let pv1 = scene.PreviewDrag(dest_col = 1, dest_row = 1)
                let (_, c20_disp, _) = scene.GetCompartmentSlot(target_comp_id = 20u64)
                // Move drag preview to empty slot (2, 1): neighbor 20 MUST snap back exactly to (1, 1)!
                let pv2 = scene.PreviewDrag(dest_col = 2, dest_row = 1)
                let (_, c20_snap, r20_snap) = scene.GetCompartmentSlot(target_comp_id = 20u64)
                // Press Esc via RouteKeyEvent: MUST cancel drag and restore 10 to (0, 1) and release InputLockGuard!
                let esc_res = ir.RouteKeyEvent(scene = borrow! scene, key_code = ir.KeyEscape(), modifiers = ir.ModNone())
                let (_, c10_rest, r10_rest) = scene.GetCompartmentSlot(target_comp_id = 10u64)
                let ok_drag = (((((bd == sg.UxOk()) and (lock_st == sg.ErrInputLocked())) and ((pv1 == sg.UxOk()) and (c20_disp == 2))) and (((pv2 == sg.UxOk()) and (c20_snap == 1)) and ((r20_snap == 1) and (esc_res.action == ir.KeyActionCancelEsc())))) and ((c10_rest == 0) and (r10_rest == 1) and (not scene.input_lock_active)))

                // 3. Middle-drag yaw orbit + vertical Y-axis translation (no Y-rotation!), wheel FOV zoom [24, 118], CenterOnCompartment!
                let yaw0 = scene.camera_yaw_deg
                let y0 = scene.camera_y_m
                scene.MiddleDragOrbitPan(dx_px = 50.0, dy_px = 25.0)
                let moved_ok = (scene.camera_yaw_deg != yaw0) and (scene.camera_y_m > y0)
                let z_hi = scene.WheelFovZoom(delta_deg = 200.0)
                let z_lo = scene.WheelFovZoom(delta_deg = -300.0)
                let _ = scene.WheelFovZoom(delta_deg = 24.0)
                let cen = scene.CenterOnCompartment(target_comp_id = 20u64)
                let ok_cam = ((moved_ok and (z_hi == 118.0)) and ((z_lo == 24.0) and (cen == sg.UxOk()))) and ((scene.camera_yaw_deg - 16.0).Abs() < 0.01)

                // 4. Content Well allowlist rejects spoofed Chrome* kinds & out-of-range bounds; Chrome header hit-test works!
                var ctrls = ir.NewContentControlTable()
                let ok_btn = ctrls.RegisterControl(owner_comp_id = 10u64, control_id = 1u32, kind = ir.CtrlButton(), rect_u = 0.1, rect_v = 0.25, rect_w = 0.3, rect_h = 0.12)
                let bad_spoof = ctrls.RegisterControl(owner_comp_id = 10u64, control_id = 2u32, kind = ir.CtrlChromeClose(), rect_u = 0.8, rect_v = 0.2, rect_w = 0.1, rect_h = 0.1)
                let bad_hdr = ctrls.RegisterControl(owner_comp_id = 10u64, control_id = 3u32, kind = ir.CtrlButton(), rect_u = 0.1, rect_v = 0.02, rect_w = 0.2, rect_h = 0.08)
                let hit_chrome = ctrls.HitTestLocal(target_comp_id = 10u64, local_u = 0.48, local_v = 0.05)
                let hit_btn = ctrls.HitTestLocal(target_comp_id = 10u64, local_u = 0.20, local_v = 0.30)
                let ok_ctrl = ((((ok_btn == sg.UxOk()) and (bad_spoof == sg.ErrPermissionDenied())) and (bad_hdr == sg.ErrInvalidArgument())) and ((hit_chrome.hit and (hit_chrome.control_kind == ir.CtrlChromeNotes())) and (hit_btn.hit and (hit_btn.control_id == 1u32))))

                // 5. Focus, Zero Focus Stealing, Focused-Only Alt Semantic Overlay, Ctrl+N Companion Sheet without bumping Layer 1!
                let _ = scene.CenterOnCompartment(target_comp_id = 10u64)
                let (clk_st, clk_hit) = ir.DispatchPointerClick(scene = borrow! scene, screen_x = 640.0, screen_y = 360.0, vp_w = 1280, vp_h = 720)
                // Background compartment 20 requests attention -> MUST NOT steal focus from 10!
                let _ = scene.SignalAttention(target_comp_id = 20u64, urgency = sg.AttentionActionRequired())
                let alt_res = ir.RouteKeyEvent(scene = borrow! scene, key_code = ir.KeyAlt(), modifiers = ir.ModAlt())
                let ctrl_n = ir.RouteKeyEvent(scene = borrow! scene, key_code = ir.KeyN(), modifiers = ir.ModCtrl())
                let (_, c10_after_sheet, _) = scene.GetCompartmentSlot(target_comp_id = 10u64)
                let ok_focus = (((((clk_st == sg.UxOk()) and clk_hit.hit) and (scene.focused_comp_id == 10u64)) and ((alt_res.action == ir.KeyActionToggleSemanticOverlay()) and scene.semantic_overlay_active)) and (((ctrl_n.action == ir.KeyActionOpenNotesSheet()) and (scene.ActiveSheetCount() == 1)) and (c10_after_sheet == 0)))

                // 5b. Unfocused Alt MUST NOT toggle semantic overlay; Ctrl+L/K/H open Log/Code/History sheets; AttenuationCard traps Layer 2 clicks; SwitchGallery & DeviceProfile work!
                let prev_focus = scene.focused_comp_id
                scene.focused_comp_id = 0u64
                scene.semantic_overlay_active = false
                let alt_unfocused = ir.RouteKeyEvent(scene = borrow! scene, key_code = ir.KeyAlt(), modifiers = ir.ModAlt())
                scene.focused_comp_id = prev_focus
                let ctrl_l = ir.RouteKeyEvent(scene = borrow! scene, key_code = ir.KeyL(), modifiers = ir.ModCtrl())
                let ctrl_k = ir.RouteKeyEvent(scene = borrow! scene, key_code = ir.KeyK(), modifiers = ir.ModCtrl())
                let ctrl_h = ir.RouteKeyEvent(scene = borrow! scene, key_code = ir.KeyH(), modifiers = ir.ModCtrl())
                scene.attenuation_card_active = true
                let att_trap = ir.HitTestScreen(scene = borrow! scene, screen_x = 120.0, screen_y = 120.0, vp_w = 1280, vp_h = 720)
                scene.attenuation_card_active = false
                let sw_g = scene.SwitchGallery(next_gallery_id = 1u32)
                let sw_back = scene.SwitchGallery(next_gallery_id = 0u32)
                let dp_phone = scene.SetDeviceProfile(profile = sg.DeviceProfilePhone())
                let dp_desk = scene.SetDeviceProfile(profile = sg.DeviceProfileDesktop())
                let ok_extras = (((((not alt_unfocused.dispatched) and (not scene.semantic_overlay_active)) and ((ctrl_l.action == ir.KeyActionOpenLogSheet()) and (ctrl_k.action == ir.KeyActionOpenCodeSheet()))) and ((ctrl_h.action == ir.KeyActionOpenHistorySheet()) and (att_trap.is_attenuation_card and (att_trap.layer == sg.ZLayerTransientSheet())))) and (((sw_g == sg.UxOk()) and (sw_back == sg.UxOk())) and ((dp_phone == sg.UxOk()) and (dp_desk == sg.UxOk()))))

                // 6. Strict Pre-3D Vault Lock isolation via Super+L: keys & clicks NEVER reach Layer 1!
                let lock_key = ir.RouteKeyEvent(scene = borrow! scene, key_code = ir.KeyL(), modifiers = ir.ModSuper())
                let isolated_key = ir.RouteKeyEvent(scene = borrow! scene, key_code = ir.KeyN(), modifiers = ir.ModCtrl())
                let locked_hit_center = ir.HitTestScreen(scene = borrow! scene, screen_x = 640.0, screen_y = 360.0, vp_w = 1280, vp_h = 720)
                let locked_hit_corner = ir.HitTestScreen(scene = borrow! scene, screen_x = 20.0, screen_y = 20.0, vp_w = 1280, vp_h = 720)
                let ok_vault_iso = ((((lock_key.action == ir.KeyActionLockVault()) and scene.vault_locked) and (isolated_key.action == ir.KeyActionVaultKey())) and ((scene.ActiveSheetCount() == 0) and (locked_hit_center.hud_control == ir.HudVaultUnlockCard()) and (not locked_hit_corner.hit)))

                // 7. Unlock + Persona filter hiding Persona 2 + "HGAL" binary snapshot encode/decode round-trip + corrupt rejection!
                scene.SetVaultLocked(locked = false)
                let _ = scene.SetPersonaFilter(pid = 2u32, visible = false, audio_muted = true)
                let p30_hidden = not scene.IsPersonaVisible(pid = 2u32)
                let p30_muted = scene.IsPersonaAudioMuted(pid = 2u32)
                let (enc_st, enc_len) = scene.EncodeHgalSnapshot(buf = hgal_buf, offset = 0u32)
                let (dec_st, restored) = sg.DecodeHgalSnapshot(buf = hgal_buf, offset = 0u32, byte_len = enc_len)
                // Negative control: corrupt HGAL magic STRICTLY AFTER Decode completes (data-dependent barrier)!
                var bad_hgal : u16 = sg.UxOk()
                if (dec_st == sg.UxOk()) and (restored.CompartmentCount() == 3) then
                    let corrupt_tok = hgal_buf.StoreU32(offset = 0u32, value = 0xDEAD_BEEFu32)
                    if corrupt_tok == 0u64 then
                        let (bh, _) = sg.DecodeHgalSnapshot(buf = hgal_buf, offset = 0u32, byte_len = enc_len)
                        bad_hgal = bh
                    end
                end
                let ok_hgal = (((((p30_hidden and p30_muted) and (enc_st == sg.UxOk())) and ((dec_st == sg.UxOk()) and (restored.CompartmentCount() == 3))) and ((not restored.IsPersonaVisible(pid = 2u32)) and restored.IsPersonaAudioMuted(pid = 2u32))) and (bad_hgal == sg.ErrInvalidArgument()))

                var mask : u64 = 0u64
                if ok_geom then mask = mask + 1u64 end
                if ok_place then mask = mask + 2u64 end
                if ok_drag then mask = mask + 4u64 end
                if ok_cam then mask = mask + 8u64 end
                if ok_ctrl then mask = mask + 16u64 end
                if ok_focus then mask = mask + 32u64 end
                if ok_vault_iso then mask = mask + 64u64 end
                if ok_hgal then mask = mask + 128u64 end
                if ok_extras then mask = mask + 256u64 end
                ret mask
            end

            func Main yields u64
                ret 0u64
            end
            """;

        var linked = NativeUxShellCatalog.CompileAndLinkWithUxShell(
            driver,
            driverNamespace: "ux_scene_test",
            extraRootTemplates: ["Main", "RunSceneAndInputSuite"]);
        var container = linked.Container!;

        var cfg = SimulatorConfig.FromProfile(ChipProfileKind.DesktopNative, maxSteps: 20_000_000, enableSpilling: false);
        var sim = new ChipSimulator(container, cfg);
        var bus = new PeripheralBus(sim, enableReplayRecording: false);
        Assert.True(bus.Buffers.TryAllocate(0, 4096, CapPermissions.Read | CapPermissions.Write, 65536, out var hgalCap, out _));

        var tplIdx = FindTemplate(container, "RunSceneAndInputSuite");
        var tile0 = sim.GetTile(0);
        var args = PackTuple(tile0, [
            sim.CreateBufferCapability(0, hgalCap.BufferId, hgalCap.Generation, CapPermissions.Read | CapPermissions.Write),
            tile0.AllocateImmU32Node(hgalCap.BufferId),
            tile0.AllocateImmU32Node(hgalCap.Generation),
        ]);
        tile0.LoadTemplateWithRoots(tplIdx, [PortValue.FromSlot(args, PortSlot.Principal), PortValue.FromRoot(0)]);

        var res = sim.RunParallel(maxSteps: 20_000_000, epochBatchSize: 128);
        Assert.True(res.ReachedNormalForm, $"Scene/input suite did not reach normal form (interactions={res.TotalInteractions}).");
        var val = sim.ReadRootValue(0);
        Assert.True(val.Kind == SimValueKind.U64, $"Expected U64, got {val}");
        Assert.Equal(511UL, val.AsU64());
    }

    [Fact]
    public void RealNotoSansHvgf_Parse_BinarySearchCmap_BidiIpv4_LatinDiacritics_ArabicLamHarakatAlef_And_CorruptRejection_On_8x8_Chip()
    {
        var hvgfPath = Path.Combine(FindRepoRoot(), "os", "ux-shell", "Hermjoll.OS.UxShell", "Assets", "NotoSans-Hermjoll.hvgf");
        Assert.True(File.Exists(hvgfPath), $"Missing HVGF asset: {hvgfPath}");
        var hvgfBytes = File.ReadAllBytes(hvgfPath);

        const string driver = """
            import ux/hw_bridge as hw
            import ux/scene_graph as sg
            import ux/hvgf_typography as typo

            func RunHvgfSuite
                font_cap : u64
                font_id : u32
                font_gen : u32
                font_len : u32
                sdf_cap : u64
                sdf_id : u32
                sdf_gen : u32
            yields u64
                let fbuf = hw.MakeUxDmaBuf(
                    cap_handle = font_cap,
                    buffer_id = font_id,
                    generation = font_gen,
                    byte_length = ((font_len + 63u32) / 64u32) * 64u32,
                    permissions = 24u16,
                    owner_actor_id = 0u32)
                let sbuf = hw.MakeUxDmaBuf(
                    cap_handle = sdf_cap,
                    buffer_id = sdf_id,
                    generation = sdf_gen,
                    byte_length = 4096u32,
                    permissions = 24u16,
                    owner_actor_id = 0u32)

                // 1. Parse real 407 KiB NotoSans-Hermjoll.hvgf directly from DMA BufferCap!
                let (pst, font) = typo.ParseHvgfContainer(buf = fbuf, base_offset = 0u32, byte_len = font_len)
                let g_A = typo.LookupGlyph(buf = fbuf, font = font, codepoint = 0x0041u32)
                let g_zero = typo.LookupGlyph(buf = fbuf, font = font, codepoint = 0x0030u32)
                let g_missing = typo.LookupGlyph(buf = fbuf, font = font, codepoint = 0x0010_FFF0u32)
                let ok_parse = (((pst == sg.UxOk()) and font.valid) and ((font.glyph_count > 100u32) and (g_A > 0u32))) and ((g_zero > 0u32) and (g_missing == 0u32))

                // 2. LTR IPv4 & port "127.0.0.1:4318" MUST stay strictly LTR (visual_order[k] == k, level == 0)!
                var ip_cps : Array[64, u32] = mut [0u32; 64]
                ip_cps[0] = 49u32  // '1'
                ip_cps[1] = 50u32  // '2'
                ip_cps[2] = 55u32  // '7'
                ip_cps[3] = 46u32  // '.'
                ip_cps[4] = 48u32  // '0'
                ip_cps[5] = 46u32  // '.'
                ip_cps[6] = 48u32  // '0'
                ip_cps[7] = 46u32  // '.'
                ip_cps[8] = 49u32  // '1'
                ip_cps[9] = 58u32  // ':'
                ip_cps[10] = 52u32 // '4'
                ip_cps[11] = 51u32 // '3'
                ip_cps[12] = 49u32 // '1'
                ip_cps[13] = 56u32 // '8'
                let ip_run = typo.ShapeCodepoints(buf = fbuf, font = font, cps = ip_cps, cp_count = 14, max_width_fu = 0)
                var ip_ltr : bool = (not ip_run.is_rtl_base) and (ip_run.glyph_count == 14)
                var k : i32 = 0
                while k < 14 do
                    if (ip_run.visual_order[k] != k) or (ip_run.bidi_levels[k] != 0u8) then
                        ip_ltr = false
                    end
                    k = k + 1
                end

                // 3. Latin combining diacritic ("e" + U+0301 acute) -> single UAX #29 grapheme cluster + mark attached!
                var lat_cps : Array[64, u32] = mut [0u32; 64]
                lat_cps[0] = 0x0065u32 // 'e'
                lat_cps[1] = 0x0301u32 // combining acute accent
                lat_cps[2] = 0x0020u32 // ' '
                lat_cps[3] = 0x0041u32 // 'A'
                let lat_run = typo.ShapeCodepoints(buf = fbuf, font = font, cps = lat_cps, cp_count = 4, max_width_fu = 800)
                let ok_lat = (((lat_run.grapheme_count == 3) and (lat_run.is_mark[1] == 1u8)) and (lat_run.x_advances[1] == 0)) and (lat_run.line_count >= 2)

                // 4. RTL Arabic contextual joining + mandatory Lam (U+0644) + Fatha harakat (U+064E) + Alef (U+0627) + embedded digits "42"!
                var arb_cps : Array[64, u32] = mut [0u32; 64]
                arb_cps[0] = 0x0644u32 // Lam
                arb_cps[1] = 0x064Eu32 // Fatha (transparent harakat between Lam and Alef!)
                arb_cps[2] = 0x0627u32 // Alef
                arb_cps[3] = 0x0020u32 // Space
                arb_cps[4] = 0x0034u32 // '4'
                arb_cps[5] = 0x0032u32 // '2'
                let arb_run = typo.ShapeCodepoints(buf = fbuf, font = font, cps = arb_cps, cp_count = 6, max_width_fu = 0)
                // Embedded digits inside RTL run get level 2 so '4' still precedes '2' visually!
                let ok_arb = ((arb_run.is_rtl_base and (arb_run.glyph_count >= 4)) and (arb_run.bidi_levels[arb_run.glyph_count - 1] == 2u8)) and (arb_run.bidi_levels[arb_run.glyph_count - 2] == 2u8)

                // 5. Analytical Bezier SDF rasterizer produces non-zero interior & exterior contrast from real NotoSans 'A'!
                let sdf_len = typo.RasterizeHvgfGlyphSdf(font_buf = fbuf, font = font, glyph_id = g_A, dst_buf = sbuf, dst_offset = 0u32, tile_w = 10, tile_h = 12)
                var has_hi : bool = false
                var has_lo : bool = false
                var si : u32 = 0u32
                while si < sdf_len do
                    let pv = sbuf.LoadU8(offset = si)
                    if pv > 140u8 then has_hi = true end
                    if pv < 110u8 then has_lo = true end
                    si = si + 1u32
                end
                let ok_sdf = (sdf_len == 120u32) and (has_hi and has_lo)

                // 6. Negative controls: corrupt HVGF magic & truncated buffer MUST fail closed!
                let bad_tok = sbuf.StoreU32(offset = 1024u32, value = 0xBAD0_BAD0u32)
                var bad_magic : u16 = sg.UxOk()
                if bad_tok == 0u64 then
                    let (bm, _) = typo.ParseHvgfContainer(buf = sbuf, base_offset = 1024u32, byte_len = 64u32)
                    bad_magic = bm
                end
                let (bad_trunc, _) = typo.ParseHvgfContainer(buf = fbuf, base_offset = 0u32, byte_len = 64u32)
                let ok_neg = (bad_magic == sg.ErrInvalidArgument()) and (bad_trunc == sg.ErrInvalidArgument())

                if ((ok_parse and ip_ltr) and (ok_lat and ok_arb)) and (ok_sdf and ok_neg) then
                    ret 1u64
                end
                ret 0u64
            end

            func Main yields u64
                ret 0u64
            end
            """;

        var linked = NativeUxShellCatalog.CompileAndLinkWithUxShell(
            driver,
            driverNamespace: "ux_hvgf_test",
            extraRootTemplates: ["Main", "RunHvgfSuite"]);
        var container = linked.Container!;

        var cfg = SimulatorConfig.FromProfile(ChipProfileKind.DesktopNative, maxSteps: 30_000_000, enableSpilling: false);
        var sim = new ChipSimulator(container, cfg);
        var bus = new PeripheralBus(sim, enableReplayRecording: false);
        Assert.True(bus.Buffers.TryAllocate(0, (ulong)hvgfBytes.Length, CapPermissions.Read | CapPermissions.Write, 2 * 1024 * 1024, out var fontCap, out _));
        Assert.True(bus.Buffers.TryWriteComputeBytes(fontCap, 0, hvgfBytes, out _));
        Assert.True(bus.Buffers.TryAllocate(0, 4096, CapPermissions.Read | CapPermissions.Write, 2 * 1024 * 1024, out var sdfCap, out _));

        var tplIdx = FindTemplate(container, "RunHvgfSuite");
        var tile0 = sim.GetTile(0);
        var args = PackTuple(tile0, [
            sim.CreateBufferCapability(0, fontCap.BufferId, fontCap.Generation, CapPermissions.Read | CapPermissions.Write),
            tile0.AllocateImmU32Node(fontCap.BufferId),
            tile0.AllocateImmU32Node(fontCap.Generation),
            tile0.AllocateImmU32Node((uint)hvgfBytes.Length),
            sim.CreateBufferCapability(0, sdfCap.BufferId, sdfCap.Generation, CapPermissions.Read | CapPermissions.Write),
            tile0.AllocateImmU32Node(sdfCap.BufferId),
            tile0.AllocateImmU32Node(sdfCap.Generation),
        ]);
        tile0.LoadTemplateWithRoots(tplIdx, [PortValue.FromSlot(args, PortSlot.Principal), PortValue.FromRoot(0)]);

        var res = sim.RunParallel(maxSteps: 30_000_000, epochBatchSize: 128);
        Assert.True(res.ReachedNormalForm, $"HVGF suite did not reach normal form (interactions={res.TotalInteractions}).");
        var val = sim.ReadRootValue(0);
        Assert.True(val.Kind == SimValueKind.U64, $"Expected U64, got {val}");
        Assert.Equal(1UL, val.AsU64());
    }

    [Fact]
    public void LiveDisplayEdgeActor_H3dcV1_VaultLockedBlank_UnlockedGallery_HighContrast_And_BitIdenticalDeterminism_On_8x8_Chip()
    {
        var hvgfPath = Path.Combine(FindRepoRoot(), "os", "ux-shell", "Hermjoll.OS.UxShell", "Assets", "NotoSans-Hermjoll.hvgf");
        var hvgfBytes = File.ReadAllBytes(hvgfPath);

        const string driver = """
            import std/math as math
            import ux/hw_bridge as hw
            import ux/scene_graph as sg
            import ux/input_router as ir
            import ux/hvgf_typography as typo
            import ux/h3dc_compositor as comp

            // Mode 0 = Vault Locked blank space, Mode 1 = Unlocked LightAtelier 3D Gallery (+ real HVGF glyphs + live Clock),
            // Mode 2 = Unlocked HighContrast (zero drop shadows!).
            func RenderFrameOnChip
                display_cap : u64
                clock_cap : u64
                cmd_cap : u64
                cmd_id : u32
                cmd_gen : u32
                fb_cap : u64
                fb_id : u32
                fb_gen : u32
                fb_bytes : u32
                font_cap : u64
                font_id : u32
                font_gen : u32
                font_len : u32
                mode : u32
            yields u64
                let cmd_buf = hw.MakeUxDmaBuf(
                    cap_handle = cmd_cap, buffer_id = cmd_id, generation = cmd_gen,
                    byte_length = 65536u32, permissions = 24u16, owner_actor_id = 0u32)
                let fb_buf = hw.MakeUxDmaBuf(
                    cap_handle = fb_cap, buffer_id = fb_id, generation = fb_gen,
                    byte_length = fb_bytes, permissions = 24u16, owner_actor_id = 0u32)
                let f_buf = hw.MakeUxDmaBuf(
                    cap_handle = font_cap, buffer_id = font_id, generation = font_gen,
                    byte_length = ((font_len + 63u32) / 64u32) * 64u32, permissions = 24u16, owner_actor_id = 0u32)

                let (pst, font) = typo.ParseHvgfContainer(buf = f_buf, base_offset = 0u32, byte_len = font_len)
                if pst != sg.UxOk() then
                    ret 0u64
                end

                // Read live JulianDate from ClockEdgeActor!
                let (clk_st, live_jd, _) = hw.ClockReadJulianNow(clock_cap = clock_cap)
                if clk_st != 0u32 then
                    ret 0u64
                end

                var scene = sg.NewGalleryScene()
                let _ = scene.PlaceCompartment(new_comp_id = 1u64, gallery_id = 0u32, persona_id_val = 1u32, app_kind = 5u8, col = 0, row = 1, title_hash = 0x1001u64)
                let _ = scene.PlaceCompartment(new_comp_id = 2u64, gallery_id = 0u32, persona_id_val = 1u32, app_kind = 7u8, col = 1, row = 1, title_hash = 0x1002u64)
                scene.focused_comp_id = 1u64

                var a11y = ir.MakeAccessibilitySettings(high_contrast = false, reduced_motion = false, text_scale = 1.0)
                if mode == 0u32 then
                    scene.SetVaultLocked(locked = true)
                elsif mode == 2u32 then
                    let _ = scene.SetTheme(theme = sg.ThemeHighContrast())
                    a11y = ir.MakeAccessibilitySettings(high_contrast = true, reduced_motion = true, text_scale = 1.25)
                end

                let res = comp.ComposeAndPresentFrame(
                    display_cap = display_cap,
                    scene = scene,
                    a11y = a11y,
                    jd = live_jd,
                    cmd_buf = cmd_buf,
                    fb_buf = fb_buf,
                    font_buf = f_buf,
                    font = font,
                    use_hvgf_font = (mode == 1u32),
                    vp_w = 640,
                    vp_h = 360)

                if not res.ok then
                    ret 0u64
                end
                if mode == 0u32 then
                    if (not res.vault_blank_mode) or (res.compartment_cards != 0u32) then
                        ret 0u64
                    end
                elsif mode == 1u32 then
                    if ((res.vault_blank_mode or (res.compartment_cards != 2u32)) or (res.shadow_commands == 0u32)) or (res.glyph_commands == 0u32) then
                        ret 0u64
                    end
                elsif mode == 2u32 then
                    if (res.shadow_commands != 0u32) or (res.compartment_cards != 2u32) then
                        ret 0u64
                    end
                end

                ret res.commands_executed
            end

            func Main yields u64
                ret 0u64
            end
            """;

        var linked = NativeUxShellCatalog.CompileAndLinkWithUxShell(
            driver,
            driverNamespace: "ux_h3dc_live",
            extraRootTemplates: ["Main", "RenderFrameOnChip"]);
        var container = linked.Container!;
        var tplIdx = FindTemplate(container, "RenderFrameOnChip");

        (ContentHash Hash, ulong CmdsExecuted, byte[] Pixels) ExecuteRender(uint mode)
        {
            var cfg = SimulatorConfig.FromProfile(ChipProfileKind.DesktopNative, maxSteps: 30_000_000, enableSpilling: false);
            var sim = new ChipSimulator(container, cfg);
            sim.ClockActor.SetUtcSource(static () => JulianDate.FromDateTimeOffset(new DateTimeOffset(2026, 12, 12, 17, 30, 0, TimeSpan.Zero)));
            var bus = new PeripheralBus(sim, enableReplayRecording: false);
            var display = new DisplayEdgeActor(
                bus.Directory.AllocatePeripheralActorId(),
                bus.Buffers,
                sim.ClockActor,
                features: DisplayFeatures.CommandList | DisplayFeatures.DirtyRect | DisplayFeatures.Mailbox | DisplayFeatures.DynamicResize | DisplayFeatures.HotplugConnector);
            var dispDesc = bus.AttachPeripheral(display);
            _ = bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, dispDesc.DeviceId);
            Assert.True(display.SetDynamicViewportSize(640, 360));

            var fbSize = (ulong)display.ActiveMode.StrideBytes * display.ActiveMode.Height;
            Assert.True(bus.Buffers.TryAllocate(0, 65536, CapPermissions.Read | CapPermissions.Write, 8 * 1024 * 1024, out var cmdCap, out _));
            Assert.True(bus.Buffers.TryAllocate(0, fbSize, CapPermissions.Read | CapPermissions.Write, 8 * 1024 * 1024, out var fbCap, out _));
            Assert.True(bus.Buffers.TryAllocate(0, (ulong)hvgfBytes.Length, CapPermissions.Read | CapPermissions.Write, 8 * 1024 * 1024, out var fontCap, out _));
            Assert.True(bus.Buffers.TryWriteComputeBytes(fontCap, 0, hvgfBytes, out _));

            var tile0 = sim.GetTile(0);
            var args = PackTuple(tile0, [
                sim.CreateBootCapability(0, display.ActorId, CapPermissions.All),
                sim.CreateBootCapability(0, sim.ClockActor.ActorId, CapPermissions.All),
                sim.CreateBufferCapability(0, cmdCap.BufferId, cmdCap.Generation, CapPermissions.Read | CapPermissions.Write),
                tile0.AllocateImmU32Node(cmdCap.BufferId),
                tile0.AllocateImmU32Node(cmdCap.Generation),
                sim.CreateBufferCapability(0, fbCap.BufferId, fbCap.Generation, CapPermissions.Read | CapPermissions.Write),
                tile0.AllocateImmU32Node(fbCap.BufferId),
                tile0.AllocateImmU32Node(fbCap.Generation),
                tile0.AllocateImmU32Node((uint)fbCap.ByteLength),
                sim.CreateBufferCapability(0, fontCap.BufferId, fontCap.Generation, CapPermissions.Read | CapPermissions.Write),
                tile0.AllocateImmU32Node(fontCap.BufferId),
                tile0.AllocateImmU32Node(fontCap.Generation),
                tile0.AllocateImmU32Node((uint)hvgfBytes.Length),
                tile0.AllocateImmU32Node(mode),
            ]);
            tile0.LoadTemplateWithRoots(tplIdx, [PortValue.FromSlot(args, PortSlot.Principal), PortValue.FromRoot(0)]);

            var res = sim.RunParallel(maxSteps: 30_000_000, epochBatchSize: 128);
            Assert.True(res.ReachedNormalForm, $"H3DC render mode={mode} did not reach normal form.");
            var val = sim.ReadRootValue(0);
            Assert.Equal(SimValueKind.U64, val.Kind);
            Assert.True(val.AsU64() > 0UL, $"H3DC render mode={mode} failed inside native Verdandi.");
            Assert.Equal(1UL, display.FrameSequence);
            display.CopyFrontBufferSnapshot(out _, out var pixels);
            return (display.ComputeFrontBufferSha256(), val.AsU64(), pixels);
        }

        // 1. Pre-3D Vault Lock blank space: non-zero deterministic pixels, bit-identical across repeated runs,
        //    and top-left corner (where UTC Clock HUD would sit if unlocked) is PURE blank backdrop!
        var locked1 = ExecuteRender(0u);
        var locked2 = ExecuteRender(0u);
        Assert.Equal(locked1.Hash, locked2.Hash);
        Assert.NotEqual(ContentHash.Zero, locked1.Hash);
        // Pixel (16, 16) in locked mode MUST be LightAtelier backdrop (236, 233, 226, 255) — zero HUD clock/switcher!
        var topLeftOffset = (16 * 640 * 4) + (16 * 4);
        Assert.Equal(236, locked1.Pixels[topLeftOffset + 0]);
        Assert.Equal(233, locked1.Pixels[topLeftOffset + 1]);
        Assert.Equal(226, locked1.Pixels[topLeftOffset + 2]);

        // 2. Unlocked Atelier 3D Gallery with real NotoSans-Hermjoll.hvgf glyphs & live Clock HUD:
        //    bit-identical across repeated runs AND distinct from Vault Locked!
        var unlocked1 = ExecuteRender(1u);
        var unlocked2 = ExecuteRender(1u);
        Assert.Equal(unlocked1.Hash, unlocked2.Hash);
        Assert.NotEqual(locked1.Hash, unlocked1.Hash);

        // 3. HighContrast theme: strictly 0 drop-shadow commands emitted and distinct framebuffer!
        var highContrast = ExecuteRender(2u);
        Assert.NotEqual(unlocked1.Hash, highContrast.Hash);
        // Pixel (0, 0) in HighContrast is pure black (0, 0, 0, 255).
        Assert.Equal(0, highContrast.Pixels[0]);
        Assert.Equal(0, highContrast.Pixels[1]);
        Assert.Equal(0, highContrast.Pixels[2]);
        Assert.Equal(255, highContrast.Pixels[3]);
    }

    [Fact]
    public void HsdfAtlas_ParseValidation_NegativeControls_ProportionalMetrics_And_BilinearRender_On_8x8_Chip()
    {
        // Build deterministic canonical 99,872-byte "HSDF" v1 proportional & monospace atlases with smooth 32x32 SDF tiles.
        static byte[] BuildSyntheticHsdfAtlas(bool monospace)
        {
            const uint magic = 0x4644_5348u; // "HSDF"
            const ushort tileSize = 32;
            const ushort upem = 1000;
            const ushort glyphCount = 96;
            const uint metricsOff = 32u;
            const uint tilesOff = 32u + (glyphCount * 16u);
            const uint totalBytes = tilesOff + (glyphCount * tileSize * tileSize);

            var data = new byte[totalBytes];
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0, 4), magic);
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(4, 2), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(6, 2), tileSize);
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(8, 2), upem);
            BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(10, 2), 1069);
            BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(12, 2), -293);
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(14, 2), glyphCount);
            BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(16, 4), 6.0f);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(20, 4), metricsOff);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(24, 4), tilesOff);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(28, 4), totalBytes);

            for (var slot = 0; slot < glyphCount; slot++)
            {
                var cp = slot < 95 ? 32 + slot : 0x2022;
                short adv = monospace
                    ? (short)600
                    : cp switch
                    {
                        'i' or 'l' or '!' or '.' => (short)258,
                        'm' => (short)880,
                        'W' => (short)942,
                        ' ' => (short)260,
                        _ => (short)560,
                    };

                var mOff = (int)(metricsOff + ((uint)slot * 16u));
                if (cp == ' ')
                {
                    BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(mOff + 0, 2), adv);
                    BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(mOff + 12, 4), 0xFFFF_FFFFu);
                    continue;
                }

                BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(mOff + 0, 2), adv);
                BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(mOff + 2, 2), -80);
                BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(mOff + 4, 2), 820);
                BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(mOff + 6, 2), 960);
                BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(mOff + 8, 2), 960);
                BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(mOff + 10, 2), 1);
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(mOff + 12, 4), (uint)slot);

                // Smooth circular analytical SDF inside 32x32 tile (radius 9.5 texels, px_range 6.0).
                var tOff = (int)(tilesOff + ((uint)slot * tileSize * tileSize));
                for (var ty = 0; ty < tileSize; ty++)
                {
                    var dy = (ty + 0.5) - 16.0;
                    for (var tx = 0; tx < tileSize; tx++)
                    {
                        var dx = (tx + 0.5) - 16.0;
                        var signedTexels = 9.5 - Math.Sqrt((dx * dx) + (dy * dy));
                        var norm = Math.Clamp(0.5 + (signedTexels / 6.0), 0.0, 1.0);
                        data[tOff + (ty * tileSize) + tx] = (byte)Math.Clamp((int)Math.Round(norm * 255.0), 0, 255);
                    }
                }
            }

            return data;
        }

        var sansAtlas = BuildSyntheticHsdfAtlas(monospace: false);
        var monoAtlas = BuildSyntheticHsdfAtlas(monospace: true);

        const string driver = """
            import std/math as math
            import ux/hw_bridge as hw
            import ux/scene_graph as sg
            import ux/input_router as ir
            import ux/hvgf_typography as typo
            import ux/h3dc_compositor as comp

            func RunHsdfSuite
                display_cap : u64
                clock_cap : u64
                atlas_cap : u64
                atlas_id : u32
                atlas_gen : u32
                atlas_len : u32
                cmd_cap : u64
                cmd_id : u32
                cmd_gen : u32
                fb_cap : u64
                fb_id : u32
                fb_gen : u32
                fb_bytes : u32
            yields u64
                let abuf = hw.MakeUxDmaBuf(
                    cap_handle = atlas_cap, buffer_id = atlas_id, generation = atlas_gen,
                    byte_length = atlas_len, permissions = 24u16, owner_actor_id = 0u32)
                let cmd_buf = hw.MakeUxDmaBuf(
                    cap_handle = cmd_cap, buffer_id = cmd_id, generation = cmd_gen,
                    byte_length = 262144u32, permissions = 24u16, owner_actor_id = 0u32)
                let fb_buf = hw.MakeUxDmaBuf(
                    cap_handle = fb_cap, buffer_id = fb_id, generation = fb_gen,
                    byte_length = fb_bytes, permissions = 24u16, owner_actor_id = 0u32)

                let stride = 99872u32
                let sans = typo.ParseHsdfAtlas(buf = abuf, base_off = 0u32, byte_len = stride)
                let mono = typo.ParseHsdfAtlas(buf = abuf, base_off = stride, byte_len = stride)

                // 1. Valid parse & proportional vs monospace metric checks!
                let adv_i_sans = typo.HsdfCharAdvanceFp(buf = abuf, atlas = sans, ch = 105u8, em_px = 16)
                let adv_m_sans = typo.HsdfCharAdvanceFp(buf = abuf, atlas = sans, ch = 109u8, em_px = 16)
                let adv_l_sans = typo.HsdfCharAdvanceFp(buf = abuf, atlas = sans, ch = 108u8, em_px = 16)
                let adv_W_sans = typo.HsdfCharAdvanceFp(buf = abuf, atlas = sans, ch = 87u8, em_px = 16)

                let adv_i_mono = typo.HsdfCharAdvanceFp(buf = abuf, atlas = mono, ch = 105u8, em_px = 16)
                let adv_m_mono = typo.HsdfCharAdvanceFp(buf = abuf, atlas = mono, ch = 109u8, em_px = 16)
                let adv_W_mono = typo.HsdfCharAdvanceFp(buf = abuf, atlas = mono, ch = 87u8, em_px = 16)

                let ok_valid = sans.valid and mono.valid
                let ok_prop = (adv_i_sans > 0) and ((adv_i_sans < adv_m_sans) and (adv_l_sans < adv_W_sans))
                let ok_mono = (adv_i_mono > 0) and ((adv_i_mono == adv_m_mono) and (adv_m_mono == adv_W_mono))

                // 2. Render full Flow B screen with HSDF atlases via DisplayEdgeActor!
                var scene = sg.NewGalleryScene()
                scene.SetVaultLocked(locked = true)
                let a11y = ir.MakeAccessibilitySettings(high_contrast = false, reduced_motion = false, text_scale = 1.0)
                let (_, live_jd, _) = hw.ClockReadJulianNow(clock_cap = clock_cap)
                let fr = comp.ComposeAndPresentFrameWithAtlas(
                    display_cap = display_cap,
                    scene = scene,
                    a11y = a11y,
                    jd = live_jd,
                    ui = comp.DefaultShellUiRenderState(),
                    ram_buf = cmd_buf,
                    has_ram_buf = false,
                    cmd_buf = cmd_buf,
                    fb_buf = fb_buf,
                    font_buf = abuf,
                    font = typo.EmptyFontView(),
                    use_hvgf_font = false,
                    atlas_buf = abuf,
                    sans_atlas = sans,
                    mono_atlas = mono,
                    vp_w = 640,
                    vp_h = 360)
                let ok_render = fr.ok and (fr.glyph_commands > 30u32)

                // 3. Negative controls (strictly AFTER render completes via SWI barrier on fr.ok):
                var ok_neg : bool = false
                if ok_render or (not ok_render) then
                    // (a) Truncated byte_len
                    let n_trunc = typo.ParseHsdfAtlas(buf = abuf, base_off = 0u32, byte_len = stride - 1u32)
                    // (b) Out-of-bounds offset overflow
                    let n_oob = typo.ParseHsdfAtlas(buf = abuf, base_off = 0xFFFF_FFF0u32, byte_len = stride)
                    // (c) Bad magic (mutate byte 0 of sans copy in scratch region at offset 2*stride)
                    let bad_off = stride * 2u32
                    let c1 = abuf.CopyRange(dst_offset = bad_off, src_offset = 0u32, length = stride)
                    var ok_c1 : bool = false
                    if c1 == 0u64 then
                        let m1 = abuf.StoreU32(offset = bad_off + 0u32, value = 0xDEAD_BEEFu32)
                        if m1 == 0u64 then
                            let n_magic = typo.ParseHsdfAtlas(buf = abuf, base_off = bad_off, byte_len = stride)
                            // Restore magic, corrupt version = 2
                            let m2 = abuf.StoreU32(offset = bad_off + 0u32, value = typo.HsdfMagic()).BitOr(other = abuf.StoreU16Le(offset = bad_off + 4u32, value = 2u16))
                            if m2 == 0u64 then
                                let n_ver = typo.ParseHsdfAtlas(buf = abuf, base_off = bad_off, byte_len = stride)
                                // Restore version, corrupt tile_size = 4 (< 8)
                                let m3 = abuf.StoreU16Le(offset = bad_off + 4u32, value = 1u16).BitOr(other = abuf.StoreU16Le(offset = bad_off + 6u32, value = 4u16))
                                if m3 == 0u64 then
                                    let n_ts = typo.ParseHsdfAtlas(buf = abuf, base_off = bad_off, byte_len = stride)
                                    // Restore tile_size, corrupt slot 1 tile_index = 96 (>= glyph_count)
                                    let m4 = abuf.StoreU16Le(offset = bad_off + 6u32, value = 32u16).BitOr(other = abuf.StoreU32(offset = (bad_off + 32u32) + 28u32, value = 96u32))
                                    if m4 == 0u64 then
                                        let n_tidx = typo.ParseHsdfAtlas(buf = abuf, base_off = bad_off, byte_len = stride)
                                        ok_c1 = ((not n_magic.valid) and (not n_ver.valid)) and ((not n_ts.valid) and (not n_tidx.valid))
                                    end
                                end
                            end
                        end
                    end
                    ok_neg = ((not n_trunc.valid) and (not n_oob.valid)) and ok_c1
                end

                var mask : u64 = 0u64
                if ok_valid then mask = mask + 1u64 end
                if ok_prop then mask = mask + 2u64 end
                if ok_mono then mask = mask + 4u64 end
                if ok_render then mask = mask + 8u64 end
                if ok_neg then mask = mask + 16u64 end
                ret mask
            end

            func Main yields u64
                ret 0u64
            end
            """;

        var linked = NativeUxShellCatalog.CompileAndLinkWithUxShell(
            driver,
            driverNamespace: "ux_hsdf_test",
            extraRootTemplates: ["Main", "RunHsdfSuite"]);
        var container = linked.Container!;
        var tplIdx = FindTemplate(container, "RunHsdfSuite");

        var cfg = SimulatorConfig.FromProfile(ChipProfileKind.DesktopNative, maxSteps: 30_000_000, enableSpilling: false);
        var sim = new ChipSimulator(container, cfg);
        sim.ClockActor.SetUtcSource(static () => JulianDate.FromDateTimeOffset(new DateTimeOffset(2026, 12, 19, 23, 30, 0, TimeSpan.Zero)));
        var bus = new PeripheralBus(sim, enableReplayRecording: false);
        var display = new DisplayEdgeActor(
            bus.Directory.AllocatePeripheralActorId(),
            bus.Buffers,
            sim.ClockActor,
            features: DisplayFeatures.CommandList | DisplayFeatures.DirtyRect | DisplayFeatures.Mailbox | DisplayFeatures.DynamicResize | DisplayFeatures.HotplugConnector);
        var dispDesc = bus.AttachPeripheral(display);
        _ = bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, dispDesc.DeviceId);
        Assert.True(display.SetDynamicViewportSize(640, 360));

        var atlasStride = (uint)sansAtlas.Length;
        var atlasTotal = atlasStride * 3u; // sans + mono + scratch copy for negative controls
        var fbSize = (ulong)display.ActiveMode.StrideBytes * display.ActiveMode.Height;
        Assert.True(bus.Buffers.TryAllocate(0, atlasTotal, CapPermissions.Read | CapPermissions.Write, 16 * 1024 * 1024, out var atlasCap, out _));
        Assert.True(bus.Buffers.TryAllocate(0, 262144, CapPermissions.Read | CapPermissions.Write, 16 * 1024 * 1024, out var cmdCap, out _));
        Assert.True(bus.Buffers.TryAllocate(0, fbSize, CapPermissions.Read | CapPermissions.Write, 16 * 1024 * 1024, out var fbCap, out _));
        Assert.True(bus.Buffers.TryWriteComputeBytes(atlasCap, 0, sansAtlas, out _));
        Assert.True(bus.Buffers.TryWriteComputeBytes(atlasCap, (int)atlasStride, monoAtlas, out _));

        var tile0 = sim.GetTile(0);
        var args = PackTuple(tile0, [
            sim.CreateBootCapability(0, display.ActorId, CapPermissions.All),
            sim.CreateBootCapability(0, sim.ClockActor.ActorId, CapPermissions.All),
            sim.CreateBufferCapability(0, atlasCap.BufferId, atlasCap.Generation, CapPermissions.Read | CapPermissions.Write),
            tile0.AllocateImmU32Node(atlasCap.BufferId),
            tile0.AllocateImmU32Node(atlasCap.Generation),
            tile0.AllocateImmU32Node((uint)atlasCap.ByteLength),
            sim.CreateBufferCapability(0, cmdCap.BufferId, cmdCap.Generation, CapPermissions.Read | CapPermissions.Write),
            tile0.AllocateImmU32Node(cmdCap.BufferId),
            tile0.AllocateImmU32Node(cmdCap.Generation),
            sim.CreateBufferCapability(0, fbCap.BufferId, fbCap.Generation, CapPermissions.Read | CapPermissions.Write),
            tile0.AllocateImmU32Node(fbCap.BufferId),
            tile0.AllocateImmU32Node(fbCap.Generation),
            tile0.AllocateImmU32Node((uint)fbCap.ByteLength),
        ]);
        tile0.LoadTemplateWithRoots(tplIdx, [PortValue.FromSlot(args, PortSlot.Principal), PortValue.FromRoot(0)]);

        var res = sim.RunParallel(maxSteps: 30_000_000, epochBatchSize: 128);
        Assert.True(res.ReachedNormalForm, $"HSDF suite did not reach normal form (interactions={res.TotalInteractions}).");
        var val = sim.ReadRootValue(0);
        Assert.Equal(SimValueKind.U64, val.Kind);
        Assert.Equal(31UL, val.AsU64());

        // Verify the rendered framebuffer actually contains smooth bilinear anti-aliased intermediate colors!
        display.CopyFrontBufferSnapshot(out _, out var pixels);
        var distinctR = new HashSet<byte>();
        for (var i = 0; i < pixels.Length; i += 4)
        {
            distinctR.Add(pixels[i]);
        }

        Assert.True(distinctR.Count >= 24, $"Expected smooth bilinear anti-aliased glyph pixels (>= 24 distinct R values), got {distinctR.Count}.");
    }

    private static byte[] BuildTestHsdfAtlas(bool monospace)
    {
        const uint magic = 0x4644_5348u; // "HSDF"
        const ushort tileSize = 32;
        const ushort upem = 1000;
        const ushort glyphCount = 96;
        const uint metricsOff = 32u;
        const uint tilesOff = 32u + (glyphCount * 16u);
        const uint totalBytes = tilesOff + (glyphCount * tileSize * tileSize);

        var data = new byte[totalBytes];
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0, 4), magic);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(4, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(6, 2), tileSize);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(8, 2), upem);
        BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(10, 2), 1069);
        BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(12, 2), -293);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(14, 2), glyphCount);
        BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(16, 4), 6.0f);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(20, 4), metricsOff);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(24, 4), tilesOff);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(28, 4), totalBytes);

        for (var slot = 0; slot < glyphCount; slot++)
        {
            var cp = slot < 95 ? 32 + slot : 0x2022;
            short adv = monospace
                ? (short)600
                : cp switch
                {
                    'i' or 'l' or '!' or '.' => (short)258,
                    'm' => (short)880,
                    'W' => (short)942,
                    ' ' => (short)260,
                    _ => (short)560,
                };

            var mOff = (int)(metricsOff + ((uint)slot * 16u));
            if (cp == ' ')
            {
                BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(mOff + 0, 2), adv);
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(mOff + 12, 4), 0xFFFF_FFFFu);
                continue;
            }

            BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(mOff + 0, 2), adv);
            BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(mOff + 2, 2), -80);
            BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(mOff + 4, 2), 820);
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(mOff + 6, 2), 960);
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(mOff + 8, 2), 960);
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(mOff + 10, 2), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(mOff + 12, 4), (uint)slot);

            var tOff = (int)(tilesOff + ((uint)slot * tileSize * tileSize));
            for (var ty = 0; ty < tileSize; ty++)
            {
                var dy = (ty + 0.5) - 16.0;
                for (var tx = 0; tx < tileSize; tx++)
                {
                    var dx = (tx + 0.5) - 16.0;
                    var signedTexels = 9.5 - Math.Sqrt((dx * dx) + (dy * dy));
                    var norm = Math.Clamp(0.5 + (signedTexels / 6.0), 0.0, 1.0);
                    data[tOff + (ty * tileSize) + tx] = (byte)Math.Clamp((int)Math.Round(norm * 255.0), 0, 255);
                }
            }
        }

        return data;
    }

    [Fact]
    public void InitialAtelierGallery_RowSpanGeometry_DragMultiDisplacementSnapBack_And_HgalV2RoundTrip_On_8x8_Chip()
    {
        const string driver = """
            import ux/hw_bridge as hw
            import ux/scene_graph as sg
            import ux/input_router as ir

            func RunRowSpanSuite
                hgal_cap : u64
                hgal_id : u32
                hgal_gen : u32
            yields u64
                let hgal_buf = hw.MakeUxDmaBuf(
                    cap_handle = hgal_cap, buffer_id = hgal_id, generation = hgal_gen,
                    byte_length = 4096u32, permissions = 24u16, owner_actor_id = 0u32)

                // 1. SeedInitialAtelierGallery: exact 4 compartments (-1,0,1), (-1,1,1), (0,0,2) focused, (+1,0,2)
                var scene = sg.NewAtelierGalleryScene()
                let seed_st = sg.SeedInitialAtelierGallery(scene = borrow! scene, gallery_id = 0u32, owner_persona_id = 1u32)
                let (f1, c1, r1, sp1) = scene.GetCompartmentSlotWithSpan(target_comp_id = 1u64)
                let (f2, c2, r2, sp2) = scene.GetCompartmentSlotWithSpan(target_comp_id = 2u64)
                let (f3, c3, r3, sp3) = scene.GetCompartmentSlotWithSpan(target_comp_id = 3u64)
                let (f4, c4, r4, sp4) = scene.GetCompartmentSlotWithSpan(target_comp_id = 4u64)
                let ok_seed = (((((seed_st == sg.UxOk()) and (scene.CompartmentCount() == 4)) and (scene.focused_comp_id == 3u64)) and (not scene.HasAnyPairwiseOverlap(gallery_id = 0u32))) and (((((f1 and (c1 == -1)) and ((r1 == 0) and (sp1 == 1))) and ((f2 and (c2 == -1)) and ((r2 == 1) and (sp2 == 1)))) and (((f3 and (c3 == 0)) and ((r3 == 0) and (sp3 == 2))) and ((f4 and (c4 == 1)) and ((r4 == 0) and (sp4 == 2)))))))

                // 2. Exact half-height vs full-height vertical alignment on 1920x1080 & 1280x720!
                //    Compare at same column (col=0) via ProjectCylinderSlotWithSpan so perspective depth matches identically!
                let p_top = sg.ProjectCylinderSlotWithSpan(col = 0, row = 0, row_span = 1, use_half_row_grid = true, row_count = 4, camera_yaw_deg = 0.0, camera_y_m = 0.0, camera_fov_deg = 48.0, device_profile = 0u8, phone_overview = false, vp_w = 1920, vp_h = 1080, slot_index = 0, comp_id = 1u64)
                let p_bot = sg.ProjectCylinderSlotWithSpan(col = 0, row = 1, row_span = 1, use_half_row_grid = true, row_count = 4, camera_yaw_deg = 0.0, camera_y_m = 0.0, camera_fov_deg = 48.0, device_profile = 0u8, phone_overview = false, vp_w = 1920, vp_h = 1080, slot_index = 1, comp_id = 2u64)
                let p_full = sg.ProjectCylinderSlotWithSpan(col = 0, row = 0, row_span = 2, use_half_row_grid = true, row_count = 4, camera_yaw_deg = 0.0, camera_y_m = 0.0, camera_fov_deg = 48.0, device_profile = 0u8, phone_overview = false, vp_w = 1920, vp_h = 1080, slot_index = 2, comp_id = 3u64)
                let top_bot_y = p_top.screen_y + p_top.screen_h
                let bot_bot_y = p_bot.screen_y + p_bot.screen_h
                let full_bot_y = p_full.screen_y + p_full.screen_h
                let bot_diff = bot_bot_y - full_bot_y
                let ok_align = (((p_top.visible and p_bot.visible) and p_full.visible) and ((p_top.screen_y == p_full.screen_y) and ((bot_diff >= -1) and (bot_diff <= 1)))) and ((top_bot_y < p_bot.screen_y) and ((p_bot.screen_y - top_bot_y) >= 8))

                // 3. Fail-closed invalid row_span & overlap rejection!
                let bad_sp0 = scene.PlaceCompartmentWithSpan(new_comp_id = 50u64, gallery_id = 0u32, persona_id_val = 1u32, app_kind = 10u8, col = 2, row = 0, row_span = 0, title_hash = 1u64)
                let bad_sp3 = scene.PlaceCompartmentWithSpan(new_comp_id = 51u64, gallery_id = 0u32, persona_id_val = 1u32, app_kind = 10u8, col = 2, row = 0, row_span = 3, title_hash = 1u64)
                let bad_oob = scene.PlaceCompartmentWithSpan(new_comp_id = 52u64, gallery_id = 0u32, persona_id_val = 1u32, app_kind = 10u8, col = 2, row = 3, row_span = 2, title_hash = 1u64)
                let bad_ov1 = scene.PlaceCompartmentWithSpan(new_comp_id = 53u64, gallery_id = 0u32, persona_id_val = 1u32, app_kind = 10u8, col = 0, row = 1, row_span = 1, title_hash = 1u64)
                let bad_ov2 = scene.PlaceCompartmentWithSpan(new_comp_id = 54u64, gallery_id = 0u32, persona_id_val = 1u32, app_kind = 10u8, col = -1, row = 0, row_span = 2, title_hash = 1u64)
                let ok_neg_place = (((bad_sp0 == sg.ErrInvalidArgument()) and (bad_sp3 == sg.ErrInvalidArgument())) and (bad_oob == sg.ErrInvalidArgument())) and ((bad_ov1 == sg.ErrSlotOverlap()) and (bad_ov2 == sg.ErrSlotOverlap()))

                // 4. Dragging row_span=2 Documentation (0,0,2) onto (-1,0) displaces BOTH System (-1,0,1) AND Directory (-1,1,1)
                //    with zero pairwise overlap, then snaps BOTH back EXACTLY when preview moves away!
                let bd1 = scene.BeginDrag(target_comp_id = 3u64)
                let pv_on_stack = scene.PreviewDrag(dest_col = -1, dest_row = 0)
                let (_, c1_disp, r1_disp, _) = scene.GetCompartmentSlotWithSpan(target_comp_id = 1u64)
                let (_, c2_disp, r2_disp, _) = scene.GetCompartmentSlotWithSpan(target_comp_id = 2u64)
                let no_ov_mid = not scene.HasAnyPairwiseOverlap(gallery_id = 0u32)
                let both_moved = (c1_disp != -1) and (c2_disp != -1)
                // Move preview off to empty slot (-2, 0): BOTH System & Directory MUST snap back to (-1,0) & (-1,1)!
                let pv_away = scene.PreviewDrag(dest_col = -2, dest_row = 0)
                let (_, c1_snap, r1_snap, _) = scene.GetCompartmentSlotWithSpan(target_comp_id = 1u64)
                let (_, c2_snap, r2_snap, _) = scene.GetCompartmentSlotWithSpan(target_comp_id = 2u64)
                let cd1 = scene.CancelDrag()
                let (_, c3_rest, r3_rest, _) = scene.GetCompartmentSlotWithSpan(target_comp_id = 3u64)
                let ok_drag_2on1 = (((((bd1 == sg.UxOk()) and (pv_on_stack == sg.UxOk())) and (no_ov_mid and both_moved)) and ((pv_away == sg.UxOk()) and (((c1_snap == -1) and (r1_snap == 0)) and ((c2_snap == -1) and (r2_snap == 1))))) and (((cd1 == sg.UxOk()) and ((c3_rest == 0) and (r3_rest == 0))) and (not scene.HasAnyPairwiseOverlap(gallery_id = 0u32))))

                // 5. Dragging row_span=1 System (-1,0,1) onto row_span=2 Documentation (0,0,2) displaces Documentation cleanly and snaps back!
                let bd2 = scene.BeginDrag(target_comp_id = 1u64)
                let pv_1on2 = scene.PreviewDrag(dest_col = 0, dest_row = 0)
                let (_, c3_disp, _, _) = scene.GetCompartmentSlotWithSpan(target_comp_id = 3u64)
                let no_ov_1on2 = not scene.HasAnyPairwiseOverlap(gallery_id = 0u32)
                let pv_off2 = scene.PreviewDrag(dest_col = -2, dest_row = 0)
                let (_, c3_snap2, r3_snap2, _) = scene.GetCompartmentSlotWithSpan(target_comp_id = 3u64)
                let cd2 = scene.CancelDrag()
                let ok_drag_1on2 = ((((bd2 == sg.UxOk()) and (pv_1on2 == sg.UxOk())) and ((c3_disp != 0) and no_ov_1on2)) and (((pv_off2 == sg.UxOk()) and ((c3_snap2 == 0) and (r3_snap2 == 0))) and (cd2 == sg.UxOk())))

                // 6. HGAL v2 round-trip preserves exact row_spans (1,1,2,2) + use_half_row_grid,
                //    AND v1 legacy decode defaults row_span=1, AND corrupt v2 row_span=0 fails closed!
                let (enc_st, enc_len) = scene.EncodeHgalSnapshot(buf = hgal_buf, offset = 0u32)
                let (dec_st, rest) = sg.DecodeHgalSnapshot(buf = hgal_buf, offset = 0u32, byte_len = enc_len)
                let (_, _, _, rsp1) = rest.GetCompartmentSlotWithSpan(target_comp_id = 1u64)
                let (_, _, _, rsp2) = rest.GetCompartmentSlotWithSpan(target_comp_id = 2u64)
                let (_, _, _, rsp3) = rest.GetCompartmentSlotWithSpan(target_comp_id = 3u64)
                let (_, _, _, rsp4) = rest.GetCompartmentSlotWithSpan(target_comp_id = 4u64)

                // Corrupt first compartment's row_span byte (48 + 27 = 75) to 0u8 in v2 -> MUST fail closed!
                var bad_span_st : u16 = sg.UxOk()
                if (dec_st == sg.UxOk()) and (rest.CompartmentCount() == 4) then
                    let c_err = hgal_buf.StoreU8(offset = 75u32, value = 0u8)
                    if c_err == 0u64 then
                        let (bs, _) = sg.DecodeHgalSnapshot(buf = hgal_buf, offset = 0u32, byte_len = enc_len)
                        bad_span_st = bs
                    end
                end

                // Legacy HGAL v1 snapshot round-trip at offset 1024 -> decodes cleanly with use_half_row_grid=false, row_span=1!
                var leg = sg.NewGalleryScene()
                let _ = leg.PlaceCompartment(new_comp_id = 77u64, gallery_id = 0u32, persona_id_val = 1u32, app_kind = 5u8, col = 0, row = 1, title_hash = 7u64)
                let (l_enc, l_len) = leg.EncodeHgalSnapshot(buf = hgal_buf, offset = 1024u32)
                let (l_dec, l_rest) = sg.DecodeHgalSnapshot(buf = hgal_buf, offset = 1024u32, byte_len = l_len)
                let (_, _, _, l_sp) = l_rest.GetCompartmentSlotWithSpan(target_comp_id = 77u64)
                let ok_hgal = (((((enc_st == sg.UxOk()) and (dec_st == sg.UxOk())) and (rest.use_half_row_grid and (((rsp1 == 1) and (rsp2 == 1)) and ((rsp3 == 2) and (rsp4 == 2))))) and (bad_span_st == sg.ErrInvalidArgument())) and (((l_enc == sg.UxOk()) and (l_dec == sg.UxOk())) and ((not l_rest.use_half_row_grid) and (l_sp == 1))))

                var mask : u64 = 0u64
                if ok_seed then mask = mask + 1u64 end
                if ok_align then mask = mask + 2u64 end
                if ok_neg_place then mask = mask + 4u64 end
                if ok_drag_2on1 then mask = mask + 8u64 end
                if ok_drag_1on2 then mask = mask + 16u64 end
                if ok_hgal then mask = mask + 32u64 end
                ret mask
            end

            func Main yields u64
                ret 0u64
            end
            """;

        var linked = NativeUxShellCatalog.CompileAndLinkWithUxShell(
            driver,
            driverNamespace: "ux_rowspan_test",
            extraRootTemplates: ["Main", "RunRowSpanSuite"]);
        var container = linked.Container!;

        var cfg = SimulatorConfig.FromProfile(ChipProfileKind.DesktopNative, maxSteps: 20_000_000, enableSpilling: false);
        var sim = new ChipSimulator(container, cfg);
        var bus = new PeripheralBus(sim, enableReplayRecording: false);
        Assert.True(bus.Buffers.TryAllocate(0, 4096, CapPermissions.Read | CapPermissions.Write, 65536, out var hgalCap, out _));

        var tplIdx = FindTemplate(container, "RunRowSpanSuite");
        var tile0 = sim.GetTile(0);
        var args = PackTuple(tile0, [
            sim.CreateBufferCapability(0, hgalCap.BufferId, hgalCap.Generation, CapPermissions.Read | CapPermissions.Write),
            tile0.AllocateImmU32Node(hgalCap.BufferId),
            tile0.AllocateImmU32Node(hgalCap.Generation),
        ]);
        tile0.LoadTemplateWithRoots(tplIdx, [PortValue.FromSlot(args, PortSlot.Principal), PortValue.FromRoot(0)]);

        var res = sim.RunParallel(maxSteps: 20_000_000, epochBatchSize: 128);
        Assert.True(res.ReachedNormalForm, $"RowSpan suite did not reach normal form (interactions={res.TotalInteractions}).");
        var val = sim.ReadRootValue(0);
        Assert.True(val.Kind == SimValueKind.U64, $"Expected U64, got {val}");
        Assert.Equal(63UL, val.AsU64());
    }

    [Fact]
    public void TypedDragDropMatrix_EmptySlotRaycast_Layer2AnnotationSheet_And_NotificationDrawerU2_On_8x8_Chip()
    {
        const string driver = """
            import ux/scene_graph as sg
            import ux/input_router as ir

            func Main yields u64
                var scene = sg.NewAtelierGalleryScene()
                let _ = sg.SeedInitialAtelierGallery(scene = borrow! scene, gallery_id = 0u32, owner_persona_id = 1u32)

                // 1. Typed DnD matrix (SPEC-UX-INITIAL-GALLERY Section 4.2):
                //    Persona -> System (Argon2id U3 lock), Persona -> Contacts (Intro),
                //    Persona -> Empty Slot (Unintroduced vs Introduced), Mesh/Tool/DocLink -> Empty Slot,
                //    CapCard -> Contacts (mandatory AttenuationCard!), CapCard -> Empty Slot rejected!
                let d_sys = ir.ResolveTypedDrop(scene = borrow! scene, drag_tag = ir.DragTagPersona(), target_kind = ir.DropTargetSystem(), target_comp_id = 1u64, dest_col = -1, dest_row = 0, target_is_introduced = false)
                let d_cnt = ir.ResolveTypedDrop(scene = borrow! scene, drag_tag = ir.DragTagPersona(), target_kind = ir.DropTargetContacts(), target_comp_id = 4u64, dest_col = 1, dest_row = 0, target_is_introduced = false)
                let d_emp_un = ir.ResolveTypedDrop(scene = borrow! scene, drag_tag = ir.DragTagPersona(), target_kind = ir.DropTargetEmptySlot(), target_comp_id = 0u64, dest_col = 2, dest_row = 0, target_is_introduced = false)
                let d_emp_in = ir.ResolveTypedDrop(scene = borrow! scene, drag_tag = ir.DragTagPersona(), target_kind = ir.DropTargetEmptySlot(), target_comp_id = 0u64, dest_col = 2, dest_row = 0, target_is_introduced = true)
                let d_mesh = ir.ResolveTypedDrop(scene = borrow! scene, drag_tag = ir.DragTagMesh(), target_kind = ir.DropTargetEmptySlot(), target_comp_id = 0u64, dest_col = -2, dest_row = 0, target_is_introduced = false)
                let d_tool = ir.ResolveTypedDrop(scene = borrow! scene, drag_tag = ir.DragTagTool(), target_kind = ir.DropTargetEmptySlot(), target_comp_id = 0u64, dest_col = -2, dest_row = 1, target_is_introduced = false)
                let d_link = ir.ResolveTypedDrop(scene = borrow! scene, drag_tag = ir.DragTagDocLink(), target_kind = ir.DropTargetEmptySlot(), target_comp_id = 0u64, dest_col = 2, dest_row = 1, target_is_introduced = false)
                let d_bad = ir.ResolveTypedDrop(scene = borrow! scene, drag_tag = ir.DragTagCapCard(), target_kind = ir.DropTargetEmptySlot(), target_comp_id = 0u64, dest_col = 2, dest_row = 0, target_is_introduced = false)
                let d_cap = ir.ResolveTypedDrop(scene = borrow! scene, drag_tag = ir.DragTagCapCard(), target_kind = ir.DropTargetContacts(), target_comp_id = 4u64, dest_col = 1, dest_row = 0, target_is_introduced = true)
                let att_was_opened = scene.attenuation_card_active
                scene.attenuation_card_active = false

                let ok_matrix = ((((((d_sys.allowed and (d_sys.action == ir.DropActionUnlockAddPersona())) and d_sys.requires_u3_lock) and ((d_cnt.allowed and (d_cnt.action == ir.DropActionIntroduceContact())) and ((d_emp_un.allowed and (d_emp_un.action == ir.DropActionSpawnFilteredContacts())) and d_emp_un.spawns_unintroduced_view))) and (((d_emp_in.allowed and (not d_emp_in.spawns_unintroduced_view)) and ((d_mesh.action == ir.DropActionSpawnCompartment()) and (d_tool.action == ir.DropActionSpawnCompartment()))) and ((d_link.action == ir.DropActionSpawnCompartment()) and ((not d_bad.allowed) and (d_bad.status == sg.ErrPermissionDenied()))))) and (((d_cap.allowed and (d_cap.action == ir.DropActionAttenuationSend())) and d_cap.opens_attenuation_card) and att_was_opened)))

                // 2. Negative controls: VaultLocked and InputLockGuard MUST reject ALL drops & empty-slot raycasts!
                scene.input_lock_active = true
                let d_inplock = ir.ResolveTypedDrop(scene = borrow! scene, drag_tag = ir.DragTagPersona(), target_kind = ir.DropTargetSystem(), target_comp_id = 1u64, dest_col = -1, dest_row = 0, target_is_introduced = false)
                let e_inplock = ir.ScreenPointToEmptySlot(scene = borrow! scene, vp_w = 1920, vp_h = 1080, px = 1750.0, py = 540.0)
                scene.input_lock_active = false
                scene.SetVaultLocked(locked = true)
                let d_vlock = ir.ResolveTypedDrop(scene = borrow! scene, drag_tag = ir.DragTagMesh(), target_kind = ir.DropTargetEmptySlot(), target_comp_id = 0u64, dest_col = 2, dest_row = 0, target_is_introduced = false)
                let e_vlock = ir.ScreenPointToEmptySlot(scene = borrow! scene, vp_w = 1920, vp_h = 1080, px = 1750.0, py = 540.0)
                scene.SetVaultLocked(locked = false)
                let ok_neg_dnd = (((not d_inplock.allowed) and (d_inplock.status == sg.ErrInputLocked())) and (not e_inplock.hit)) and (((not d_vlock.allowed) and (d_vlock.status == sg.ErrVaultLocked())) and (not e_vlock.hit))

                // 3. Empty Gallery grid slot raycast: occupied center returns hit=false; zoomed-out empty col +2 resolves!
                let e_occ = ir.ScreenPointToEmptySlot(scene = borrow! scene, vp_w = 1920, vp_h = 1080, px = 960.0, py = 540.0)
                scene.camera_fov_deg = 82.0
                let e_free = ir.ScreenPointToEmptySlot(scene = borrow! scene, vp_w = 1920, vp_h = 1080, px = 1740.0, py = 460.0)
                let d_screen_emp = ir.ResolveTypedDropAtScreen(scene = borrow! scene, drag_tag = ir.DragTagPersona(), screen_x = 1740.0, screen_y = 460.0, vp_w = 1920, vp_h = 1080, target_is_introduced = false)
                scene.camera_fov_deg = sg.DefaultCameraFovDeg()
                let ok_empty_ray = (((not e_occ.hit) and e_free.hit) and ((e_free.col >= 2) and (e_free.max_row_span == 2))) and ((d_screen_emp.allowed and (d_screen_emp.action == ir.DropActionSpawnFilteredContacts())) and d_screen_emp.spawns_unintroduced_view)

                // 4. Layer-2 Annotation sheet: opens beside Documentation WITHOUT moving Contacts (+1,0,2),
                //    header buttons hit-test accurately, and PinAnnotationSheetToSlot promotes cleanly without overlap!
                let (ao_st, ao_sid) = scene.OpenAnnotationSheet(
                    parent_comp_id = 3u64, anchor_kind = sg.AnchorKindDocParagraph(), anchor_id = 2u64,
                    owning_persona = 1u32, dock = sg.SheetDockBesideRight(), x = 1140, y = 200, w = 320, h = 260)
                let (_, c4_after_annot, r4_after_annot, sp4_after_annot) = scene.GetCompartmentSlotWithSpan(target_comp_id = 4u64)
                let (b_pin, sid_pin) = ir.HitTestAnnotationSheetButton(scene = borrow! scene, screen_x = 1340.0, screen_y = 212.0)
                let (b_sc, _) = ir.HitTestAnnotationSheetButton(scene = borrow! scene, screen_x = 1400.0, screen_y = 212.0)
                let (b_cl, _) = ir.HitTestAnnotationSheetButton(scene = borrow! scene, screen_x = 1444.0, screen_y = 212.0)
                let pin_ov = scene.PinAnnotationSheetToSlot(new_comp_id = 5u64, dest_col = 1, dest_row = 0, dest_row_span = 1)
                let pin_ok = scene.PinAnnotationSheetToSlot(new_comp_id = 5u64, dest_col = 2, dest_row = 0, dest_row_span = 1)
                let (f5, c5, r5, sp5) = scene.GetCompartmentSlotWithSpan(target_comp_id = 5u64)
                let ok_annot = (((((ao_st == sg.UxOk()) and (ao_sid > 0u64)) and ((c4_after_annot == 1) and ((r4_after_annot == 0) and (sp4_after_annot == 2)))) and (((b_pin == ir.AnnotBtnPin()) and (sid_pin == ao_sid)) and ((b_sc == ir.AnnotBtnShareCap()) and (b_cl == ir.AnnotBtnClose())))) and ((((pin_ov == sg.ErrSlotOverlap()) and (pin_ok == sg.UxOk())) and ((f5 and (c5 == 2)) and ((r5 == 0) and (sp5 == 1)))) and ((scene.annot_pinned and (scene.ActiveSheetCount() == 0)) and (not scene.HasAnyPairwiseOverlap(gallery_id = 0u32)))))

                // 5. Per-compartment Notification Drawer (U2): opening, clicking Offline Passphrase, AND clicking Dismiss
                //    on Contacts (id=4) MUST NEVER steal keyboard focus from Documentation (id=3)!
                scene.focused_comp_id = 3u64
                let n_open = scene.OpenNotificationDrawer(
                    target_comp_id = 4u64, severity = sg.NotifSeverityWarn(),
                    action_kind = sg.NotifActionOfflinePassphrase(), code = 0x8410u16, target_id = 99u64)
                let foc_after_open = scene.focused_comp_id
                let (p_st, p_btn) = ir.DispatchNotificationDrawerClick(scene = borrow! scene, target_comp_id = 4u64, local_u = 0.50, local_v = 0.94)
                let foc_after_prim = scene.focused_comp_id
                // Also test clicking Dismiss via full DispatchPointerClick on Contacts' projected screen rect!
                let p4 = scene.ProjectSlot(slot_index = 3, vp_w = 1920, vp_h = 1080)
                let dis_x = p4.screen_x.ToF64() + (p4.screen_w.ToF64() * 0.85)
                let dis_y = p4.screen_y.ToF64() + (p4.screen_h.ToF64() * 0.95)
                let (clk_st, _) = ir.DispatchPointerClick(scene = borrow! scene, screen_x = dis_x, screen_y = dis_y, vp_w = 1920, vp_h = 1080)
                let (n_still, _, _, _, _) = scene.GetNotificationDrawer(target_comp_id = 4u64)
                let foc_after_dismiss = scene.focused_comp_id
                let ok_notif = (((((n_open == sg.UxOk()) and (foc_after_open == 3u64)) and ((p_st == sg.UxOk()) and (p_btn == ir.NotifBtnPrimaryAction()))) and (foc_after_prim == 3u64)) and (((clk_st == sg.UxOk()) and (not n_still)) and (foc_after_dismiss == 3u64)))

                var mask : u64 = 0u64
                if ok_matrix then mask = mask + 1u64 end
                if ok_neg_dnd then mask = mask + 2u64 end
                if ok_empty_ray then mask = mask + 4u64 end
                if ok_annot then mask = mask + 8u64 end
                if ok_notif then mask = mask + 16u64 end
                ret mask
            end
            """;

        var val = RunPureUxDriverOnChip(driver);
        Assert.Equal(SimValueKind.U64, val.Kind);
        Assert.Equal(31UL, val.AsU64());
    }

    [Fact]
    public void OptionCAtelierDensity_RowSpan1And2_AnnotationSheet_NotificationDrawer_Render_1920x1080_And_1280x720_On_8x8_Chip()
    {
        var sansAtlas = BuildTestHsdfAtlas(monospace: false);
        var monoAtlas = BuildTestHsdfAtlas(monospace: true);

        const string driver = """
            import std/math as math
            import ux/hw_bridge as hw
            import ux/scene_graph as sg
            import ux/input_router as ir
            import ux/hvgf_typography as typo
            import ux/h3dc_compositor as comp

            func RenderAtelierPreview
                display_cap : u64
                clock_cap : u64
                atlas_cap : u64
                atlas_id : u32
                atlas_gen : u32
                atlas_len : u32
                cmd_cap : u64
                cmd_id : u32
                cmd_gen : u32
                fb_cap : u64
                fb_id : u32
                fb_gen : u32
                fb_bytes : u32
                vp_w : i32
                vp_h : i32
            yields u64
                let abuf = hw.MakeUxDmaBuf(
                    cap_handle = atlas_cap, buffer_id = atlas_id, generation = atlas_gen,
                    byte_length = atlas_len, permissions = 24u16, owner_actor_id = 0u32)
                let cmd_buf = hw.MakeUxDmaBuf(
                    cap_handle = cmd_cap, buffer_id = cmd_id, generation = cmd_gen,
                    byte_length = 524288u32, permissions = 24u16, owner_actor_id = 0u32)
                let fb_buf = hw.MakeUxDmaBuf(
                    cap_handle = fb_cap, buffer_id = fb_id, generation = fb_gen,
                    byte_length = fb_bytes, permissions = 24u16, owner_actor_id = 0u32)

                let stride = 99872u32
                let sans = typo.ParseHsdfAtlas(buf = abuf, base_off = 0u32, byte_len = stride)
                let mono = typo.ParseHsdfAtlas(buf = abuf, base_off = stride, byte_len = stride)
                if (not sans.valid) or (not mono.valid) then
                    ret 0u64
                end

                let (_, live_jd, _) = hw.ClockReadJulianNow(clock_cap = clock_cap)
                var scene = sg.NewAtelierGalleryScene()
                let s_st = sg.SeedInitialAtelierGallery(scene = borrow! scene, gallery_id = 0u32, owner_persona_id = 1u32)
                if s_st != sg.UxOk() then
                    ret 0u64
                end

                // Open a non-focus-stealing Notification Drawer on Contacts (id=4)
                let _ = scene.OpenNotificationDrawer(
                    target_comp_id = 4u64, severity = sg.NotifSeverityWarn(),
                    action_kind = sg.NotifActionOfflinePassphrase(), code = 0x8410u16, target_id = 42u64)

                // Open a beside-docked Layer-2 Annotation · Private sheet anchored to Documentation paragraph 2!
                let sheet_x = (vp_w * 64) / 100
                let sheet_y = (vp_h * 20) / 100
                let (_, _) = scene.OpenAnnotationSheet(
                    parent_comp_id = 3u64, anchor_kind = sg.AnchorKindDocParagraph(), anchor_id = 2u64,
                    owning_persona = 1u32, dock = sg.SheetDockBesideRight(),
                    x = sheet_x, y = sheet_y, w = 316, h = 210)

                let a11y = ir.MakeAccessibilitySettings(high_contrast = false, reduced_motion = false, text_scale = 1.0)
                let ui = comp.DefaultShellUiRenderState()

                let fr = comp.ComposeAndPresentFrameWithAtlas(
                    display_cap = display_cap,
                    scene = scene,
                    a11y = a11y,
                    jd = live_jd,
                    ui = ui,
                    ram_buf = cmd_buf,
                    has_ram_buf = false,
                    cmd_buf = cmd_buf,
                    fb_buf = fb_buf,
                    font_buf = abuf,
                    font = typo.EmptyFontView(),
                    use_hvgf_font = false,
                    atlas_buf = abuf,
                    sans_atlas = sans,
                    mono_atlas = mono,
                    vp_w = vp_w,
                    vp_h = vp_h)

                if (not fr.ok) or ((fr.compartment_cards != 4u32) or (fr.glyph_commands < 200u32)) then
                    ret 0u64
                end
                ret fr.commands_executed
            end

            func Main yields u64
                ret 0u64
            end
            """;

        var linked = NativeUxShellCatalog.CompileAndLinkWithUxShell(
            driver,
            driverNamespace: "ux_atelier_render",
            extraRootTemplates: ["Main", "RenderAtelierPreview"]);
        var container = linked.Container!;
        var tplIdx = FindTemplate(container, "RenderAtelierPreview");

        void RunViewportCheck(int vpW, int vpH)
        {
            var cfg = SimulatorConfig.FromProfile(ChipProfileKind.DesktopNative, maxSteps: 60_000_000, enableSpilling: false);
            var sim = new ChipSimulator(container, cfg);
            sim.ClockActor.SetUtcSource(static () => JulianDate.FromDateTimeOffset(new DateTimeOffset(2026, 12, 19, 17, 58, 0, TimeSpan.Zero)));
            var bus = new PeripheralBus(sim, enableReplayRecording: false);
            var display = new DisplayEdgeActor(
                bus.Directory.AllocatePeripheralActorId(),
                bus.Buffers,
                sim.ClockActor,
                features: DisplayFeatures.CommandList | DisplayFeatures.DirtyRect | DisplayFeatures.Mailbox | DisplayFeatures.DynamicResize | DisplayFeatures.HotplugConnector);
            var dispDesc = bus.AttachPeripheral(display);
            _ = bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, dispDesc.DeviceId);
            Assert.True(display.SetDynamicViewportSize((uint)vpW, (uint)vpH));

            var atlasStride = (uint)sansAtlas.Length;
            var atlasTotal = atlasStride * 2u;
            var fbSize = (ulong)display.ActiveMode.StrideBytes * display.ActiveMode.Height;
            Assert.True(bus.Buffers.TryAllocate(0, atlasTotal, CapPermissions.Read | CapPermissions.Write, 32 * 1024 * 1024, out var atlasCap, out _));
            Assert.True(bus.Buffers.TryAllocate(0, 524288, CapPermissions.Read | CapPermissions.Write, 32 * 1024 * 1024, out var cmdCap, out _));
            Assert.True(bus.Buffers.TryAllocate(0, fbSize, CapPermissions.Read | CapPermissions.Write, 32 * 1024 * 1024, out var fbCap, out _));
            Assert.True(bus.Buffers.TryWriteComputeBytes(atlasCap, 0, sansAtlas, out _));
            Assert.True(bus.Buffers.TryWriteComputeBytes(atlasCap, (int)atlasStride, monoAtlas, out _));

            var tile0 = sim.GetTile(0);
            var args = PackTuple(tile0, [
                sim.CreateBootCapability(0, display.ActorId, CapPermissions.All),
                sim.CreateBootCapability(0, sim.ClockActor.ActorId, CapPermissions.All),
                sim.CreateBufferCapability(0, atlasCap.BufferId, atlasCap.Generation, CapPermissions.Read | CapPermissions.Write),
                tile0.AllocateImmU32Node(atlasCap.BufferId),
                tile0.AllocateImmU32Node(atlasCap.Generation),
                tile0.AllocateImmU32Node((uint)atlasCap.ByteLength),
                sim.CreateBufferCapability(0, cmdCap.BufferId, cmdCap.Generation, CapPermissions.Read | CapPermissions.Write),
                tile0.AllocateImmU32Node(cmdCap.BufferId),
                tile0.AllocateImmU32Node(cmdCap.Generation),
                sim.CreateBufferCapability(0, fbCap.BufferId, fbCap.Generation, CapPermissions.Read | CapPermissions.Write),
                tile0.AllocateImmU32Node(fbCap.BufferId),
                tile0.AllocateImmU32Node(fbCap.Generation),
                tile0.AllocateImmU32Node((uint)fbCap.ByteLength),
                tile0.AllocateImmU32Node((uint)vpW),
                tile0.AllocateImmU32Node((uint)vpH),
            ]);
            tile0.LoadTemplateWithRoots(tplIdx, [PortValue.FromSlot(args, PortSlot.Principal), PortValue.FromRoot(0)]);

            var res = sim.RunParallel(maxSteps: 60_000_000, epochBatchSize: 128);
            Assert.True(res.ReachedNormalForm, $"Atelier render {vpW}x{vpH} did not reach normal form (interactions={res.TotalInteractions}).");
            var val = sim.ReadRootValue(0);
            Assert.Equal(SimValueKind.U64, val.Kind);
            Assert.True(val.AsU64() > 200UL, $"Atelier render {vpW}x{vpH} failed inside native Verdandi (cmds={val.AsU64()}).");

            display.CopyFrontBufferSnapshot(out _, out var pixels);
            var distinctR = new HashSet<byte>();
            var amberPixels = 0;
            for (var i = 0; i < pixels.Length; i += 4)
            {
                var r = pixels[i];
                var g = pixels[i + 1];
                var b = pixels[i + 2];
                distinctR.Add(r);
                // Warm terracotta-amber (#B87333 -> R=184, G=115, B=51) from DrawAnnotationGlyph / Annotation sheet / Offline Passphrase button
                if (Math.Abs(r - 184) <= 10 && Math.Abs(g - 115) <= 10 && Math.Abs(b - 51) <= 10)
                {
                    amberPixels++;
                }
            }

            Assert.True(distinctR.Count >= 24, $"Expected smooth bilinear anti-aliased glyph pixels (>= 24 distinct R) at {vpW}x{vpH}, got {distinctR.Count}.");
            Assert.True(amberPixels >= 100, $"Expected non-zero terracotta-amber annotation/drawer pixels (>= 100) at {vpW}x{vpH}, got {amberPixels}.");
        }

        RunViewportCheck(1280, 720);
        RunViewportCheck(1920, 1080);
    }

    [Fact]
    public void R8_09_Pass1AuditRegressions_AtomicPreviewRollback_ColBounds_U3Guards_SheetOcclusion_And_ViewportBounds_On_8x8_Chip()
    {
        const string driver = """
            import ux/scene_graph as sg
            import ux/input_router as ir

            func Main yields u64
                var scene = sg.NewAtelierGalleryScene()
                let _ = sg.SeedInitialAtelierGallery(scene = borrow! scene, gallery_id = 0u32, owner_persona_id = 1u32)

                // 1. Out-of-bounds col guard ([-100_000, 100_000]) prevents i32 checked overflow in Place & PreviewDrag!
                let bad_col_hi = scene.PlaceCompartmentWithSpan(new_comp_id = 80u64, gallery_id = 0u32, persona_id_val = 1u32, app_kind = 10u8, col = 100001, row = 0, row_span = 1, title_hash = 1u64)
                let bad_col_lo = scene.PlaceCompartment(new_comp_id = 81u64, gallery_id = 0u32, persona_id_val = 1u32, app_kind = 10u8, col = -100001, row = 0, title_hash = 2u64)
                let ok_col_guard = (bad_col_hi == sg.ErrInvalidArgument()) and (bad_col_lo == sg.ErrInvalidArgument())

                // 2. Atomic PreviewDrag rollback when hitting a fully crowded 9-column wall (cols 2..10 full-height):
                //    comp at col=6 has zero free shifts within +/-4 -> PreviewDrag(6, 0) MUST fail with ErrSlotOverlap
                //    AND atomically preserve the prior valid preview state with zero pairwise overlap (immediately, after Commit, and after Cancel)!
                var col_w : i32 = 2
                var cid_w : u64 = 100u64
                while col_w <= 10 do
                    let _ = scene.PlaceCompartmentWithSpan(new_comp_id = cid_w, gallery_id = 0u32, persona_id_val = 1u32, app_kind = 12u8, col = col_w, row = 0, row_span = 2, title_hash = cid_w)
                    col_w = col_w + 1
                    cid_w = cid_w + 1u64
                end

                let bd1 = scene.BeginDrag(target_comp_id = 3u64)
                // Out-of-bounds dest_col during PreviewDrag rejected cleanly
                let bad_pv_col = scene.PreviewDrag(dest_col = 100001, dest_row = 0)
                // First valid preview onto (-1, 0): displaces both System (1) and Directory (2) cleanly
                let pv_ok = scene.PreviewDrag(dest_col = -1, dest_row = 0)
                let (_, c1_before, r1_before, _) = scene.GetCompartmentSlotWithSpan(target_comp_id = 1u64)
                let (_, c2_before, r2_before, _) = scene.GetCompartmentSlotWithSpan(target_comp_id = 2u64)
                let (_, c3_before, r3_before, _) = scene.GetCompartmentSlotWithSpan(target_comp_id = 3u64)
                // Second preview hits crowded col=6 -> MUST return ErrSlotOverlap & roll back atomically!
                let pv_fail = scene.PreviewDrag(dest_col = 6, dest_row = 0)
                let no_ov_after_fail = not scene.HasAnyPairwiseOverlap(gallery_id = 0u32)
                let (_, c1_after, r1_after, _) = scene.GetCompartmentSlotWithSpan(target_comp_id = 1u64)
                let (_, c2_after, r2_after, _) = scene.GetCompartmentSlotWithSpan(target_comp_id = 2u64)
                let (_, c3_after, r3_after, _) = scene.GetCompartmentSlotWithSpan(target_comp_id = 3u64)
                // CancelDrag MUST still restore ALL compartments back to exact pre-drag slots with zero overlap!
                let cd1 = scene.CancelDrag()
                let no_ov_after_cancel = not scene.HasAnyPairwiseOverlap(gallery_id = 0u32)
                let (_, c3_orig, _, _) = scene.GetCompartmentSlotWithSpan(target_comp_id = 3u64)
                // Repeat and verify CommitDrag after a rejected PreviewDrag also has zero overlap!
                let _ = scene.BeginDrag(target_comp_id = 3u64)
                let _ = scene.PreviewDrag(dest_col = -1, dest_row = 0)
                let pv_fail2 = scene.PreviewDrag(dest_col = 6, dest_row = 0)
                let cm1 = scene.CommitDrag()
                let no_ov_after_commit = not scene.HasAnyPairwiseOverlap(gallery_id = 0u32)
                let ok_atomic_drag = ((((((bd1 == sg.UxOk()) and (bad_pv_col == sg.ErrInvalidArgument())) and (pv_ok == sg.UxOk())) and ((pv_fail == sg.ErrSlotOverlap()) and no_ov_after_fail)) and (((c1_after == c1_before) and (r1_after == r1_before)) and (((c2_after == c2_before) and (r2_after == r2_before)) and ((c3_after == c3_before) and (r3_after == r3_before))))) and ((((cd1 == sg.UxOk()) and no_ov_after_cancel) and (c3_orig == 0)) and (((pv_fail2 == sg.ErrSlotOverlap()) and (cm1 == sg.UxOk())) and no_ov_after_commit)))

                // 3. U3 guards: input_lock_active, drag_active, attenuation_card_active, and vault_locked MUST block mutations & hits!
                var sc2 = sg.NewAtelierGalleryScene()
                let _ = sg.SeedInitialAtelierGallery(scene = borrow! sc2, gallery_id = 0u32, owner_persona_id = 1u32)
                let _ = sc2.OpenNotificationDrawer(target_comp_id = 4u64, severity = sg.NotifSeverityWarn(), action_kind = sg.NotifActionRetryUnlock(), code = 1u16, target_id = 1u64)
                let (_, _) = sc2.OpenAnnotationSheet(parent_comp_id = 3u64, anchor_kind = sg.AnchorKindDocParagraph(), anchor_id = 1u64, owning_persona = 1u32, dock = sg.SheetDockBesideRight(), x = 800, y = 160, w = 280, h = 200)

                // (a) input_lock_active
                sc2.input_lock_active = true
                let il_bd = sc2.BeginDrag(target_comp_id = 3u64)
                let (il_oa, _) = sc2.OpenAnnotationSheet(parent_comp_id = 3u64, anchor_kind = sg.AnchorKindDocParagraph(), anchor_id = 2u64, owning_persona = 1u32, dock = sg.SheetDockBesideRight(), x = 800, y = 160, w = 280, h = 200)
                let il_pin = sc2.PinAnnotationSheetToSlot(new_comp_id = 20u64, dest_col = 2, dest_row = 0, dest_row_span = 1)
                let il_on = sc2.OpenNotificationDrawer(target_comp_id = 1u64, severity = sg.NotifSeverityInfo(), action_kind = sg.NotifActionNone(), code = 2u16, target_id = 0u64)
                let il_dn = sc2.DismissNotificationDrawer(target_comp_id = 4u64)
                let (il_dc, _) = ir.DispatchNotificationDrawerClick(scene = borrow! sc2, target_comp_id = 4u64, local_u = 0.50, local_v = 0.95)
                sc2.input_lock_active = false
                let ok_il = ((((il_bd == sg.ErrInputLocked()) and (il_oa == sg.ErrInputLocked())) and (il_pin == sg.ErrInputLocked())) and ((il_on == sg.ErrInputLocked()) and ((il_dn == sg.ErrInputLocked()) and (il_dc == sg.ErrInputLocked()))))

                // (b) attenuation_card_active modal trap
                sc2.attenuation_card_active = true
                let ac_bd = sc2.BeginDrag(target_comp_id = 3u64)
                let (ac_oa, _) = sc2.OpenAnnotationSheet(parent_comp_id = 3u64, anchor_kind = sg.AnchorKindDocParagraph(), anchor_id = 2u64, owning_persona = 1u32, dock = sg.SheetDockBesideRight(), x = 800, y = 160, w = 280, h = 200)
                let ac_pin = sc2.PinAnnotationSheetToSlot(new_comp_id = 20u64, dest_col = 2, dest_row = 0, dest_row_span = 1)
                let ac_hb = ir.HitTestNotificationDrawerButton(scene = borrow! sc2, target_comp_id = 4u64, local_u = 0.50, local_v = 0.95)
                let (ac_dc, _) = ir.DispatchNotificationDrawerClick(scene = borrow! sc2, target_comp_id = 4u64, local_u = 0.50, local_v = 0.95)
                sc2.attenuation_card_active = false
                let ok_ac = ((((ac_bd == sg.ErrPermissionDenied()) and (ac_oa == sg.ErrPermissionDenied())) and (ac_pin == sg.ErrPermissionDenied())) and ((ac_hb == ir.NotifBtnNone()) and (ac_dc == sg.ErrPermissionDenied())))

                // (c) drag_active (second BeginDrag, OpenAnnotationSheet, PinAnnotationSheetToSlot)
                let _ = sc2.BeginDrag(target_comp_id = 3u64)
                let dr_bd = sc2.BeginDrag(target_comp_id = 4u64)
                let (dr_oa, _) = sc2.OpenAnnotationSheet(parent_comp_id = 3u64, anchor_kind = sg.AnchorKindDocParagraph(), anchor_id = 2u64, owning_persona = 1u32, dock = sg.SheetDockBesideRight(), x = 800, y = 160, w = 280, h = 200)
                let dr_pin = sc2.PinAnnotationSheetToSlot(new_comp_id = 20u64, dest_col = 2, dest_row = 0, dest_row_span = 1)
                let _ = sc2.CancelDrag()
                let ok_dr = ((dr_bd == sg.ErrInputLocked()) and (dr_oa == sg.ErrInputLocked())) and (dr_pin == sg.ErrInputLocked())

                // (d) vault_locked blocks DismissNotificationDrawer as well as Open/Pin/BeginDrag/Dispatch
                sc2.SetVaultLocked(locked = true)
                let vl_dn = sc2.DismissNotificationDrawer(target_comp_id = 4u64)
                let vl_on = sc2.OpenNotificationDrawer(target_comp_id = 4u64, severity = sg.NotifSeverityWarn(), action_kind = sg.NotifActionNone(), code = 1u16, target_id = 0u64)
                let (vl_dc, _) = ir.DispatchNotificationDrawerClick(scene = borrow! sc2, target_comp_id = 4u64, local_u = 0.50, local_v = 0.95)
                sc2.SetVaultLocked(locked = false)
                let ok_vl = ((vl_dn == sg.ErrVaultLocked()) and (vl_on == sg.ErrVaultLocked())) and (vl_dc == sg.ErrVaultLocked())

                // 4. Higher-Z sheet occlusion & narrow sw < 200 parity in HitTestAnnotationSheetButton,
                //    plus exact surface-derived UV bounds in HitTestNotificationDrawerButton!
                let (_, annot_sid) = sc2.OpenAnnotationSheet(parent_comp_id = 3u64, anchor_kind = sg.AnchorKindDocParagraph(), anchor_id = 3u64, owning_persona = 1u32, dock = sg.SheetDockBesideRight(), x = 800, y = 160, w = 280, h = 200)
                let (pin_vis, sid_vis) = ir.HitTestAnnotationSheetButton(scene = borrow! sc2, screen_x = 960.0, screen_y = 172.0)
                // Open higher-Z Log sheet directly overlapping the Annotation sheet's Pin button -> MUST occlude it!
                let (_, log_sid) = sc2.OpenCompanionSheet(parent_comp_id = 3u64, kind = sg.SheetKindLog(), dock = sg.SheetDockOverParent(), x = 790, y = 150, w = 320, h = 220)
                let (pin_occ, _) = ir.HitTestAnnotationSheetButton(scene = borrow! sc2, screen_x = 960.0, screen_y = 172.0)
                let _ = sc2.CloseCompanionSheet(target_sheet_id = log_sid)
                // Narrow Annotation sheet (sw = 160 < 200) renders no buttons -> HitTestAnnotationSheetButton returns AnnotBtnNone!
                let (_, _) = sc2.OpenAnnotationSheet(parent_comp_id = 3u64, anchor_kind = sg.AnchorKindDocParagraph(), anchor_id = 4u64, owning_persona = 1u32, dock = sg.SheetDockBesideRight(), x = 800, y = 160, w = 160, h = 200)
                let (pin_narrow, _) = ir.HitTestAnnotationSheetButton(scene = borrow! sc2, screen_x = 944.0, screen_y = 172.0)

                // Exact UV bounds on half-height (244 px) drawer: margin u = 0.01 (< 6/390) -> NotifBtnNone; button center (0.50, 0.91) -> NotifBtnPrimaryAction!
                let _ = sc2.OpenNotificationDrawer(target_comp_id = 1u64, severity = sg.NotifSeverityWarn(), action_kind = sg.NotifActionOpenAttenuation(), code = 5u16, target_id = 9u64)
                let nb_margin = ir.HitTestNotificationDrawerButton(scene = borrow! sc2, target_comp_id = 1u64, local_u = 0.01, local_v = 0.91)
                let nb_pri = ir.HitTestNotificationDrawerButton(scene = borrow! sc2, target_comp_id = 1u64, local_u = 0.50, local_v = 0.91)
                let nb_dis = ir.HitTestNotificationDrawerButton(scene = borrow! sc2, target_comp_id = 1u64, local_u = 0.85, local_v = 0.91)
                let ok_parity = ((((pin_vis == ir.AnnotBtnPin()) and (sid_vis == annot_sid)) and ((pin_occ == ir.AnnotBtnNone()) and (pin_narrow == ir.AnnotBtnNone()))) and (((nb_margin == ir.NotifBtnNone()) and (nb_pri == ir.NotifBtnPrimaryAction())) and (nb_dis == ir.NotifBtnDismiss())))

                // 5. ScreenPointToEmptySlot viewport bounds: negative, >= vp_w/vp_h, and huge 1e20 MUST return hit = false!
                let oob_neg = ir.ScreenPointToEmptySlot(scene = borrow! sc2, vp_w = 1920, vp_h = 1080, px = -1.0, py = 540.0)
                let oob_w = ir.ScreenPointToEmptySlot(scene = borrow! sc2, vp_w = 1920, vp_h = 1080, px = 1920.0, py = 540.0)
                let oob_h = ir.ScreenPointToEmptySlot(scene = borrow! sc2, vp_w = 1920, vp_h = 1080, px = 960.0, py = 1080.0)
                let oob_huge = ir.ScreenPointToEmptySlot(scene = borrow! sc2, vp_w = 1920, vp_h = 1080, px = 1.0e20, py = 540.0)
                let ok_vp = (((not oob_neg.hit) and (not oob_w.hit)) and ((not oob_h.hit) and (not oob_huge.hit)))

                var mask : u64 = 0u64
                if ok_col_guard then mask = mask + 1u64 end
                if ok_atomic_drag then mask = mask + 2u64 end
                if ok_il and ok_ac then mask = mask + 4u64 end
                if ok_dr and ok_vl then mask = mask + 8u64 end
                if ok_parity then mask = mask + 16u64 end
                if ok_vp then mask = mask + 32u64 end
                ret mask
            end
            """;

        var val = RunPureUxDriverOnChip(driver);
        Assert.Equal(SimValueKind.U64, val.Kind);
        Assert.Equal(63UL, val.AsU64());
    }

    [Fact]
    public void R8_10_SystemAndDirectory_HitTestParity_QuerySortFilter_DomainMeshForms_And_Notes_On_8x8_Chip()
    {
        const string driver = """
            import ux/hw_bridge as hw
            import ux/scene_graph as sg
            import ux/input_router as ir
            import ux/h3dc_compositor as comp
            import apps/system_directory as sysdir

            func RunStepSysAct
                ram : hw.UxDmaBuf
                scene : borrow! sg.GalleryScene
            yields u64
                let (w1, _) = sysdir.HandleSystemSurfaceClick(ram = ram, scene = borrow! scene, local_u = 160.0 / 390.0, local_v = 40.0 / 244.0)
                if w1 != 0u64 then ret 201u64 end
                if ram.LoadU32(offset = ir.RamSysUiOff() + 0u32) != ir.SysTabMachine() then ret 202u64 end

                let (w2, _) = sysdir.HandleSystemSurfaceClick(ram = ram, scene = borrow! scene, local_u = 90.0 / 390.0, local_v = 172.0 / 244.0)
                if w2 != 0u64 then ret 203u64 end
                if scene.ActiveSheetCount() != 1 then ret 204u64 end
                scene.CloseAllTransientSheets()

                let (w3, _) = sysdir.HandleSystemSurfaceClick(ram = ram, scene = borrow! scene, local_u = 40.0 / 390.0, local_v = 40.0 / 244.0)
                if w3 != 0u64 then ret 205u64 end

                let (w4, _) = sysdir.HandleSystemSurfaceClick(ram = ram, scene = borrow! scene, local_u = 295.0 / 390.0, local_v = 74.0 / 244.0)
                if w4 != 0u64 then ret 206u64 end
                if scene.IsPersonaVisible(pid = 1u32) or (not scene.IsPersonaAudioMuted(pid = 1u32)) then ret 207u64 end

                let (w5, _) = sysdir.HandleSystemSurfaceClick(ram = ram, scene = borrow! scene, local_u = 295.0 / 390.0, local_v = 74.0 / 244.0)
                if w5 != 0u64 then ret 208u64 end
                if (not scene.IsPersonaVisible(pid = 1u32)) or scene.IsPersonaAudioMuted(pid = 1u32) then ret 209u64 end

                let (_, lock_act) = sysdir.HandleSystemSurfaceClick(ram = ram, scene = borrow! scene, local_u = 345.0 / 390.0, local_v = 74.0 / 244.0)
                if lock_act != sysdir.SysActionLockAllSession() then ret 210u64 end

                // Regression (Finding 2): open unlock prompt, stage passphrase, click Network tab -> prompt closed & 256 B wiped!
                var wp : u64 = ram.StoreU32(offset = ir.RamSysUiOff() + 16u32, value = 1u32)
                wp = wp.BitOr(other = ram.StoreU32(offset = ir.RamSysUiOff() + 24u32, value = 4u32))
                wp = wp.BitOr(other = ram.StoreU64(offset = ir.RamSysUnlockPassOff(), value = 0x0000000044434241u64))
                if wp != 0u64 then ret 211u64 end
                let (wt_net, _) = sysdir.HandleSystemSurfaceClick(ram = ram, scene = borrow! scene, local_u = 100.0 / 390.0, local_v = 40.0 / 244.0)
                if wt_net != 0u64 then ret 212u64 end
                if ram.LoadU32(offset = ir.RamSysUiOff() + 16u32) != 0u32 then ret 213u64 end
                if ram.LoadU64(offset = ir.RamSysUnlockPassOff()) != 0u64 then ret 214u64 end
                let (wt_p, _) = sysdir.HandleSystemSurfaceClick(ram = ram, scene = borrow! scene, local_u = 40.0 / 390.0, local_v = 40.0 / 244.0)
                if wt_p != 0u64 then ret 215u64 end
                ret 0u64
            end

            func RunStepQuery
                ram : hw.UxDmaBuf
            yields u64
                let rows_dom_all = ir.BuildDirectoryViewRows(ram = ram, tab = ir.DirTabDomains(), scope = ir.DirScopeAll(), sort_col = 0u32, sort_desc = false, search_off = ir.RamDirSearchOff(), search_len = 0u32)
                if rows_dom_all.count != 3u32 then ret 301u64 end
                if rows_dom_all.idx[0] != 1u32 then ret 302u64 end
                let rows_dom_desc = ir.BuildDirectoryViewRows(ram = ram, tab = ir.DirTabDomains(), scope = ir.DirScopeAll(), sort_col = 0u32, sort_desc = true, search_off = ir.RamDirSearchOff(), search_len = 0u32)
                if rows_dom_desc.idx[0] != 2u32 then ret 303u64 end
                let rows_dom_mesh = ir.BuildDirectoryViewRows(ram = ram, tab = ir.DirTabDomains(), scope = ir.DirScopeMesh(), sort_col = 0u32, sort_desc = false, search_off = ir.RamDirSearchOff(), search_len = 0u32)
                if rows_dom_mesh.count != 1u32 then ret 304u64 end
                let ws_q = ram.StoreU64(offset = ir.RamDirSearchOff(), value = 0x007265696C657461u64) // "atelier"
                if ws_q != 0u64 then ret 305u64 end
                let rows_dom_search = ir.BuildDirectoryViewRows(ram = ram, tab = ir.DirTabDomains(), scope = ir.DirScopeAll(), sort_col = 0u32, sort_desc = false, search_off = ir.RamDirSearchOff(), search_len = 7u32)
                if (rows_dom_search.count != 1u32) or (rows_dom_search.idx[0] != 1u32) then ret 306u64 end
                ret ram.FillZero(offset = ir.RamDirSearchOff(), length = 32u32)
            end

            func RunStepDomains
                ram : hw.UxDmaBuf
                scene : borrow! sg.GalleryScene
            yields u64
                if sysdir.HandleDirectorySurfaceClick(ram = ram, scene = borrow! scene, local_u = 95.0 / 390.0, local_v = 40.0 / 244.0, screen_x = 100, screen_y = 600, vp_w = 1920, vp_h = 1080) != 0u64 then ret 401u64 end
                if sysdir.HandleDirectorySurfaceClick(ram = ram, scene = borrow! scene, local_u = 345.0 / 390.0, local_v = 14.0 / 244.0, screen_x = 400, screen_y = 580, vp_w = 1920, vp_h = 1080) != 0u64 then ret 402u64 end
                if sysdir.HandleDirectorySurfaceClick(ram = ram, scene = borrow! scene, local_u = 100.0 / 390.0, local_v = 166.0 / 244.0, screen_x = 100, screen_y = 700, vp_w = 1920, vp_h = 1080) != 0u64 then ret 403u64 end
                if ram.LoadU32(offset = ir.RamDirUiOff() + 40u32) != ir.DirFormErrNameRequired() then ret 404u64 end

                if sysdir.HandleDirectoryKey(ram = ram, key_code = 68u16, codepoint = 100u32) != 0u64 then ret 405u64 end
                if sysdir.HandleDirectoryKey(ram = ram, key_code = 69u16, codepoint = 101u32) != 0u64 then ret 406u64 end
                if sysdir.HandleDirectoryKey(ram = ram, key_code = 86u16, codepoint = 118u32) != 0u64 then ret 407u64 end
                if sysdir.HandleDirectorySurfaceClick(ram = ram, scene = borrow! scene, local_u = 100.0 / 390.0, local_v = 116.0 / 244.0, screen_x = 100, screen_y = 660, vp_w = 1920, vp_h = 1080) != 0u64 then ret 408u64 end
                if sysdir.HandleDirectorySurfaceClick(ram = ram, scene = borrow! scene, local_u = 280.0 / 390.0, local_v = 116.0 / 244.0, screen_x = 280, screen_y = 660, vp_w = 1920, vp_h = 1080) != 0u64 then ret 409u64 end
                if sysdir.HandleDirectorySurfaceClick(ram = ram, scene = borrow! scene, local_u = 100.0 / 390.0, local_v = 166.0 / 244.0, screen_x = 100, screen_y = 700, vp_w = 1920, vp_h = 1080) != 0u64 then ret 410u64 end
                if ram.LoadU32(offset = ir.RamDirUiOff() + 44u32) != 4u32 then ret 411u64 end
                let new_dom_off = ir.RamDirDomainsOff() + (3u32 * ir.DirEntryStride())
                if ram.LoadU32(offset = new_dom_off + 20u32) != 1u32 then ret 412u64 end
                if ram.LoadU32(offset = new_dom_off + 4u32) != 1u32 then ret 413u64 end

                // Duplicate negative control: "dev.gordon.personal" again -> DirFormErrDuplicate (2)
                if sysdir.HandleDirectorySurfaceClick(ram = ram, scene = borrow! scene, local_u = 345.0 / 390.0, local_v = 14.0 / 244.0, screen_x = 400, screen_y = 580, vp_w = 1920, vp_h = 1080) != 0u64 then ret 414u64 end
                if sysdir.HandleDirectoryKey(ram = ram, key_code = 68u16, codepoint = 100u32) != 0u64 then ret 415u64 end
                if sysdir.HandleDirectoryKey(ram = ram, key_code = 69u16, codepoint = 101u32) != 0u64 then ret 416u64 end
                if sysdir.HandleDirectoryKey(ram = ram, key_code = 86u16, codepoint = 118u32) != 0u64 then ret 417u64 end
                if sysdir.HandleDirectorySurfaceClick(ram = ram, scene = borrow! scene, local_u = 100.0 / 390.0, local_v = 116.0 / 244.0, screen_x = 100, screen_y = 660, vp_w = 1920, vp_h = 1080) != 0u64 then ret 418u64 end
                if sysdir.HandleDirectorySurfaceClick(ram = ram, scene = borrow! scene, local_u = 100.0 / 390.0, local_v = 166.0 / 244.0, screen_x = 100, screen_y = 700, vp_w = 1920, vp_h = 1080) != 0u64 then ret 419u64 end
                if ram.LoadU32(offset = ir.RamDirUiOff() + 40u32) != ir.DirFormErrDuplicate() then ret 420u64 end
                if ram.LoadU32(offset = ir.RamDirUiOff() + 44u32) != 4u32 then ret 421u64 end

                // Regression (Finding 7a): overlong sub-domain (>32 B with ".gordon.personal") rejects with DirFormErrNameTooLong!
                let w_long = ram.StoreU32(offset = ir.RamDirUiOff() + 28u32, value = 20u32)
                if w_long != 0u64 then ret 423u64 end
                if sysdir.HandleDirectorySurfaceClick(ram = ram, scene = borrow! scene, local_u = 100.0 / 390.0, local_v = 166.0 / 244.0, screen_x = 100, screen_y = 700, vp_w = 1920, vp_h = 1080) != 0u64 then ret 424u64 end
                if ram.LoadU32(offset = ir.RamDirUiOff() + 40u32) != ir.DirFormErrNameTooLong() then ret 425u64 end
                if ram.LoadU32(offset = ir.RamDirUiOff() + 44u32) != 4u32 then ret 426u64 end

                if sysdir.HandleDirectorySurfaceClick(ram = ram, scene = borrow! scene, local_u = 300.0 / 390.0, local_v = 166.0 / 244.0, screen_x = 300, screen_y = 700, vp_w = 1920, vp_h = 1080) != 0u64 then ret 422u64 end
                ret 0u64
            end

            func RunStepMeshAndTools
                ram : hw.UxDmaBuf
                scene : borrow! sg.GalleryScene
            yields u64
                if sysdir.HandleDirectorySurfaceClick(ram = ram, scene = borrow! scene, local_u = 155.0 / 390.0, local_v = 40.0 / 244.0, screen_x = 155, screen_y = 600, vp_w = 1920, vp_h = 1080) != 0u64 then ret 501u64 end
                if sysdir.HandleDirectorySurfaceClick(ram = ram, scene = borrow! scene, local_u = 345.0 / 390.0, local_v = 14.0 / 244.0, screen_x = 400, screen_y = 580, vp_w = 1920, vp_h = 1080) != 0u64 then ret 502u64 end
                if sysdir.HandleDirectoryKey(ram = ram, key_code = 77u16, codepoint = 77u32) != 0u64 then ret 503u64 end
                if sysdir.HandleDirectoryKey(ram = ram, key_code = 49u16, codepoint = 49u32) != 0u64 then ret 504u64 end
                if sysdir.HandleDirectorySurfaceClick(ram = ram, scene = borrow! scene, local_u = 190.0 / 390.0, local_v = 116.0 / 244.0, screen_x = 190, screen_y = 660, vp_w = 1920, vp_h = 1080) != 0u64 then ret 505u64 end
                if sysdir.HandleDirectorySurfaceClick(ram = ram, scene = borrow! scene, local_u = 100.0 / 390.0, local_v = 166.0 / 244.0, screen_x = 100, screen_y = 700, vp_w = 1920, vp_h = 1080) != 0u64 then ret 506u64 end
                if ram.LoadU32(offset = ir.RamDirUiOff() + 48u32) != 3u32 then ret 507u64 end

                if sysdir.HandleDirectorySurfaceClick(ram = ram, scene = borrow! scene, local_u = 354.0 / 390.0, local_v = 114.0 / 244.0, screen_x = 354, screen_y = 680, vp_w = 1920, vp_h = 1080) != 0u64 then ret 508u64 end
                if scene.annot_sheet_id == 0u64 then ret 509u64 end
                let (_, c4, r4, sp4) = scene.GetCompartmentSlotWithSpan(target_comp_id = 4u64)
                if (c4 != 1) or ((r4 != 0) or (sp4 != 2)) then ret 510u64 end

                if sysdir.HandleDirectorySurfaceClick(ram = ram, scene = borrow! scene, local_u = 205.0 / 390.0, local_v = 40.0 / 244.0, screen_x = 205, screen_y = 600, vp_w = 1920, vp_h = 1080) != 0u64 then ret 511u64 end
                if sysdir.HandleDirectorySurfaceClick(ram = ram, scene = borrow! scene, local_u = 312.0 / 390.0, local_v = 140.0 / 244.0, screen_x = 312, screen_y = 700, vp_w = 1920, vp_h = 1080) != 0u64 then ret 512u64 end
                if scene.CompartmentCount() != 5 then ret 513u64 end
                if scene.HasAnyPairwiseOverlap(gallery_id = 0u32) then ret 514u64 end

                // Regression (Finding 6): Remote Persona Note uses slot 8..11 & anchor_id + 50 (no collision with local slot 4!)
                let r0 = comp.CompRamRemoteRosterOff()
                var wr : u64 = ram.StoreU32(offset = 380u32, value = 1u32)
                wr = wr.BitOr(other = ram.StoreU32(offset = r0 + 0u32, value = 1u32))
                wr = wr.BitOr(other = ram.StoreU32(offset = r0 + 8u32, value = 5u32))
                wr = wr.BitOr(other = ram.StoreU32(offset = r0 + 12u32, value = 9u32))
                wr = wr.BitOr(other = ram.StoreU64(offset = r0 + 136u32, value = 0x0000006172616C43u64)) // "Clara" (sorts first!)
                wr = wr.BitOr(other = ram.StoreU64(offset = r0 + 168u32, value = 0x6F6C6C65682E616Du64))
                if wr != 0u64 then ret 515u64 end
                if sysdir.HandleDirectorySurfaceClick(ram = ram, scene = borrow! scene, local_u = 40.0 / 390.0, local_v = 40.0 / 244.0, screen_x = 40, screen_y = 600, vp_w = 1920, vp_h = 1080) != 0u64 then ret 516u64 end
                if sysdir.HandleDirectorySurfaceClick(ram = ram, scene = borrow! scene, local_u = 354.0 / 390.0, local_v = 114.0 / 244.0, screen_x = 354, screen_y = 680, vp_w = 1920, vp_h = 1080) != 0u64 then ret 517u64 end
                if ram.LoadU32(offset = ir.RamAnnotCountsOff() + (8u32 * 4u32)) != 1u32 then ret 518u64 end
                if ram.LoadU32(offset = ir.RamAnnotCountsOff() + (4u32 * 4u32)) != 0u32 then ret 519u64 end
                if scene.annot_anchor_id != 150u64 then ret 520u64 end

                // Regression (Finding 7b): HitTestCompartmentChrome exact micro-pill parity
                if ir.HitTestCompartmentChrome(local_u = 255.0 / 390.0, local_v = 14.0 / 244.0, surf_h = 244.0, show_notes_pill = true) != ir.ChromeNotes() then ret 521u64 end
                if ir.HitTestCompartmentChrome(local_u = 255.0 / 390.0, local_v = 14.0 / 244.0, surf_h = 244.0, show_notes_pill = false) != ir.ChromeNone() then ret 522u64 end
                if ir.HitTestCompartmentChrome(local_u = 294.0 / 390.0, local_v = 14.0 / 244.0, surf_h = 244.0, show_notes_pill = true) != ir.ChromeLog() then ret 523u64 end
                if ir.HitTestCompartmentChrome(local_u = 328.0 / 390.0, local_v = 14.0 / 244.0, surf_h = 244.0, show_notes_pill = true) != ir.ChromeCode() then ret 524u64 end
                if ir.HitTestCompartmentChrome(local_u = 366.0 / 390.0, local_v = 14.0 / 244.0, surf_h = 244.0, show_notes_pill = true) != ir.ChromeHist() then ret 525u64 end
                ret 0u64
            end

            func RunTest
                ram_cap : u64
                ram_id : u32
                ram_gen : u32
                ram_len : u32
            yields u64
                let ram = hw.MakeUxDmaBuf(
                    cap_handle = ram_cap, buffer_id = ram_id, generation = ram_gen,
                    byte_length = ram_len, permissions = 24u16, owner_actor_id = 0u32)
                let z0 = ram.FillZero(offset = 0u32, length = 24576u32)
                if z0 != 0u64 then
                    ret 100u64
                end

                // Seed 2 local enrolled Personas in RamLocalRosterOff (10240): slot 0 = "Gordon"/"gordon.personal" (Admin), slot 1 = "Research"/"lab.domain"
                let e0 = comp.CompRamLocalRosterOff()
                let e1 = comp.CompRamLocalRosterOff() + comp.CompRosterStride()
                var w : u64 = ram.StoreU32(offset = 352u32, value = 2u32)
                w = w.BitOr(other = ram.StoreU32(offset = 356u32, value = 0u32))
                w = w.BitOr(other = ram.StoreU32(offset = 376u32, value = 1u32))
                w = w.BitOr(other = ram.StoreU32(offset = e0 + 0u32, value = 1u32))
                w = w.BitOr(other = ram.StoreU32(offset = e0 + 4u32, value = 1u32))
                w = w.BitOr(other = ram.StoreU32(offset = e0 + 8u32, value = 6u32))
                w = w.BitOr(other = ram.StoreU32(offset = e0 + 12u32, value = 15u32))
                w = w.BitOr(other = ram.StoreU64(offset = e0 + 136u32, value = 0x00006E6F64726F47u64)) // "Gordon"
                w = w.BitOr(other = ram.StoreU64(offset = e0 + 168u32, value = 0x702E6E6F64726F67u64)) // "gordon.p"
                w = w.BitOr(other = ram.StoreU64(offset = e0 + 176u32, value = 0x006C616E6F737265u64)) // "ersonal"

                w = w.BitOr(other = ram.StoreU32(offset = e1 + 0u32, value = 1u32))
                w = w.BitOr(other = ram.StoreU32(offset = e1 + 4u32, value = 0u32))
                w = w.BitOr(other = ram.StoreU32(offset = e1 + 8u32, value = 8u32))
                w = w.BitOr(other = ram.StoreU32(offset = e1 + 12u32, value = 10u32))
                w = w.BitOr(other = ram.StoreU64(offset = e1 + 136u32, value = 0x6863726165736552u64)) // "Research"
                w = w.BitOr(other = ram.StoreU64(offset = e1 + 168u32, value = 0x616D6F642E62616Cu64)) // "lab.doma"
                w = w.BitOr(other = ram.StoreU64(offset = e1 + 176u32, value = 0x0000000000006E69u64)) // "in"

                var scene = sg.NewAtelierGalleryScene()
                let _ = sg.SeedInitialAtelierGallery(scene = borrow! scene, gallery_id = 0u32, owner_persona_id = 1u32)
                if w != 0u64 then
                    ret 101u64
                end
                let w_init = sysdir.InitUnlockedAtelierSessionState(ram = ram, scene = borrow! scene, active_slot = 0u32, nic_hw_addr = 0x0248_4A00_0000_0001u64)
                if w_init != 0u64 then
                    ret 102u64
                end

                // 1. Hit-test parity for System
                let (sh_t1, _) = ir.HitTestSystemSurface(local_u = 100.0 / 390.0, local_v = 40.0 / 244.0, active_tab = 0u32, prompt_active = 0u32, row_count = 1u32)
                let (sh_t2, _) = ir.HitTestSystemSurface(local_u = 160.0 / 390.0, local_v = 40.0 / 244.0, active_tab = 0u32, prompt_active = 0u32, row_count = 1u32)
                let (sh_tog, sh_ti) = ir.HitTestSystemSurface(local_u = 295.0 / 390.0, local_v = 74.0 / 244.0, active_tab = 0u32, prompt_active = 0u32, row_count = 1u32)
                let (sh_lk, _) = ir.HitTestSystemSurface(local_u = 345.0 / 390.0, local_v = 74.0 / 244.0, active_tab = 0u32, prompt_active = 0u32, row_count = 1u32)
                let (sh_log, _) = ir.HitTestSystemSurface(local_u = 90.0 / 390.0, local_v = 172.0 / 244.0, active_tab = 2u32, prompt_active = 0u32, row_count = 1u32)
                let (sh_uadd, _) = ir.HitTestSystemSurface(local_u = 120.0 / 390.0, local_v = 164.0 / 244.0, active_tab = 0u32, prompt_active = 1u32, row_count = 1u32)
                let (sh_ucan, _) = ir.HitTestSystemSurface(local_u = 300.0 / 390.0, local_v = 164.0 / 244.0, active_tab = 0u32, prompt_active = 1u32, row_count = 1u32)
                let (sh_oob, _) = ir.HitTestSystemSurface(local_u = -0.1, local_v = 0.5, active_tab = 0u32, prompt_active = 0u32, row_count = 1u32)
                let ok_sys_hit = (((((sh_t1 == ir.SysHitTabNetwork()) and (sh_t2 == ir.SysHitTabMachine())) and ((sh_tog == ir.SysHitPersonaToggle()) and (sh_ti == 0u32))) and ((sh_lk == ir.SysHitPersonaLock()) and (sh_log == ir.SysHitOpenSystemLog()))) and (((sh_uadd == ir.SysHitPromptUnlockBtn()) and (sh_ucan == ir.SysHitPromptCancelBtn())) and (sh_oob == ir.SysHitNone())))
                if not ok_sys_hit then ret 103u64 end

                let s2 = RunStepSysAct(ram = ram, scene = borrow! scene)
                if s2 != 0u64 then ret s2 end
                let s3 = RunStepQuery(ram = ram)
                if s3 != 0u64 then ret s3 end
                let s4 = RunStepDomains(ram = ram, scene = borrow! scene)
                if s4 != 0u64 then ret s4 end
                let s5 = RunStepMeshAndTools(ram = ram, scene = borrow! scene)
                if s5 != 0u64 then ret s5 end
                ret 63u64
            end

            func Main yields u64
                ret 0u64
            end
            """;

        var linked = NativeAppsCatalog.CompileAndLinkWithApps(
            driver,
            driverNamespace: "ux_r8_10_sysdir_test",
            extraRootTemplates: ["Main", "RunTest"]);
        var container = linked.Container!;
        var vres = IsaValidator.Validate(container, new ValidationOptions(VerifyContentHashes: true, AllowPrivilegedCapConstruction: false));
        Assert.True(vres.IsSuccess, string.Join("; ", vres.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));
        var tplIdx = FindTemplate(container, "RunTest");
        var cfg = SimulatorConfig.FromProfile(ChipProfileKind.DesktopNative, maxSteps: 30_000_000, enableSpilling: true);
        var sim = new ChipSimulator(container, cfg);
        var bus = new PeripheralBus(sim, enableReplayRecording: false);
        Assert.True(bus.Buffers.TryAllocate(0, 65536, CapPermissions.Read | CapPermissions.Write, 32 * 1024 * 1024, out var ramCap, out _));
        var tile0 = sim.GetTile(0);
        var args = PackTuple(tile0, [
            sim.CreateBufferCapability(0, ramCap.BufferId, ramCap.Generation, CapPermissions.Read | CapPermissions.Write),
            tile0.AllocateImmU32Node(ramCap.BufferId),
            tile0.AllocateImmU32Node(ramCap.Generation),
            tile0.AllocateImmU32Node((uint)ramCap.ByteLength),
        ]);
        tile0.LoadTemplateWithRoots(tplIdx, [PortValue.FromSlot(args, PortSlot.Principal), PortValue.FromRoot(0)]);
        var res = sim.RunParallel(maxSteps: 30_000_000, epochBatchSize: 128);
        Assert.True(res.ReachedNormalForm, $"R8-10 SysDir test did not reach normal form (interactions={res.TotalInteractions}).");
        var ramDump = new byte[24576];
        Assert.True(bus.Buffers.TryReadComputeBytes(ramCap, 0, ramDump, out _));
        uint Ru32(int off) => BinaryPrimitives.ReadUInt32LittleEndian(ramDump.AsSpan(off, 4));
        var val = sim.ReadRootValue(0);
        Assert.True(
            val.Kind == SimValueKind.U64,
            $"Expected U64, got {val.Kind} ({val}), interactions={res.TotalInteractions}, " +
            $"mask={Ru32(16388)}, sysTab={Ru32(16384)}, logOpen={Ru32(16420)}, dirTab={Ru32(17664)}, domCnt={Ru32(17708)}, meshCnt={Ru32(17712)}, formErr={Ru32(17704)}, lastSpawn={Ru32(17724)}");
        Assert.Equal(63UL, val.AsU64());
    }
}
