using System.Text;
using Hermjoll.Native.Apps;
using Laeradr.Isa.Codec;
using Laeradr.Isa.Model;
using Laeradr.Isa.Validator;
using Laeradr.Peripherals.Bus;
using Laeradr.Simulator;
using Laeradr.Simulator.Scaled;
using Laeradr.Simulator.Tile;
using Xunit;

namespace Hermjoll.Native.Ux.Tests;

/// <summary>
/// Zero-mock on-chip tests for all 7 native Verdandi core shell applications (<c>apps/core_shell</c>)
/// AND end-to-end execution of the native Verdandi-in-Verdandi <c>VerdandiMiniCompiler</c>
/// (<c>apps/verdandi_mini_compiler</c>, ADR-002 Decision #5) compiling Verdandi source strings on-chip
/// into canonical SHA-256-verified <c>.lbc</c> v1 containers that decode, pass unprivileged
/// <see cref="IsaValidator"/>, and execute to exact values on <see cref="ChipSimulator"/>!
/// </summary>
public sealed class NativeAppsAndMiniCompilerTests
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

    [Fact]
    public void AllSevenCoreNativeShellApps_StateMachines_SecurityBoundaries_And_Redaction_On_8x8_Chip()
    {
        const string driver = """
            import std/math as math
            import ux/scene_graph as sg
            import ux/input_router as ir
            import apps/core_shell as apps

            func Main yields bool
                var scene = sg.NewGalleryScene()

                // 1. Pre-3D Vault Lock App: wrong passphrase fails & wipes buffer, right passphrase unlocks & wipes buffer!
                var secret_pw : Array[32, u8] = mut [0u8; 32]
                secret_pw[0] = 104u8 // 'h'
                secret_pw[1] = 105u8 // 'i'
                let expected_hash = apps.HashPassphraseBytes(buf = secret_pw, len = 2)
                var vault = apps.NewVaultLockApp(pass_hash = expected_hash, start_locked = true)
                scene.SetVaultLocked(locked = true)
                let _ = vault.TypeChar(ch = 120u8)
                let bad_unlock = vault.SubmitUnlock(scene = borrow! scene)
                let wiped_after_fail = vault.IsPassBufferZeroed()
                let _ = vault.TypeChar(ch = 104u8)
                let _ = vault.TypeChar(ch = 105u8)
                let good_unlock = vault.SubmitUnlock(scene = borrow! scene)
                let ok_vault = ((((bad_unlock == sg.ErrVaultLocked()) and wiped_after_fail) and (good_unlock == sg.UxOk())) and ((not scene.vault_locked) and vault.IsPassBufferZeroed()))

                // 2. Persona Picker App: MachineDomain -> PersonalDomain -> Personas, uJ..GJ tiering, [ON]/[OFF] vis & audio mute!
                var picker = apps.NewPersonaPickerApp(machine_dom = 1u32, personal_dom = 2u32)
                let (cp1, p1) = picker.CreatePersona(domain_id = 2u32, initial_uj = 2_500_000u64, scene = borrow! scene)
                let (cp2, p2) = picker.CreatePersona(domain_id = 2u32, initial_uj = 5_000_000_000_000_000u64, scene = borrow! scene)
                let (b1_ok, b1_w, b1_u) = picker.GetBalanceTier(pid = p1)
                let (b2_ok, b2_w, b2_u) = picker.GetBalanceTier(pid = p2)
                let (tv_st, vis2) = picker.ToggleVisibility(pid = p2, scene = borrow! scene)
                let (tm_st, mut2) = picker.ToggleAudioMute(pid = p2, scene = borrow! scene)
                let set_act = picker.SetActiveCreationPersona(pid = p2)
                let ok_picker = (((((cp1 == sg.UxOk()) and (cp2 == sg.UxOk())) and ((b1_ok and (b1_w == 2u64)) and (b1_u == apps.UnitJoule()))) and (((b2_ok and (b2_w == 5u64)) and (b2_u == apps.UnitGigaJoule())) and ((tv_st == sg.UxOk()) and (not vis2)))) and (((tm_st == sg.UxOk()) and mut2) and ((set_act == sg.UxOk()) and (not scene.IsPersonaVisible(pid = p2)))))

                // 3. System Status + Secret-Redacting System Log Ring Buffer!
                var status = apps.NewSystemStatusApp()
                let jd = math.JulianDateFromGregorianUtc(year = 2026i64, month = 12, day = 12, hour = 17, minute = 45, second = 0, nanosecond = 0i64)
                status.UpdateTelemetry(tiles = 64u32, ops = 125_000u64, t0 = 512u32, t1 = 1024u32, t2 = 4096u32, t3 = 3u32, peers = 4u32, jd = jd)
                let _ = status.AppendLog(category = 1u8, payload_hash = 0x1234u64, flags = apps.LogFlagNone())
                let _ = status.AppendLog(category = 2u8, payload_hash = 0xDEAD_BEEFu64, flags = apps.LogFlagContainsSecret())
                var raw_msg : Array[32, u8] = mut [32u8; 32]
                // "key=s3cr3t"
                raw_msg[0] = 107u8
                raw_msg[1] = 101u8
                raw_msg[2] = 121u8
                raw_msg[3] = 61u8
                raw_msg[4] = 115u8
                raw_msg[5] = 51u8
                let (did_red, clean_msg) = status.RedactMessageBytes(msg = raw_msg, len = 6)
                let ok_status = ((((status.last_utc_year == 2026i64) and (status.last_utc_month == 12)) and ((status.log_redacted_total == 1u32) and (status.log_payload_hash[1] == apps.RedactedPayloadSentinel()))) and ((did_red and (clean_msg[4] == 42u8)) and (clean_msg[5] == 42u8)))

                // 4. Guide & Tutorial App: requires TransientOverlayCap, blocked when locked, sits below AttenuationCard!
                var guide_unpriv = apps.NewGuideApp(granted_overlay_cap = false)
                let g_denied = guide_unpriv.ShowCallout(scene = borrow! scene, step = 0)
                var guide = apps.NewGuideApp(granted_overlay_cap = true)
                scene.attenuation_card_active = true
                let g_ok = guide.ShowCallout(scene = borrow! scene, step = 1)
                let ok_guide = (((g_denied == sg.ErrPermissionDenied()) and (g_ok == sg.UxOk())) and (guide.suppressed_by_attenuation and scene.guide_overlay_active))

                // 5. Journal & Mesh App: tabbed journal, dual BoxFlow / MasterPageFrameFlow toggle, HJOB publish, link open modes!
                var journal = apps.NewJournalMeshApp()
                let (j1, t0) = journal.OpenLink(doc_hash = 0xAAAAu64, open_mode = apps.LinkOpenInPlace(), layout_mode = apps.LayoutBoxFlow())
                let (j2, t1) = journal.OpenLink(doc_hash = 0xBBBBu64, open_mode = apps.LinkOpenNewTab(), layout_mode = apps.LayoutBoxFlow())
                let next_mode = journal.ToggleLayoutMode()
                let (j3, _) = journal.OpenLink(doc_hash = 0xCCCCu64, open_mode = apps.LinkOpenNewCompartment(), layout_mode = apps.LayoutMasterPageFrameFlow())
                let jp = journal.PublishHjobNote(hjob_hash = 0xDDDDu64, author_persona = p1)
                let ok_journal = ((((j1 == sg.UxOk()) and (t0 == 0)) and ((j2 == sg.UxOk()) and (t1 == 1))) and (((next_mode == apps.LayoutMasterPageFrameFlow()) and (j3 == sg.UxOk())) and ((journal.opened_comp_requests == 1u32) and (jp == sg.UxOk()))))

                // 6. Contacts & Introductions App: nonce-passphrase intro + replay block + typed DragTagCapabilityCard target!
                var contacts = apps.NewContactsIntroApp()
                let _ = contacts.AddPeer(pid = 77u32, balance_uj = 900_000u64, introduced = false)
                let _ = contacts.CreateOfflineIntro(nonce = 9991u64, pass_hash = 0x5555u64)
                let bad_intro = contacts.RedeemOfflineIntro(peer_id = 77u32, nonce = 9991u64, pass_hash = 0x9999u64)
                let good_intro = contacts.RedeemOfflineIntro(peer_id = 77u32, nonce = 9991u64, pass_hash = 0x5555u64)
                let replay_intro = contacts.RedeemOfflineIntro(peer_id = 77u32, nonce = 9991u64, pass_hash = 0x5555u64)
                var drag_bad = ir.NewTypedDragSession()
                let _ = drag_bad.Begin(src_comp_id = 1u64, drag_tag = ir.DragTagJournalNote(), payload = 1u64)
                let drop_bad = contacts.AcceptDroppedCapabilityCard(drag = borrow! drag_bad, target_peer_id = 77u32)
                var drag_ok = ir.NewTypedDragSession()
                let _ = drag_ok.Begin(src_comp_id = 1u64, drag_tag = ir.DragTagCapabilityCard(), payload = 2u64)
                let drop_ok = contacts.AcceptDroppedCapabilityCard(drag = borrow! drag_ok, target_peer_id = 77u32)
                let ok_contacts = (((((bad_intro == sg.ErrPermissionDenied()) and (good_intro == sg.UxOk())) and (replay_intro == sg.ErrPermissionDenied())) and ((drop_bad == sg.ErrPermissionDenied()) and (drop_ok == sg.UxOk()))) and (contacts.peer_msg_count[0] == 1u32))

                // 7. Live Verdandi Code App: foldable right-rail handler view & viewer vs. sandboxed doc code separation!
                var code_app = apps.NewLiveVerdandiCodeApp()
                let fm = code_app.ToggleHandlerFold()
                let esc_denied = code_app.SetCodeDomain(requested_domain = apps.CodeDomainViewerTemplate(), has_viewer_upgrade_cap = false)
                let esc_ok = code_app.SetCodeDomain(requested_domain = apps.CodeDomainViewerTemplate(), has_viewer_upgrade_cap = true)
                let ok_code = ((fm == apps.CodeFoldWithRightRailHandlers()) and (esc_denied == sg.ErrPermissionDenied())) and (esc_ok == sg.UxOk())

                ret (((ok_vault and ok_picker) and (ok_status and ok_guide)) and ((ok_journal and ok_contacts) and ok_code))
            end
            """;

        var linked = NativeAppsCatalog.CompileAndLinkWithApps(driver, "apps_core_test");
        var container = linked.Container!;
        var val = IsaValidator.Validate(container, new ValidationOptions(VerifyContentHashes: true, AllowPrivilegedCapConstruction: false));
        Assert.True(val.IsSuccess, string.Join("; ", val.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));

        var cfg = SimulatorConfig.FromProfile(ChipProfileKind.DesktopNative, maxSteps: 20_000_000, enableSpilling: false);
        var sim = new ChipSimulator(container, cfg);
        sim.LoadEntry();
        var simRes = sim.RunParallel(maxSteps: 20_000_000, epochBatchSize: 128);
        Assert.True(simRes.ReachedNormalForm);
        var entryTpl = container.Templates[(int)container.EntryTemplateIndex!.Value];
        var outVal = entryTpl.RootPortCount >= 2 ? sim.ReadRootValue(1) : simRes.NormalForm;
        Assert.True(outVal.AsBool());
    }

    [Theory]
    [InlineData("func Main yields i32 let a = 6 * 7 ret a + 58 end", 100)]
    [InlineData("func Main yields i32 let x = 7 ret if x < 10 then x * 3 else x + 100 end end", 21)]
    [InlineData("func Main yields i32 let x = 15 ret if x < 10 then x * 3 else x + 100 end end", 115)]
    [InlineData("func Main yields i32 let unused = 999 let a = (10 + 5) * 2 ret a - 7 end", 23)]
    [InlineData("func Main yields i32 let v = 12 ret (v + v) + (v / 3) end", 28)]
    [InlineData("func Main yields i32 let a = -5 let b = 17 % 5 ret if a != b then b * 10 - a else 0 end end", 25)]
    public void VerdandiMiniCompiler_CompilesRealSourceOnChip_PassesLbcCodecAndIsaValidator_AndExecutesToExactResult(
        string sourceCode,
        int expectedResult)
    {
        const string driver = """
            import ux/hw_bridge as hw
            import apps/core_shell as apps
            import apps/verdandi_mini_compiler as mc

            func CompileOnChip
                src_cap : u64
                src_id : u32
                src_gen : u32
                src_len : u32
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

                var code_app = apps.NewLiveVerdandiCodeApp()
                let res = code_app.RunCompilePreview(
                    src_buf = sbuf, src_offset = 0u32, src_len = src_len,
                    out_buf = obuf, out_offset = 0u32, out_cap = 8192u32)
                if (res.status != mc.CompOk()) or (res.validator_status != mc.CompOk()) then
                    ret 0u64
                end
                let cst = code_app.CommitCowPreview()
                if cst != 0u16 then
                    ret 0u64
                end
                ret res.lbc_byte_len.ToU64()
            end

            func Main yields u64
                ret 0u64
            end
            """;

        var linked = NativeAppsCatalog.CompileAndLinkWithApps(
            driver,
            driverNamespace: "mini_comp_exec",
            extraRootTemplates: ["Main", "CompileOnChip"]);
        var container = linked.Container!;
        var tplIdx = FindTemplate(container, "CompileOnChip");

        var cfg = SimulatorConfig.FromProfile(ChipProfileKind.DesktopNative, maxSteps: 30_000_000, enableSpilling: false);
        var sim = new ChipSimulator(container, cfg);
        var bus = new PeripheralBus(sim, enableReplayRecording: false);
        Assert.True(bus.Buffers.TryAllocate(0, 4096, CapPermissions.Read | CapPermissions.Write, 65536, out var srcCap, out _));
        Assert.True(bus.Buffers.TryAllocate(0, 8192, CapPermissions.Read | CapPermissions.Write, 65536, out var outCap, out _));

        var srcBytes = Encoding.UTF8.GetBytes(sourceCode);
        Assert.True(bus.Buffers.TryWriteComputeBytes(srcCap, 0, srcBytes, out _));

        var tile0 = sim.GetTile(0);
        var args = PackTuple(tile0, [
            sim.CreateBufferCapability(0, srcCap.BufferId, srcCap.Generation, CapPermissions.Read | CapPermissions.Write),
            tile0.AllocateImmU32Node(srcCap.BufferId),
            tile0.AllocateImmU32Node(srcCap.Generation),
            tile0.AllocateImmU32Node((uint)srcBytes.Length),
            sim.CreateBufferCapability(0, outCap.BufferId, outCap.Generation, CapPermissions.Read | CapPermissions.Write),
            tile0.AllocateImmU32Node(outCap.BufferId),
            tile0.AllocateImmU32Node(outCap.Generation),
        ]);
        tile0.LoadTemplateWithRoots(tplIdx, [PortValue.FromSlot(args, PortSlot.Principal), PortValue.FromRoot(0)]);

        var compRun = sim.RunParallel(maxSteps: 30_000_000, epochBatchSize: 128);
        Assert.True(compRun.ReachedNormalForm, $"On-chip VerdandiMiniCompiler did not reach normal form.");

        var lbcLenVal = sim.ReadRootValue(0);
        Assert.Equal(SimValueKind.U64, lbcLenVal.Kind);
        var lbcLen = (int)lbcLenVal.AsU64();
        Assert.True(lbcLen >= 64, $"Expected emitted .lbc >= 64 bytes, got {lbcLen}.");

        // Extract the emitted .lbc binary bytes directly from the hardware BufferCap!
        var emittedBytes = new byte[lbcLen];
        Assert.True(bus.Buffers.TryReadComputeBytes(outCap, 0, emittedBytes, out _));

        // 1. Decode via authoritative Laeradr LbcCodec (verifies magic, version, layout, AND canonical SHA-256 template hash!).
        var decoded = LbcCodec.Decode(emittedBytes);
        Assert.True(decoded.IsSuccess, string.Join("; ", decoded.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));

        // 2. Validate via authoritative unprivileged IsaValidator (ZERO NodeKind.Cap, exact-once linearity!).
        var validated = IsaValidator.Validate(decoded.Value!, new ValidationOptions(VerifyContentHashes: true, AllowPrivilegedCapConstruction: false));
        Assert.True(validated.IsSuccess, string.Join("; ", validated.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));

        // 3. Execute the on-chip-compiled .lbc container directly on ChipSimulator and verify exact i32 result!
        var execCfg = SimulatorConfig.FromProfile(ChipProfileKind.CompactTest, maxSteps: 1_000_000, enableSpilling: false);
        var execSim = new ChipSimulator(decoded.Value!, execCfg);
        execSim.LoadEntry();
        var execRes = execSim.RunParallel(maxSteps: 1_000_000, epochBatchSize: 64);
        Assert.True(execRes.ReachedNormalForm, "Emitted .lbc container did not reach normal form.");
        Assert.Equal(SimValueKind.I32, execRes.NormalForm.Kind);
        Assert.Equal(expectedResult, execRes.NormalForm.AsI32());
    }

    [Fact]
    public void VerdandiMiniCompiler_RejectsMalformedSyntax_UnknownIdentifier_And_ForgedCapNode_On_8x8_Chip()
    {
        const string driver = """
            import ux/hw_bridge as hw
            import apps/verdandi_mini_compiler as mc

            func RunNegativeControls
                src_cap : u64
                src_id : u32
                src_gen : u32
                bad_len : u32
                unk_len : u32
                good_off : u32
                good_len : u32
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

                // 1. Malformed syntax MUST fail with ErrSyntax!
                let bad_res = mc.CompileVerdandiToLbc(
                    src_buf = sbuf, src_offset = 0u32, src_len = bad_len,
                    out_buf = obuf, out_offset = 0u32, out_cap = 8192u32)
                if bad_res.status != mc.ErrSyntax() then
                    ret 10u64
                end

                // 1b. Unknown identifier MUST fail with ErrUnknownIdent!
                let unk_res = mc.CompileVerdandiToLbc(
                    src_buf = sbuf, src_offset = 512u32, src_len = unk_len,
                    out_buf = obuf, out_offset = 0u32, out_cap = 8192u32)
                if unk_res.status != mc.ErrUnknownIdent() then
                    ret 15u64
                end

                // 2. Compile valid source, then tamper node 0 kind to NodeKind.Cap (16) -> on-chip validator MUST return ErrCapForgery!
                let good_res = mc.CompileVerdandiToLbc(
                    src_buf = sbuf, src_offset = good_off, src_len = good_len,
                    out_buf = obuf, out_offset = 0u32, out_cap = 8192u32)
                if good_res.status != mc.CompOk() then
                    ret 20u64
                end

                // Node 0 begins at offset 80 (template payload) + 64 (template header) = 144!
                // Even after recomputing a matching SHA-256 digest, forged NodeKind.Cap MUST be rejected with ErrCapForgery!
                let tamper_tok = obuf.StoreU8(offset = 144u32, value = mc.NkCap())
                if tamper_tok != 0u64 then
                    ret 25u64
                end
                let tpl_len = obuf.LoadU32(offset = 68u32)
                let canon_len = (tpl_len - 4u32) - 36u32
                let rehash_tok = mc.ComputeSha256IntoDma(buf = obuf, msg_offset = 116u32, msg_len = canon_len, digest_offset = 80u32)
                if rehash_tok != 0u64 then
                    ret 26u64
                end
                let forged_st = mc.ValidateLbcUnprivileged(buf = obuf, offset = 0u32, byte_len = good_res.lbc_byte_len)
                if forged_st != mc.ErrCapForgery() then
                    ret 30u64
                end

                ret 1u64
            end

            func Main yields u64
                ret 0u64
            end
            """;

        var linked = NativeAppsCatalog.CompileAndLinkWithApps(
            driver,
            driverNamespace: "mini_comp_neg",
            extraRootTemplates: ["Main", "RunNegativeControls"]);
        var container = linked.Container!;
        var tplIdx = FindTemplate(container, "RunNegativeControls");

        var cfg = SimulatorConfig.FromProfile(ChipProfileKind.DesktopNative, maxSteps: 20_000_000, enableSpilling: false);
        var sim = new ChipSimulator(container, cfg);
        var bus = new PeripheralBus(sim, enableReplayRecording: false);
        Assert.True(bus.Buffers.TryAllocate(0, 4096, CapPermissions.Read | CapPermissions.Write, 65536, out var srcCap, out _));
        Assert.True(bus.Buffers.TryAllocate(0, 8192, CapPermissions.Read | CapPermissions.Write, 65536, out var outCap, out _));

        var badBytes = Encoding.UTF8.GetBytes("func Main yields i32 ret 1 + * end");
        var unkBytes = Encoding.UTF8.GetBytes("func Main yields i32 ret missing_var + 1 end");
        var goodBytes = Encoding.UTF8.GetBytes("func Main yields i32 ret 40 + 2 end");
        Assert.True(bus.Buffers.TryWriteComputeBytes(srcCap, 0, badBytes, out _));
        Assert.True(bus.Buffers.TryWriteComputeBytes(srcCap, 512, unkBytes, out _));
        Assert.True(bus.Buffers.TryWriteComputeBytes(srcCap, 256, goodBytes, out _));

        var tile0 = sim.GetTile(0);
        var args = PackTuple(tile0, [
            sim.CreateBufferCapability(0, srcCap.BufferId, srcCap.Generation, CapPermissions.Read | CapPermissions.Write),
            tile0.AllocateImmU32Node(srcCap.BufferId),
            tile0.AllocateImmU32Node(srcCap.Generation),
            tile0.AllocateImmU32Node((uint)badBytes.Length),
            tile0.AllocateImmU32Node((uint)unkBytes.Length),
            tile0.AllocateImmU32Node(256u),
            tile0.AllocateImmU32Node((uint)goodBytes.Length),
            sim.CreateBufferCapability(0, outCap.BufferId, outCap.Generation, CapPermissions.Read | CapPermissions.Write),
            tile0.AllocateImmU32Node(outCap.BufferId),
            tile0.AllocateImmU32Node(outCap.Generation),
        ]);
        tile0.LoadTemplateWithRoots(tplIdx, [PortValue.FromSlot(args, PortSlot.Principal), PortValue.FromRoot(0)]);

        var res = sim.RunParallel(maxSteps: 20_000_000, epochBatchSize: 128);
        Assert.True(res.ReachedNormalForm);
        var val = sim.ReadRootValue(0);
        Assert.Equal(SimValueKind.U64, val.Kind);
        Assert.Equal(1UL, val.AsU64());
    }
}
