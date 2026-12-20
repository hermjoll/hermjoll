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
}
