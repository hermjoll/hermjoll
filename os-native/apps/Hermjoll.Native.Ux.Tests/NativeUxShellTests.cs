using System.Buffers.Binary;
using System.Reflection;
using System.Text;
using Hermjoll.Native.Apps;
using Hermjoll.Native.Identity;
using Hermjoll.Native.Tcb;
using Hermjoll.Native.UxShell;
using Laeradr.Isa.Model;
using Laeradr.Isa.Validator;
using Laeradr.Peripherals.Bus;
using Laeradr.Peripherals.Display;
using Laeradr.Peripherals.Storage;
using Laeradr.Simulator;
using Laeradr.Simulator.Observability;
using Laeradr.Simulator.Scaled;
using Laeradr.Simulator.Tile;
using Verdandi.Compiler;
using Verdandi.Compiler.Linking;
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
        foreach (var mod in NativeAppsCatalog.AppModules)
        {
            Assert.False(mod.AllowExternLasm, $"App module '{mod.SourcePath}' must have AllowExternLasm = false.");
        }

        const string probe = """
            import ux/scene_graph as sg
            import ux/input_router as ir
            import ux/hvgf_typography as typo
            import ux/h3dc_compositor as comp
            import apps/verdandi_mini_compiler as mc
            import apps/core_shell as apps
            import apps/docs_contacts_annotations as dca
            import apps/system_directory as sysdir

            func Main yields bool
                let sc = sg.NewGalleryScene()
                let ct = ir.NewContentControlTable()
                let _ = typo.EmptyFontView()
                let _ = apps.NewVaultLockApp(pass_hash = 1u64, start_locked = true)
                ret (sc.CompartmentCount() == 0) and (mc.CompOk() == 0u16) and (comp.H3dcMagic() == 0x4344_3348u32) and (ct.HitTestLocal(target_comp_id = 1u64, local_u = 0.5, local_v = 0.5).hit == false) and (dca.UnifiedToSceneAnchorKind(unified_kind = ir.AnnotKindDocPara()) == sg.AnchorKindDocParagraph()) and (sysdir.SysActionNone() == 0u8)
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

    [Fact]
    public void R8_11_DocumentationMultiTabLinks_LeftGutterAnnotations_And_ExclusiveGuidedTour_On_8x8_Chip()
    {
        const string driver = """
            import ux/hw_bridge as hw
            import ux/scene_graph as sg
            import ux/input_router as ir
            import ux/h3dc_compositor as comp
            import apps/docs_contacts_annotations as dca
            import apps/system_directory as sysdir

            func RunTest
                ram_cap : u64
                ram_id : u32
                ram_gen : u32
                ram_len : u32
            yields u64
                let ram = hw.MakeUxDmaBuf(
                    cap_handle = ram_cap, buffer_id = ram_id, generation = ram_gen,
                    byte_length = ram_len, permissions = 24u16, owner_actor_id = 0u32)
                if ram.FillZero(offset = 0u32, length = 40960u32) != 0u64 then ret 100u64 end

                // Seed local Persona 0 = "Gordon" / "gordon.personal"
                let e0 = comp.CompRamLocalRosterOff()
                var w : u64 = ram.StoreU32(offset = 352u32, value = 1u32)
                w = w.BitOr(other = ram.StoreU32(offset = 356u32, value = 0u32))
                w = w.BitOr(other = ram.StoreU32(offset = e0 + 0u32, value = 1u32))
                w = w.BitOr(other = ram.StoreU32(offset = e0 + 8u32, value = 6u32))
                w = w.BitOr(other = ram.StoreU32(offset = e0 + 12u32, value = 15u32))
                w = w.BitOr(other = ram.StoreU64(offset = e0 + 136u32, value = 0x00006E6F64726F47u64))
                w = w.BitOr(other = ram.StoreU64(offset = e0 + 168u32, value = 0x702E6E6F64726F67u64))
                w = w.BitOr(other = ram.StoreU64(offset = e0 + 176u32, value = 0x006C616E6F737265u64))
                if w != 0u64 then ret 101u64 end

                var scene = sg.NewAtelierGalleryScene()
                let _ = sg.SeedInitialAtelierGallery(scene = borrow! scene, gallery_id = 0u32, owner_persona_id = 1u32)
                if sysdir.InitUnlockedAtelierSessionState(ram = ram, scene = borrow! scene, active_slot = 0u32, nic_hw_addr = 0x0248_4A00_0000_0001u64) != 0u64 then ret 102u64 end

                // 1. Verify initial Overview tab state (tab_count == 1, active == 0, tabs[0] == 0, exclusive cap == 1)
                if ram.LoadU32(offset = ir.RamDocUiOff() + 0u32) != 1u32 then ret 201u64 end
                if ram.LoadU32(offset = ir.RamDocUiOff() + 4u32) != 0u32 then ret 202u64 end
                if ram.LoadU32(offset = ir.RamDocUiOff() + 28u32) != 0u32 then ret 203u64 end
                if ram.LoadU32(offset = ir.RamDocUiOff() + 20u32) != 1u32 then ret 204u64 end

                // 2. Default click on "Verdandi Linear" link (x=80, y=258 -> page 1) -> opens NEW tab 1!
                if dca.HandleDocumentationClick(ram = ram, scene = borrow! scene, comp_id = 3u64, local_u = 80.0 / 390.0, local_v = 258.0 / 520.0, screen_x = 960, screen_y = 540, vp_w = 1920, vp_h = 1080, shift_held = false) != 0u64 then ret 205u64 end
                let (w_click1, _) = sysdir.CommitTypedDragDrop(ram = ram, scene = borrow! scene, screen_x = 960, screen_y = 540, vp_w = 1920, vp_h = 1080)
                if w_click1 != 0u64 then ret 206u64 end
                if ram.LoadU32(offset = ir.RamDocUiOff() + 0u32) != 2u32 then ret 207u64 end
                if ram.LoadU32(offset = ir.RamDocUiOff() + 4u32) != 1u32 then ret 208u64 end
                if ram.LoadU32(offset = ir.RamDocUiOff() + 32u32) != 1u32 then ret 209u64 end

                // 3. Shift+Click on first Related Cross-Link on Page 1 (y=384 -> page 2 "Laeradr") -> navigates IN-PLACE!
                if dca.HandleDocumentationClick(ram = ram, scene = borrow! scene, comp_id = 3u64, local_u = 120.0 / 390.0, local_v = 384.0 / 520.0, screen_x = 960, screen_y = 680, vp_w = 1920, vp_h = 1080, shift_held = true) != 0u64 then ret 210u64 end
                let (w_sh, _) = sysdir.CommitTypedDragDrop(ram = ram, scene = borrow! scene, screen_x = 960, screen_y = 680, vp_w = 1920, vp_h = 1080)
                if w_sh != 0u64 then ret 211u64 end
                if ram.LoadU32(offset = ir.RamDocUiOff() + 0u32) != 2u32 then ret 212u64 end
                if ram.LoadU32(offset = ir.RamDocUiOff() + 4u32) != 1u32 then ret 213u64 end
                if ram.LoadU32(offset = ir.RamDocUiOff() + 32u32) != 2u32 then ret 214u64 end

                // 4. Open up to max 5 tabs & verify cap + tab close button!
                if dca.ResolveDocumentationLinkClick(ram = ram, target_page_id = 3u32, shift_held = false) != 0u64 then ret 215u64 end
                if dca.ResolveDocumentationLinkClick(ram = ram, target_page_id = 4u32, shift_held = false) != 0u64 then ret 216u64 end
                if dca.ResolveDocumentationLinkClick(ram = ram, target_page_id = 5u32, shift_held = false) != 0u64 then ret 217u64 end
                if ram.LoadU32(offset = ir.RamDocUiOff() + 0u32) != 5u32 then ret 218u64 end
                // 6th distinct page reuses last tab (index 4) without overflowing 5!
                if dca.ResolveDocumentationLinkClick(ram = ram, target_page_id = 6u32, shift_held = false) != 0u64 then ret 219u64 end
                if ram.LoadU32(offset = ir.RamDocUiOff() + 0u32) != 5u32 then ret 220u64 end
                if ram.LoadU32(offset = ir.RamDocUiOff() + 44u32) != 6u32 then ret 221u64 end
                // Close tab 1 via 'x' hit target (tw=44, stride=46 -> tab 1 x0=52, close at 88)
                if dca.HandleDocumentationClick(ram = ram, scene = borrow! scene, comp_id = 3u64, local_u = 88.0 / 390.0, local_v = 14.0 / 520.0, screen_x = 88, screen_y = 14, vp_w = 1920, vp_h = 1080, shift_held = false) != 0u64 then ret 222u64 end
                if ram.LoadU32(offset = ir.RamDocUiOff() + 0u32) != 4u32 then ret 223u64 end

                // Switch back to Tab 0 (Overview)
                if dca.HandleDocumentationClick(ram = ram, scene = borrow! scene, comp_id = 3u64, local_u = 20.0 / 390.0, local_v = 14.0 / 520.0, screen_x = 20, screen_y = 14, vp_w = 1920, vp_h = 1080, shift_held = false) != 0u64 then ret 224u64 end
                if ram.LoadU32(offset = ir.RamDocUiOff() + 4u32) != 0u32 then ret 225u64 end

                // 5. Drag link ("PQ-FLIP & HJOB", page 4, y=336) onto an empty Gallery slot -> spawns Documentation compartment with SpawnMetaDocPage(4) & zero overlap!
                if dca.HandleDocumentationClick(ram = ram, scene = borrow! scene, comp_id = 3u64, local_u = 80.0 / 390.0, local_v = 336.0 / 520.0, screen_x = 960, screen_y = 600, vp_w = 1920, vp_h = 1080, shift_held = false) != 0u64 then ret 226u64 end
                if ram.StoreU32(offset = ir.RamDragStateOff() + 36u32, value = 1u32) != 0u64 then ret 227u64 end
                // Zoom out FOV so empty Gallery column +2 is visible on screen, then drop at (1740, 460)!
                scene.camera_fov_deg = 82.0
                let (w_drag, _) = sysdir.CommitTypedDragDrop(ram = ram, scene = borrow! scene, screen_x = 1740, screen_y = 460, vp_w = 1920, vp_h = 1080)
                scene.camera_fov_deg = sg.DefaultCameraFovDeg()
                if w_drag != 0u64 then ret 228u64 end
                if scene.CompartmentCount() != 5 then ret 229u64 end
                if scene.HasAnyPairwiseOverlap(gallery_id = 0u32) then ret 230u64 end
                let (sp_page, is_sp) = dca.GetDocumentationPageId(ram = ram, scene = borrow! scene, comp_id = 5u64)
                if (not is_sp) or (sp_page != 4u32) then ret 231u64 end

                // 6. Left-gutter paragraph annotation on Overview paragraph 1 (cy=126) -> ○ -> amber ● 1 -> ○!
                let vis = ir.ActiveVisiblePersonaMask(ram = ram)
                if ir.CountAnnotationsForAnchor(ram = ram, owner_slot_mask = vis, anchor_kind = ir.AnnotKindDocPara(), anchor_id = 1u64) != 0u32 then ret 232u64 end
                if dca.HandleDocumentationClick(ram = ram, scene = borrow! scene, comp_id = 3u64, local_u = 20.0 / 390.0, local_v = 126.0 / 520.0, screen_x = 760, screen_y = 320, vp_w = 1920, vp_h = 1080, shift_held = false) != 0u64 then ret 233u64 end
                if scene.annot_sheet_id == 0u64 then ret 234u64 end
                if scene.annot_anchor_kind != sg.AnchorKindDocParagraph() then ret 235u64 end
                if ram.LoadU32(offset = ir.RamAnnotUiOff() + 20u32) != 1u32 then ret 236u64 end
                // Type "Hi" directly (zero Save button, U6) -> flips count 0 -> 1 & marks HANT dirty!
                if dca.HandleAnnotationEditorKey(ram = ram, scene = borrow! scene, key_code = 0u16, codepoint = 72u32) != 0u64 then ret 237u64 end
                if dca.HandleAnnotationEditorKey(ram = ram, scene = borrow! scene, key_code = 0u16, codepoint = 105u32) != 0u64 then ret 238u64 end
                if ir.CountAnnotationsForAnchor(ram = ram, owner_slot_mask = vis, anchor_kind = ir.AnnotKindDocPara(), anchor_id = 1u64) != 1u32 then ret 239u64 end
                if ram.LoadU32(offset = ir.RamContactsUiOff() + 116u32) != 1u32 then ret 240u64 end
                // Backspace twice -> frees annotation and reverts ○!
                if dca.HandleAnnotationEditorKey(ram = ram, scene = borrow! scene, key_code = ir.KeyBackspace(), codepoint = 0u32) != 0u64 then ret 241u64 end
                if dca.HandleAnnotationEditorKey(ram = ram, scene = borrow! scene, key_code = ir.KeyBackspace(), codepoint = 0u32) != 0u64 then ret 242u64 end
                if ir.CountAnnotationsForAnchor(ram = ram, owner_slot_mask = vis, anchor_kind = ir.AnnotKindDocPara(), anchor_id = 1u64) != 0u32 then ret 243u64 end

                // 7. Exclusive TransientOverlayCap 4-step Guided Tour (U2 zero focus steal + subordinate to VaultLock & AttenuationCard!)
                scene.focused_comp_id = 1u64 // Focus System
                if dca.HandleDocumentationClick(ram = ram, scene = borrow! scene, comp_id = 3u64, local_u = 280.0 / 390.0, local_v = 466.0 / 520.0, screen_x = 1000, screen_y = 820, vp_w = 1920, vp_h = 1080, shift_held = false) != 0u64 then ret 244u64 end
                if ram.LoadU32(offset = ir.RamDocUiOff() + 12u32) != 1u32 then ret 245u64 end
                if ram.LoadU32(offset = ir.RamDocUiOff() + 16u32) != 0u32 then ret 246u64 end
                if scene.focused_comp_id != 1u64 then ret 247u64 end

                // Subordinate to AttenuationCard & VaultLock: HitTestGuidedTourOverlay returns TourBtnNone()!
                let (tcx, tcy, tcw, tch) = ir.ComputeGuidedTourCardRect(vp_w = 1920, vp_h = 1080)
                let nxt_x = (((tcx + tcw) - 150) + 20).ToF64()
                let nxt_y = (((tcy + tch) - 30) + 10).ToF64()
                scene.attenuation_card_active = true
                if ir.HitTestGuidedTourOverlay(scene = borrow! scene, ram = ram, screen_x = nxt_x, screen_y = nxt_y, vp_w = 1920, vp_h = 1080) != ir.TourBtnNone() then ret 248u64 end
                scene.attenuation_card_active = false
                scene.vault_locked = true
                if ir.HitTestGuidedTourOverlay(scene = borrow! scene, ram = ram, screen_x = nxt_x, screen_y = nxt_y, vp_w = 1920, vp_h = 1080) != ir.TourBtnNone() then ret 249u64 end
                scene.vault_locked = false

                // Step through all 4 steps 0 -> 1 -> 2 -> 3 -> close with ZERO focus steal!
                var step_k : u32 = 0u32
                while step_k < 4u32 do
                    let tb = ir.HitTestGuidedTourOverlay(scene = borrow! scene, ram = ram, screen_x = nxt_x, screen_y = nxt_y, vp_w = 1920, vp_h = 1080)
                    if tb != ir.TourBtnNext() then ret 250u64 + step_k.ToU64() end
                    if dca.HandleGuidedTourClick(ram = ram, tour_btn = tb) != 0u64 then ret 260u64 end
                    if scene.focused_comp_id != 1u64 then ret 261u64 end
                    step_k = step_k + 1u32
                end
                if ram.LoadU32(offset = ir.RamDocUiOff() + 12u32) != 0u32 then ret 262u64 end

                // Revoking exclusive TransientOverlayCap -> Start Guided Tour fails closed with ErrPermissionDenied!
                if ram.StoreU32(offset = ir.RamDocUiOff() + 20u32, value = 0u32) != 0u64 then ret 263u64 end
                if dca.HandleDocumentationClick(ram = ram, scene = borrow! scene, comp_id = 3u64, local_u = 280.0 / 390.0, local_v = 466.0 / 520.0, screen_x = 1000, screen_y = 820, vp_w = 1920, vp_h = 1080, shift_held = false) != 0u64 then ret 264u64 end
                if ram.LoadU32(offset = ir.RamDocUiOff() + 12u32) != 0u32 then ret 265u64 end
                if ram.LoadU32(offset = ir.RamDocUiOff() + 52u32) != sg.ErrPermissionDenied().ToU32() then ret 266u64 end

                ret 1001u64
            end

            func Main yields u64 ret 0u64 end
            """;

        var linked = NativeAppsCatalog.CompileAndLinkWithApps(driver, "ux_r8_11_doc_test", extraRootTemplates: ["Main", "RunTest"]);
        var container = linked.Container!;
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
        tile0.LoadTemplateWithRoots(FindTemplate(container, "RunTest"), [PortValue.FromSlot(args, PortSlot.Principal), PortValue.FromRoot(0)]);
        var res = sim.RunParallel(maxSteps: 30_000_000, epochBatchSize: 128);
        Assert.True(res.ReachedNormalForm, $"R8-11 Documentation test did not reach normal form (interactions={res.TotalInteractions}).");
        var val = sim.ReadRootValue(0);
        Assert.Equal(SimValueKind.U64, val.Kind);
        Assert.Equal(1001UL, val.AsU64());
    }

    private const string TestContactsFixtureVrd = """
            // Test-only fixture seeding 3 contacts (Alice #core/#ux, Bob #dsp, Clara #lang) & 4 threaded messages
            // AFTER asserting production InitUnlockedAtelierSessionState boots cleanly with 0 demo contacts & 0 messages!
            func SeedTestContactsFixture
                ram : hw.UxDmaBuf
                eff_slot : u32
            yields u64
                var w : u64 = ram.StoreU32(offset = ir.RamContactsUiOff() + 0u32, value = 1u32)
                w = w.BitOr(other = ram.StoreU32(offset = ir.RamContactsUiOff() + 4u32, value = 1u32))
                w = w.BitOr(other = ram.StoreU32(offset = ir.RamContactsUiOff() + 40u32, value = 4u32))
                w = w.BitOr(other = ram.StoreU32(offset = ir.RamContactsUiOff() + 44u32, value = 5u32))
                w = w.BitOr(other = ram.StoreU32(offset = ir.RamContactsUiOff() + 120u32, value = 14u32))
                w = w.BitOr(other = ram.StoreU32(offset = ir.RamContactsUiOff() + 124u32, value = 14u32))

                let c0 = ir.RamContactsTableOff() + (0u32 * ir.ContactStride())
                w = w.BitOr(other = ram.StoreU32(offset = c0 + 0u32, value = 1u32))
                w = w.BitOr(other = ram.StoreU32(offset = c0 + 4u32, value = 1u32))
                w = w.BitOr(other = ram.StoreU32(offset = c0 + 8u32, value = eff_slot))
                w = w.BitOr(other = ram.StoreU32(offset = c0 + 12u32, value = 0u32))
                w = w.BitOr(other = ram.StoreU64(offset = c0 + 16u32, value = 420u64))
                w = w.BitOr(other = ram.StoreU32(offset = c0 + 24u32, value = 5u32))
                w = w.BitOr(other = ram.StoreU32(offset = c0 + 28u32, value = 14u32))
                w = w.BitOr(other = dca.DcaStoreAscii1(ram = ram, dst_off = c0 + 32u32, w0 = 0x0000006563696C41u64))
                w = w.BitOr(other = dca.DcaStoreAscii2(ram = ram, dst_off = c0 + 56u32, w0 = 0x65702E6563696C61u64, w1 = 0x00006C616E6F7372u64))
                w = w.BitOr(other = ram.StoreU32(offset = c0 + 80u32, value = 2u32))
                w = w.BitOr(other = ram.StoreU32(offset = c0 + 84u32, value = 4u32))
                w = w.BitOr(other = ram.StoreU32(offset = c0 + 88u32, value = 2u32))
                w = w.BitOr(other = dca.DcaStoreAscii1(ram = ram, dst_off = c0 + 96u32, w0 = 0x0000000065726F63u64))
                w = w.BitOr(other = dca.DcaStoreAscii1(ram = ram, dst_off = c0 + 112u32, w0 = 0x0000000000007875u64))
                w = w.BitOr(other = ram.StoreU32(offset = c0 + 144u32, value = 1u32))
                w = w.BitOr(other = ram.StoreU32(offset = c0 + ir.ContactCheckedOff(), value = 1u32))

                let c1 = ir.RamContactsTableOff() + (1u32 * ir.ContactStride())
                w = w.BitOr(other = ram.StoreU32(offset = c1 + 0u32, value = 1u32))
                w = w.BitOr(other = ram.StoreU32(offset = c1 + 4u32, value = 2u32))
                w = w.BitOr(other = ram.StoreU32(offset = c1 + 8u32, value = eff_slot))
                w = w.BitOr(other = ram.StoreU32(offset = c1 + 12u32, value = 0xFFFF_FFFFu32))
                w = w.BitOr(other = ram.StoreU64(offset = c1 + 16u32, value = 185u64))
                w = w.BitOr(other = ram.StoreU32(offset = c1 + 24u32, value = 3u32))
                w = w.BitOr(other = ram.StoreU32(offset = c1 + 28u32, value = 14u32))
                w = w.BitOr(other = dca.DcaStoreAscii1(ram = ram, dst_off = c1 + 32u32, w0 = 0x0000000000626F42u64))
                w = w.BitOr(other = dca.DcaStoreAscii2(ram = ram, dst_off = c1 + 56u32, w0 = 0x2E7265696C657461u64, w1 = 0x00006F6964757473u64))
                w = w.BitOr(other = ram.StoreU32(offset = c1 + 80u32, value = 1u32))
                w = w.BitOr(other = ram.StoreU32(offset = c1 + 84u32, value = 3u32))
                w = w.BitOr(other = dca.DcaStoreAscii1(ram = ram, dst_off = c1 + 96u32, w0 = 0x0000000000707364u64))
                w = w.BitOr(other = ram.StoreU32(offset = c1 + 144u32, value = 1u32))
                w = w.BitOr(other = ram.StoreU32(offset = c1 + ir.ContactCheckedOff(), value = 1u32))

                let c2 = ir.RamContactsTableOff() + (2u32 * ir.ContactStride())
                w = w.BitOr(other = ram.StoreU32(offset = c2 + 0u32, value = 1u32))
                w = w.BitOr(other = ram.StoreU32(offset = c2 + 4u32, value = 3u32))
                w = w.BitOr(other = ram.StoreU32(offset = c2 + 8u32, value = eff_slot))
                w = w.BitOr(other = ram.StoreU32(offset = c2 + 12u32, value = 0xFFFF_FFFFu32))
                w = w.BitOr(other = ram.StoreU64(offset = c2 + 16u32, value = 960u64))
                w = w.BitOr(other = ram.StoreU32(offset = c2 + 24u32, value = 5u32))
                w = w.BitOr(other = ram.StoreU32(offset = c2 + 28u32, value = 12u32))
                w = w.BitOr(other = dca.DcaStoreAscii1(ram = ram, dst_off = c2 + 32u32, w0 = 0x0000006172616C43u64))
                w = w.BitOr(other = dca.DcaStoreAscii2(ram = ram, dst_off = c2 + 56u32, w0 = 0x69646E6164726576u64, w1 = 0x000000007665642Eu64))
                w = w.BitOr(other = ram.StoreU32(offset = c2 + 80u32, value = 1u32))
                w = w.BitOr(other = ram.StoreU32(offset = c2 + 84u32, value = 4u32))
                w = w.BitOr(other = dca.DcaStoreAscii1(ram = ram, dst_off = c2 + 96u32, w0 = 0x00000000676E616Cu64))
                w = w.BitOr(other = ram.StoreU32(offset = c2 + 144u32, value = 1u32))
                w = w.BitOr(other = ram.StoreU32(offset = c2 + ir.ContactCheckedOff(), value = 1u32))

                let m0 = ir.RamMessagesOff() + (0u32 * ir.MessageStride())
                let b0 = ir.RamMessageBodiesOff() + (0u32 * ir.MessageBodyStride())
                w = w.BitOr(other = ram.StoreU32(offset = m0 + 0u32, value = 1u32))
                w = w.BitOr(other = ram.StoreU32(offset = m0 + 4u32, value = 1u32))
                w = w.BitOr(other = ram.StoreU32(offset = m0 + 8u32, value = 0u32))
                w = w.BitOr(other = ram.StoreU32(offset = m0 + 12u32, value = 1u32))
                w = w.BitOr(other = ram.StoreU32(offset = m0 + 16u32, value = eff_slot))
                w = w.BitOr(other = ram.StoreU32(offset = m0 + 20u32, value = 0u32))
                w = w.BitOr(other = ram.StoreU32(offset = m0 + 24u32, value = 0u32))
                w = w.BitOr(other = ram.StoreU32(offset = m0 + 28u32, value = eff_slot))
                w = w.BitOr(other = ram.StoreU32(offset = m0 + 32u32, value = 555u32))
                w = w.BitOr(other = ram.StoreU32(offset = m0 + 136u32, value = 5u32))
                w = w.BitOr(other = dca.DcaStoreAscii1(ram = ram, dst_off = m0 + 140u32, w0 = 0x0000006563696C41u64))
                var wb0 : u64 = ram.StoreU8(offset = b0, value = 91u8)
                wb0 = wb0.BitOr(other = dca.DcaStoreAscii4(ram = ram, dst_off = b0 + 1u32, w0 = 0x20656D6F636C6557u64, w1 = 0x6A6D726548206F74u64, w2 = 0x756F5920216C6C6Fu64, w3 = 0x65696C6574412072u64))
                wb0 = wb0.BitOr(other = dca.DcaStoreAscii4(ram = ram, dst_off = b0 + 33u32, w0 = 0x72656C6C61672072u64, w1 = 0x6165722073692079u64, w2 = 0x72636E65202C7964u64, w3 = 0x61202C6465747079u64))
                wb0 = wb0.BitOr(other = dca.DcaStoreAscii4(ram = ram, dst_off = b0 + 65u32, w0 = 0x65636E797320646Eu64, w1 = 0x4120687469772064u64, w2 = 0x646F74206563696Cu64, w3 = 0x00000000002E7961u64))
                w = w.BitOr(other = wb0)
                if dca.DcaForceU64(v = wb0) then
                    let (ws0, sl0) = dca.DeriveMessageSubjectPreview(ram = ram, src_off = b0 + 1u32, src_len = 91u32, dst_off = m0 + 40u32)
                    w = w.BitOr(other = ws0)
                    w = w.BitOr(other = ram.StoreU32(offset = m0 + 36u32, value = sl0))
                end

                let m1 = ir.RamMessagesOff() + (1u32 * ir.MessageStride())
                let b1 = ir.RamMessageBodiesOff() + (1u32 * ir.MessageBodyStride())
                w = w.BitOr(other = ram.StoreU32(offset = m1 + 0u32, value = 1u32))
                w = w.BitOr(other = ram.StoreU32(offset = m1 + 4u32, value = 2u32))
                w = w.BitOr(other = ram.StoreU32(offset = m1 + 8u32, value = 1u32))
                w = w.BitOr(other = ram.StoreU32(offset = m1 + 12u32, value = 1u32))
                w = w.BitOr(other = ram.StoreU32(offset = m1 + 16u32, value = eff_slot))
                w = w.BitOr(other = ram.StoreU32(offset = m1 + 20u32, value = 1u32))
                w = w.BitOr(other = ram.StoreU32(offset = m1 + 24u32, value = 1u32))
                w = w.BitOr(other = ram.StoreU32(offset = m1 + 28u32, value = eff_slot))
                w = w.BitOr(other = ram.StoreU32(offset = m1 + 32u32, value = 562u32))
                w = w.BitOr(other = ram.StoreU32(offset = m1 + 136u32, value = 6u32))
                w = w.BitOr(other = dca.DcaStoreAscii1(ram = ram, dst_off = m1 + 140u32, w0 = 0x00006E6F64726F47u64))
                var wb1 : u64 = ram.StoreU8(offset = b1, value = 108u8)
                wb1 = wb1.BitOr(other = dca.DcaStoreAscii4(ram = ram, dst_off = b1 + 1u32, w0 = 0x6F74207964616552u64, w1 = 0x5150207473657420u64, w2 = 0x54203F50494C462Du64, w3 = 0x2D74736F70206568u64))
                wb1 = wb1.BitOr(other = dca.DcaStoreAscii4(ram = ram, dst_off = b1 + 33u32, w0 = 0x206D75746E617571u64, w1 = 0x6E206C656E6E7574u64, w2 = 0x65746169746F6765u64, w3 = 0x6C6E61656C632064u64))
                wb1 = wb1.BitOr(other = dca.DcaStoreAscii4(ram = ram, dst_off = b1 + 65u32, w0 = 0x6C207265766F2079u64, w1 = 0x206B636162706F6Fu64, w2 = 0x6874697720504455u64, w3 = 0x6572206F72657A20u64))
                wb1 = wb1.BitOr(other = dca.DcaStoreAscii2(ram = ram, dst_off = b1 + 97u32, w0 = 0x7272652079616C70u64, w1 = 0x000000002E73726Fu64))
                w = w.BitOr(other = wb1)
                if dca.DcaForceU64(v = wb1) then
                    let (ws1, sl1) = dca.DeriveMessageSubjectPreview(ram = ram, src_off = b1 + 1u32, src_len = 108u32, dst_off = m1 + 40u32)
                    w = w.BitOr(other = ws1)
                    w = w.BitOr(other = ram.StoreU32(offset = m1 + 36u32, value = sl1))
                end

                let m2 = ir.RamMessagesOff() + (2u32 * ir.MessageStride())
                let b2 = ir.RamMessageBodiesOff() + (2u32 * ir.MessageBodyStride())
                w = w.BitOr(other = ram.StoreU32(offset = m2 + 0u32, value = 1u32))
                w = w.BitOr(other = ram.StoreU32(offset = m2 + 4u32, value = 3u32))
                w = w.BitOr(other = ram.StoreU32(offset = m2 + 8u32, value = 0u32))
                w = w.BitOr(other = ram.StoreU32(offset = m2 + 12u32, value = 2u32))
                w = w.BitOr(other = ram.StoreU32(offset = m2 + 16u32, value = eff_slot))
                w = w.BitOr(other = ram.StoreU32(offset = m2 + 20u32, value = 1u32))
                w = w.BitOr(other = ram.StoreU32(offset = m2 + 24u32, value = 0u32))
                w = w.BitOr(other = ram.StoreU32(offset = m2 + 28u32, value = eff_slot))
                w = w.BitOr(other = ram.StoreU32(offset = m2 + 32u32, value = 604u32))
                w = w.BitOr(other = ram.StoreU32(offset = m2 + 136u32, value = 3u32))
                w = w.BitOr(other = dca.DcaStoreAscii1(ram = ram, dst_off = m2 + 140u32, w0 = 0x0000000000626F42u64))
                var wb2 : u64 = ram.StoreU8(offset = b2, value = 117u8)
                wb2 = wb2.BitOr(other = dca.DcaStoreAscii4(ram = ram, dst_off = b2 + 1u32, w0 = 0x207265696C657441u64, w1 = 0x732074756F79616Cu64, w2 = 0x6C63206465636E79u64, w3 = 0x636120796C6E6165u64))
                wb2 = wb2.BitOr(other = dca.DcaStoreAscii4(ram = ram, dst_off = b2 + 33u32, w0 = 0x6C6C612073736F72u64, w1 = 0x736E6D756C6F6320u64, w2 = 0x206B63656843202Eu64, w3 = 0x7369726320656874u64))
                wb2 = wb2.BitOr(other = dca.DcaStoreAscii4(ram = ram, dst_off = b2 + 65u32, w0 = 0x642D686769682070u64, w1 = 0x7420797469736E65u64, w2 = 0x68706172676F7079u64, w3 = 0x6E6920646E612079u64))
                wb2 = wb2.BitOr(other = dca.DcaStoreAscii3(ram = ram, dst_off = b2 + 97u32, w0 = 0x73656D20656E696Cu64, w1 = 0x7268742065676173u64, w2 = 0x0000002E73646165u64))
                w = w.BitOr(other = wb2)
                if dca.DcaForceU64(v = wb2) then
                    let (ws2, sl2) = dca.DeriveMessageSubjectPreview(ram = ram, src_off = b2 + 1u32, src_len = 117u32, dst_off = m2 + 40u32)
                    w = w.BitOr(other = ws2)
                    w = w.BitOr(other = ram.StoreU32(offset = m2 + 36u32, value = sl2))
                end

                let m3 = ir.RamMessagesOff() + (3u32 * ir.MessageStride())
                let b3 = ir.RamMessageBodiesOff() + (3u32 * ir.MessageBodyStride())
                w = w.BitOr(other = ram.StoreU32(offset = m3 + 0u32, value = 1u32))
                w = w.BitOr(other = ram.StoreU32(offset = m3 + 4u32, value = 4u32))
                w = w.BitOr(other = ram.StoreU32(offset = m3 + 8u32, value = 0u32))
                w = w.BitOr(other = ram.StoreU32(offset = m3 + 12u32, value = 3u32))
                w = w.BitOr(other = ram.StoreU32(offset = m3 + 16u32, value = eff_slot))
                w = w.BitOr(other = ram.StoreU32(offset = m3 + 20u32, value = 1u32))
                w = w.BitOr(other = ram.StoreU32(offset = m3 + 24u32, value = 0u32))
                w = w.BitOr(other = ram.StoreU32(offset = m3 + 28u32, value = eff_slot))
                w = w.BitOr(other = ram.StoreU32(offset = m3 + 32u32, value = 690u32))
                w = w.BitOr(other = ram.StoreU32(offset = m3 + 136u32, value = 5u32))
                w = w.BitOr(other = dca.DcaStoreAscii1(ram = ram, dst_off = m3 + 140u32, w0 = 0x0000006172616C43u64))
                var wb3 : u64 = ram.StoreU8(offset = b3, value = 123u8)
                wb3 = wb3.BitOr(other = dca.DcaStoreAscii4(ram = ram, dst_off = b3 + 1u32, w0 = 0x74207261656E694Cu64, w1 = 0x7665722073657079u64, w2 = 0x706D6F6320776569u64, w3 = 0x726F66206574656Cu64))
                wb3 = wb3.BitOr(other = dca.DcaStoreAscii4(ram = ram, dst_off = b3 + 33u32, w0 = 0x646E616472655620u64, w1 = 0x206F72655A202E69u64, w2 = 0x676E697361696C61u64, w3 = 0x6620736B61656C20u64))
                wb3 = wb3.BitOr(other = dca.DcaStoreAscii4(ram = ram, dst_off = b3 + 65u32, w0 = 0x72636120646E756Fu64, w1 = 0x206568742073736Fu64, w2 = 0x7463617265746E69u64, w3 = 0x2074656E206E6F69u64))
                wb3 = wb3.BitOr(other = dca.DcaStoreAscii4(ram = ram, dst_off = b3 + 97u32, w0 = 0x6574616C706D6574u64, w1 = 0x4D4420646E612073u64, w2 = 0x6569727261622041u64, w3 = 0x00000000002E7372u64))
                w = w.BitOr(other = wb3)
                if dca.DcaForceU64(v = wb3) then
                    let (ws3, sl3) = dca.DeriveMessageSubjectPreview(ram = ram, src_off = b3 + 1u32, src_len = 123u32, dst_off = m3 + 40u32)
                    w = w.BitOr(other = ws3)
                    w = w.BitOr(other = ram.StoreU32(offset = m3 + 36u32, value = sl3))
                end
                ret w
            end
            """;

    [Fact]
    public void R8_11_ContactsTagFilterSort_MessageTreeMultiPersonaCompose_IntrosOfflinePass_Unintroduced_And_Attenuation_On_8x8_Chip()
    {
        string driver = """
            import ux/hw_bridge as hw
            import ux/scene_graph as sg
            import ux/input_router as ir
            import ux/h3dc_compositor as comp
            import apps/docs_contacts_annotations as dca
            import apps/system_directory as sysdir
            """ + "\n" + TestContactsFixtureVrd + "\n" + """
            func SeedPersona
                ram : hw.UxDmaBuf
                slot : u32
                name_w0 : u64
                name_len : u32
                dom_w0 : u64
                dom_w1 : u64
                dom_len : u32
            yields u64
                let off = comp.CompRamLocalRosterOff() + (slot * comp.CompRosterStride())
                var w : u64 = ram.StoreU32(offset = off + 0u32, value = 1u32)
                w = w.BitOr(other = ram.StoreU32(offset = off + 8u32, value = name_len))
                w = w.BitOr(other = ram.StoreU32(offset = off + 12u32, value = dom_len))
                w = w.BitOr(other = ram.StoreU64(offset = off + 136u32, value = name_w0))
                w = w.BitOr(other = ram.StoreU64(offset = off + 168u32, value = dom_w0))
                w = w.BitOr(other = ram.StoreU64(offset = off + 176u32, value = dom_w1))
                ret w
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
                if ram.FillZero(offset = 0u32, length = 40960u32) != 0u64 then ret 100u64 end

                // Seed 6 local personas:
                //   0: Gordon (gordon.personal) [active]
                //   1: Work (work.corp)         [2nd unlocked persona for From: switching]
                //   2: Research (research.personal) [no mutual/auto-intro -> refuses & requires Offline Passphrase!]
                //   3: Dana (atelier.studio)    [Auto-Intro shared domain!]
                //   4: Eve (verdandi.dev)       [Mutual vouch via Clara!]
                //   5: Frank (frank.net)        [Unintroduced spawned view test!]
                var w : u64 = ram.StoreU32(offset = 352u32, value = 6u32)
                w = w.BitOr(other = ram.StoreU32(offset = 356u32, value = 0u32))
                w = w.BitOr(other = SeedPersona(ram = ram, slot = 0u32, name_w0 = 0x00006E6F64726F47u64, name_len = 6u32, dom_w0 = 0x702E6E6F64726F67u64, dom_w1 = 0x006C616E6F737265u64, dom_len = 15u32))
                w = w.BitOr(other = SeedPersona(ram = ram, slot = 1u32, name_w0 = 0x000000006B726F57u64, name_len = 4u32, dom_w0 = 0x726F632E6B726F77u64, dom_w1 = 0x0000000000000070u64, dom_len = 9u32))
                w = w.BitOr(other = SeedPersona(ram = ram, slot = 2u32, name_w0 = 0x6863726165736552u64, name_len = 8u32, dom_w0 = 0x6863726165736572u64, dom_w1 = 0x6F737265702E0000u64, dom_len = 8u32))
                w = w.BitOr(other = SeedPersona(ram = ram, slot = 3u32, name_w0 = 0x00000000616E6144u64, name_len = 4u32, dom_w0 = 0x2E7265696C657461u64, dom_w1 = 0x00006F6964757473u64, dom_len = 14u32))
                w = w.BitOr(other = SeedPersona(ram = ram, slot = 4u32, name_w0 = 0x0000000000657645u64, name_len = 3u32, dom_w0 = 0x69646E6164726576u64, dom_w1 = 0x000000007665642Eu64, dom_len = 12u32))
                w = w.BitOr(other = SeedPersona(ram = ram, slot = 5u32, name_w0 = 0x0000006B6E617246u64, name_len = 5u32, dom_w0 = 0x656E2E6B6E617266u64, dom_w1 = 0x0000000000000074u64, dom_len = 9u32))
                if w != 0u64 then ret 101u64 end

                var scene = sg.NewAtelierGalleryScene()
                let _ = sg.SeedInitialAtelierGallery(scene = borrow! scene, gallery_id = 0u32, owner_persona_id = 1u32)
                if sysdir.InitUnlockedAtelierSessionState(ram = ram, scene = borrow! scene, active_slot = 0u32, nic_hw_addr = 0x0248_4A00_0000_0001u64) != 0u64 then ret 102u64 end

                // 0. R8-16 clean boot check: zero pre-seeded demo contacts & zero demo messages!
                let vis0 = ir.ActiveVisiblePersonaMask(ram = ram)
                let cv_empty = ir.BuildContactsViewRows(ram = ram, vis_persona_mask = vis0, filter_contact_id = 0u32)
                if (cv_empty.count != 0u32) or (cv_empty.checked_visible_contact_mask != 0u32) then ret 300u64 end
                if SeedTestContactsFixture(ram = ram, eff_slot = 0u32) != 0u64 then ret 300u64 end

                // 1. Test fixture: 3 contacts & 4 visible messages
                let cv0 = ir.BuildContactsViewRows(ram = ram, vis_persona_mask = vis0, filter_contact_id = 0u32)
                let mv0 = ir.BuildVisibleMessagesView(ram = ram, visible_contact_mask = cv0.visible_contact_mask, vis_persona_mask = vis0)
                if (cv0.count != 3u32) or (mv0.count != 4u32) then ret 301u64 end

                // 2. #tag filter ("#dsp") dynamically filters BOTH contacts AND bottom message tree to ONLY Bob!
                if dca.HandleContactsClick(ram = ram, scene = borrow! scene, comp_id = 4u64, local_u = 80.0 / 390.0, local_v = 46.0 / 520.0, vp_w = 1920, vp_h = 1080, hhmm = 600u32) != 0u64 then ret 302u64 end
                if dca.HandleContactsKey(ram = ram, scene = borrow! scene, comp_id = 4u64, key_code = 0u16, codepoint = 35u32, hhmm = 600u32) != 0u64 then ret 303u64 end // '#'
                if dca.HandleContactsKey(ram = ram, scene = borrow! scene, comp_id = 4u64, key_code = 0u16, codepoint = 100u32, hhmm = 600u32) != 0u64 then ret 304u64 end // 'd'
                if dca.HandleContactsKey(ram = ram, scene = borrow! scene, comp_id = 4u64, key_code = 0u16, codepoint = 115u32, hhmm = 600u32) != 0u64 then ret 305u64 end // 's'
                if dca.HandleContactsKey(ram = ram, scene = borrow! scene, comp_id = 4u64, key_code = 0u16, codepoint = 112u32, hhmm = 600u32) != 0u64 then ret 306u64 end // 'p'
                let cv_dsp = ir.BuildContactsViewRows(ram = ram, vis_persona_mask = vis0, filter_contact_id = 0u32)
                let mv_dsp = ir.BuildVisibleMessagesView(ram = ram, visible_contact_mask = cv_dsp.visible_contact_mask, vis_persona_mask = vis0)
                if (cv_dsp.count != 1u32) or (cv_dsp.contact_id[0] != 2u32) then ret 307u64 end
                if (mv_dsp.count != 1u32) or (mv_dsp.msg_id[0] != 3u32) then ret 308u64 end

                // Clear search -> restores all 3 contacts & 4 messages
                if dca.HandleContactsClick(ram = ram, scene = borrow! scene, comp_id = 4u64, local_u = 365.0 / 390.0, local_v = 46.0 / 520.0, vp_w = 1920, vp_h = 1080, hhmm = 600u32) != 0u64 then ret 309u64 end

                // 3. Inline "+ tag" add ("#ai") on Bob (row 1, y=84+34+10=128, [+] at x=320) + click pill to remove!
                if dca.HandleContactsClick(ram = ram, scene = borrow! scene, comp_id = 4u64, local_u = 320.0 / 390.0, local_v = 128.0 / 520.0, vp_w = 1920, vp_h = 1080, hhmm = 600u32) != 0u64 then ret 310u64 end
                if dca.HandleContactsKey(ram = ram, scene = borrow! scene, comp_id = 4u64, key_code = 0u16, codepoint = 97u32, hhmm = 600u32) != 0u64 then ret 311u64 end // 'a'
                if dca.HandleContactsKey(ram = ram, scene = borrow! scene, comp_id = 4u64, key_code = 0u16, codepoint = 105u32, hhmm = 600u32) != 0u64 then ret 312u64 end // 'i'
                if dca.HandleContactsKey(ram = ram, scene = borrow! scene, comp_id = 4u64, key_code = ir.KeyEnter(), codepoint = 0u32, hhmm = 600u32) != 0u64 then ret 313u64 end
                let bob_off = ir.RamContactsTableOff() + (1u32 * ir.ContactStride())
                if ram.LoadU32(offset = bob_off + 80u32) != 2u32 then ret 314u64 end
                // Click Tag1 pill on Bob (x=250, y=128) -> removes "#ai", back to 1 tag!
                if dca.HandleContactsClick(ram = ram, scene = borrow! scene, comp_id = 4u64, local_u = 250.0 / 390.0, local_v = 128.0 / 520.0, vp_w = 1920, vp_h = 1080, hhmm = 600u32) != 0u64 then ret 315u64 end
                if ram.LoadU32(offset = bob_off + 80u32) != 1u32 then ret 316u64 end

                // 4. Sort column toggle (Contact desc -> Clara first!)
                if dca.HandleContactsClick(ram = ram, scene = borrow! scene, comp_id = 4u64, local_u = 40.0 / 390.0, local_v = 70.0 / 520.0, vp_w = 1920, vp_h = 1080, hhmm = 600u32) != 0u64 then ret 317u64 end
                let cv_desc = ir.BuildContactsViewRows(ram = ram, vis_persona_mask = vis0, filter_contact_id = 0u32)
                if cv_desc.contact_id[0] != 3u32 then ret 318u64 end
                // Toggle back to ascending
                if dca.HandleContactsClick(ram = ram, scene = borrow! scene, comp_id = 4u64, local_u = 40.0 / 390.0, local_v = 70.0 / 520.0, vp_w = 1920, vp_h = 1080, hhmm = 600u32) != 0u64 then ret 319u64 end

                // 5. Thread expand/collapse (collapse Alice's root thread -> drops from 4 -> 3; expand -> back to 4!)
                if dca.HandleContactsClick(ram = ram, scene = borrow! scene, comp_id = 4u64, local_u = 20.0 / 390.0, local_v = 250.0 / 520.0, vp_w = 1920, vp_h = 1080, hhmm = 600u32) != 0u64 then ret 320u64 end
                let mv_col = ir.BuildVisibleMessagesView(ram = ram, visible_contact_mask = cv0.visible_contact_mask, vis_persona_mask = vis0)
                if mv_col.count != 3u32 then ret 321u64 end
                if dca.HandleContactsClick(ram = ram, scene = borrow! scene, comp_id = 4u64, local_u = 20.0 / 390.0, local_v = 250.0 / 520.0, vp_w = 1920, vp_h = 1080, hhmm = 600u32) != 0u64 then ret 322u64 end

                // 6. Multi-Persona From: cycling + Send + System [ON]/[OFF] message visibility filter!
                var wm : u64 = ram.StoreU32(offset = ir.RamSysUiOff() + 4u32, value = 3u32) // Unlock slot 0 + slot 1 (Work)
                wm = wm.BitOr(other = ram.StoreU32(offset = ir.RamSysUiOff() + 8u32, value = 2u32))
                if wm != 0u64 then ret 323u64 end
                // Cycle From: Gordon -> Work (x=50, y=490)
                if dca.HandleContactsClick(ram = ram, scene = borrow! scene, comp_id = 4u64, local_u = 50.0 / 390.0, local_v = 490.0 / 520.0, vp_w = 1920, vp_h = 1080, hhmm = 845u32) != 0u64 then ret 324u64 end
                if ram.LoadU32(offset = ir.RamContactsUiOff() + 24u32) != 1u32 then ret 325u64 end
                // Focus compose -> settle slide-up modal (U3) -> type "Pi" + click [Send]
                if dca.HandleContactsClick(ram = ram, scene = borrow! scene, comp_id = 4u64, local_u = 200.0 / 390.0, local_v = 490.0 / 520.0, vp_w = 1920, vp_h = 1080, hhmm = 845u32) != 0u64 then ret 326u64 end
                if ram.StoreU32(offset = ir.RamContactsComposeUiOff() + 4u32, value = 3u32) != 0u64 then ret 326u64 end
                if dca.HandleContactsKey(ram = ram, scene = borrow! scene, comp_id = 4u64, key_code = 0u16, codepoint = 80u32, hhmm = 845u32) != 0u64 then ret 327u64 end
                if dca.HandleContactsKey(ram = ram, scene = borrow! scene, comp_id = 4u64, key_code = 0u16, codepoint = 105u32, hhmm = 845u32) != 0u64 then ret 328u64 end
                if dca.HandleContactsClick(ram = ram, scene = borrow! scene, comp_id = 4u64, local_u = 350.0 / 390.0, local_v = 490.0 / 520.0, vp_w = 1920, vp_h = 1080, hhmm = 845u32) != 0u64 then ret 329u64 end
                let vis_both = ir.ActiveVisiblePersonaMask(ram = ram)
                let mv_both = ir.BuildVisibleMessagesView(ram = ram, visible_contact_mask = cv0.visible_contact_mask, vis_persona_mask = vis_both)
                if mv_both.count != 5u32 then ret 330u64 end
                if ram.LoadU32(offset = ir.RamContactsUiOff() + 112u32) != 5u32 then ret 331u64 end
                // Toggle Work (slot 1) [OFF] -> Work's message disappears from bottom tree!
                if ram.StoreU32(offset = (ir.RamSysUiOff() + 128u32) + 4u32, value = 0u32) != 0u64 then ret 332u64 end
                let vis_g = ir.ActiveVisiblePersonaMask(ram = ram)
                let mv_g = ir.BuildVisibleMessagesView(ram = ram, visible_contact_mask = cv0.visible_contact_mask, vis_persona_mask = vis_g)
                if mv_g.count != 4u32 then ret 333u64 end

                // 7. Introduction Protocol: Auto-Intro (Dana in atelier.studio) + Mutual Vouch (Eve in verdandi.dev) + Refusal (Research)!
                if dca.TryIntroduceDirectoryPersona(ram = ram, scene = borrow! scene, target_comp_id = 4u64, item_idx = 3u32, is_remote = false, item_id = 103u64) != 0u64 then ret 334u64 end
                if ram.LoadU32(offset = ir.RamContactsUiOff() + 92u32) != ir.IntroResAutoIntroDomain() then ret 335u64 end
                if dca.TryIntroduceDirectoryPersona(ram = ram, scene = borrow! scene, target_comp_id = 4u64, item_idx = 4u32, is_remote = false, item_id = 104u64) != 0u64 then ret 336u64 end
                if ram.LoadU32(offset = ir.RamContactsUiOff() + 92u32) != ir.IntroResMutualVouch() then ret 337u64 end

                // Refusal on Research -> zero contact added, Notification Drawer opens, focused_comp_id preserved (U2)!
                scene.focused_comp_id = 2u64
                if dca.TryIntroduceDirectoryPersona(ram = ram, scene = borrow! scene, target_comp_id = 4u64, item_idx = 2u32, is_remote = false, item_id = 102u64) != 0u64 then ret 338u64 end
                if ram.LoadU32(offset = ir.RamContactsUiOff() + 92u32) != ir.IntroResRefusedNeedsOffline() then ret 339u64 end
                if scene.focused_comp_id != 2u64 then ret 340u64 end
                let (n_act, _, n_ak, _, _) = scene.GetNotificationDrawer(target_comp_id = 4u64)
                if (not n_act) or (n_ak != sg.NotifActionOfflinePassphrase()) then ret 341u64 end

                // Offline Passphrase 5-attempt lockout burn + unconditional RamOfflinePassOff wipe!
                if dca.OpenOfflinePassphrasePrompt(ram = ram, scene = borrow! scene, prompt_mode = 1u32, target_comp_id = 4u64, preserve_focus = true) != 0u64 then ret 342u64 end
                if scene.focused_comp_id != 2u64 then ret 343u64 end
                var att : u32 = 0u32
                while att < 5u32 do
                    if ram.StoreU64(offset = ir.RamOfflinePassOff(), value = 0x3132333435363738u64) != 0u64 then ret 344u64 end
                    if dca.CompleteOfflinePassphraseCheck(ram = ram, scene = borrow! scene, matched = false, was_too_short = false) != 0u64 then ret 345u64 end
                    if ram.LoadU64(offset = ir.RamOfflinePassOff()) != 0u64 then ret 346u64 end
                    att = att + 1u32
                end
                if ram.LoadU32(offset = ir.RamContactsUiOff() + 80u32) != 1u32 then ret 347u64 end
                if ram.LoadU32(offset = ir.RamContactsUiOff() + 88u32) != ir.OfflineErrBurned() then ret 348u64 end

                // Cancel burned prompt so focus_field resets cleanly before Unintroduced view test
                if dca.CancelOfflinePassphrasePrompt(ram = ram) != 0u64 then ret 348u64 end
                if ram.StoreU32(offset = ir.RamContactsUiOff() + 20u32, value = ir.ContactsFocusNone()) != 0u64 then ret 348u64 end

                // 8. Directory -> Empty Slot Unintroduced view (Frank): blocks compose until offline intro succeeds!
                if ram.StoreU32(offset = ir.RamDragStateOff() + 0u32, value = 1u32) != 0u64 then ret 349u64 end
                if ram.StoreU32(offset = ir.RamDragStateOff() + 4u32, value = ir.DragTagPersona().ToU32()) != 0u64 then ret 350u64 end
                if ram.StoreU32(offset = ir.RamDragStateOff() + 12u32, value = 5u32) != 0u64 then ret 351u64 end
                if ram.StoreU32(offset = ir.RamDragStateOff() + 36u32, value = 1u32) != 0u64 then ret 352u64 end
                scene.camera_fov_deg = 82.0
                let (w_un, _) = sysdir.CommitTypedDragDrop(ram = ram, scene = borrow! scene, screen_x = 1740, screen_y = 460, vp_w = 1920, vp_h = 1080)
                scene.camera_fov_deg = sg.DefaultCameraFovDeg()
                if w_un != 0u64 then ret 353u64 end
                let (_, is_un, _, _) = dca.GetContactsCompMode(ram = ram, scene = borrow! scene, comp_id = 5u64)
                if not is_un then ret 354u64 end
                // Attempting to click bottom compose bar in Unintroduced view does NOTHING (focus_field remains None!)
                if dca.HandleContactsClick(ram = ram, scene = borrow! scene, comp_id = 5u64, local_u = 200.0 / 390.0, local_v = 490.0 / 520.0, vp_w = 1920, vp_h = 1080, hhmm = 900u32) != 0u64 then ret 355u64 end
                if ram.LoadU32(offset = ir.RamContactsUiOff() + 20u32) != ir.ContactsFocusNone() then ret 356u64 end
                // Click [Enter Offline Passphrase] on Unintroduced view (y=155) -> complete offline intro -> transitions in-place to Introduced!
                if dca.HandleContactsClick(ram = ram, scene = borrow! scene, comp_id = 5u64, local_u = 180.0 / 390.0, local_v = 155.0 / 520.0, vp_w = 1920, vp_h = 1080, hhmm = 900u32) != 0u64 then ret 357u64 end
                if dca.CompleteOfflinePassphraseCheck(ram = ram, scene = borrow! scene, matched = true, was_too_short = false) != 0u64 then ret 358u64 end
                let (fcid_now, is_un_now, _, _) = dca.GetContactsCompMode(ram = ram, scene = borrow! scene, comp_id = 5u64)
                if is_un_now or (fcid_now == 0u32) then ret 359u64 end

                // 9. Capability Drop (Mesh -> Contacts) ALWAYS opens mandatory CapabilityAttenuationCard!
                if ram.StoreU32(offset = ir.RamDragStateOff() + 0u32, value = 1u32) != 0u64 then ret 360u64 end
                if ram.StoreU32(offset = ir.RamDragStateOff() + 4u32, value = ir.DragTagMesh().ToU32()) != 0u64 then ret 361u64 end
                if ram.StoreU32(offset = ir.RamDragStateOff() + 12u32, value = 0u32) != 0u64 then ret 362u64 end
                if ram.StoreU32(offset = ir.RamDragStateOff() + 36u32, value = 1u32) != 0u64 then ret 363u64 end
                // Contacts is at col=+1, row=0..1 -> right-of-center x=1420, y=540 on 1920x1080
                let (w_cap, _) = sysdir.CommitTypedDragDrop(ram = ram, scene = borrow! scene, screen_x = 1420, screen_y = 540, vp_w = 1920, vp_h = 1080)
                if w_cap != 0u64 then ret 364u64 end
                if not scene.attenuation_card_active then ret 365u64 end
                if ram.LoadU32(offset = ir.RamContactsUiOff() + 96u32) != ir.AttenPendingCapDropContact() then ret 366u64 end
                // Select Comment scope & click [Grant & Send] -> closes card & appends cap-grant message!
                if dca.HandleAttenuationCardClick(ram = ram, scene = borrow! scene, btn = ir.AttenBtnScopeComment(), hhmm = 910u32) != 0u64 then ret 367u64 end
                if dca.HandleAttenuationCardClick(ram = ram, scene = borrow! scene, btn = ir.AttenBtnGrant(), hhmm = 910u32) != 0u64 then ret 368u64 end
                if scene.attenuation_card_active then ret 369u64 end

                ret 2002u64
            end

            func Main yields u64 ret 0u64 end
            """;

        var linked = NativeAppsCatalog.CompileAndLinkWithApps(driver, "ux_r8_11_contacts_test", extraRootTemplates: ["Main", "RunTest"]);
        var container = linked.Container!;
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
        tile0.LoadTemplateWithRoots(FindTemplate(container, "RunTest"), [PortValue.FromSlot(args, PortSlot.Principal), PortValue.FromRoot(0)]);
        var res = sim.RunParallel(maxSteps: 30_000_000, epochBatchSize: 128);
        Assert.True(res.ReachedNormalForm, $"R8-11 Contacts test did not reach normal form (interactions={res.TotalInteractions}).");
        var val = sim.ReadRootValue(0);
        Assert.Equal(SimValueKind.U64, val.Kind);
        Assert.Equal(2002UL, val.AsU64());
    }

    [Fact]
    public void R8_11_PrivateAnnotationsCrud_PinShareCap_And_AeadHantPersistenceIsolationTamper_On_8x8_Chip()
    {
        const string driver = """
            import id/hw_bridge as idhw
            import ux/hw_bridge as hw
            import ux/scene_graph as sg
            import ux/input_router as ir
            import ux/h3dc_compositor as comp
            import apps/docs_contacts_annotations as dca
            import apps/system_directory as sysdir

            func ForceU8
                b : u8
            yields bool
                if b == 0u8 then ret true end
                ret true
            end

            func ForceU64
                v : u64
            yields bool
                if v == 0u64 then ret true end
                ret true
            end

            // Hardware SHA-256 KDF -> ChaCha20-Poly1305 AEAD seal -> Disk LBA = 18 + slot*4 + FlushBarrier + wipe!
            func SealHantBlock
                disk_cap : u64
                crypto_cap : u64
                entropy_cap : u64
                dma_ux : hw.UxDmaBuf
                dma_id : idhw.DmaBuf
                ram : hw.UxDmaBuf
                slot : u32
            yields u32
                let blk_off : u32 = 8192u32
                let req_off : u32 = 12288u32
                if dma_ux.FillZero(offset = blk_off, length = 8192u32) != 0u64 then ret 1u32 end
                // Derive isolated per-Persona AEAD key via SHA-256("HERMJOLL-HANT-KEY-V1\0" || priv[32])
                let kdf_in : u32 = 12352u32
                var wk : u64 = dma_ux.StoreU64(offset = kdf_in + 0u32, value = 0x4C4C4F4A4D524548u64)
                wk = wk.BitOr(other = dma_ux.StoreU64(offset = kdf_in + 8u32, value = 0x454B2D544E41482Du64))
                wk = wk.BitOr(other = dma_ux.StoreU64(offset = kdf_in + 16u32, value = 0x0000000031562D59u64))
                let priv_src = (ir.RamSysActiveKeysOff() + (slot * 64u32)) + 32u32
                var i : u32 = 0u32
                while i < 32u32 do
                    let b = ram.LoadU8(offset = priv_src + i)
                    if ForceU8(b = b) then
                        wk = wk.BitOr(other = dma_ux.StoreU8(offset = (kdf_in + 21u32) + i, value = b))
                    end
                    i = i + 1u32
                end
                if wk != 0u64 then ret 2u32 end
                let (kst, _) = idhw.CryptoSha256Dma(crypto_cap = crypto_cap, buf = dma_id, in_offset = kdf_in, in_length = 53u32, out_offset = req_off)
                if kst != 0u32 then ret 30u32 + kst end
                let zk = dma_ux.FillZero(offset = kdf_in, length = 64u32)
                if zk != 0u64 then ret 3u32 end

                let (ws, pt_len) = dca.SerializePersonaHantPlaintext(ram = ram, owner_slot = slot, dst_buf = dma_ux, dst_off = req_off + 100u32, max_len = 3900u32)
                if (ws != 0u64) or (pt_len < 16u32) then ret 4u32 end
                let (est, _) = idhw.EntropyFillDma(entropy_cap = entropy_cap, dst_buf = dma_id, dst_offset = blk_off + 20u32, byte_count = 12u32)
                if est != 0u32 then ret 50u32 + est end
                var wh : u64 = dma_ux.StoreU32(offset = blk_off + 0u32, value = 0x544E_4148u32)
                wh = wh.BitOr(other = dma_ux.StoreU32(offset = blk_off + 4u32, value = 1u32))
                wh = wh.BitOr(other = dma_ux.StoreU32(offset = blk_off + 8u32, value = slot))
                wh = wh.BitOr(other = dma_ux.StoreU32(offset = blk_off + 12u32, value = pt_len))
                if ForceU64(v = wh) then
                    var ni : u32 = 0u32
                    while ni < 12u32 do
                        let nb = dma_ux.LoadU8(offset = (blk_off + 20u32) + ni)
                        if ForceU8(b = nb) then
                            wh = wh.BitOr(other = dma_ux.StoreU8(offset = (req_off + 32u32) + ni, value = nb))
                        end
                        if wh == 0u64 then ni = ni + 1u32 else ni = ni + 1u32 end
                    end
                    wh = wh.BitOr(other = dma_ux.StoreU32(offset = req_off + 44u32, value = 48u32))
                    wh = wh.BitOr(other = dma_ux.StoreU32(offset = req_off + 48u32, value = pt_len))
                    var ai : u32 = 0u32
                    while ai < 48u32 do
                        let ab = dma_ux.LoadU8(offset = blk_off + ai)
                        if ForceU8(b = ab) then
                            wh = wh.BitOr(other = dma_ux.StoreU8(offset = (req_off + 52u32) + ai, value = ab))
                        end
                        if wh == 0u64 then ai = ai + 1u32 else ai = ai + 1u32 end
                    end
                end
                if wh != 0u64 then ret 6u32 end
                let (sst, _) = idhw.CryptoChaChaSealDma(crypto_cap = crypto_cap, buf = dma_id, in_offset = req_off, in_length = 100u32 + pt_len, out_offset = blk_off + 48u32, out_capacity = pt_len + 16u32)
                if sst != 0u32 then ret 70u32 + sst end
                let zr = dma_ux.FillZero(offset = req_off, length = 4096u32)
                if zr != 0u64 then ret 7u32 end
                let lba = 18u64 + (slot.ToU64() * 4u64)
                let (wst, _) = idhw.DiskWriteBlocksDma(disk_cap = disk_cap, src_buf = dma_id, start_block = lba, block_count = 1u32, buf_offset = blk_off)
                if wst != 0u32 then ret 80u32 + wst end
                let (fst, _) = idhw.DiskFlushBarrierStatus(disk_cap = disk_cap)
                if fst != 0u32 then ret 90u32 + fst end
                let ze = dma_ux.FillZero(offset = blk_off, length = 8192u32)
                if ze != 0u64 then ret 8u32 end
                ret 0u32
            end

            func OpenHantBlock
                disk_cap : u64
                crypto_cap : u64
                dma_ux : hw.UxDmaBuf
                dma_id : idhw.DmaBuf
                ram : hw.UxDmaBuf
                lba_slot : u32
                key_slot : u32
            yields u32
                let blk_off : u32 = 8192u32
                let req_off : u32 = 12288u32
                let lba = 18u64 + (lba_slot.ToU64() * 4u64)
                let (rst, _) = idhw.DiskReadBlocksDma(disk_cap = disk_cap, dst_buf = dma_id, start_block = lba, block_count = 1u32, buf_offset = blk_off)
                if rst != 0u32 then ret 10u32 end
                let magic = dma_ux.LoadU32(offset = blk_off + 0u32)
                let ct_len = dma_ux.LoadU32(offset = blk_off + 12u32)
                if (magic != 0x544E_4148u32) or ((ct_len < 16u32) or (ct_len > 3900u32)) then ret 11u32 end

                let kdf_in : u32 = 12352u32
                if dma_ux.FillZero(offset = req_off, length = 4096u32).BitOr(other = dma_ux.FillZero(offset = 0u32, length = 4096u32)) != 0u64 then ret 12u32 end
                var wk : u64 = dma_ux.StoreU64(offset = kdf_in + 0u32, value = 0x4C4C4F4A4D524548u64)
                wk = wk.BitOr(other = dma_ux.StoreU64(offset = kdf_in + 8u32, value = 0x454B2D544E41482Du64))
                wk = wk.BitOr(other = dma_ux.StoreU64(offset = kdf_in + 16u32, value = 0x0000000031562D59u64))
                let priv_src = (ir.RamSysActiveKeysOff() + (key_slot * 64u32)) + 32u32
                var i : u32 = 0u32
                while i < 32u32 do
                    let b = ram.LoadU8(offset = priv_src + i)
                    if ForceU8(b = b) then
                        wk = wk.BitOr(other = dma_ux.StoreU8(offset = (kdf_in + 21u32) + i, value = b))
                    end
                    if wk == 0u64 then i = i + 1u32 else i = i + 1u32 end
                end
                if wk != 0u64 then ret 13u32 end
                let (kst, _) = idhw.CryptoSha256Dma(crypto_cap = crypto_cap, buf = dma_id, in_offset = kdf_in, in_length = 53u32, out_offset = req_off)
                if kst != 0u32 then ret 14u32 end
                let zk = dma_ux.FillZero(offset = kdf_in, length = 64u32)
                if zk != 0u64 then ret 14u32 end

                var wo : u64 = 0u64
                var ni : u32 = 0u32
                while ni < 12u32 do
                    let nb = dma_ux.LoadU8(offset = (blk_off + 20u32) + ni)
                    if ForceU8(b = nb) then
                        wo = wo.BitOr(other = dma_ux.StoreU8(offset = (req_off + 32u32) + ni, value = nb))
                    end
                    if wo == 0u64 then ni = ni + 1u32 else ni = ni + 1u32 end
                end
                wo = wo.BitOr(other = dma_ux.StoreU32(offset = req_off + 44u32, value = 48u32))
                wo = wo.BitOr(other = dma_ux.StoreU32(offset = req_off + 48u32, value = ct_len))
                var ai : u32 = 0u32
                while ai < 48u32 do
                    let ab = dma_ux.LoadU8(offset = blk_off + ai)
                    if ForceU8(b = ab) then
                        wo = wo.BitOr(other = dma_ux.StoreU8(offset = (req_off + 52u32) + ai, value = ab))
                    end
                    if wo == 0u64 then ai = ai + 1u32 else ai = ai + 1u32 end
                end
                let ctt = ct_len + 16u32
                var ci : u32 = 0u32
                while ci < ctt do
                    let cb = dma_ux.LoadU8(offset = (blk_off + 48u32) + ci)
                    if ForceU8(b = cb) then
                        wo = wo.BitOr(other = dma_ux.StoreU8(offset = (req_off + 100u32) + ci, value = cb))
                    end
                    if wo == 0u64 then ci = ci + 1u32 else ci = ci + 1u32 end
                end
                if wo != 0u64 then ret 15u32 end
                let (ost, _) = idhw.CryptoChaChaOpenDma(crypto_cap = crypto_cap, buf = dma_id, in_offset = req_off, in_length = 116u32 + ct_len, out_offset = 0u32, out_capacity = ct_len)
                var res_code : u32 = ost
                if ost == 0u32 then
                    if dca.DeserializePersonaHantPlaintext(ram = ram, owner_slot = key_slot, src_buf = dma_ux, src_off = 0u32, pt_len = ct_len) != 0u64 then
                        res_code = 16u32
                    end
                end
                if (res_code == 0u32) or (res_code != 0u32) then
                    let zall = dma_ux.FillZero(offset = 0u32, length = 4096u32).BitOr(other = dma_ux.FillZero(offset = blk_off, length = 8192u32))
                    if ForceU64(v = zall) then
                        if zall != 0u64 then ret 17u32 end
                        ret res_code
                    end
                end
                ret 17u32
            end

            func RunTest
                ent_cap : u64
                cry_cap : u64
                dsk_cap : u64
                ram_cap : u64
                ram_id : u32
                ram_gen : u32
                dma_cap : u64
                dma_id_n : u32
                dma_gen : u32
            yields u64
                let ram = hw.MakeUxDmaBuf(cap_handle = ram_cap, buffer_id = ram_id, generation = ram_gen, byte_length = 65536u32, permissions = 24u16, owner_actor_id = 0u32)
                let dma_ux = hw.MakeUxDmaBuf(cap_handle = dma_cap, buffer_id = dma_id_n, generation = dma_gen, byte_length = 16384u32, permissions = 24u16, owner_actor_id = 0u32)
                let dma_id = idhw.MakeDmaBuf(cap_handle = dma_cap, buffer_id = dma_id_n, generation = dma_gen, byte_length = 16384u32, permissions = 24u16, owner_actor_id = 0u32)
                if ram.FillZero(offset = 0u32, length = 40960u32) != 0u64 then ret 100u64 end

                var scene = sg.NewAtelierGalleryScene()
                let _ = sg.SeedInitialAtelierGallery(scene = borrow! scene, gallery_id = 0u32, owner_persona_id = 1u32)
                if sysdir.InitUnlockedAtelierSessionState(ram = ram, scene = borrow! scene, active_slot = 0u32, nic_hw_addr = 0x0248_4A00_0000_0001u64) != 0u64 then ret 101u64 end

                // Provision distinct 32-byte private keys for Persona A (slot 0) and Persona B (slot 1)!
                var wk : u64 = ram.StoreU64(offset = (ir.RamSysActiveKeysOff() + 0u32) + 32u32, value = 0x1111_2222_3333_4444u64)
                wk = wk.BitOr(other = ram.StoreU64(offset = (ir.RamSysActiveKeysOff() + 64u32) + 32u32, value = 0xAAAA_BBBB_CCCC_DDDDu64))
                if wk != 0u64 then ret 102u64 end

                // 1. Unified Annotation CRUD across 4 anchor kinds (DirDomain, DocPara, Contact, Message) for Persona A (slot 0)!
                if dca.OpenAnnotationForAnchor(ram = ram, scene = borrow! scene, parent_comp_id = 2u64, unified_kind = ir.AnnotKindDirDomain(), anchor_id = 200u64, ctx_src_off = 0u32, ctx_len = 0u32, vp_w = 1920, vp_h = 1080) != 0u64 then ret 401u64 end
                if dca.HandleAnnotationEditorKey(ram = ram, scene = borrow! scene, key_code = 0u16, codepoint = 68u32) != 0u64 then ret 402u64 end // 'D'
                if dca.OpenDocParagraphAnnotation(ram = ram, scene = borrow! scene, parent_comp_id = 3u64, page_id = 0u32, para_idx = 2u32, vp_w = 1920, vp_h = 1080) != 0u64 then ret 403u64 end
                if dca.HandleAnnotationEditorKey(ram = ram, scene = borrow! scene, key_code = 0u16, codepoint = 80u32) != 0u64 then ret 404u64 end // 'P'
                if dca.OpenAnnotationForAnchor(ram = ram, scene = borrow! scene, parent_comp_id = 4u64, unified_kind = ir.AnnotKindContact(), anchor_id = 1u64, ctx_src_off = 0u32, ctx_len = 0u32, vp_w = 1920, vp_h = 1080) != 0u64 then ret 405u64 end
                if dca.HandleAnnotationEditorKey(ram = ram, scene = borrow! scene, key_code = 0u16, codepoint = 67u32) != 0u64 then ret 406u64 end // 'C'
                if dca.OpenAnnotationForAnchor(ram = ram, scene = borrow! scene, parent_comp_id = 4u64, unified_kind = ir.AnnotKindMessage(), anchor_id = 1u64, ctx_src_off = 0u32, ctx_len = 0u32, vp_w = 1920, vp_h = 1080) != 0u64 then ret 407u64 end
                if dca.HandleAnnotationEditorKey(ram = ram, scene = borrow! scene, key_code = 0u16, codepoint = 77u32) != 0u64 then ret 408u64 end // 'M'

                // Verify all 4 anchor kinds immediately show count == 1 for Persona A (slot 0) and 0 for Persona B (slot 1)!
                if ir.CountAnnotationsForAnchor(ram = ram, owner_slot_mask = 1u32, anchor_kind = ir.AnnotKindDirDomain(), anchor_id = 200u64) != 1u32 then ret 409u64 end
                if ir.CountAnnotationsForAnchor(ram = ram, owner_slot_mask = 1u32, anchor_kind = ir.AnnotKindDocPara(), anchor_id = 2u64) != 1u32 then ret 410u64 end
                if ir.CountAnnotationsForAnchor(ram = ram, owner_slot_mask = 1u32, anchor_kind = ir.AnnotKindContact(), anchor_id = 1u64) != 1u32 then ret 411u64 end
                if ir.CountAnnotationsForAnchor(ram = ram, owner_slot_mask = 1u32, anchor_kind = ir.AnnotKindMessage(), anchor_id = 1u64) != 1u32 then ret 412u64 end
                if ir.CountAnnotationsForAnchor(ram = ram, owner_slot_mask = 2u32, anchor_kind = ir.AnnotKindDocPara(), anchor_id = 2u64) != 0u32 then ret 413u64 end

                // 2. Pin Layer-2 Annotation to Layer-1 Gallery slot (zero overlap!) & Share Cap via mandatory AttenuationCard!
                let fslot = sysdir.FindFreeGallerySlot(scene = borrow! scene, prefer_span2 = false)
                if not fslot.found then ret 414u64 end
                if scene.PinAnnotationSheetToSlot(new_comp_id = 5u64, dest_col = fslot.col, dest_row = fslot.row, dest_row_span = fslot.row_span) != sg.UxOk() then ret 415u64 end
                if dca.BindPinnedAnnotationSlot(ram = ram, scene = borrow! scene, pinned_comp_id = 5u64) != 0u64 then ret 416u64 end
                if scene.HasAnyPairwiseOverlap(gallery_id = 0u32) then ret 417u64 end
                // Share Cap opens AttenuationCard first (private until confirmed!)
                if dca.ArmShareAnnotationAttenuation(ram = ram, scene = borrow! scene) != 0u64 then ret 418u64 end
                if not scene.attenuation_card_active then ret 419u64 end
                if dca.HandleAttenuationCardClick(ram = ram, scene = borrow! scene, btn = ir.AttenBtnGrant(), hhmm = 920u32) != 0u64 then ret 420u64 end
                let sh_idx = ram.LoadU32(offset = ir.RamAnnotUiOff() + 180u32)
                if ram.LoadU8(offset = (ir.RamAnnotStoreOff() + (sh_idx * ir.AnnotStride())) + 3u32) != 1u8 then ret 421u64 end

                // 3. AEAD "HANT" seal Persona A (slot 0) to LBA = 18 on live DiskEdgeActor!
                let seal_rc = SealHantBlock(disk_cap = dsk_cap, crypto_cap = cry_cap, entropy_cap = ent_cap, dma_ux = dma_ux, dma_id = dma_id, ram = ram, slot = 0u32)
                if seal_rc != 0u32 then ret 422000u64 + seal_rc.ToU64() end

                // 4. Simulate Vault Lock full volatile wipe (16384..40959)!
                if ram.FillZero(offset = ir.RamSysUiOff(), length = ir.RamAtelierWipeLen()) != 0u64 then ret 423u64 end
                if ir.CountAnnotationsForAnchor(ram = ram, owner_slot_mask = 1u32, anchor_kind = ir.AnnotKindDocPara(), anchor_id = 2u64) != 0u32 then ret 424u64 end

                // 5. Cold reboot -> Persona B (slot 1) attempts to open Persona A's LBA 18 with Persona B's key -> MUST FAIL CLOSED!
                if ram.StoreU64(offset = (ir.RamSysActiveKeysOff() + 64u32) + 32u32, value = 0xAAAA_BBBB_CCCC_DDDDu64) != 0u64 then ret 425u64 end
                let cross_st = OpenHantBlock(disk_cap = dsk_cap, crypto_cap = cry_cap, dma_ux = dma_ux, dma_id = dma_id, ram = ram, lba_slot = 0u32, key_slot = 1u32)
                if cross_st == 0u32 then ret 426u64 end
                if ir.CountAnnotationsForAnchor(ram = ram, owner_slot_mask = 2u32, anchor_kind = ir.AnnotKindDocPara(), anchor_id = 2u64) != 0u32 then ret 427u64 end

                // 6. Persona A (slot 0) unlocks with its own key -> AEAD verifies & restores ALL 4 annotations + Contacts + Shared bit!
                if ram.StoreU64(offset = (ir.RamSysActiveKeysOff() + 0u32) + 32u32, value = 0x1111_2222_3333_4444u64) != 0u64 then ret 428u64 end
                if OpenHantBlock(disk_cap = dsk_cap, crypto_cap = cry_cap, dma_ux = dma_ux, dma_id = dma_id, ram = ram, lba_slot = 0u32, key_slot = 0u32) != 0u32 then ret 429u64 end
                if ir.CountAnnotationsForAnchor(ram = ram, owner_slot_mask = 1u32, anchor_kind = ir.AnnotKindDirDomain(), anchor_id = 200u64) != 1u32 then ret 430u64 end
                if ir.CountAnnotationsForAnchor(ram = ram, owner_slot_mask = 1u32, anchor_kind = ir.AnnotKindDocPara(), anchor_id = 2u64) != 1u32 then ret 431u64 end
                if ir.CountAnnotationsForAnchor(ram = ram, owner_slot_mask = 1u32, anchor_kind = ir.AnnotKindContact(), anchor_id = 1u64) != 1u32 then ret 432u64 end
                if ir.CountAnnotationsForAnchor(ram = ram, owner_slot_mask = 1u32, anchor_kind = ir.AnnotKindMessage(), anchor_id = 1u64) != 1u32 then ret 433u64 end

                // 7. Tamper a single ciphertext byte on LBA 18 -> AEAD MUST reject & fail closed!
                let (rt_st, _) = idhw.DiskReadBlocksDma(disk_cap = dsk_cap, dst_buf = dma_id, start_block = 18u64, block_count = 1u32, buf_offset = 8192u32)
                if rt_st != 0u32 then ret 434u64 end
                let orig_b = dma_ux.LoadU8(offset = 8192u32 + 52u32)
                if ForceU8(b = orig_b) then
                    if dma_ux.StoreU8(offset = 8192u32 + 52u32, value = orig_b.BitXor(other = 0xFFu8)) != 0u64 then ret 435u64 end
                end
                let (wt_st, _) = idhw.DiskWriteBlocksDma(disk_cap = dsk_cap, src_buf = dma_id, start_block = 18u64, block_count = 1u32, buf_offset = 8192u32)
                if wt_st != 0u32 then ret 436u64 end
                if ram.FillZero(offset = ir.RamAnnotStoreOff(), length = ir.MaxAnnotations() * ir.AnnotStride()) != 0u64 then ret 437u64 end
                let tamp_st = OpenHantBlock(disk_cap = dsk_cap, crypto_cap = cry_cap, dma_ux = dma_ux, dma_id = dma_id, ram = ram, lba_slot = 0u32, key_slot = 0u32)
                if tamp_st == 0u32 then ret 438u64 end
                if ir.CountAnnotationsForAnchor(ram = ram, owner_slot_mask = 1u32, anchor_kind = ir.AnnotKindDocPara(), anchor_id = 2u64) != 0u32 then ret 439u64 end

                ret 3003u64
            end

            func Main yields u64 ret 0u64 end
            """;

        var idHwDisambig = new VerdandiSourceModule(
            NativeIdentityCatalog.HwBridgeNamespace,
            NativeIdentityCatalog.HwBridgeSource.Replace("EncodeBufferCapIntoChunk", "IdEncodeBufferCapIntoChunk", StringComparison.Ordinal),
            "id_hw_bridge.vrd",
            AllowExternLasm: true,
            LbcBundleKind.VerdandiService);
        var allSources = new List<VerdandiSourceModule>(NativeAppsCatalog.AllUxAndAppModules)
        {
            idHwDisambig,
            new("ux_r8_11_annot_hant_test", driver, "ux_r8_11_annot_hant_test.vrd", AllowExternLasm: false, LbcBundleKind.App),
        };
        var compiled = VerdandiCompiler.CompileProject(allSources, new CompilerOptions(ValidateOutput: true), entryNamespace: "ux_r8_11_annot_hant_test", linkSingleContainer: false);
        Assert.False(compiled.HasErrors, string.Join(Environment.NewLine, compiled.Diagnostics.Select(static d => $"{d.Code} ({d.SourcePath}:{d.Line}): {d.Message}")));

        var inputs = new List<LbcModuleInput>
        {
            new(NativeTcbCatalog.TcbModuleName, NativeTcbCatalog.CoreBundle.Container, NativeTcbCatalog.CoreBundle.ContentHash, LbcBundleKind.TcbLasm),
            NativeIdentityCatalog.DmaBridgeBundle,
            NativeUxShellCatalog.IoBridgeBundle,
        };
        foreach (var ns in compiled.TopologicalOrder)
        {
            var mod = compiled.Modules[ns];
            inputs.Add(new LbcModuleInput(ns, mod.Container!, mod.ContainerHash, LbcBundleKind.VerdandiService));
        }

        var linked = LbcLinker.LinkSingleContainer(inputs, options: new LbcLinkOptions(
            RootTemplateNames: ["Main", "RunTest"],
            EntryModuleName: "ux_r8_11_annot_hant_test",
            EliminateDeadTemplates: true,
            ValidateOutput: true,
            AllowPrivilegedCapConstruction: false));
        Assert.False(linked.HasErrors, string.Join(Environment.NewLine, linked.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));

        var container = linked.Container!;
        var cfg = SimulatorConfig.FromProfile(ChipProfileKind.DesktopNative, maxSteps: 40_000_000, enableSpilling: true);
        var sim = new ChipSimulator(container, cfg);
        var bus = new PeripheralBus(sim, enableReplayRecording: false);
        var entropy = new EntropyEdgeActor(bus.Directory.AllocatePeripheralActorId(), bus.Buffers, deterministicSeed: 0x0811_CAFE_0001UL);
        var crypto = new CryptoEdgeActor(bus.Directory.AllocatePeripheralActorId(), bus.Buffers);
        using var disk = new DiskEdgeActor(bus.Directory.AllocatePeripheralActorId(), bus.Buffers, blockCount: 64);

        var entDesc = bus.AttachPeripheral(entropy);
        var cryDesc = bus.AttachPeripheral(crypto);
        var dskDesc = bus.AttachPeripheral(disk);
        Assert.True(bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, entDesc.DeviceId).Succeeded);
        Assert.True(bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, cryDesc.DeviceId).Succeeded);
        Assert.True(bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, dskDesc.DeviceId).Succeeded);

        Assert.True(bus.Buffers.TryAllocate(0, 65536, CapPermissions.Read | CapPermissions.Write, 32 * 1024 * 1024, out var ramCap, out _));
        Assert.True(bus.Buffers.TryAllocate(0, 16384, CapPermissions.Read | CapPermissions.Write, 32 * 1024 * 1024, out var dmaCap, out _));

        var tile0 = sim.GetTile(0);
        var args = PackTuple(tile0, [
            sim.CreateBootCapability(0, entropy.ActorId, CapPermissions.All),
            sim.CreateBootCapability(0, crypto.ActorId, CapPermissions.All),
            sim.CreateBootCapability(0, disk.ActorId, CapPermissions.All),
            sim.CreateBufferCapability(0, ramCap.BufferId, ramCap.Generation, CapPermissions.Read | CapPermissions.Write),
            tile0.AllocateImmU32Node(ramCap.BufferId),
            tile0.AllocateImmU32Node(ramCap.Generation),
            sim.CreateBufferCapability(0, dmaCap.BufferId, dmaCap.Generation, CapPermissions.Read | CapPermissions.Write),
            tile0.AllocateImmU32Node(dmaCap.BufferId),
            tile0.AllocateImmU32Node(dmaCap.Generation),
        ]);
        tile0.LoadTemplateWithRoots(FindTemplate(container, "RunTest"), [PortValue.FromSlot(args, PortSlot.Principal), PortValue.FromRoot(0)]);
        var res = sim.RunParallel(maxSteps: 40_000_000, epochBatchSize: 128);
        Assert.True(res.ReachedNormalForm, $"R8-11 Annotations/HANT test did not reach normal form (interactions={res.TotalInteractions}).");
        var val = sim.ReadRootValue(0);
        Assert.Equal(SimValueKind.U64, val.Kind);
        Assert.Equal(3003UL, val.AsU64());
        Assert.True(disk.TotalBlocksWritten >= 2UL);
        Assert.True(disk.FlushGeneration >= 1UL);
        Assert.True(crypto.TotalOperations >= 6UL);
        Assert.True(entropy.TotalBytesGenerated >= 12UL);
    }

    [Fact]
    public void R8_11_Pass1AuditRegressions_OfflineBurnPersistence_MalformedHant_PinnedEviction_UserMeshCapIsolation_And_UnintroducedKeyBlock_On_8x8_Chip()
    {
        const string TestSource = """
            import ux/hw_bridge as hw
            import ux/scene_graph as sg
            import ux/input_router as ir
            import ux/h3dc_compositor as comp
            import apps/docs_contacts_annotations as dca
            import apps/system_directory as sysdir

            func SeedLocalPersona
                ram : hw.UxDmaBuf
                slot : u32
                name_w0 : u64
                name_len : u32
                dom_w0 : u64
                dom_w1 : u64
                dom_len : u32
            yields u64
                let eoff = comp.CompRamLocalRosterOff() + (slot * comp.CompRosterStride())
                var w : u64 = ram.FillZero(offset = eoff, length = comp.CompRosterStride())
                if w == 0u64 then
                    w = w.BitOr(other = ram.StoreU32(offset = eoff + 0u32, value = 1u32))
                    w = w.BitOr(other = ram.StoreU32(offset = eoff + 4u32, value = slot))
                    w = w.BitOr(other = ram.StoreU32(offset = eoff + 8u32, value = name_len))
                    w = w.BitOr(other = ram.StoreU32(offset = eoff + 12u32, value = dom_len))
                    w = w.BitOr(other = ram.StoreU64(offset = eoff + 40u32, value = 0x811A_0000_0000_0001u64 + slot.ToU64()))
                    w = w.BitOr(other = ram.StoreU64(offset = eoff + 136u32, value = name_w0))
                    w = w.BitOr(other = ram.StoreU64(offset = eoff + 168u32, value = dom_w0))
                    w = w.BitOr(other = ram.StoreU64(offset = eoff + 176u32, value = dom_w1))
                end
                ret w
            end

            func RunTest
                ram_cap : u64
                ram_id : u32
                ram_gen : u32
                dma_cap : u64
                dma_id : u32
                dma_gen : u32
            yields u64
                let ram = hw.MakeUxDmaBuf(cap_handle = ram_cap, buffer_id = ram_id, generation = ram_gen, byte_length = 65536u32, permissions = 24u16, owner_actor_id = 0u32)
                let dma = hw.MakeUxDmaBuf(cap_handle = dma_cap, buffer_id = dma_id, generation = dma_gen, byte_length = 16384u32, permissions = 24u16, owner_actor_id = 0u32)
                if ram.FillZero(offset = 0u32, length = 40960u32) != 0u64 then ret 500u64 end
                var scene = sg.NewAtelierGalleryScene()
                let _ = sg.SeedInitialAtelierGallery(scene = borrow! scene, gallery_id = 0u32, owner_persona_id = 1u32)
                scene.SetVaultLocked(locked = false)

                // Seed Personas: 0=Gordon, 1=Work, 2=Research (isolated), 5=Frank (isolated)
                if SeedLocalPersona(ram = ram, slot = 0u32, name_w0 = 0x00006E6F64726F47u64, name_len = 6u32, dom_w0 = 0x2E6E6F64726F67u64, dom_w1 = 0u64, dom_len = 7u32) != 0u64 then ret 501u64 end
                if SeedLocalPersona(ram = ram, slot = 1u32, name_w0 = 0x000000006B726F57u64, name_len = 4u32, dom_w0 = 0x2E6B726F77u64, dom_w1 = 0u64, dom_len = 5u32) != 0u64 then ret 502u64 end
                if SeedLocalPersona(ram = ram, slot = 2u32, name_w0 = 0x6863726165736552u64, name_len = 8u32, dom_w0 = 0x6863726165736572u64, dom_w1 = 0x0000000062616C2Eu64, dom_len = 12u32) != 0u64 then ret 503u64 end
                if SeedLocalPersona(ram = ram, slot = 5u32, name_w0 = 0x0000006B6E617246u64, name_len = 5u32, dom_w0 = 0x6F6E2E6B6E617266u64, dom_w1 = 0x000000000000656Eu64, dom_len = 10u32) != 0u64 then ret 504u64 end
                if ram.StoreU32(offset = 352u32, value = 4u32) != 0u64 then ret 505u64 end
                if ram.StoreU32(offset = 356u32, value = 0u32) != 0u64 then ret 506u64 end
                if sysdir.InitUnlockedAtelierSessionState(ram = ram, scene = borrow! scene, active_slot = 0u32, nic_hw_addr = 0x02484A0000000011u64) != 0u64 then ret 507u64 end

                // Activate Persona 1 ("Work") alongside Persona 0 ("Gordon")
                if ram.StoreU32(offset = ir.RamSysUiOff() + 4u32, value = 3u32) != 0u64 then ret 508u64 end
                if ram.StoreU32(offset = ir.RamSysUiOff() + 8u32, value = 2u32) != 0u64 then ret 509u64 end
                if ram.StoreU64(offset = ir.RamSysActiveKeysOff() + 64u32, value = 0xAABB_CCDD_EEFF_1122u64) != 0u64 then ret 510u64 end
                let _ = scene.SetPersonaFilter(pid = 2u32, visible = true, audio_muted = false)

                // =========================================================================
                // 1. Finding 1: Persistent per-target 5-attempt lockout burn survives
                //    Cancel+Re-open AND Re-drag, blocks 6th attempt even with matched=true!
                // =========================================================================
                if dca.TryIntroduceDirectoryPersona(ram = ram, scene = borrow! scene, target_comp_id = 4u64, item_idx = 2u32, is_remote = false, item_id = 102u64) != 0u64 then ret 511u64 end
                if dca.OpenOfflinePassphrasePrompt(ram = ram, scene = borrow! scene, prompt_mode = 1u32, target_comp_id = 4u64, preserve_focus = true) != 0u64 then ret 512u64 end
                // Confirm OpenOfflinePassphrasePrompt NEVER auto-arms any hardcoded hash!
                if ram.LoadU64(offset = ir.RamOfflineExpectedHashOff()) != 0u64 then ret 513u64 end

                var att : u32 = 0u32
                while att < 5u32 do
                    if ram.StoreU64(offset = ir.RamOfflinePassOff(), value = 0x3132333435363738u64) != 0u64 then ret 514u64 end
                    if dca.CompleteOfflinePassphraseCheck(ram = ram, scene = borrow! scene, matched = false, was_too_short = false) != 0u64 then ret 515u64 end
                    att = att + 1u32
                end
                if ram.LoadU32(offset = ir.RamOfflineBurnMaskOff()).BitAnd(other = 1u32.Shl(bits = 2u32)) == 0u32 then ret 516u64 end
                if ram.LoadU8(offset = ir.RamOfflineAttemptsOff() + 2u32) != 5u8 then ret 517u64 end

                // Cancel + Re-open + Re-drag MUST NOT clear burn status or attempt count!
                if dca.CancelOfflinePassphrasePrompt(ram = ram) != 0u64 then ret 518u64 end
                if dca.TryIntroduceDirectoryPersona(ram = ram, scene = borrow! scene, target_comp_id = 4u64, item_idx = 2u32, is_remote = false, item_id = 102u64) != 0u64 then ret 519u64 end
                if (ram.LoadU32(offset = ir.RamContactsUiOff() + 80u32) != 1u32) or (ram.LoadU32(offset = ir.RamContactsUiOff() + 76u32) != 5u32) then ret 520u64 end
                if dca.OpenOfflinePassphrasePrompt(ram = ram, scene = borrow! scene, prompt_mode = 1u32, target_comp_id = 4u64, preserve_focus = false) != 0u64 then ret 521u64 end
                if (ram.LoadU32(offset = ir.RamContactsUiOff() + 80u32) != 1u32) or (ram.LoadU32(offset = ir.RamContactsUiOff() + 88u32) != ir.OfflineErrBurned()) then ret 522u64 end

                // 6th attempt EVEN WITH matched=true MUST FAIL CLOSED (Research NOT added!)
                if dca.CompleteOfflinePassphraseCheck(ram = ram, scene = borrow! scene, matched = true, was_too_short = false) != 0u64 then ret 523u64 end
                if ram.LoadU32(offset = ir.RamContactsUiOff() + 88u32) != ir.OfflineErrBurned() then ret 524u64 end
                let (res_intro, _) = dca.IsDirectoryPersonaIntroduced(ram = ram, item_idx = 2u32, is_remote = false)
                if res_intro then ret 525u64 end

                // Tab switch in System/Directory/Documentation & clicking away in Contacts wipes RamOfflinePassOff!
                if ram.StoreU64(offset = ir.RamOfflinePassOff(), value = 0x5345435245543131u64) != 0u64 then ret 526u64 end
                let (wt_sys, _) = sysdir.HandleSystemSurfaceClick(ram = ram, scene = borrow! scene, local_u = 100.0 / 390.0, local_v = 40.0 / 244.0)
                if wt_sys != 0u64 then ret 527u64 end
                if (ram.LoadU64(offset = ir.RamOfflinePassOff()) != 0u64) or (ram.LoadU32(offset = ir.RamContactsUiOff() + 48u32) != 0u32) then ret 528u64 end
                // Restore System tab to Personas
                let (_, _) = sysdir.HandleSystemSurfaceClick(ram = ram, scene = borrow! scene, local_u = 40.0 / 390.0, local_v = 40.0 / 244.0)

                // =========================================================================
                // 2. Finding 6: Crafted malformed HANT plaintexts fail closed with ZERO trap
                //    and preserve existing owner_slot=0 annotations untouched!
                // =========================================================================
                if dca.OpenDocParagraphAnnotation(ram = ram, scene = borrow! scene, parent_comp_id = 3u64, page_id = 1u32, para_idx = 0u32, vp_w = 1920, vp_h = 1080) != 0u64 then ret 529u64 end
                if dca.HandleAnnotationEditorKey(ram = ram, scene = borrow! scene, key_code = 79u16, codepoint = 79u32) != 0u64 then ret 530u64 end // 'O'
                if dca.HandleAnnotationEditorKey(ram = ram, scene = borrow! scene, key_code = 75u16, codepoint = 75u32) != 0u64 then ret 531u64 end // 'K'
                let ok_before = ir.CountAnnotationsForAnchor(ram = ram, owner_slot_mask = 1u32, anchor_kind = ir.AnnotKindDocPara(), anchor_id = 16u64)
                if ok_before != 1u32 then ret 532u64 end

                // 2a. pt_len > 3900 rejected
                if dca.DeserializePersonaHantPlaintext(ram = ram, owner_slot = 0u32, src_buf = dma, src_off = 0u32, pt_len = 3904u32) == 0u64 then ret 533u64 end
                // 2b. Contact cid == 0 rejected
                if dma.FillZero(offset = 0u32, length = 128u32) != 0u64 then ret 534u64 end
                if dma.StoreU32(offset = 0u32, value = 1u32) != 0u64 then ret 535u64 end // ver=1
                if dma.StoreU32(offset = 4u32, value = 0u32) != 0u64 then ret 536u64 end // slot=0
                if dma.StoreU32(offset = 12u32, value = 1u32) != 0u64 then ret 537u64 end // cnt_cnt=1
                if dma.StoreU32(offset = 16u32, value = 0u32) != 0u64 then ret 538u64 end // cid=0 (invalid!)
                if dca.DeserializePersonaHantPlaintext(ram = ram, owner_slot = 0u32, src_buf = dma, src_off = 0u32, pt_len = 44u32) != 13u64 then ret 539u64 end
                // 2c. Contact cid == 0xFFFF_FFFF rejected (no u32 overflow!)
                if dma.StoreU32(offset = 16u32, value = 0xFFFF_FFFFu32) != 0u64 then ret 540u64 end
                if dca.DeserializePersonaHantPlaintext(ram = ram, owner_slot = 0u32, src_buf = dma, src_off = 0u32, pt_len = 44u32) != 13u64 then ret 541u64 end
                // 2d. Message mid == 0xFFFF_FFFF rejected (no u32 overflow!)
                if dma.FillZero(offset = 0u32, length = 128u32) != 0u64 then ret 542u64 end
                if dma.StoreU32(offset = 0u32, value = 1u32) != 0u64 then ret 543u64 end
                if dma.StoreU32(offset = 12u32, value = 1u32.Shl(bits = 16u32)) != 0u64 then ret 544u64 end // msg_cnt=1
                if dma.StoreU32(offset = 16u32, value = 0xFFFF_FFFFu32) != 0u64 then ret 545u64 end // mid=0xFFFFFFFF
                if dma.StoreU32(offset = 24u32, value = 1u32) != 0u64 then ret 546u64 end // cid=1
                if dca.DeserializePersonaHantPlaintext(ram = ram, owner_slot = 0u32, src_buf = dma, src_off = 0u32, pt_len = 40u32) != 14u64 then ret 547u64 end
                // Verify existing annotation remained 100% untouched after all malformed rejects!
                if ir.CountAnnotationsForAnchor(ram = ram, owner_slot_mask = 1u32, anchor_kind = ir.AnnotKindDocPara(), anchor_id = 16u64) != 1u32 then ret 548u64 end

                // Out-of-bounds item_idx & invalid from_slot bounds checks
                let (oob_i, _) = dca.IsDirectoryPersonaIntroduced(ram = ram, item_idx = 99u32, is_remote = false)
                if oob_i then ret 549u64 end
                if dca.TryIntroduceDirectoryPersona(ram = ram, scene = borrow! scene, target_comp_id = 4u64, item_idx = 99u32, is_remote = true, item_id = 999u64) != 0u64 then ret 550u64 end

                // =========================================================================
                // 3. Finding 4: Partial lock evicts pinned Layer-1 Annotation compartment,
                //    clears ctx/compose/tag/offline buffers, & prevents cross-Persona reuse leak!
                // =========================================================================
                if scene.PinAnnotationSheetToSlot(new_comp_id = 5u64, dest_col = 2, dest_row = 0, dest_row_span = 1) != sg.UxOk() then ret 551u64 end
                if dca.BindPinnedAnnotationSlot(ram = ram, scene = borrow! scene, pinned_comp_id = 5u64) != 0u64 then ret 552u64 end
                let pin_sidx = sg.FindCompartmentIdx(active = scene.comp_active, ids = scene.comp_id, comp_id = 5u64)
                if pin_sidx < 0 then ret 553u64 end
                // Stage draft compose message attributed to Persona 0 + tag draft + offline pass + open Layer-2 sheet
                if dca.OpenDocParagraphAnnotation(ram = ram, scene = borrow! scene, parent_comp_id = 3u64, page_id = 1u32, para_idx = 0u32, vp_w = 1920, vp_h = 1080) != 0u64 then ret 554u64 end
                if ram.StoreU64(offset = ir.RamContactsComposeOff(), value = 0x544552434553u64) != 0u64 then ret 555u64 end
                if ram.StoreU32(offset = ir.RamContactsUiOff() + 28u32, value = 6u32) != 0u64 then ret 556u64 end
                if ram.StoreU64(offset = ir.RamContactsTagInputOff(), value = 0x676174u64) != 0u64 then ret 557u64 end

                // HandleSystemSurfaceClick on Persona 0 Lock button MUST return SysActionLockPersonaSlot (4) with slot=0!
                let (w_lreq, act_lreq) = sysdir.HandleSystemSurfaceClick(ram = ram, scene = borrow! scene, local_u = 345.0 / 390.0, local_v = 74.0 / 244.0)
                if (w_lreq != 0u64) or (act_lreq != sysdir.SysActionLockPersonaSlot()) then ret 558u64 end
                if ram.LoadU32(offset = ir.RamSysUiOff() + 52u32) != 0u32 then ret 559u64 end

                // Complete partial lock for slot 0 -> evicts pinned Layer-1 comp_id=5, wipes ctx/compose/tag/annot!
                let (w_pl, act_pl) = sysdir.CompletePartialPersonaLock(ram = ram, scene = borrow! scene, slot = 0u32)
                if (w_pl != 0u64) or (act_pl != sysdir.SysActionSyncPrimaryKey()) then ret 560u64 end
                if sg.FindCompartmentIdx(active = scene.comp_active, ids = scene.comp_id, comp_id = 5u64) >= 0 then ret 561u64 end
                if ram.LoadU32(offset = (ir.RamAnnotUiOff() + 80u32) + (pin_sidx.ToU32() * 4u32)) != 0xFFFF_FFFFu32 then ret 562u64 end
                if ram.LoadU64(offset = ir.RamAnnotUiOff() + 32u32) != 0u64 then ret 563u64 end
                if ram.LoadU64(offset = ir.RamContactsComposeOff()) != 0u64 then ret 564u64 end
                if ram.LoadU64(offset = ir.RamContactsTagInputOff()) != 0u64 then ret 565u64 end

                // Toggling Persona 1 ("Work") [OFF] closes its open Layer-2 Annotation sheet immediately!
                if dca.OpenDocParagraphAnnotation(ram = ram, scene = borrow! scene, parent_comp_id = 3u64, page_id = 1u32, para_idx = 1u32, vp_w = 1920, vp_h = 1080) != 0u64 then ret 566u64 end
                if scene.annot_sheet_id == 0u64 then ret 567u64 end
                let (w_tog, _) = sysdir.HandleSystemSurfaceClick(ram = ram, scene = borrow! scene, local_u = 295.0 / 390.0, local_v = 74.0 / 244.0)
                if w_tog != 0u64 then ret 568u64 end
                if scene.annot_sheet_id != 0u64 then ret 569u64 end
                // Toggle Persona 1 back [ON]
                let (_, _) = sysdir.HandleSystemSurfaceClick(ram = ram, scene = borrow! scene, local_u = 295.0 / 390.0, local_v = 74.0 / 244.0)

                // =========================================================================
                // 4. Finding 7: SpawnMetaUserMesh CANNOT invoke Start Guided Tour (TransientOverlayCap)
                //    or mutate primary Documentation tabs, but CAN annotate its own gutter!
                // =========================================================================
                let sp_m = sysdir.SpawnCompartmentWithMeta(
                    ram = ram, scene = borrow! scene, app_kind = sg.AppKindDocumentation(),
                    col = 2, row = 0, row_span = 2, owner_pid = 2u32,
                    title_hash = 0x4A52_4E4Cu64, meta_kind = ir.SpawnMetaUserMesh(),
                    meta_target = 1u32, label_src_off = 0u32, label_len = 0u32)
                if sp_m.status != sg.UxOk() then ret 570u64 end
                // Attempt to click Start Guided Tour coordinates (280, 468) on spawned UserMesh -> MUST FAIL CLOSED!
                if dca.HandleDocumentationClick(ram = ram, scene = borrow! scene, comp_id = sp_m.comp_id, local_u = 280.0 / 390.0, local_v = 468.0 / 520.0, screen_x = 0, screen_y = 0, vp_w = 1920, vp_h = 1080, shift_held = false) != 0u64 then ret 571u64 end
                if ram.LoadU32(offset = ir.RamDocUiOff() + 12u32) != 0u32 then ret 572u64 end
                if ram.LoadU32(offset = ir.RamDocUiOff() + 52u32) != sg.ErrPermissionDenied().ToU32() then ret 573u64 end
                // Left-gutter annotation on spawned UserMesh (20, 84) opens AnnotKindDirMesh (300 + 1 = 301)!
                if dca.HandleDocumentationClick(ram = ram, scene = borrow! scene, comp_id = sp_m.comp_id, local_u = 20.0 / 390.0, local_v = 84.0 / 520.0, screen_x = 0, screen_y = 0, vp_w = 1920, vp_h = 1080, shift_held = false) != 0u64 then ret 574u64 end
                if (ram.LoadU32(offset = ir.RamAnnotUiOff() + 4u32) != ir.AnnotKindDirMesh().ToU32()) or (ram.LoadU64(offset = ir.RamAnnotUiOff() + 8u32) != 301u64) then ret 575u64 end

                // =========================================================================
                // 5. Finding 8: Keyboard Enter on Unintroduced Contacts view (even with
                //    ContactsFocusCompose & non-empty compose buffer!) sends ZERO messages!
                // =========================================================================
                let sp_un = sysdir.SpawnCompartmentWithMeta(
                    ram = ram, scene = borrow! scene, app_kind = sg.AppKindContactsV2(),
                    col = -2, row = 0, row_span = 2, owner_pid = 2u32,
                    title_hash = 0x554E_494Eu64, meta_kind = ir.SpawnMetaContactsUnintroduced(),
                    meta_target = 5u32, label_src_off = 0u32, label_len = 0u32)
                if sp_un.status != sg.UxOk() then ret 576u64 end
                if ram.StoreU32(offset = ir.RamContactsUiOff() + 20u32, value = ir.ContactsFocusCompose()) != 0u64 then ret 577u64 end
                if ram.StoreU64(offset = ir.RamContactsComposeOff(), value = 0x4D415053u64) != 0u64 then ret 578u64 end
                if ram.StoreU32(offset = ir.RamContactsUiOff() + 28u32, value = 4u32) != 0u64 then ret 579u64 end
                let next_mid_before = ram.LoadU32(offset = ir.RamContactsUiOff() + 44u32)
                if dca.HandleContactsKey(ram = ram, scene = borrow! scene, comp_id = sp_un.comp_id, key_code = ir.KeyEnter(), codepoint = 13u32, hhmm = 905u32) != 0u64 then ret 580u64 end
                if ram.LoadU32(offset = ir.RamContactsUiOff() + 44u32) != next_mid_before then ret 581u64 end

                ret 3004u64
            end

            func Main yields i32 ret 0 end
            """;

        var linked = NativeAppsCatalog.CompileAndLinkWithApps(TestSource, "ux_r8_11_audit_reg_test", extraRootTemplates: ["Main", "RunTest"]);
        var container = linked.Container!;
        var cfg = SimulatorConfig.FromProfile(ChipProfileKind.DesktopNative, maxSteps: 30_000_000, enableSpilling: true);
        var sim = new ChipSimulator(container, cfg);
        var bus = new PeripheralBus(sim, enableReplayRecording: false);
        Assert.True(bus.Buffers.TryAllocate(0, 65536, CapPermissions.Read | CapPermissions.Write, 32 * 1024 * 1024, out var ramCap, out _));
        Assert.True(bus.Buffers.TryAllocate(0, 16384, CapPermissions.Read | CapPermissions.Write, 32 * 1024 * 1024, out var dmaCap, out _));

        var tile0 = sim.GetTile(0);
        var args = PackTuple(tile0, [
            sim.CreateBufferCapability(0, ramCap.BufferId, ramCap.Generation, CapPermissions.Read | CapPermissions.Write),
            tile0.AllocateImmU32Node(ramCap.BufferId),
            tile0.AllocateImmU32Node(ramCap.Generation),
            sim.CreateBufferCapability(0, dmaCap.BufferId, dmaCap.Generation, CapPermissions.Read | CapPermissions.Write),
            tile0.AllocateImmU32Node(dmaCap.BufferId),
            tile0.AllocateImmU32Node(dmaCap.Generation),
        ]);
        tile0.LoadTemplateWithRoots(FindTemplate(container, "RunTest"), [PortValue.FromSlot(args, PortSlot.Principal), PortValue.FromRoot(0)]);
        var res = sim.RunParallel(maxSteps: 30_000_000, epochBatchSize: 128);
        Assert.True(res.ReachedNormalForm, $"R8-11 Pass-1 audit regression test did not reach normal form (interactions={res.TotalInteractions}).");
        var val = sim.ReadRootValue(0);
        Assert.Equal(SimValueKind.U64, val.Kind);
        Assert.Equal(3004UL, val.AsU64());
    }

    [Fact]
    public void R8_14_ContactsMultiSelectCheckboxes_TriStateHeader_SearchScoped_HitTestParity_And_H3dcRender_On_8x8_Chip()
    {
        string TestSource = """
            import std/math as math
            import ux/hw_bridge as hw
            import ux/scene_graph as sg
            import ux/input_router as ir
            import ux/hvgf_typography as typo
            import ux/h3dc_compositor as comp
            import apps/docs_contacts_annotations as dca
            import apps/system_directory as sysdir
            """ + "\n" + TestContactsFixtureVrd + "\n" + """
            func SeedPersona
                ram : hw.UxDmaBuf
                slot : u32
                name_w0 : u64
                name_len : u32
                dom_w0 : u64
                dom_w1 : u64
                dom_len : u32
            yields u64
                let off = comp.CompRamLocalRosterOff() + (slot * comp.CompRosterStride())
                var w : u64 = ram.StoreU32(offset = off + 0u32, value = 1u32)
                w = w.BitOr(other = ram.StoreU32(offset = off + 8u32, value = name_len))
                w = w.BitOr(other = ram.StoreU32(offset = off + 12u32, value = dom_len))
                w = w.BitOr(other = ram.StoreU64(offset = off + 136u32, value = name_w0))
                w = w.BitOr(other = ram.StoreU64(offset = off + 168u32, value = dom_w0))
                w = w.BitOr(other = ram.StoreU64(offset = off + 176u32, value = dom_w1))
                ret w
            end

            func HashFbRegion
                fb : hw.UxDmaBuf
                stride_px : u32
                x0 : u32
                y0 : u32
                rw : u32
                rh : u32
            yields u64
                var h : u64 = 14695981039346656037u64
                var y : u32 = y0
                while y < (y0 + rh) do
                    var x : u32 = x0
                    while x < (x0 + rw) do
                        let off = ((y * stride_px) + x) * 4u32
                        if (off + 4u32) <= fb.byte_length then
                            let px = fb.LoadU32(offset = off).ToU64()
                            h = h.BitXor(other = px)
                            h = h.MulWrap(other = 1099511628211u64)
                        end
                        x = x + 4u32
                    end
                    y = y + 2u32
                end
                ret h
            end

            func RunTest
                display_cap : u64
                ram_cap : u64
                ram_id : u32
                ram_gen : u32
                cmd_cap : u64
                cmd_id : u32
                cmd_gen : u32
                fb_cap : u64
                fb_id : u32
                fb_gen : u32
                fb_bytes : u32
            yields u64
                let ram = hw.MakeUxDmaBuf(
                    cap_handle = ram_cap, buffer_id = ram_id, generation = ram_gen,
                    byte_length = 65536u32, permissions = 24u16, owner_actor_id = 0u32)
                let cmd_buf = hw.MakeUxDmaBuf(
                    cap_handle = cmd_cap, buffer_id = cmd_id, generation = cmd_gen,
                    byte_length = 131072u32, permissions = 24u16, owner_actor_id = 0u32)
                let fb_buf = hw.MakeUxDmaBuf(
                    cap_handle = fb_cap, buffer_id = fb_id, generation = fb_gen,
                    byte_length = fb_bytes, permissions = 24u16, owner_actor_id = 0u32)
                if ram.FillZero(offset = 0u32, length = 40960u32) != 0u64 then ret 100u64 end

                // Seed 3 local personas: Gordon (0, active), Work (1), Dana (2, atelier.studio Auto-Intro)
                var w : u64 = ram.StoreU32(offset = 352u32, value = 3u32)
                w = w.BitOr(other = ram.StoreU32(offset = 356u32, value = 0u32))
                w = w.BitOr(other = SeedPersona(ram = ram, slot = 0u32, name_w0 = 0x00006E6F64726F47u64, name_len = 6u32, dom_w0 = 0x702E6E6F64726F67u64, dom_w1 = 0x006C616E6F737265u64, dom_len = 15u32))
                w = w.BitOr(other = SeedPersona(ram = ram, slot = 1u32, name_w0 = 0x000000006B726F57u64, name_len = 4u32, dom_w0 = 0x726F632E6B726F77u64, dom_w1 = 0x0000000000000070u64, dom_len = 9u32))
                w = w.BitOr(other = SeedPersona(ram = ram, slot = 2u32, name_w0 = 0x00000000616E6144u64, name_len = 4u32, dom_w0 = 0x2E7265696C657461u64, dom_w1 = 0x00006F6964757473u64, dom_len = 14u32))
                if w != 0u64 then ret 101u64 end

                var scene = sg.NewAtelierGalleryScene()
                let _ = sg.SeedInitialAtelierGallery(scene = borrow! scene, gallery_id = 0u32, owner_persona_id = 1u32)
                if sysdir.InitUnlockedAtelierSessionState(ram = ram, scene = borrow! scene, active_slot = 0u32, nic_hw_addr = 0x0248_4A00_0000_0014u64) != 0u64 then ret 102u64 end

                // 0. R8-16 clean boot: 0 demo contacts, header unchecked, then populate 3-contact test fixture!
                let vis0 = ir.ActiveVisiblePersonaMask(ram = ram)
                let cv_empty = ir.BuildContactsViewRows(ram = ram, vis_persona_mask = vis0, filter_contact_id = 0u32)
                if (cv_empty.count != 0u32) or (ir.ContactsHeaderCheckboxState(visible_count = cv_empty.count, checked_visible_count = cv_empty.checked_visible_count) != ir.CheckboxStateUnchecked()) then ret 102u64 end
                if SeedTestContactsFixture(ram = ram, eff_slot = 0u32) != 0u64 then ret 102u64 end

                // 1. Test fixture: all 3 contacts start checked, header is [x], all 4 messages visible!
                let cv0 = ir.BuildContactsViewRows(ram = ram, vis_persona_mask = vis0, filter_contact_id = 0u32)
                if ((cv0.count != 3u32) or (cv0.checked_visible_count != 3u32)) or (cv0.checked_visible_contact_mask != 14u32) then ret 103u64 end
                if ir.ContactsHeaderCheckboxState(visible_count = cv0.count, checked_visible_count = cv0.checked_visible_count) != ir.CheckboxStateChecked() then ret 104u64 end
                let mv0 = ir.BuildVisibleMessagesView(ram = ram, visible_contact_mask = cv0.checked_visible_contact_mask, vis_persona_mask = vis0)
                if mv0.count != 4u32 then ret 105u64 end

                // 2. Pixel-exact hit-test parity & zero boundary overlap across header and contact rows!
                let (hh0, _) = ir.HitTestContactsSurface(local_u = 12.5 / 390.0, local_v = 71.5 / 520.0, search_len = 0u32, visible_contacts = 3u32, visible_msgs = 4u32, offline_prompt_active = 0u32, tag_edit_active = false, is_unintroduced_view = false, has_mutual_option = false)
                let (hh1, _) = ir.HitTestContactsSurface(local_u = 31.5 / 390.0, local_v = 71.5 / 520.0, search_len = 0u32, visible_contacts = 3u32, visible_msgs = 4u32, offline_prompt_active = 0u32, tag_edit_active = false, is_unintroduced_view = false, has_mutual_option = false)
                let (hs0, _) = ir.HitTestContactsSurface(local_u = 32.5 / 390.0, local_v = 71.5 / 520.0, search_len = 0u32, visible_contacts = 3u32, visible_msgs = 4u32, offline_prompt_active = 0u32, tag_edit_active = false, is_unintroduced_view = false, has_mutual_option = false)
                let (hs0_end, _) = ir.HitTestContactsSurface(local_u = 111.5 / 390.0, local_v = 71.5 / 520.0, search_len = 0u32, visible_contacts = 3u32, visible_msgs = 4u32, offline_prompt_active = 0u32, tag_edit_active = false, is_unintroduced_view = false, has_mutual_option = false)
                let (hs1, _) = ir.HitTestContactsSurface(local_u = 112.5 / 390.0, local_v = 71.5 / 520.0, search_len = 0u32, visible_contacts = 3u32, visible_msgs = 4u32, offline_prompt_active = 0u32, tag_edit_active = false, is_unintroduced_view = false, has_mutual_option = false)
                let (hs2, _) = ir.HitTestContactsSurface(local_u = 196.5 / 390.0, local_v = 71.5 / 520.0, search_len = 0u32, visible_contacts = 3u32, visible_msgs = 4u32, offline_prompt_active = 0u32, tag_edit_active = false, is_unintroduced_view = false, has_mutual_option = false)
                let (hs3, _) = ir.HitTestContactsSurface(local_u = 334.5 / 390.0, local_v = 71.5 / 520.0, search_len = 0u32, visible_contacts = 3u32, visible_msgs = 4u32, offline_prompt_active = 0u32, tag_edit_active = false, is_unintroduced_view = false, has_mutual_option = false)
                if (((hh0 != ir.CntHitHeaderCheckbox()) or (hh1 != ir.CntHitHeaderCheckbox())) or (hs0 != ir.CntHitSortCol0())) or (hs0_end != ir.CntHitSortCol0()) then ret 106u64 end
                if ((hs1 != ir.CntHitSortCol1()) or (hs2 != ir.CntHitSortCol2())) or (hs3 != ir.CntHitSortCol3()) then ret 107u64 end

                let (rcb, rcb_i) = ir.HitTestContactsSurface(local_u = 21.5 / 390.0, local_v = 101.5 / 520.0, search_len = 0u32, visible_contacts = 3u32, visible_msgs = 4u32, offline_prompt_active = 0u32, tag_edit_active = false, is_unintroduced_view = false, has_mutual_option = false)
                let (rrow, rrow_i) = ir.HitTestContactsSurface(local_u = 32.5 / 390.0, local_v = 101.5 / 520.0, search_len = 0u32, visible_contacts = 3u32, visible_msgs = 4u32, offline_prompt_active = 0u32, tag_edit_active = false, is_unintroduced_view = false, has_mutual_option = false)
                let (rtag, _) = ir.HitTestContactsSurface(local_u = 210.5 / 390.0, local_v = 94.5 / 520.0, search_len = 0u32, visible_contacts = 3u32, visible_msgs = 4u32, offline_prompt_active = 0u32, tag_edit_active = false, is_unintroduced_view = false, has_mutual_option = false)
                let (rnote, _) = ir.HitTestContactsSurface(local_u = 354.5 / 390.0, local_v = 101.5 / 520.0, search_len = 0u32, visible_contacts = 3u32, visible_msgs = 4u32, offline_prompt_active = 0u32, tag_edit_active = false, is_unintroduced_view = false, has_mutual_option = false)
                if ((rcb != ir.CntHitContactCheckbox()) or (rcb_i != 0u32)) or ((rrow != ir.CntHitContactRow()) or (rrow_i != 0u32)) then ret 108u64 end
                if (rtag != ir.CntHitContactTag0()) or (rnote != ir.CntHitContactNote()) then ret 109u64 end

                // Render Frame 1: ALL CHECKED ([x], 4 messages visible)
                let a11y = ir.MakeAccessibilitySettings(high_contrast = false, reduced_motion = false, text_scale = 1.0)
                let jd = math.JulianDateFromGregorianUtc(year = 2026i64, month = 12, day = 21, hour = 18, minute = 0, second = 0, nanosecond = 0i64)
                let ui = comp.DefaultShellUiRenderState()
                let empty_font = typo.EmptyFontView()
                let fr_all = comp.ComposeAndPresentFrameEx(
                    display_cap = display_cap, scene = scene, a11y = a11y, jd = jd, ui = ui,
                    ram_buf = ram, has_ram_buf = true, cmd_buf = cmd_buf, fb_buf = fb_buf,
                    font_buf = cmd_buf, font = empty_font, use_hvgf_font = false, vp_w = 640, vp_h = 360)
                if (not fr_all.ok) or (fr_all.commands_emitted == 0u32) then ret 110u64 end
                let hash_all = HashFbRegion(fb = fb_buf, stride_px = 640u32, x0 = 400u32, y0 = 40u32, rw = 230u32, rh = 280u32)
                // Explicit SWI causal barrier so Frame 1 framebuffer hash settles strictly before Frame 2 overwrites fb_buf!
                if hash_all == 14695981039346656037u64 then ret 110u64 end

                // 3. Select Bob as compose recipient, then toggle Alice's row checkbox -> indeterminate [-],
                //    Bob remains selected_contact_id, Alice's 2 messages vanish; clicking Alice text selects her WITHOUT re-checking!
                if dca.HandleContactsClick(ram = ram, scene = borrow! scene, comp_id = 4u64, local_u = 80.0 / 390.0, local_v = 135.0 / 520.0, vp_w = 1920, vp_h = 1080, hhmm = 600u32) != 0u64 then ret 111u64 end
                if ram.LoadU32(offset = ir.RamContactsUiOff() + 0u32) != 2u32 then ret 112u64 end
                if dca.HandleContactsClick(ram = ram, scene = borrow! scene, comp_id = 4u64, local_u = 21.0 / 390.0, local_v = 101.0 / 520.0, vp_w = 1920, vp_h = 1080, hhmm = 600u32) != 0u64 then ret 113u64 end
                if ram.LoadU32(offset = ir.RamContactsUiOff() + 0u32) != 2u32 then ret 114u64 end // Checkbox click did NOT alter selected_contact_id!
                let cv1 = ir.BuildContactsViewRows(ram = ram, vis_persona_mask = vis0, filter_contact_id = 0u32)
                if ((cv1.count != 3u32) or (cv1.checked_visible_count != 2u32)) or (cv1.checked_visible_contact_mask != 12u32) then ret 115u64 end
                if ir.ContactsHeaderCheckboxState(visible_count = cv1.count, checked_visible_count = cv1.checked_visible_count) != ir.CheckboxStateIndeterminate() then ret 116u64 end
                let mv1 = ir.BuildVisibleMessagesView(ram = ram, visible_contact_mask = cv1.checked_visible_contact_mask, vis_persona_mask = vis0)
                if (mv1.count != 2u32) or ((mv1.msg_id[0] != 3u32) or (mv1.msg_id[1] != 4u32)) then ret 117u64 end

                // Click Alice's row text outside checkbox -> selects Alice (cid=1) WITHOUT re-checking her!
                if dca.HandleContactsClick(ram = ram, scene = borrow! scene, comp_id = 4u64, local_u = 80.0 / 390.0, local_v = 101.0 / 520.0, vp_w = 1920, vp_h = 1080, hhmm = 600u32) != 0u64 then ret 118u64 end
                if ram.LoadU32(offset = ir.RamContactsUiOff() + 0u32) != 1u32 then ret 119u64 end
                if ram.LoadU32(offset = ir.RamContactsTableOff() + ir.ContactCheckedOff()) != 0u32 then ret 120u64 end

                // Render Frame 2: INDETERMINATE ([-], 2 messages visible)
                let fr_part = comp.ComposeAndPresentFrameEx(
                    display_cap = display_cap, scene = scene, a11y = a11y, jd = jd, ui = ui,
                    ram_buf = ram, has_ram_buf = true, cmd_buf = cmd_buf, fb_buf = fb_buf,
                    font_buf = cmd_buf, font = empty_font, use_hvgf_font = false, vp_w = 640, vp_h = 360)
                if not fr_part.ok then ret 121u64 end
                let hash_part = HashFbRegion(fb = fb_buf, stride_px = 640u32, x0 = 400u32, y0 = 40u32, rw = 230u32, rh = 280u32)
                if hash_part == hash_all then ret 122u64 end

                // 4. Click header checkbox while Indeterminate [-] -> checks ALL visible contacts [x] (4 messages restored!)
                if dca.HandleContactsClick(ram = ram, scene = borrow! scene, comp_id = 4u64, local_u = 21.0 / 390.0, local_v = 71.0 / 520.0, vp_w = 1920, vp_h = 1080, hhmm = 600u32) != 0u64 then ret 123u64 end
                let cv2 = ir.BuildContactsViewRows(ram = ram, vis_persona_mask = vis0, filter_contact_id = 0u32)
                if (cv2.checked_visible_count != 3u32) or (cv2.checked_visible_contact_mask != 14u32) then ret 124u64 end
                let mv2 = ir.BuildVisibleMessagesView(ram = ram, visible_contact_mask = cv2.checked_visible_contact_mask, vis_persona_mask = vis0)
                if mv2.count != 4u32 then ret 125u64 end

                // 5. Click header checkbox while ALL checked [x] -> unchecks ALL visible contacts [ ] (0 messages, "No contacts selected"!)
                if dca.HandleContactsClick(ram = ram, scene = borrow! scene, comp_id = 4u64, local_u = 21.0 / 390.0, local_v = 71.0 / 520.0, vp_w = 1920, vp_h = 1080, hhmm = 600u32) != 0u64 then ret 126u64 end
                let cv3 = ir.BuildContactsViewRows(ram = ram, vis_persona_mask = vis0, filter_contact_id = 0u32)
                if (cv3.checked_visible_count != 0u32) or (cv3.checked_visible_contact_mask != 0u32) then ret 127u64 end
                if ir.ContactsHeaderCheckboxState(visible_count = cv3.count, checked_visible_count = cv3.checked_visible_count) != ir.CheckboxStateUnchecked() then ret 128u64 end
                let mv3 = ir.BuildVisibleMessagesView(ram = ram, visible_contact_mask = cv3.checked_visible_contact_mask, vis_persona_mask = vis0)
                if mv3.count != 0u32 then ret 129u64 end
                // Clicking empty message tree row 0 does NOT alter selected_msg_id!
                let prev_mid = ram.LoadU32(offset = ir.RamContactsUiOff() + 4u32)
                if dca.HandleContactsClick(ram = ram, scene = borrow! scene, comp_id = 4u64, local_u = 150.0 / 390.0, local_v = 254.0 / 520.0, vp_w = 1920, vp_h = 1080, hhmm = 600u32) != 0u64 then ret 130u64 end
                if ram.LoadU32(offset = ir.RamContactsUiOff() + 4u32) != prev_mid then ret 131u64 end

                // Render Frame 3: UNCHECKED ([ ], "No contacts selected") -> distinct pixels from both Frame 1 & Frame 2!
                let fr_none = comp.ComposeAndPresentFrameEx(
                    display_cap = display_cap, scene = scene, a11y = a11y, jd = jd, ui = ui,
                    ram_buf = ram, has_ram_buf = true, cmd_buf = cmd_buf, fb_buf = fb_buf,
                    font_buf = cmd_buf, font = empty_font, use_hvgf_font = false, vp_w = 640, vp_h = 360)
                if not fr_none.ok then ret 132u64 end
                let hash_none = HashFbRegion(fb = fb_buf, stride_px = 640u32, x0 = 400u32, y0 = 40u32, rw = 230u32, rh = 280u32)
                if (hash_none == hash_all) or (hash_none == hash_part) then ret 133u64 end

                // 6. Search-scoped Select All/None: filter to "#dsp" (Bob only), click header checkbox -> checks ONLY Bob!
                if dca.HandleContactsClick(ram = ram, scene = borrow! scene, comp_id = 4u64, local_u = 80.0 / 390.0, local_v = 46.0 / 520.0, vp_w = 1920, vp_h = 1080, hhmm = 600u32) != 0u64 then ret 134u64 end
                if dca.HandleContactsKey(ram = ram, scene = borrow! scene, comp_id = 4u64, key_code = 0u16, codepoint = 35u32, hhmm = 600u32) != 0u64 then ret 135u64 end // '#'
                if dca.HandleContactsKey(ram = ram, scene = borrow! scene, comp_id = 4u64, key_code = 0u16, codepoint = 100u32, hhmm = 600u32) != 0u64 then ret 136u64 end // 'd'
                if dca.HandleContactsKey(ram = ram, scene = borrow! scene, comp_id = 4u64, key_code = 0u16, codepoint = 115u32, hhmm = 600u32) != 0u64 then ret 137u64 end // 's'
                if dca.HandleContactsKey(ram = ram, scene = borrow! scene, comp_id = 4u64, key_code = 0u16, codepoint = 112u32, hhmm = 600u32) != 0u64 then ret 138u64 end // 'p'
                if dca.HandleContactsClick(ram = ram, scene = borrow! scene, comp_id = 4u64, local_u = 21.0 / 390.0, local_v = 71.0 / 520.0, vp_w = 1920, vp_h = 1080, hhmm = 600u32) != 0u64 then ret 139u64 end
                // Clear search -> header is Indeterminate [-] (1/3), ONLY Bob checked, ONLY Bob's message visible!
                if dca.HandleContactsClick(ram = ram, scene = borrow! scene, comp_id = 4u64, local_u = 365.0 / 390.0, local_v = 46.0 / 520.0, vp_w = 1920, vp_h = 1080, hhmm = 600u32) != 0u64 then ret 140u64 end
                let cv_sc = ir.BuildContactsViewRows(ram = ram, vis_persona_mask = vis0, filter_contact_id = 0u32)
                if ((cv_sc.count != 3u32) or (cv_sc.checked_visible_count != 1u32)) or (cv_sc.checked_visible_contact_mask != 4u32) then ret 141u64 end
                let mv_sc = ir.BuildVisibleMessagesView(ram = ram, visible_contact_mask = cv_sc.checked_visible_contact_mask, vis_persona_mask = vis0)
                if (mv_sc.count != 1u32) or (mv_sc.msg_id[0] != 3u32) then ret 142u64 end

                // 7. Zero-match search ("zzz") -> header is Unchecked, clicking header is a safe no-op leaving Bob checked!
                if dca.HandleContactsKey(ram = ram, scene = borrow! scene, comp_id = 4u64, key_code = 0u16, codepoint = 122u32, hhmm = 600u32) != 0u64 then ret 143u64 end
                if dca.HandleContactsKey(ram = ram, scene = borrow! scene, comp_id = 4u64, key_code = 0u16, codepoint = 122u32, hhmm = 600u32) != 0u64 then ret 144u64 end
                let cv_z = ir.BuildContactsViewRows(ram = ram, vis_persona_mask = vis0, filter_contact_id = 0u32)
                if (cv_z.count != 0u32) or (ir.ContactsHeaderCheckboxState(visible_count = cv_z.count, checked_visible_count = cv_z.checked_visible_count) != ir.CheckboxStateUnchecked()) then ret 145u64 end
                if dca.HandleContactsClick(ram = ram, scene = borrow! scene, comp_id = 4u64, local_u = 21.0 / 390.0, local_v = 71.0 / 520.0, vp_w = 1920, vp_h = 1080, hhmm = 600u32) != 0u64 then ret 146u64 end
                if dca.HandleContactsClick(ram = ram, scene = borrow! scene, comp_id = 4u64, local_u = 365.0 / 390.0, local_v = 46.0 / 520.0, vp_w = 1920, vp_h = 1080, hhmm = 600u32) != 0u64 then ret 147u64 end
                if ram.LoadU32(offset = (ir.RamContactsTableOff() + (1u32 * ir.ContactStride())) + ir.ContactCheckedOff()) != 1u32 then ret 148u64 end

                // 8. Pre-filtered single-contact ToggleAll (filter_contact_id = 2) toggles ONLY Bob!
                if dca.ToggleAllVisibleContactsChecked(ram = ram, vis_mask = vis0, filter_contact_id = 2u32) != 0u64 then ret 149u64 end
                if ram.LoadU32(offset = (ir.RamContactsTableOff() + (1u32 * ir.ContactStride())) + ir.ContactCheckedOff()) != 0u32 then ret 150u64 end
                if dca.ToggleAllVisibleContactsChecked(ram = ram, vis_mask = vis0, filter_contact_id = 2u32) != 0u64 then ret 151u64 end
                if ram.LoadU32(offset = (ir.RamContactsTableOff() + (1u32 * ir.ContactStride())) + ir.ContactCheckedOff()) != 1u32 then ret 152u64 end

                // 9. Newly introduced contact (Dana, Auto-Intro atelier.studio) defaults to checked = 1!
                //    Also verify Defect 2 regression: under active search "#dsp", adding non-matching Dana
                //    MUST NOT pollute cached RamContactsUiOff + 120 / + 124 with Dana's bit (cid=4 -> bit 16)!
                if dca.HandleContactsClick(ram = ram, scene = borrow! scene, comp_id = 4u64, local_u = 80.0 / 390.0, local_v = 46.0 / 520.0, vp_w = 1920, vp_h = 1080, hhmm = 600u32) != 0u64 then ret 152u64 end
                if dca.HandleContactsKey(ram = ram, scene = borrow! scene, comp_id = 4u64, key_code = 0u16, codepoint = 35u32, hhmm = 600u32) != 0u64 then ret 152u64 end // '#'
                if dca.HandleContactsKey(ram = ram, scene = borrow! scene, comp_id = 4u64, key_code = 0u16, codepoint = 100u32, hhmm = 600u32) != 0u64 then ret 152u64 end // 'd'
                if dca.HandleContactsKey(ram = ram, scene = borrow! scene, comp_id = 4u64, key_code = 0u16, codepoint = 115u32, hhmm = 600u32) != 0u64 then ret 152u64 end // 's'
                if dca.HandleContactsKey(ram = ram, scene = borrow! scene, comp_id = 4u64, key_code = 0u16, codepoint = 112u32, hhmm = 600u32) != 0u64 then ret 152u64 end // 'p'
                if dca.TryIntroduceDirectoryPersona(ram = ram, scene = borrow! scene, target_comp_id = 4u64, item_idx = 2u32, is_remote = false, item_id = 102u64) != 0u64 then ret 153u64 end
                let dana_slot = dca.FindContactSlotById(ram = ram, contact_id = 4u32)
                if dana_slot >= ir.MaxContacts() then ret 154u64 end
                if ram.LoadU32(offset = (ir.RamContactsTableOff() + (dana_slot * ir.ContactStride())) + ir.ContactCheckedOff()) != 1u32 then ret 155u64 end
                // Cached masks under "#dsp" must contain ONLY Bob (bit 4), NOT Dana (bit 16)!
                if ram.LoadU32(offset = ir.RamContactsUiOff() + 120u32) != 4u32 then ret 162u64 end
                if ram.LoadU32(offset = ir.RamContactsUiOff() + 124u32) != 4u32 then ret 163u64 end
                // Clear search -> cached masks update to include Bob (4) & Dana (16) = 20!
                if dca.HandleContactsClick(ram = ram, scene = borrow! scene, comp_id = 4u64, local_u = 365.0 / 390.0, local_v = 46.0 / 520.0, vp_w = 1920, vp_h = 1080, hhmm = 600u32) != 0u64 then ret 164u64 end
                if ram.LoadU32(offset = ir.RamContactsUiOff() + 120u32) != 20u32 then ret 165u64 end

                // 9b. Defect 3 regression: a child reply belonging to unchecked Alice (cid=1) under checked Bob's root (mid=3)
                //     MUST NOT leak into BuildVisibleMessagesView!
                let leak_moff = ir.RamMessagesOff() + (10u32 * ir.MessageStride())
                var w_leak : u64 = ram.StoreU32(offset = leak_moff + 0u32, value = 1u32)
                w_leak = w_leak.BitOr(other = ram.StoreU32(offset = leak_moff + 4u32, value = 99u32))
                w_leak = w_leak.BitOr(other = ram.StoreU32(offset = leak_moff + 8u32, value = 3u32))  // parent_msg_id = 3 (Bob's checked root)
                w_leak = w_leak.BitOr(other = ram.StoreU32(offset = leak_moff + 12u32, value = 1u32)) // contact_id = 1 (Alice, UNCHECKED!)
                w_leak = w_leak.BitOr(other = ram.StoreU32(offset = leak_moff + 16u32, value = 0u32)) // owner_slot = 0 (visible)
                if w_leak != 0u64 then ret 166u64 end
                let mv_leak = ir.BuildVisibleMessagesView(ram = ram, visible_contact_mask = 4u32, vis_persona_mask = vis0)
                if (mv_leak.count != 1u32) or (mv_leak.msg_id[0] != 3u32) then ret 167u64 end
                if ram.FillZero(offset = leak_moff, length = ir.MessageStride()) != 0u64 then ret 168u64 end

                // 10. Per-Persona isolation: add contact owned by slot 1 (Work), purge slot 0 (Gordon) ->
                //     slot 0 contacts & checked bits strictly wiped; slot 1 contact & checked bit untouched!
                let (wa_p1, cid_p1) = dca.AddContactToTable(ram = ram, owner_slot = 1u32, name_off = comp.CompRamLocalRosterOff() + 136u32, name_len = 6u32, dom_off = comp.CompRamLocalRosterOff() + 168u32, dom_len = 15u32, peer_roster_idx = 0xFFFF_FFFFu32, intro_flags = 1u32, vouch_cid = 0u32)
                if (wa_p1 != 0u64) or (cid_p1 == 0u32) then ret 156u64 end
                let p1_slot = dca.FindContactSlotById(ram = ram, contact_id = cid_p1)
                if p1_slot >= ir.MaxContacts() then ret 157u64 end
                if ram.StoreU32(offset = ir.RamSysUiOff() + 4u32, value = 2u32) != 0u64 then ret 158u64 end
                if dca.PurgePersonaDocsContactsAnnot(ram = ram, scene = borrow! scene, locked_slot = 0u32) != 0u64 then ret 159u64 end
                if ram.LoadU32(offset = ir.RamContactsTableOff() + ir.ContactCheckedOff()) != 0u32 then ret 160u64 end
                if ram.LoadU32(offset = (ir.RamContactsTableOff() + (p1_slot * ir.ContactStride())) + ir.ContactCheckedOff()) != 1u32 then ret 161u64 end

                ret 8140u64
            end

            func Main yields i32 ret 0 end
            """;

        var linked = NativeAppsCatalog.CompileAndLinkWithApps(TestSource, "ux_r8_14_checkbox_test", extraRootTemplates: ["Main", "RunTest"]);
        var container = linked.Container!;
        var cfg = SimulatorConfig.FromProfile(ChipProfileKind.DesktopNative, maxSteps: 60_000_000, enableSpilling: true);
        var sim = new ChipSimulator(container, cfg);
        var bus = new PeripheralBus(sim, enableReplayRecording: false);
        var display = new DisplayEdgeActor(
            bus.Directory.AllocatePeripheralActorId(),
            bus.Buffers,
            sim.ClockActor,
            features: DisplayFeatures.CommandList | DisplayFeatures.DirtyRect | DisplayFeatures.Mailbox | DisplayFeatures.DynamicResize | DisplayFeatures.HotplugConnector);
        var dispDesc = bus.AttachPeripheral(display);
        _ = bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, dispDesc.DeviceId);
        display.SetDynamicViewportSize(640, 360);

        var fbSize = (ulong)display.ActiveMode.StrideBytes * display.ActiveMode.Height;
        Assert.True(bus.Buffers.TryAllocate(0, 65536, CapPermissions.Read | CapPermissions.Write, 32 * 1024 * 1024, out var ramCap, out _));
        Assert.True(bus.Buffers.TryAllocate(0, 131072, CapPermissions.Read | CapPermissions.Write, 32 * 1024 * 1024, out var cmdCap, out _));
        Assert.True(bus.Buffers.TryAllocate(0, fbSize, CapPermissions.Read | CapPermissions.Write, 32 * 1024 * 1024, out var fbCap, out _));

        var tile0 = sim.GetTile(0);
        var args = PackTuple(tile0, [
            sim.CreateBootCapability(0, display.ActorId, CapPermissions.All),
            sim.CreateBufferCapability(0, ramCap.BufferId, ramCap.Generation, CapPermissions.Read | CapPermissions.Write),
            tile0.AllocateImmU32Node(ramCap.BufferId),
            tile0.AllocateImmU32Node(ramCap.Generation),
            sim.CreateBufferCapability(0, cmdCap.BufferId, cmdCap.Generation, CapPermissions.Read | CapPermissions.Write),
            tile0.AllocateImmU32Node(cmdCap.BufferId),
            tile0.AllocateImmU32Node(cmdCap.Generation),
            sim.CreateBufferCapability(0, fbCap.BufferId, fbCap.Generation, CapPermissions.Read | CapPermissions.Write),
            tile0.AllocateImmU32Node(fbCap.BufferId),
            tile0.AllocateImmU32Node(fbCap.Generation),
            tile0.AllocateImmU32Node((uint)fbCap.ByteLength),
        ]);
        tile0.LoadTemplateWithRoots(FindTemplate(container, "RunTest"), [PortValue.FromSlot(args, PortSlot.Principal), PortValue.FromRoot(0)]);
        var res = sim.RunParallel(maxSteps: 60_000_000, epochBatchSize: 128);
        Assert.True(res.ReachedNormalForm, $"R8-14 checkbox unit/render test did not reach normal form (interactions={res.TotalInteractions}).");
        var val = sim.ReadRootValue(0);
        Assert.Equal(SimValueKind.U64, val.Kind);
        Assert.Equal(8140UL, val.AsU64());
    }

    [Fact]
    public void R8_15_InlineMessageViewer_MultiOpen_DerivedSubjects_SlideUpModalCompose_U3_And_H3dcPixels_On_8x8_Chip()
    {
        string TestSource = """
            import std/math as math
            import ux/hw_bridge as hw
            import ux/scene_graph as sg
            import ux/input_router as ir
            import ux/hvgf_typography as typo
            import ux/h3dc_compositor as comp
            import apps/docs_contacts_annotations as dca
            import apps/system_directory as sysdir
            """ + "\n" + TestContactsFixtureVrd + "\n" + """
            func SeedPersona
                ram : hw.UxDmaBuf
                slot : u32
                name_w0 : u64
                name_len : u32
                dom_w0 : u64
                dom_w1 : u64
                dom_len : u32
            yields u64
                let off = comp.CompRamLocalRosterOff() + (slot * comp.CompRosterStride())
                var w : u64 = ram.StoreU32(offset = off + 0u32, value = 1u32)
                w = w.BitOr(other = ram.StoreU32(offset = off + 8u32, value = name_len))
                w = w.BitOr(other = ram.StoreU32(offset = off + 12u32, value = dom_len))
                w = w.BitOr(other = ram.StoreU64(offset = off + 136u32, value = name_w0))
                w = w.BitOr(other = ram.StoreU64(offset = off + 168u32, value = dom_w0))
                w = w.BitOr(other = ram.StoreU64(offset = off + 176u32, value = dom_w1))
                ret w
            end

            func HashFbRegion
                fb : hw.UxDmaBuf
                stride_px : u32
                x0 : u32
                y0 : u32
                rw : u32
                rh : u32
            yields u64
                var h : u64 = 14695981039346656037u64
                var dy : u32 = 0u32
                while dy < rh do
                    let row_off = ((y0 + dy) * stride_px) * 4u32
                    var dx : u32 = 0u32
                    while dx < rw do
                        let px = fb.LoadU32(offset = row_off + ((x0 + dx) * 4u32)).ToU64()
                        h = h.BitXor(other = px).MulWrap(other = 1099511628211u64)
                        dx = dx + 4u32
                    end
                    dy = dy + 4u32
                end
                ret h
            end

            func TypeRepeatedChar
                ram : hw.UxDmaBuf
                scene : borrow! sg.GalleryScene
                ch : u32
                count : u32
            yields u64
                var w : u64 = 0u64
                var i : u32 = 0u32
                while i < count do
                    w = w.BitOr(other = dca.HandleContactsKey(ram = ram, scene = borrow! scene, comp_id = 4u64, key_code = 0u16, codepoint = ch, hhmm = 700u32))
                    if w == 0u64 then i = i + 1u32 else i = i + 1u32 end
                end
                ret w
            end

            func CheckZeroRange
                ram : hw.UxDmaBuf
                off : u32
                len : u32
            yields bool
                var i : u32 = 0u32
                while i < len do
                    if ram.LoadU8(offset = off + i) != 0u8 then
                        ret false
                    end
                    i = i + 1u32
                end
                ret true
            end

            func RunTest
                display_cap : u64
                ram_cap : u64
                ram_id : u32
                ram_gen : u32
                cmd_cap : u64
                cmd_id : u32
                cmd_gen : u32
                fb_cap : u64
                fb_id : u32
                fb_gen : u32
                fb_bytes : u32
                hant_cap : u64
                hant_id : u32
                hant_gen : u32
            yields u64
                let ram = hw.MakeUxDmaBuf(
                    cap_handle = ram_cap, buffer_id = ram_id, generation = ram_gen,
                    byte_length = 65536u32, permissions = 24u16, owner_actor_id = 0u32)
                let cmd_buf = hw.MakeUxDmaBuf(
                    cap_handle = cmd_cap, buffer_id = cmd_id, generation = cmd_gen,
                    byte_length = 262144u32, permissions = 24u16, owner_actor_id = 0u32)
                let fb_buf = hw.MakeUxDmaBuf(
                    cap_handle = fb_cap, buffer_id = fb_id, generation = fb_gen,
                    byte_length = fb_bytes, permissions = 24u16, owner_actor_id = 0u32)
                let hant_buf = hw.MakeUxDmaBuf(
                    cap_handle = hant_cap, buffer_id = hant_id, generation = hant_gen,
                    byte_length = 4096u32, permissions = 24u16, owner_actor_id = 0u32)
                if ram.FillZero(offset = 0u32, length = 40960u32) != 0u64 then ret 100u64 end
                if hant_buf.FillZero(offset = 0u32, length = 4096u32) != 0u64 then ret 100u64 end

                // Seed 2 local personas: Gordon (0, active) & Work (1, unlocked for From: switching inside modal!)
                var w : u64 = ram.StoreU32(offset = 352u32, value = 2u32)
                w = w.BitOr(other = ram.StoreU32(offset = 356u32, value = 0u32))
                w = w.BitOr(other = SeedPersona(ram = ram, slot = 0u32, name_w0 = 0x00006E6F64726F47u64, name_len = 6u32, dom_w0 = 0x702E6E6F64726F67u64, dom_w1 = 0x006C616E6F737265u64, dom_len = 15u32))
                w = w.BitOr(other = SeedPersona(ram = ram, slot = 1u32, name_w0 = 0x000000006B726F57u64, name_len = 4u32, dom_w0 = 0x726F632E6B726F77u64, dom_w1 = 0x0000000000000070u64, dom_len = 9u32))
                if w != 0u64 then ret 101u64 end

                var scene = sg.NewAtelierGalleryScene()
                let _ = sg.SeedInitialAtelierGallery(scene = borrow! scene, gallery_id = 0u32, owner_persona_id = 1u32)
                if sysdir.InitUnlockedAtelierSessionState(ram = ram, scene = borrow! scene, active_slot = 0u32, nic_hw_addr = 0x0248_4A00_0000_0015u64) != 0u64 then ret 102u64 end

                // 0. R8-16 clean boot: 0 demo contacts & 0 demo messages, then populate 3-contact / 4-message test fixture!
                let vis_init = ir.ActiveVisiblePersonaMask(ram = ram)
                let cv_init = ir.BuildContactsViewRows(ram = ram, vis_persona_mask = vis_init, filter_contact_id = 0u32)
                if cv_init.count != 0u32 then ret 102u64 end
                if SeedTestContactsFixture(ram = ram, eff_slot = 0u32) != 0u64 then ret 102u64 end

                // 1. Test fixture: 4 multi-sentence bodies (91, 108, 117, 123 B) with distinct auto-derived subjects!
                //    m0 starts EXPANDED (collapsed=0, h=46), m1/m2/m3 start COLLAPSED (collapsed=1, h=25), count == 4!
                let (_, b0_len) = ir.GetMessageBodySlice(ram = ram, mslot = 0u32)
                let (_, b1_len) = ir.GetMessageBodySlice(ram = ram, mslot = 1u32)
                let (_, b2_len) = ir.GetMessageBodySlice(ram = ram, mslot = 2u32)
                let (_, b3_len) = ir.GetMessageBodySlice(ram = ram, mslot = 3u32)
                if ((b0_len != 91u32) or (b1_len != 108u32)) or ((b2_len != 117u32) or (b3_len != 123u32)) then ret 103u64 end
                let s0_len = ram.LoadU32(offset = (ir.RamMessagesOff() + (0u32 * ir.MessageStride())) + 36u32)
                let s1_len = ram.LoadU32(offset = (ir.RamMessagesOff() + (1u32 * ir.MessageStride())) + 36u32)
                let s2_len = ram.LoadU32(offset = (ir.RamMessagesOff() + (2u32 * ir.MessageStride())) + 36u32)
                let s3_len = ram.LoadU32(offset = (ir.RamMessagesOff() + (3u32 * ir.MessageStride())) + 36u32)
                if ((s0_len != 23u32) or (s1_len != 25u32)) or ((s2_len != 24u32) or (s3_len != 22u32)) then ret 104u64 end
                if ram.LoadU32(offset = (ir.RamMessagesOff() + (0u32 * ir.MessageStride())) + 20u32) != 0u32 then ret 105u64 end
                if ram.LoadU32(offset = (ir.RamMessagesOff() + (1u32 * ir.MessageStride())) + 20u32) != 1u32 then ret 106u64 end
                if ram.LoadU32(offset = (ir.RamMessagesOff() + (2u32 * ir.MessageStride())) + 20u32) != 1u32 then ret 107u64 end
                if ram.LoadU32(offset = (ir.RamMessagesOff() + (3u32 * ir.MessageStride())) + 20u32) != 1u32 then ret 108u64 end

                if ir.ComputeMessageRowHeight(ram = ram, mslot = 0u32, is_child = false) != 46 then ret 109u64 end
                if ir.ComputeMessageRowHeight(ram = ram, mslot = 1u32, is_child = true) != 25 then ret 110u64 end
                if ir.ComputeMessageRowHeight(ram = ram, mslot = 2u32, is_child = false) != 25 then ret 111u64 end
                let vis0 = ir.ActiveVisiblePersonaMask(ram = ram)
                let cv0 = ir.BuildContactsViewRows(ram = ram, vis_persona_mask = vis0, filter_contact_id = 0u32)
                let mv0 = ir.BuildVisibleMessagesView(ram = ram, visible_contact_mask = cv0.checked_visible_contact_mask, vis_persona_mask = vis0)
                if mv0.count != 4u32 then ret 112u64 end

                // 2. Derived subject edge cases: short (<=28 B verbatim), single unbroken >28 B word (hard-cut + "..."), empty (0 B)
                let scratch : u32 = 39936u32
                if ram.StoreU64(offset = scratch, value = 0x206F6C6C6548u64) != 0u64 then ret 113u64 end
                let (c_short, d_short) = ir.ComputeDerivedSubjectLen(ram = ram, body_off = scratch, body_len = 5u32)
                if (c_short != 5u32) or d_short then ret 114u64 end
                var wi : u32 = 0u32
                while wi < 36u32 do
                    if ram.StoreU8(offset = scratch + wi, value = 65u8) != 0u64 then ret 115u64 end
                    wi = wi + 1u32
                end
                let (c_long, d_long) = ir.ComputeDerivedSubjectLen(ram = ram, body_off = scratch, body_len = 36u32)
                if (c_long != 25u32) or (not d_long) then ret 116u64 end
                let (c_empty, d_empty) = ir.ComputeDerivedSubjectLen(ram = ram, body_off = scratch, body_len = 0u32)
                if (c_empty != 0u32) or d_empty then ret 117u64 end
                if ram.FillZero(offset = scratch, length = 64u32) != 0u64 then ret 118u64 end

                // Render Frame 1: initial (m0 expanded, m1/m2/m3 collapsed)
                let a11y = ir.MakeAccessibilitySettings(high_contrast = false, reduced_motion = false, text_scale = 1.0)
                let jd = math.JulianDateFromGregorianUtc(year = 2026i64, month = 12, day = 21, hour = 19, minute = 0, second = 0, nanosecond = 0i64)
                let ui = comp.DefaultShellUiRenderState()
                let empty_font = typo.EmptyFontView()
                let fr1 = comp.ComposeAndPresentFrameEx(
                    display_cap = display_cap, scene = scene, a11y = a11y, jd = jd, ui = ui,
                    ram_buf = ram, has_ram_buf = true, cmd_buf = cmd_buf, fb_buf = fb_buf,
                    font_buf = cmd_buf, font = empty_font, use_hvgf_font = false, vp_w = 640, vp_h = 360)
                if (not fr1.ok) or (fr1.commands_emitted == 0u32) then ret 119u64 end
                let h_init = HashFbRegion(fb = fb_buf, stride_px = 640u32, x0 = 400u32, y0 = 150u32, rw = 230u32, rh = 200u32)
                if h_init == 14695981039346656037u64 then ret 119u64 end

                // 3. Simultaneous multi-open: click child m1 chevron (29.5, 294.0) -> m0 & m1 BOTH expanded!
                //    Then click Bob m2 chevron at dynamic shifted Y (20.0, 353.0) -> m0, m1, m2 ALL 3 expanded simultaneously!
                if dca.HandleContactsClick(ram = ram, scene = borrow! scene, comp_id = 4u64, local_u = 29.5 / 390.0, local_v = 294.0 / 520.0, vp_w = 1920, vp_h = 1080, hhmm = 700u32) != 0u64 then ret 120u64 end
                if ram.LoadU32(offset = (ir.RamMessagesOff() + (1u32 * ir.MessageStride())) + 20u32) != 0u32 then ret 121u64 end
                if ir.ComputeMessageRowHeight(ram = ram, mslot = 1u32, is_child = true) != 57 then ret 122u64 end
                if dca.HandleContactsClick(ram = ram, scene = borrow! scene, comp_id = 4u64, local_u = 20.0 / 390.0, local_v = 353.0 / 520.0, vp_w = 1920, vp_h = 1080, hhmm = 700u32) != 0u64 then ret 123u64 end
                if ram.LoadU32(offset = (ir.RamMessagesOff() + (2u32 * ir.MessageStride())) + 20u32) != 0u32 then ret 124u64 end
                if ir.ComputeMessageRowHeight(ram = ram, mslot = 2u32, is_child = false) != 57 then ret 125u64 end

                // Render Frame 2: m0 + m1 + m2 ALL expanded simultaneously -> distinct framebuffer hash!
                let fr2 = comp.ComposeAndPresentFrameEx(
                    display_cap = display_cap, scene = scene, a11y = a11y, jd = jd, ui = ui,
                    ram_buf = ram, has_ram_buf = true, cmd_buf = cmd_buf, fb_buf = fb_buf,
                    font_buf = cmd_buf, font = empty_font, use_hvgf_font = false, vp_w = 640, vp_h = 360)
                if not fr2.ok then ret 126u64 end
                let h_multi3 = HashFbRegion(fb = fb_buf, stride_px = 640u32, x0 = 400u32, y0 = 150u32, rw = 230u32, rh = 200u32)
                if h_multi3 == h_init then ret 127u64 end

                // Dynamic hit-test parity below expanded m0 (46) + m1 (57): m2 Note glyph at (354.0, 353.0) opens anchor_id == 3!
                if dca.HandleContactsClick(ram = ram, scene = borrow! scene, comp_id = 4u64, local_u = 354.0 / 390.0, local_v = 353.0 / 520.0, vp_w = 1920, vp_h = 1080, hhmm = 700u32) != 0u64 then ret 128u64 end
                if (scene.annot_sheet_id == 0u64) or (scene.annot_anchor_id != 3u64) then ret 129u64 end
                scene.CloseAllTransientSheets()

                // Also expand m3 at dynamic shifted Y (240+46+57+57 = 400 -> click 20.0, 410.0) -> ALL 4 expanded simultaneously!
                if dca.HandleContactsClick(ram = ram, scene = borrow! scene, comp_id = 4u64, local_u = 20.0 / 390.0, local_v = 410.0 / 520.0, vp_w = 1920, vp_h = 1080, hhmm = 700u32) != 0u64 then ret 130u64 end
                if ram.LoadU32(offset = (ir.RamMessagesOff() + (3u32 * ir.MessageStride())) + 20u32) != 0u32 then ret 131u64 end

                // Bottom clip check when offline_prompt_active == 1 (tree_bottom == 364): m2 (343+57=400 > 364) MUST NOT hit!
                let (h_clip, _) = ir.HitTestContactsSurfaceV2(
                    ram = ram, local_u = 20.0 / 390.0, local_v = 353.0 / 520.0,
                    search_len = 0u32, visible_contacts = 3u32, mview = mv0,
                    offline_prompt_active = 1u32, tag_edit_active = false,
                    is_unintroduced_view = false, has_mutual_option = false,
                    compose_modal_open = 0u32, compose_modal_slide_step = 0u32)
                if h_clip != ir.CntHitNone() then ret 132u64 end

                // 4. Root collapse (m0) hides child m1 while preserving m2/m3 expanded & m1's remembered open state!
                if dca.HandleContactsClick(ram = ram, scene = borrow! scene, comp_id = 4u64, local_u = 20.0 / 390.0, local_v = 250.0 / 520.0, vp_w = 1920, vp_h = 1080, hhmm = 700u32) != 0u64 then ret 133u64 end
                let mv_col = ir.BuildVisibleMessagesView(ram = ram, visible_contact_mask = cv0.checked_visible_contact_mask, vis_persona_mask = vis0)
                if mv_col.count != 3u32 then ret 134u64 end
                if ram.LoadU32(offset = (ir.RamMessagesOff() + (1u32 * ir.MessageStride())) + 20u32) != 0u32 then ret 135u64 end
                if ram.LoadU32(offset = (ir.RamMessagesOff() + (2u32 * ir.MessageStride())) + 20u32) != 0u32 then ret 136u64 end
                // Re-expand m0 -> m1 returns ALREADY expanded!
                if dca.HandleContactsClick(ram = ram, scene = borrow! scene, comp_id = 4u64, local_u = 20.0 / 390.0, local_v = 250.0 / 520.0, vp_w = 1920, vp_h = 1080, hhmm = 700u32) != 0u64 then ret 137u64 end
                let mv_re = ir.BuildVisibleMessagesView(ram = ram, visible_contact_mask = cv0.checked_visible_contact_mask, vis_persona_mask = vis0)
                if (mv_re.count != 4u32) or (ram.LoadU32(offset = (ir.RamMessagesOff() + (1u32 * ir.MessageStride())) + 20u32) != 0u32) then ret 138u64 end

                // 5. Slide-up modal compose overlay + U3 mid-slide lock + zero bleed-through + 255 B cap + wipe!
                // Unlock slot 1 (Work) so modal [From:] cycling works cleanly too
                if ram.StoreU32(offset = ir.RamSysUiOff() + 4u32, value = 3u32) != 0u64 then ret 139u64 end
                if ram.StoreU32(offset = ir.RamSysUiOff() + 8u32, value = 2u32) != 0u64 then ret 139u64 end

                // Click resting compose input (200, 490) -> opens at slide_step == 1 (mid-slide U3 lock!)
                if dca.HandleContactsClick(ram = ram, scene = borrow! scene, comp_id = 4u64, local_u = 200.0 / 390.0, local_v = 490.0 / 520.0, vp_w = 1920, vp_h = 1080, hhmm = 700u32) != 0u64 then ret 140u64 end
                if (ram.LoadU32(offset = ir.RamContactsComposeUiOff() + 0u32) != 1u32) or (ram.LoadU32(offset = ir.RamContactsComposeUiOff() + 4u32) != 1u32) then ret 141u64 end

                // Render mid-slide step 1 frame
                let fr_s1 = comp.ComposeAndPresentFrameEx(
                    display_cap = display_cap, scene = scene, a11y = a11y, jd = jd, ui = ui,
                    ram_buf = ram, has_ram_buf = true, cmd_buf = cmd_buf, fb_buf = fb_buf,
                    font_buf = cmd_buf, font = empty_font, use_hvgf_font = false, vp_w = 640, vp_h = 360)
                if not fr_s1.ok then ret 142u64 end
                let h_s1 = HashFbRegion(fb = fb_buf, stride_px = 640u32, x0 = 400u32, y0 = 100u32, rw = 230u32, rh = 250u32)
                if h_s1 == 14695981039346656037u64 then ret 142u64 end

                // U3 mid-slide rejections (step 1): Cancel, Send, From:, AND Alice checkbox ALL rejected!
                if dca.HandleContactsClick(ram = ram, scene = borrow! scene, comp_id = 4u64, local_u = 278.0 / 390.0, local_v = 488.0 / 520.0, vp_w = 1920, vp_h = 1080, hhmm = 700u32) != 0u64 then ret 143u64 end
                if dca.HandleContactsClick(ram = ram, scene = borrow! scene, comp_id = 4u64, local_u = 350.0 / 390.0, local_v = 488.0 / 520.0, vp_w = 1920, vp_h = 1080, hhmm = 700u32) != 0u64 then ret 144u64 end
                if dca.HandleContactsClick(ram = ram, scene = borrow! scene, comp_id = 4u64, local_u = 308.0 / 390.0, local_v = 257.0 / 520.0, vp_w = 1920, vp_h = 1080, hhmm = 700u32) != 0u64 then ret 145u64 end
                if dca.HandleContactsClick(ram = ram, scene = borrow! scene, comp_id = 4u64, local_u = 21.0 / 390.0, local_v = 101.0 / 520.0, vp_w = 1920, vp_h = 1080, hhmm = 700u32) != 0u64 then ret 146u64 end
                if ram.LoadU32(offset = ir.RamContactsComposeUiOff() + 8u32) != 4u32 then ret 147u64 end
                if ram.LoadU32(offset = ir.RamContactsComposeUiOff() + 0u32) != 1u32 then ret 148u64 end
                if ram.LoadU32(offset = ir.RamContactsUiOff() + 24u32) != 0u32 then ret 149u64 end
                if ram.LoadU32(offset = ir.RamContactsTableOff() + ir.ContactCheckedOff()) != 1u32 then ret 150u64 end

                // Defect 1 U3 negative controls (mid-slide step 1): printable typing, Backspace, and Enter MUST all be rejected
                // (incrementing U3 rejection counter, leaving draft len == 0, slide_step == 1, and sending 0 messages),
                // while Esc mid-slide STILL cleanly closes the modal!
                if dca.HandleContactsKey(ram = ram, scene = borrow! scene, comp_id = 4u64, key_code = 0u16, codepoint = 65u32, hhmm = 700u32) != 0u64 then ret 201u64 end
                if dca.HandleContactsKey(ram = ram, scene = borrow! scene, comp_id = 4u64, key_code = ir.KeyBackspace(), codepoint = 0u32, hhmm = 700u32) != 0u64 then ret 202u64 end
                if dca.HandleContactsKey(ram = ram, scene = borrow! scene, comp_id = 4u64, key_code = ir.KeyEnter(), codepoint = 0u32, hhmm = 700u32) != 0u64 then ret 203u64 end
                if ram.LoadU32(offset = ir.RamContactsComposeUiOff() + 8u32) != 7u32 then ret 204u64 end
                if ram.LoadU32(offset = ir.RamContactsComposeUiOff() + 4u32) != 1u32 then ret 205u64 end
                if ram.LoadU32(offset = ir.RamContactsUiOff() + 28u32) != 0u32 then ret 206u64 end
                if not CheckZeroRange(ram = ram, off = ir.RamContactsComposeModalOff(), len = 256u32) then ret 207u64 end
                if dca.HandleContactsKey(ram = ram, scene = borrow! scene, comp_id = 4u64, key_code = ir.KeyEscape(), codepoint = 0u32, hhmm = 700u32) != 0u64 then ret 208u64 end
                if ram.LoadU32(offset = ir.RamContactsComposeUiOff() + 0u32) != 0u32 then ret 209u64 end
                // Re-open at step 1 to continue step 2 -> 3 checks
                if dca.HandleContactsClick(ram = ram, scene = borrow! scene, comp_id = 4u64, local_u = 200.0 / 390.0, local_v = 490.0 / 520.0, vp_w = 1920, vp_h = 1080, hhmm = 700u32) != 0u64 then ret 210u64 end

                // Advance to step 2 -> distinct frame & U3 STILL blocks both pointer AND keyboard!
                if ram.StoreU32(offset = ir.RamContactsComposeUiOff() + 4u32, value = 2u32) != 0u64 then ret 151u64 end
                let fr_s2 = comp.ComposeAndPresentFrameEx(
                    display_cap = display_cap, scene = scene, a11y = a11y, jd = jd, ui = ui,
                    ram_buf = ram, has_ram_buf = true, cmd_buf = cmd_buf, fb_buf = fb_buf,
                    font_buf = cmd_buf, font = empty_font, use_hvgf_font = false, vp_w = 640, vp_h = 360)
                if not fr_s2.ok then ret 152u64 end
                let h_s2 = HashFbRegion(fb = fb_buf, stride_px = 640u32, x0 = 400u32, y0 = 100u32, rw = 230u32, rh = 250u32)
                if h_s2 == h_s1 then ret 153u64 end
                if dca.HandleContactsClick(ram = ram, scene = borrow! scene, comp_id = 4u64, local_u = 278.0 / 390.0, local_v = 488.0 / 520.0, vp_w = 1920, vp_h = 1080, hhmm = 700u32) != 0u64 then ret 154u64 end
                if dca.HandleContactsKey(ram = ram, scene = borrow! scene, comp_id = 4u64, key_code = 0u16, codepoint = 66u32, hhmm = 700u32) != 0u64 then ret 211u64 end
                if ram.LoadU32(offset = ir.RamContactsComposeUiOff() + 8u32) != 9u32 then ret 155u64 end
                if (ram.LoadU32(offset = ir.RamContactsComposeUiOff() + 4u32) != 2u32) or (ram.LoadU32(offset = ir.RamContactsUiOff() + 28u32) != 0u32) then ret 212u64 end

                // Settle to step 3 -> distinct frame & modal actions active!
                if ram.StoreU32(offset = ir.RamContactsComposeUiOff() + 4u32, value = 3u32) != 0u64 then ret 156u64 end
                let fr_s3 = comp.ComposeAndPresentFrameEx(
                    display_cap = display_cap, scene = scene, a11y = a11y, jd = jd, ui = ui,
                    ram_buf = ram, has_ram_buf = true, cmd_buf = cmd_buf, fb_buf = fb_buf,
                    font_buf = cmd_buf, font = empty_font, use_hvgf_font = false, vp_w = 640, vp_h = 360)
                if not fr_s3.ok then ret 157u64 end
                let h_s3 = HashFbRegion(fb = fb_buf, stride_px = 640u32, x0 = 400u32, y0 = 100u32, rw = 230u32, rh = 250u32)
                if (h_s3 == h_s2) or (h_s3 == h_s1) then ret 158u64 end

                // Zero bleed-through over hidden message rows behind settled modal: clicking (150, 353) keeps selected_msg_id unchanged!
                let prev_sel = ram.LoadU32(offset = ir.RamContactsUiOff() + 4u32)
                if dca.HandleContactsClick(ram = ram, scene = borrow! scene, comp_id = 4u64, local_u = 150.0 / 390.0, local_v = 353.0 / 520.0, vp_w = 1920, vp_h = 1080, hhmm = 700u32) != 0u64 then ret 159u64 end
                if ram.LoadU32(offset = ir.RamContactsUiOff() + 4u32) != prev_sel then ret 160u64 end

                // Cycle [From:] pill inside settled modal (0 -> 1 -> 0)
                if dca.HandleContactsClick(ram = ram, scene = borrow! scene, comp_id = 4u64, local_u = 308.0 / 390.0, local_v = 257.0 / 520.0, vp_w = 1920, vp_h = 1080, hhmm = 700u32) != 0u64 then ret 161u64 end
                if ram.LoadU32(offset = ir.RamContactsUiOff() + 24u32) != 1u32 then ret 162u64 end
                if dca.HandleContactsClick(ram = ram, scene = borrow! scene, comp_id = 4u64, local_u = 308.0 / 390.0, local_v = 257.0 / 520.0, vp_w = 1920, vp_h = 1080, hhmm = 700u32) != 0u64 then ret 163u64 end
                if ram.LoadU32(offset = ir.RamContactsUiOff() + 24u32) != 0u32 then ret 164u64 end

                // Type >255 chars -> verify hard cap at 255 B + Backspace -> 254 -> send long 140-char message!
                if TypeRepeatedChar(ram = ram, scene = borrow! scene, ch = 88u32, count = 260u32) != 0u64 then ret 165u64 end
                if ram.LoadU32(offset = ir.RamContactsUiOff() + 28u32) != 255u32 then ret 166u64 end
                if dca.HandleContactsKey(ram = ram, scene = borrow! scene, comp_id = 4u64, key_code = ir.KeyBackspace(), codepoint = 0u32, hhmm = 700u32) != 0u64 then ret 167u64 end
                if ram.LoadU32(offset = ir.RamContactsUiOff() + 28u32) != 254u32 then ret 168u64 end

                // Click [Cancel] -> closes modal & wipes ALL 256 B of RamContactsComposeModalOff + 96 B of RamContactsComposeOff!
                if dca.HandleContactsClick(ram = ram, scene = borrow! scene, comp_id = 4u64, local_u = 278.0 / 390.0, local_v = 488.0 / 520.0, vp_w = 1920, vp_h = 1080, hhmm = 700u32) != 0u64 then ret 169u64 end
                if (ram.LoadU32(offset = ir.RamContactsComposeUiOff() + 0u32) != 0u32) or (ram.LoadU32(offset = ir.RamContactsUiOff() + 28u32) != 0u32) then ret 170u64 end
                if (not CheckZeroRange(ram = ram, off = ir.RamContactsComposeModalOff(), len = 256u32)) or (not CheckZeroRange(ram = ram, off = ir.RamContactsComposeOff(), len = 96u32)) then ret 171u64 end

                // Re-open -> settle -> type draft -> click scrim over Alice checkbox (21, 101) -> wipes draft, closes, Alice STILL checked!
                if dca.HandleContactsClick(ram = ram, scene = borrow! scene, comp_id = 4u64, local_u = 200.0 / 390.0, local_v = 490.0 / 520.0, vp_w = 1920, vp_h = 1080, hhmm = 700u32) != 0u64 then ret 172u64 end
                if ram.StoreU32(offset = ir.RamContactsComposeUiOff() + 4u32, value = 3u32) != 0u64 then ret 172u64 end
                if TypeRepeatedChar(ram = ram, scene = borrow! scene, ch = 89u32, count = 10u32) != 0u64 then ret 173u64 end
                if dca.HandleContactsClick(ram = ram, scene = borrow! scene, comp_id = 4u64, local_u = 21.0 / 390.0, local_v = 101.0 / 520.0, vp_w = 1920, vp_h = 1080, hhmm = 700u32) != 0u64 then ret 174u64 end
                if ram.LoadU32(offset = ir.RamContactsComposeUiOff() + 0u32) != 0u32 then ret 175u64 end
                if not CheckZeroRange(ram = ram, off = ir.RamContactsComposeModalOff(), len = 256u32) then ret 176u64 end
                if ram.LoadU32(offset = ir.RamContactsTableOff() + ir.ContactCheckedOff()) != 1u32 then ret 177u64 end

                // Re-open -> settle -> type draft -> press Esc -> closes & wipes!
                if dca.HandleContactsClick(ram = ram, scene = borrow! scene, comp_id = 4u64, local_u = 200.0 / 390.0, local_v = 490.0 / 520.0, vp_w = 1920, vp_h = 1080, hhmm = 700u32) != 0u64 then ret 178u64 end
                if ram.StoreU32(offset = ir.RamContactsComposeUiOff() + 4u32, value = 3u32) != 0u64 then ret 178u64 end
                if TypeRepeatedChar(ram = ram, scene = borrow! scene, ch = 90u32, count = 8u32) != 0u64 then ret 179u64 end
                if dca.HandleContactsKey(ram = ram, scene = borrow! scene, comp_id = 4u64, key_code = ir.KeyEscape(), codepoint = 0u32, hhmm = 700u32) != 0u64 then ret 180u64 end
                if ram.LoadU32(offset = ir.RamContactsComposeUiOff() + 0u32) != 0u32 then ret 181u64 end
                if not CheckZeroRange(ram = ram, off = ir.RamContactsComposeModalOff(), len = 256u32) then ret 182u64 end

                // Re-open -> settle -> type a real 110-char multi-word message -> click [Send] -> verify full body, derived subject, zeroized draft, HANT round-trip!
                if dca.HandleContactsClick(ram = ram, scene = borrow! scene, comp_id = 4u64, local_u = 200.0 / 390.0, local_v = 490.0 / 520.0, vp_w = 1920, vp_h = 1080, hhmm = 700u32) != 0u64 then ret 183u64 end
                if ram.StoreU32(offset = ir.RamContactsComposeUiOff() + 4u32, value = 3u32) != 0u64 then ret 183u64 end
                if TypeRepeatedChar(ram = ram, scene = borrow! scene, ch = 65u32, count = 6u32) != 0u64 then ret 184u64 end
                if TypeRepeatedChar(ram = ram, scene = borrow! scene, ch = 32u32, count = 1u32) != 0u64 then ret 184u64 end
                if TypeRepeatedChar(ram = ram, scene = borrow! scene, ch = 66u32, count = 6u32) != 0u64 then ret 184u64 end
                if TypeRepeatedChar(ram = ram, scene = borrow! scene, ch = 32u32, count = 1u32) != 0u64 then ret 184u64 end
                if TypeRepeatedChar(ram = ram, scene = borrow! scene, ch = 67u32, count = 96u32) != 0u64 then ret 184u64 end
                if ram.LoadU32(offset = ir.RamContactsUiOff() + 28u32) != 110u32 then ret 185u64 end
                if dca.HandleContactsClick(ram = ram, scene = borrow! scene, comp_id = 4u64, local_u = 350.0 / 390.0, local_v = 488.0 / 520.0, vp_w = 1920, vp_h = 1080, hhmm = 700u32) != 0u64 then ret 186u64 end
                if ram.LoadU32(offset = ir.RamContactsComposeUiOff() + 0u32) != 0u32 then ret 187u64 end
                if not CheckZeroRange(ram = ram, off = ir.RamContactsComposeModalOff(), len = 256u32) then ret 188u64 end
                let (_, b4_len) = ir.GetMessageBodySlice(ram = ram, mslot = 4u32)
                let s4_len = ram.LoadU32(offset = (ir.RamMessagesOff() + (4u32 * ir.MessageStride())) + 36u32)
                if (b4_len != 110u32) or (s4_len != 16u32) then ret 189u64 end // "AAAAAA BBBBBB..." = 13 + 3 = 16!
                if ram.LoadU32(offset = (ir.RamMessagesOff() + (4u32 * ir.MessageStride())) + 20u32) != 1u32 then ret 190u64 end

                // 6. HANT serialize + deserialize preserves 110-byte full body & re-derives exact 16-byte subject!
                let (ser_w, pt_len) = dca.SerializePersonaHantPlaintext(ram = ram, owner_slot = 0u32, dst_buf = hant_buf, dst_off = 0u32, max_len = 3900u32)
                if (ser_w != 0u64) or (pt_len < 64u32) then ret 191u64 end
                if dca.DeserializePersonaHantPlaintext(ram = ram, owner_slot = 0u32, src_buf = hant_buf, src_off = 0u32, pt_len = pt_len) != 0u64 then ret 192u64 end
                let (_, b4_after) = ir.GetMessageBodySlice(ram = ram, mslot = 4u32)
                let s4_after = ram.LoadU32(offset = (ir.RamMessagesOff() + (4u32 * ir.MessageStride())) + 36u32)
                if (b4_after != 110u32) or (s4_after != 16u32) then ret 193u64 end

                // 6b. Defect 2 regression: OpenOfflinePassphrasePrompt with compose modal open sets ContactsFocusOfflinePass cleanly (no DMA focus race!)
                if dca.OpenContactsComposeModal(ram = ram, comp_id = 4u64) != 0u64 then ret 220u64 end
                if dca.OpenOfflinePassphrasePrompt(ram = ram, scene = borrow! scene, prompt_mode = 1u32, target_comp_id = 4u64, preserve_focus = false) != 0u64 then ret 221u64 end
                if ram.LoadU32(offset = ir.RamContactsComposeUiOff() + 0u32) != 0u32 then ret 222u64 end
                if ram.LoadU32(offset = ir.RamContactsUiOff() + 20u32) != ir.ContactsFocusOfflinePass() then ret 223u64 end
                if dca.CancelOfflinePassphrasePrompt(ram = ram) != 0u64 then ret 224u64 end

                // 6c. Defect 4a regression: Modal opened on comp_id=5 does NOT render on comp_id=4 (nor leak draft into comp_id=4 resting bar!),
                //     and opening modal on comp_id=6 wipes comp_id=5's draft cleanly!
                let fr_base4 = comp.ComposeAndPresentFrameEx(
                    display_cap = display_cap, scene = scene, a11y = a11y, jd = jd, ui = ui,
                    ram_buf = ram, has_ram_buf = true, cmd_buf = cmd_buf, fb_buf = fb_buf,
                    font_buf = cmd_buf, font = empty_font, use_hvgf_font = false, vp_w = 640, vp_h = 360)
                if not fr_base4.ok then ret 225u64 end
                let h_base4 = HashFbRegion(fb = fb_buf, stride_px = 640u32, x0 = 400u32, y0 = 100u32, rw = 230u32, rh = 250u32)
                if h_base4 == 14695981039346656037u64 then ret 225u64 end // SWI barrier: settle h_base4 before fr_other5 overwrites fb_buf!
                if dca.OpenContactsComposeModal(ram = ram, comp_id = 5u64) != 0u64 then ret 226u64 end
                if ram.StoreU32(offset = ir.RamContactsComposeUiOff() + 4u32, value = 3u32) != 0u64 then ret 227u64 end
                if TypeRepeatedChar(ram = ram, scene = borrow! scene, ch = 81u32, count = 12u32) != 0u64 then ret 228u64 end
                let fr_other5 = comp.ComposeAndPresentFrameEx(
                    display_cap = display_cap, scene = scene, a11y = a11y, jd = jd, ui = ui,
                    ram_buf = ram, has_ram_buf = true, cmd_buf = cmd_buf, fb_buf = fb_buf,
                    font_buf = cmd_buf, font = empty_font, use_hvgf_font = false, vp_w = 640, vp_h = 360)
                if not fr_other5.ok then ret 229u64 end
                let h_other5 = HashFbRegion(fb = fb_buf, stride_px = 640u32, x0 = 400u32, y0 = 100u32, rw = 230u32, rh = 250u32)
                if h_other5 != h_base4 then ret 230u64 end
                // Opening on comp_id=6 wipes comp_id=5's draft cleanly!
                if dca.OpenContactsComposeModal(ram = ram, comp_id = 6u64) != 0u64 then ret 231u64 end
                if (ram.LoadU32(offset = ir.RamContactsComposeUiOff() + 16u32) != 6u32) or (ram.LoadU32(offset = ir.RamContactsUiOff() + 28u32) != 0u32) then ret 232u64 end
                if not CheckZeroRange(ram = ram, off = ir.RamContactsComposeModalOff(), len = 256u32) then ret 233u64 end
                if dca.CloseContactsComposeModal(ram = ram) != 0u64 then ret 234u64 end

                // 6d. Defect 4b regression: Hidden [OFF] Persona contact is NEVER leaked in modal `To:` label!
                let (w_p1c, cid_p1) = dca.AddContactToTable(
                    ram = ram, owner_slot = 1u32,
                    name_off = comp.CompRamLocalRosterOff() + (1u32 * comp.CompRosterStride()) + 136u32, name_len = 4u32,
                    dom_off = comp.CompRamLocalRosterOff() + (1u32 * comp.CompRosterStride()) + 168u32, dom_len = 9u32,
                    peer_roster_idx = 0xFFFF_FFFFu32, intro_flags = 1u32, vouch_cid = 0u32)
                if (w_p1c != 0u64) or (cid_p1 == 0u32) then ret 235u64 end
                // Hide Persona 1 ([OFF]) while sel_cid == cid_p1 -> open modal on comp_id=4 -> To: MUST match fallback Alice (cid=1), NOT hidden Work!
                if ram.StoreU32(offset = (ir.RamSysUiOff() + 128u32) + 4u32, value = 0u32) != 0u64 then ret 236u64 end
                if dca.OpenContactsComposeModal(ram = ram, comp_id = 4u64) != 0u64 then ret 237u64 end
                if ram.StoreU32(offset = ir.RamContactsComposeUiOff() + 4u32, value = 3u32) != 0u64 then ret 238u64 end
                if ram.StoreU32(offset = ir.RamContactsUiOff() + 0u32, value = cid_p1) != 0u64 then ret 239u64 end
                let fr_hid_to = comp.ComposeAndPresentFrameEx(
                    display_cap = display_cap, scene = scene, a11y = a11y, jd = jd, ui = ui,
                    ram_buf = ram, has_ram_buf = true, cmd_buf = cmd_buf, fb_buf = fb_buf,
                    font_buf = cmd_buf, font = empty_font, use_hvgf_font = false, vp_w = 640, vp_h = 360)
                if not fr_hid_to.ok then ret 240u64 end
                let h_hid_to = HashFbRegion(fb = fb_buf, stride_px = 640u32, x0 = 400u32, y0 = 150u32, rw = 230u32, rh = 180u32)
                if h_hid_to == 14695981039346656037u64 then ret 240u64 end // SWI barrier: settle h_hid_to before fr_vis_to overwrites fb_buf!
                if ram.StoreU32(offset = ir.RamContactsUiOff() + 0u32, value = 1u32) != 0u64 then ret 241u64 end
                let fr_vis_to = comp.ComposeAndPresentFrameEx(
                    display_cap = display_cap, scene = scene, a11y = a11y, jd = jd, ui = ui,
                    ram_buf = ram, has_ram_buf = true, cmd_buf = cmd_buf, fb_buf = fb_buf,
                    font_buf = cmd_buf, font = empty_font, use_hvgf_font = false, vp_w = 640, vp_h = 360)
                if not fr_vis_to.ok then ret 242u64 end
                let h_vis_to = HashFbRegion(fb = fb_buf, stride_px = 640u32, x0 = 400u32, y0 = 150u32, rw = 230u32, rh = 180u32)
                if h_hid_to != h_vis_to then ret 243u64 end
                // Positive falsifiability control: selecting visible Bob (cid=2) changes the To: label pixels!
                if ram.StoreU32(offset = ir.RamContactsUiOff() + 0u32, value = 2u32) != 0u64 then ret 243u64 end
                let fr_bob_to = comp.ComposeAndPresentFrameEx(
                    display_cap = display_cap, scene = scene, a11y = a11y, jd = jd, ui = ui,
                    ram_buf = ram, has_ram_buf = true, cmd_buf = cmd_buf, fb_buf = fb_buf,
                    font_buf = cmd_buf, font = empty_font, use_hvgf_font = false, vp_w = 640, vp_h = 360)
                if not fr_bob_to.ok then ret 243u64 end
                let h_bob_to = HashFbRegion(fb = fb_buf, stride_px = 640u32, x0 = 400u32, y0 = 150u32, rw = 230u32, rh = 180u32)
                if h_bob_to == h_hid_to then ret 243u64 end
                if dca.CloseContactsComposeModal(ram = ram) != 0u64 then ret 244u64 end

                // 6e. Defect 4c regression: Toggling Persona 1 [OFF] via SysHitPersonaToggle closes & zeroizes open compose modal!
                if ram.StoreU32(offset = (ir.RamSysUiOff() + 128u32) + 4u32, value = 1u32) != 0u64 then ret 245u64 end
                if dca.OpenContactsComposeModal(ram = ram, comp_id = 4u64) != 0u64 then ret 246u64 end
                if ram.StoreU32(offset = ir.RamContactsComposeUiOff() + 4u32, value = 3u32) != 0u64 then ret 247u64 end
                if ram.StoreU32(offset = ir.RamContactsUiOff() + 24u32, value = 1u32) != 0u64 then ret 248u64 end
                if TypeRepeatedChar(ram = ram, scene = borrow! scene, ch = 84u32, count = 9u32) != 0u64 then ret 249u64 end
                let (wt_off, _) = sysdir.HandleSystemSurfaceClick(ram = ram, scene = borrow! scene, local_u = 295.0 / 390.0, local_v = 110.0 / 244.0)
                if wt_off != 0u64 then ret 250u64 end
                if (ram.LoadU32(offset = ir.RamContactsComposeUiOff() + 0u32) != 0u32) or (ram.LoadU32(offset = ir.RamContactsUiOff() + 28u32) != 0u32) then ret 251u64 end
                if not CheckZeroRange(ram = ram, off = ir.RamContactsComposeModalOff(), len = 256u32) then ret 252u64 end

                // 6f. Defect 4d regression: Partial-locking a DIFFERENT Persona (slot 1 while compose_from_slot == 0)
                //     unconditionally closes & zeroizes the compose modal so draft cannot silently redirect!
                if ram.StoreU32(offset = ir.RamContactsUiOff() + 24u32, value = 0u32) != 0u64 then ret 253u64 end
                if dca.OpenContactsComposeModal(ram = ram, comp_id = 4u64) != 0u64 then ret 254u64 end
                if ram.StoreU32(offset = ir.RamContactsComposeUiOff() + 4u32, value = 3u32) != 0u64 then ret 255u64 end
                if TypeRepeatedChar(ram = ram, scene = borrow! scene, ch = 80u32, count = 7u32) != 0u64 then ret 256u64 end
                if dca.PurgePersonaDocsContactsAnnot(ram = ram, scene = borrow! scene, locked_slot = 1u32) != 0u64 then ret 257u64 end
                if (ram.LoadU32(offset = ir.RamContactsComposeUiOff() + 0u32) != 0u32) or (ram.LoadU32(offset = ir.RamContactsUiOff() + 28u32) != 0u32) then ret 258u64 end
                if not CheckZeroRange(ram = ram, off = ir.RamContactsComposeModalOff(), len = 256u32) then ret 259u64 end

                // 7. PurgePersonaDocsContactsAnnot wipes ALL RamMessageBodiesOff slots for locked_slot 0!
                if dca.PurgePersonaDocsContactsAnnot(ram = ram, scene = borrow! scene, locked_slot = 0u32) != 0u64 then ret 194u64 end
                if not CheckZeroRange(ram = ram, off = ir.RamMessageBodiesOff(), len = 5u32 * ir.MessageBodyStride()) then ret 195u64 end

                ret 8150u64
            end

            func Main yields i32 ret 0 end
            """;

        var linked = NativeAppsCatalog.CompileAndLinkWithApps(TestSource, "ux_r8_15_msgviewer_test", extraRootTemplates: ["Main", "RunTest"]);
        var container = linked.Container!;
        var cfg = SimulatorConfig.FromProfile(ChipProfileKind.DesktopNative, maxSteps: 90_000_000, enableSpilling: true);
        var sim = new ChipSimulator(container, cfg);
        var bus = new PeripheralBus(sim, enableReplayRecording: false);
        var display = new DisplayEdgeActor(
            bus.Directory.AllocatePeripheralActorId(),
            bus.Buffers,
            sim.ClockActor,
            features: DisplayFeatures.CommandList | DisplayFeatures.DirtyRect | DisplayFeatures.Mailbox | DisplayFeatures.DynamicResize | DisplayFeatures.HotplugConnector);
        var dispDesc = bus.AttachPeripheral(display);
        _ = bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, dispDesc.DeviceId);
        display.SetDynamicViewportSize(640, 360);

        var fbSize = (ulong)display.ActiveMode.StrideBytes * display.ActiveMode.Height;
        Assert.True(bus.Buffers.TryAllocate(0, 65536, CapPermissions.Read | CapPermissions.Write, 32 * 1024 * 1024, out var ramCap, out _));
        Assert.True(bus.Buffers.TryAllocate(0, 262144, CapPermissions.Read | CapPermissions.Write, 32 * 1024 * 1024, out var cmdCap, out _));
        Assert.True(bus.Buffers.TryAllocate(0, fbSize, CapPermissions.Read | CapPermissions.Write, 32 * 1024 * 1024, out var fbCap, out _));
        Assert.True(bus.Buffers.TryAllocate(0, 4096, CapPermissions.Read | CapPermissions.Write, 32 * 1024 * 1024, out var hantCap, out _));

        var tile0 = sim.GetTile(0);
        var args = PackTuple(tile0, [
            sim.CreateBootCapability(0, display.ActorId, CapPermissions.All),
            sim.CreateBufferCapability(0, ramCap.BufferId, ramCap.Generation, CapPermissions.Read | CapPermissions.Write),
            tile0.AllocateImmU32Node(ramCap.BufferId),
            tile0.AllocateImmU32Node(ramCap.Generation),
            sim.CreateBufferCapability(0, cmdCap.BufferId, cmdCap.Generation, CapPermissions.Read | CapPermissions.Write),
            tile0.AllocateImmU32Node(cmdCap.BufferId),
            tile0.AllocateImmU32Node(cmdCap.Generation),
            sim.CreateBufferCapability(0, fbCap.BufferId, fbCap.Generation, CapPermissions.Read | CapPermissions.Write),
            tile0.AllocateImmU32Node(fbCap.BufferId),
            tile0.AllocateImmU32Node(fbCap.Generation),
            tile0.AllocateImmU32Node((uint)fbCap.ByteLength),
            sim.CreateBufferCapability(0, hantCap.BufferId, hantCap.Generation, CapPermissions.Read | CapPermissions.Write),
            tile0.AllocateImmU32Node(hantCap.BufferId),
            tile0.AllocateImmU32Node(hantCap.Generation),
        ]);
        tile0.LoadTemplateWithRoots(FindTemplate(container, "RunTest"), [PortValue.FromSlot(args, PortSlot.Principal), PortValue.FromRoot(0)]);
        var res = sim.RunParallel(maxSteps: 90_000_000, epochBatchSize: 128);
        Assert.True(res.ReachedNormalForm, $"R8-15 inline message viewer unit/render test did not reach normal form (interactions={res.TotalInteractions}).");
        var val = sim.ReadRootValue(0);
        Assert.Equal(SimValueKind.U64, val.Kind);
        Assert.Equal(8150UL, val.AsU64());
    }

    [Fact]
    public void R8_17_MutualIntro_NotificationDrawers_HitTest_RenderParity_And_PartialLockWipe_OnChip()
    {
        const string TestSource = """
            import std/math as math
            import ux/hw_bridge as hw
            import ux/scene_graph as sg
            import ux/input_router as ir
            import ux/hvgf_typography as typo
            import ux/h3dc_compositor as comp
            import apps/system_directory as sysdir
            import apps/docs_contacts_annotations as dca

            func StoreAscii
                ram : hw.UxDmaBuf
                off : u32
                w0 : u64
                w1 : u64
            yields u64
                var w : u64 = ram.StoreU64(offset = off, value = w0)
                w = w.BitOr(other = ram.StoreU64(offset = off + 8u32, value = w1))
                ret w
            end

            func HashFbRegion
                fb : hw.UxDmaBuf
                stride_px : u32
                x0 : u32
                y0 : u32
                rw : u32
                rh : u32
            yields u64
                var h : u64 = 14695981039346656037u64
                var y : u32 = 0u32
                while y < rh do
                    var x : u32 = 0u32
                    while x < rw do
                        let px = fb.LoadU32(offset = (((y0 + y) * stride_px) + (x0 + x)) * 4u32)
                        h = h.BitXor(other = px.ToU64()).MulWrap(other = 1099511628211u64)
                        x = x + 4u32
                    end
                    y = y + 4u32
                end
                ret h
            end

            func RunTest
                display_cap : u64
                ram_cap : u64
                ram_id : u32
                ram_gen : u32
                cmd_cap : u64
                cmd_id : u32
                cmd_gen : u32
                fb_cap : u64
                fb_id : u32
                fb_gen : u32
                fb_len : u32
            yields u64
                let ram = hw.MakeUxDmaBuf(cap_handle = ram_cap, buffer_id = ram_id, generation = ram_gen, byte_length = 65536u32, permissions = 24u16, owner_actor_id = 0u32)
                let cmd_buf = hw.MakeUxDmaBuf(cap_handle = cmd_cap, buffer_id = cmd_id, generation = cmd_gen, byte_length = 262144u32, permissions = 24u16, owner_actor_id = 0u32)
                let fb_buf = hw.MakeUxDmaBuf(cap_handle = fb_cap, buffer_id = fb_id, generation = fb_gen, byte_length = fb_len, permissions = 24u16, owner_actor_id = 0u32)
                if ram.FillZero(offset = 0u32, length = 40960u32) != 0u64 then ret 100u64 end

                var scene = sg.NewAtelierGalleryScene()
                let _ = sg.SeedInitialAtelierGallery(scene = borrow! scene, gallery_id = 0u32, owner_persona_id = 1u32)
                let _ = sysdir.InitUnlockedAtelierSessionState(ram = ram, scene = borrow! scene, active_slot = 0u32, nic_hw_addr = 0x112233445566u64)
                let _ = scene.FocusCompartment(target_comp_id = 3u64)
                if scene.focused_comp_id != 3u64 then ret 1001u64 end

                // 1. OpenNotificationDrawer bounds & in-place update preserving focus (Invariant U2)
                if scene.OpenNotificationDrawer(target_comp_id = 4u64, severity = sg.NotifSeverityInfo(), action_kind = 7u8, code = 1u16, target_id = 1u64) != sg.ErrInvalidArgument() then ret 101u64 end
                if scene.OpenNotificationDrawer(target_comp_id = 4u64, severity = sg.NotifSeverityWarn(), action_kind = sg.NotifActionOfflinePassphrase(), code = 0x8410u16, target_id = 10u64) != sg.UxOk() then ret 102u64 end
                // Secondary button MUST NOT hit on NotifActionOfflinePassphrase
                if ir.HitTestNotificationDrawerButton(scene = borrow! scene, target_comp_id = 4u64, local_u = 60.0 / 390.0, local_v = 499.0 / 520.0) != ir.NotifBtnBody() then ret 103u64 end

                // Upgrade drawer in-place to NotifActionRequestMutualVouch (4) -> secondary [Offline] MUST hit!
                if scene.OpenNotificationDrawer(target_comp_id = 4u64, severity = sg.NotifSeverityInfo(), action_kind = sg.NotifActionRequestMutualVouch(), code = 0x8412u16, target_id = 10u64) != sg.UxOk() then ret 104u64 end
                if scene.focused_comp_id != 3u64 then ret 105u64 end
                if ir.HitTestNotificationDrawerButton(scene = borrow! scene, target_comp_id = 4u64, local_u = 60.0 / 390.0, local_v = 499.0 / 520.0) != ir.NotifBtnSecondaryAction() then ret 106u64 end
                if ir.HitTestNotificationDrawerButton(scene = borrow! scene, target_comp_id = 4u64, local_u = 195.0 / 390.0, local_v = 499.0 / 520.0) != ir.NotifBtnPrimaryAction() then ret 107u64 end
                if ir.HitTestNotificationDrawerButton(scene = borrow! scene, target_comp_id = 4u64, local_u = 330.0 / 390.0, local_v = 499.0 / 520.0) != ir.NotifBtnDismiss() then ret 108u64 end

                // Populate RamMutualIntroOff live Zooko petnames & render parity across all 3 new drawer modes!
                let mb = ir.RamMutualIntroOff()
                var wm : u64 = ram.StoreU32(offset = mb + 0u32, value = ir.MutualStateFoundVoucher())
                wm = wm.BitOr(other = ram.StoreU32(offset = mb + 8u32, value = 0u32))
                wm = wm.BitOr(other = ram.StoreU32(offset = mb + 40u32, value = 7u32))
                wm = wm.BitOr(other = ram.StoreU32(offset = mb + 48u32, value = 7u32))
                wm = wm.BitOr(other = StoreAscii(ram = ram, off = mb + 128u32, w0 = 0x00336E6F64726F47u64, w1 = 0u64)) // "Gordon3"
                wm = wm.BitOr(other = StoreAscii(ram = ram, off = mb + 176u32, w0 = 0x00326E6F64726F47u64, w1 = 0u64)) // "Gordon2"
                wm = wm.BitOr(other = ram.StoreU32(offset = mb + 320u32, value = 1u32))
                wm = wm.BitOr(other = ram.StoreU32(offset = mb + 328u32, value = 0u32))
                wm = wm.BitOr(other = ram.StoreU32(offset = mb + 332u32, value = 7u32))
                wm = wm.BitOr(other = ram.StoreU32(offset = mb + 336u32, value = 7u32))
                wm = wm.BitOr(other = StoreAscii(ram = ram, off = mb + 416u32, w0 = 0x00316E6F64726F47u64, w1 = 0u64)) // "Gordon1"
                wm = wm.BitOr(other = StoreAscii(ram = ram, off = mb + 440u32, w0 = 0x00336E6F64726F47u64, w1 = 0u64)) // "Gordon3"
                wm = wm.BitOr(other = ram.StoreU32(offset = mb + 576u32, value = 1u32))
                wm = wm.BitOr(other = ram.StoreU32(offset = mb + 584u32, value = 1u32)) // owned by Persona 1!
                wm = wm.BitOr(other = ram.StoreU32(offset = mb + 592u32, value = 7u32))
                wm = wm.BitOr(other = ram.StoreU32(offset = mb + 596u32, value = 7u32))
                wm = wm.BitOr(other = StoreAscii(ram = ram, off = mb + 688u32, w0 = 0x00326E6F64726F47u64, w1 = 0u64))
                wm = wm.BitOr(other = StoreAscii(ram = ram, off = mb + 712u32, w0 = 0x00316E6F64726F47u64, w1 = 0u64))
                wm = wm.BitOr(other = ram.StoreU32(offset = mb + 832u32, value = 1u32))
                if wm != 0u64 then ret 109u64 end

                let a11y = ir.MakeAccessibilitySettings(high_contrast = false, reduced_motion = false, text_scale = 1.0)
                let jd = math.JulianDateFromGregorianUtc(year = 2026i64, month = 12, day = 22, hour = 16, minute = 30, second = 0, nanosecond = 0i64)
                let ui = comp.DefaultShellUiRenderState()
                let empty_font = typo.EmptyFontView()

                let fr_req = comp.ComposeAndPresentFrameEx(
                    display_cap = display_cap, scene = scene, a11y = a11y, jd = jd, ui = ui,
                    ram_buf = ram, has_ram_buf = true, cmd_buf = cmd_buf, fb_buf = fb_buf,
                    font_buf = cmd_buf, font = empty_font, use_hvgf_font = false, vp_w = 640, vp_h = 360)
                if (not fr_req.ok) or (fr_req.commands_emitted == 0u32) then ret 110u64 end
                let h_req = HashFbRegion(fb = fb_buf, stride_px = 640u32, x0 = 400u32, y0 = 240u32, rw = 230u32, rh = 110u32)
                if h_req == 14695981039346656037u64 then ret 111u64 end

                if scene.OpenNotificationDrawer(target_comp_id = 4u64, severity = sg.NotifSeverityWarn(), action_kind = sg.NotifActionApproveVouch(), code = 0x8413u16, target_id = 11u64) != sg.UxOk() then ret 112u64 end
                if ir.HitTestNotificationDrawerButton(scene = borrow! scene, target_comp_id = 4u64, local_u = 60.0 / 390.0, local_v = 499.0 / 520.0) != ir.NotifBtnBody() then ret 113u64 end
                if ir.HitTestNotificationDrawerButton(scene = borrow! scene, target_comp_id = 4u64, local_u = 195.0 / 390.0, local_v = 499.0 / 520.0) != ir.NotifBtnPrimaryAction() then ret 114u64 end
                let fr_app = comp.ComposeAndPresentFrameEx(
                    display_cap = display_cap, scene = scene, a11y = a11y, jd = jd, ui = ui,
                    ram_buf = ram, has_ram_buf = true, cmd_buf = cmd_buf, fb_buf = fb_buf,
                    font_buf = cmd_buf, font = empty_font, use_hvgf_font = false, vp_w = 640, vp_h = 360)
                if not fr_app.ok then ret 115u64 end
                let h_app = HashFbRegion(fb = fb_buf, stride_px = 640u32, x0 = 400u32, y0 = 240u32, rw = 230u32, rh = 110u32)
                if h_app == h_req then ret 116u64 end

                if scene.OpenNotificationDrawer(target_comp_id = 4u64, severity = sg.NotifSeverityInfo(), action_kind = sg.NotifActionAcceptVouch(), code = 0x8414u16, target_id = 12u64) != sg.UxOk() then ret 117u64 end
                if ir.HitTestNotificationDrawerButton(scene = borrow! scene, target_comp_id = 4u64, local_u = 60.0 / 390.0, local_v = 499.0 / 520.0) != ir.NotifBtnBody() then ret 118u64 end
                let fr_acc = comp.ComposeAndPresentFrameEx(
                    display_cap = display_cap, scene = scene, a11y = a11y, jd = jd, ui = ui,
                    ram_buf = ram, has_ram_buf = true, cmd_buf = cmd_buf, fb_buf = fb_buf,
                    font_buf = cmd_buf, font = empty_font, use_hvgf_font = false, vp_w = 640, vp_h = 360)
                if not fr_acc.ok then ret 119u64 end
                let h_acc = HashFbRegion(fb = fb_buf, stride_px = 640u32, x0 = 400u32, y0 = 240u32, rw = 230u32, rh = 110u32)
                if (h_acc == h_app) or (h_acc == h_req) then ret 120u64 end

                // 1b. Span=1 (surf_h=244, comp_id=2) NotifActionRequestMutualVouch hit-test & render parity!
                if scene.OpenNotificationDrawer(target_comp_id = 2u64, severity = sg.NotifSeverityInfo(), action_kind = sg.NotifActionRequestMutualVouch(), code = 0x8412u16, target_id = 13u64) != sg.UxOk() then ret 128u64 end
                if ir.HitTestNotificationDrawerButton(scene = borrow! scene, target_comp_id = 2u64, local_u = 60.0 / 390.0, local_v = 223.0 / 244.0) != ir.NotifBtnSecondaryAction() then ret 129u64 end
                if ir.HitTestNotificationDrawerButton(scene = borrow! scene, target_comp_id = 2u64, local_u = 195.0 / 390.0, local_v = 223.0 / 244.0) != ir.NotifBtnPrimaryAction() then ret 130u64 end
                if ir.HitTestNotificationDrawerButton(scene = borrow! scene, target_comp_id = 2u64, local_u = 330.0 / 390.0, local_v = 223.0 / 244.0) != ir.NotifBtnDismiss() then ret 131u64 end
                let fr_s1 = comp.ComposeAndPresentFrameEx(
                    display_cap = display_cap, scene = scene, a11y = a11y, jd = jd, ui = ui,
                    ram_buf = ram, has_ram_buf = true, cmd_buf = cmd_buf, fb_buf = fb_buf,
                    font_buf = cmd_buf, font = empty_font, use_hvgf_font = false, vp_w = 640, vp_h = 360)
                if not fr_s1.ok then ret 132u64 end
                let _ = scene.DismissNotificationDrawer(target_comp_id = 2u64)

                // 2. Partial Persona Lock (slot 0) MUST wipe slot 0's Section A, Section B, & Section D,
                //    while preserving Persona 1's unrelated Section C AND its open NotifActionAcceptVouch drawer on comp_id=4!
                //    Then locking slot 1 MUST wipe Section C AND dismiss its stale AcceptVouch drawer!
                if dca.PurgePersonaDocsContactsAnnot(ram = ram, scene = borrow! scene, locked_slot = 0u32) != 0u64 then ret 121u64 end
                if ram.LoadU32(offset = mb + 0u32) != 0u32 then ret 122u64 end
                if ram.LoadU32(offset = mb + 320u32) != 0u32 then ret 123u64 end
                if ram.LoadU32(offset = mb + 832u32) != 0u32 then ret 124u64 end
                if ram.LoadU32(offset = mb + 576u32) != 1u32 then ret 125u64 end
                let (d4_after0, _, d4_ak0, _, _) = scene.GetNotificationDrawer(target_comp_id = 4u64)
                if (not d4_after0) or (d4_ak0 != sg.NotifActionAcceptVouch()) then ret 133u64 end
                if dca.PurgePersonaDocsContactsAnnot(ram = ram, scene = borrow! scene, locked_slot = 1u32) != 0u64 then ret 126u64 end
                if ram.LoadU32(offset = mb + 576u32) != 0u32 then ret 127u64 end
                let (d4_after1, _, _, _, _) = scene.GetNotificationDrawer(target_comp_id = 4u64)
                if d4_after1 then ret 134u64 end

                ret 8170u64
            end

            func Main yields i32 ret 0 end
            """;

        var linked = NativeAppsCatalog.CompileAndLinkWithApps(TestSource, "ux_r8_17_mutual_test", extraRootTemplates: ["Main", "RunTest"]);
        var container = linked.Container!;
        var cfg = SimulatorConfig.FromProfile(ChipProfileKind.DesktopNative, maxSteps: 60_000_000, enableSpilling: true);
        var sim = new ChipSimulator(container, cfg);
        var bus = new PeripheralBus(sim, enableReplayRecording: false);
        var display = new DisplayEdgeActor(
            bus.Directory.AllocatePeripheralActorId(),
            bus.Buffers,
            sim.ClockActor,
            features: DisplayFeatures.CommandList | DisplayFeatures.DirtyRect | DisplayFeatures.Mailbox | DisplayFeatures.DynamicResize | DisplayFeatures.HotplugConnector);
        var dispDesc = bus.AttachPeripheral(display);
        _ = bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, dispDesc.DeviceId);
        display.SetDynamicViewportSize(640, 360);

        var fbSize = (ulong)display.ActiveMode.StrideBytes * display.ActiveMode.Height;
        Assert.True(bus.Buffers.TryAllocate(0, 65536, CapPermissions.Read | CapPermissions.Write, 32 * 1024 * 1024, out var ramCap, out _));
        Assert.True(bus.Buffers.TryAllocate(0, 262144, CapPermissions.Read | CapPermissions.Write, 32 * 1024 * 1024, out var cmdCap, out _));
        Assert.True(bus.Buffers.TryAllocate(0, fbSize, CapPermissions.Read | CapPermissions.Write, 32 * 1024 * 1024, out var fbCap, out _));

        var tile0 = sim.GetTile(0);
        var args = PackTuple(tile0, [
            sim.CreateBootCapability(0, display.ActorId, CapPermissions.All),
            sim.CreateBufferCapability(0, ramCap.BufferId, ramCap.Generation, CapPermissions.Read | CapPermissions.Write),
            tile0.AllocateImmU32Node(ramCap.BufferId),
            tile0.AllocateImmU32Node(ramCap.Generation),
            sim.CreateBufferCapability(0, cmdCap.BufferId, cmdCap.Generation, CapPermissions.Read | CapPermissions.Write),
            tile0.AllocateImmU32Node(cmdCap.BufferId),
            tile0.AllocateImmU32Node(cmdCap.Generation),
            sim.CreateBufferCapability(0, fbCap.BufferId, fbCap.Generation, CapPermissions.Read | CapPermissions.Write),
            tile0.AllocateImmU32Node(fbCap.BufferId),
            tile0.AllocateImmU32Node(fbCap.Generation),
            tile0.AllocateImmU32Node((uint)fbCap.ByteLength),
        ]);
        tile0.LoadTemplateWithRoots(FindTemplate(container, "RunTest"), [PortValue.FromSlot(args, PortSlot.Principal), PortValue.FromRoot(0)]);
        var res = sim.RunParallel(maxSteps: 60_000_000, epochBatchSize: 128);
        Assert.True(res.ReachedNormalForm, $"R8-17 mutual-intro unit/render test did not reach normal form (interactions={res.TotalInteractions}).");
        var val = sim.ReadRootValue(0);
        Assert.Equal(SimValueKind.U64, val.Kind);
        Assert.Equal(8170UL, val.AsU64());
    }
}
