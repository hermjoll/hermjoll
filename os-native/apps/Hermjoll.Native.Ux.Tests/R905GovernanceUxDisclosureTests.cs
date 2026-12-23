using System.Buffers.Binary;
using Hermjoll.Native.UxShell;
using Laeradr.Isa.Model;
using Laeradr.Isa.Validator;
using Laeradr.Peripherals.Bus;
using Laeradr.Peripherals.Display;
using Laeradr.Simulator;
using Laeradr.Simulator.Scaled;
using Laeradr.Simulator.Tile;
using Xunit;

namespace Hermjoll.Native.Ux.Tests;

/// <summary>
/// Zero-mock on-chip verification of <c>ux/governance_disclosure</c> (<c>SPEC-GOV-LEGAL-PROCESS</c> Section 4.4):
///   - Unspoofable Personal Private E2E vs. Org Compliance-Anchored badge distinction.
///   - Fail-closed pre-join explicit consent gate (rejects unconfirmed join, rejects bait-and-switch anchor swap,
///     cleanly cancels, and succeeds only after explicit confirmation).
///   - Warrant Transparency Log sealing delay enforcement (&lt;= 90 days max statutory seal; sealed rows hidden
///     both from inspection and from H3DC command emission!).
///   - Live native Verdandi H3DC v1 command emission verified against hardware <see cref="DisplayEdgeActor"/> rasterizer!
/// </summary>
public sealed class R905GovernanceUxDisclosureTests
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

    private static SimValue RunPureUxDriverOnChip(string driverSource, ulong maxSteps = 5_000_000)
    {
        var linked = NativeUxShellCatalog.CompileAndLinkWithUxShell(driverSource, "gov_ux_driver");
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

    [Fact]
    public void GovernanceDisclosureModule_IsPureUnprivilegedVerdandi()
    {
        var mod = NativeUxShellCatalog.UxShellModules.Single(
            static m => m.NamespaceName == NativeUxShellCatalog.GovernanceDisclosureNamespace);
        Assert.False(mod.AllowExternLasm);
    }

    [Fact]
    public void BadgeDistinction_PreJoinConsentGate_Cancel_BaitSwitchReject_And_SealingDelay_On_8x8_Chip()
    {
        const string driver = """
            import ux/governance_disclosure as gov

            func Main yields bool
                let st = gov.NewGovernanceDisclosureState()

                // 1. Default badge MUST be Personal Private E2E (0), distinct from Org Compliance Anchored (1).
                let ok_default = (st.ActiveBadgeKind() == gov.BadgeKindPersonalPrivateE2E()) and (gov.BadgeKindPersonalPrivateE2E() != gov.BadgeKindOrgComplianceAnchored())

                // 2. Option A guard: Personal Domain with has_anchor=true MUST be rejected!
                let bad_pers = st.SetActiveDomainPolicy(
                    domain_id = 1u32, domain_kind = gov.GovDomainKindPersonal(),
                    has_anchor = true, threshold_m = 3u8, total_n = 5u8, anchor_hint = 0x1111u64)
                // Pass-1 Audit #5: Non-zero threshold_m/total_n/anchor_hint with has_anchor=false MUST be rejected!
                let bad_pers_meta = st.SetActiveDomainPolicy(
                    domain_id = 1u32, domain_kind = gov.GovDomainKindPersonal(),
                    has_anchor = false, threshold_m = 3u8, total_n = 5u8, anchor_hint = 0u64)
                let bad_org_noanc_meta = st.BeginDomainJoinConsent(
                    domain_id = 2u32, domain_kind = gov.GovDomainKindOrgHosted(),
                    has_anchor = false, threshold_m = 0u8, total_n = 0u8, anchor_hint = 0x1234u64)
                // Org Domain with 1-of-1 or 2-of-5 anchor MUST be rejected!
                let bad_1of1 = st.SetActiveDomainPolicy(
                    domain_id = 2u32, domain_kind = gov.GovDomainKindOrgHosted(),
                    has_anchor = true, threshold_m = 1u8, total_n = 1u8, anchor_hint = 0x2222u64)
                let bad_2of5 = st.SetActiveDomainPolicy(
                    domain_id = 2u32, domain_kind = gov.GovDomainKindOrgHosted(),
                    has_anchor = true, threshold_m = 2u8, total_n = 5u8, anchor_hint = 0x2222u64)
                // Valid Personal Domain (no anchor, all-zero anchor fields) stays Personal Private E2E.
                let ok_p_set = st.SetActiveDomainPolicy(
                    domain_id = 10u32, domain_kind = gov.GovDomainKindPersonal(),
                    has_anchor = false, threshold_m = 0u8, total_n = 0u8, anchor_hint = 0u64)
                let ok_noanc_reject = (bad_pers_meta == gov.ErrGovInvalidPolicy()) and (bad_org_noanc_meta == gov.ErrGovInvalidPolicy())
                let ok_policy = (((((bad_pers == gov.ErrGovInvalidPolicy()) and ok_noanc_reject) and (bad_1of1 == gov.ErrGovInvalidPolicy())) and (bad_2of5 == gov.ErrGovInvalidPolicy())) and (ok_p_set == gov.GovUxOk())) and (st.ActiveBadgeKind() == gov.BadgeKindPersonalPrivateE2E())

                // 3. Pre-join consent modal for Org 3-of-5 Domain: CompleteDomainJoin MUST FAIL CLOSED before explicit confirm!
                let beg1 = st.BeginDomainJoinConsent(
                    domain_id = 55u32, domain_kind = gov.GovDomainKindOrgHosted(),
                    has_anchor = true, threshold_m = 3u8, total_n = 5u8, anchor_hint = 0xAC0E_5555u64)
                let unconfirmed_join = st.CompleteDomainJoin()
                // Bait-and-switch confirm with wrong anchor_hint MUST fail closed!
                let bait_confirm = st.ConfirmPendingDomainJoin(expected_domain_id = 55u32, expected_anchor_hint = 0xDEAD_BEEFu64)
                let still_blocked = st.CompleteDomainJoin()
                // Clean cancel clears pending modal & keeps CompleteDomainJoin failing closed!
                st.CancelPendingDomainJoin()
                let after_cancel_join = st.CompleteDomainJoin()
                let ok_gate_cancel = (((((beg1 == gov.GovUxOk()) and (not unconfirmed_join)) and (bait_confirm == gov.ErrGovInvalidPolicy())) and (not still_blocked)) and ((not st.IsPendingJoinActive()) and (not after_cancel_join))) and ((st.JoinedDomainCount() == 0u32) and (st.ActiveBadgeKind() == gov.BadgeKindPersonalPrivateE2E()))

                // 4. Approved explicit confirmation flow -> promotes Org Compliance Anchored badge & clears pending confirm!
                let beg2 = st.BeginDomainJoinConsent(
                    domain_id = 55u32, domain_kind = gov.GovDomainKindOrgHosted(),
                    has_anchor = true, threshold_m = 3u8, total_n = 5u8, anchor_hint = 0xAC0E_5555u64)
                let conf_ok = st.ConfirmPendingDomainJoin(expected_domain_id = 55u32, expected_anchor_hint = 0xAC0E_5555u64)
                let join_ok = st.CompleteDomainJoin()
                let replay_join = st.CompleteDomainJoin()
                let ok_approved = (((((beg2 == gov.GovUxOk()) and (conf_ok == gov.GovUxOk())) and join_ok) and (not replay_join)) and ((st.JoinedDomainCount() == 1u32) and (st.LastJoinedDomainId() == 55u32))) and (st.ActiveBadgeKind() == gov.BadgeKindOrgComplianceAnchored())

                // 5. Warrant Transparency Log sealing delay enforcement (clamped <= 90 days past not_after)!
                let not_after = 20_000_000_000u64
                let max_seal = not_after + gov.MaxStatutorySealDelayTicks()
                let (l1_st, s1) = st.RecordTransparencyLogRow(
                    commit_hint = 0x1111_AAAAu64, target_hint = 0x2222_BBBBu64,
                    not_after_ticks = not_after, requested_sealed_until_ticks = not_after, rotated = true)
                let (l2_st, s2) = st.RecordTransparencyLogRow(
                    commit_hint = 0x3333_CCCCu64, target_hint = 0x4444_DDDDu64,
                    not_after_ticks = not_after, requested_sealed_until_ticks = not_after + (500u64 * 86_400_000u64), rotated = false)
                let vis_before_all = st.DisclosedLogRowCount(now_ticks = not_after - 1u64) == 0u32
                let vis_one = st.DisclosedLogRowCount(now_ticks = not_after) == 1u32
                let (s2_hidden, _, _, _, _) = st.InspectLogRow(slot_idx = s2, now_ticks = max_seal - 1u64)
                let (s2_shown, c2, t2, _, _) = st.InspectLogRow(slot_idx = s2, now_ticks = max_seal)
                let vis_both = st.DisclosedLogRowCount(now_ticks = max_seal) == 2u32
                let ok_log = (((((l1_st == gov.GovUxOk()) and (l2_st == gov.GovUxOk())) and (vis_before_all and vis_one)) and ((not s2_hidden) and s2_shown)) and ((c2 == 0x3333_CCCCu64) and (t2 == 0x4444_DDDDu64))) and vis_both

                // 6. Post-expiry epoch-rotation notification banner toggle.
                st.TriggerPostExpiryRotationNotice(epoch_id = 351_577u64, key_gen = 2u32)
                let rot_on = st.IsRotationNoticeActive()
                st.DismissPostExpiryRotationNotice()
                let rot_off = not st.IsRotationNoticeActive()

                ret (((ok_default and ok_policy) and (ok_gate_cancel and ok_approved)) and ok_log) and (rot_on and rot_off)
            end
            """;

        var result = RunPureUxDriverOnChip(driver);
        Assert.True(result.AsBool());
    }

    [Fact]
    public void H3dcDisclosurePrimitives_EmitValidCommandStream_HideSealedRows_AndRasterizeOnDisplayEdgeActor()
    {
        const string driver = """
            import ux/hw_bridge as hw
            import ux/scene_graph as sg
            import ux/h3dc_compositor as comp
            import ux/governance_disclosure as gov

            func EmitGovernanceDisclosureScene
                display_cap : u64
                buf_cap : u64
                buf_id : u32
                buf_gen : u32
                fb_cap : u64
                fb_id : u32
                fb_gen : u32
                fb_len : u32
                now_ticks : u64
                show_rotation_banner : bool
            yields (bool, u32, u32, u32, u32, u64)
                let cmd_buf = hw.MakeUxDmaBuf(
                    cap_handle = buf_cap,
                    buffer_id = buf_id,
                    generation = buf_gen,
                    byte_length = 65536u32,
                    permissions = 24u16,
                    owner_actor_id = 0u32)
                let fb_buf = hw.MakeUxDmaBuf(
                    cap_handle = fb_cap,
                    buffer_id = fb_id,
                    generation = fb_gen,
                    byte_length = fb_len,
                    permissions = 24u16,
                    owner_actor_id = 0u32)

                var w = comp.NewH3dcWriter(
                    buf = cmd_buf,
                    width = 640u32,
                    height = 480u32,
                    clear_rgba = comp.PackRgba(r = 12u32, g = 14u32, b = 22u32, a = 255u32))

                let st = gov.NewGovernanceDisclosureState()
                let _ = st.BeginDomainJoinConsent(
                    domain_id = 77u32,
                    domain_kind = gov.GovDomainKindOrgHosted(),
                    has_anchor = true,
                    threshold_m = 3u8,
                    total_n = 5u8,
                    anchor_hint = 0xABCD_1234u64)

                // Record 1 sealed row (disclosed at 10_000) and 1 later row (disclosed at 50_000).
                let _ = st.RecordTransparencyLogRow(
                    commit_hint = 0x1001u64, target_hint = 0x2002u64,
                    not_after_ticks = 10_000u64, requested_sealed_until_ticks = 10_000u64, rotated = true)
                let _ = st.RecordTransparencyLogRow(
                    commit_hint = 0x3003u64, target_hint = 0x4004u64,
                    not_after_ticks = 50_000u64, requested_sealed_until_ticks = 50_000u64, rotated = false)

                if show_rotation_banner then
                    st.TriggerPostExpiryRotationNotice(epoch_id = 42u64, key_gen = 2u32)
                end

                // 1. Emit BOTH Personal Private E2E badge and Org 3-of-5 Compliance Anchor badge!
                let c_pers = gov.EmitComplianceBadge(
                    w = borrow! w, badge_kind = gov.BadgeKindPersonalPrivateE2E(),
                    threshold_m = 0u8, total_n = 0u8,
                    x = 16, y = 16, width = 220, height = 28, theme_kind = sg.ThemeDarkDrafting())
                let c_org = gov.EmitComplianceBadge(
                    w = borrow! w, badge_kind = gov.BadgeKindOrgComplianceAnchored(),
                    threshold_m = 3u8, total_n = 5u8,
                    x = 250, y = 16, width = 260, height = 28, theme_kind = sg.ThemeDarkDrafting())

                // 2. Emit Pre-Join Domain Compliance Consent Modal Card!
                let c_modal = gov.EmitPreJoinConsentCard(
                    w = borrow! w, st = borrow! st,
                    x = 16, y = 60, width = 360, height = 140, theme_kind = sg.ThemeDarkDrafting())

                // 3. Emit Warrant Transparency Log Panel at `now_ticks`!
                let c_log = gov.EmitTransparencyLogPanel(
                    w = borrow! w, st = borrow! st, now_ticks = now_ticks,
                    x = 16, y = 216, width = 360, height = 220, theme_kind = sg.ThemeDarkDrafting())

                let (fin_ok, total_bytes) = w.Finalize()
                if not fin_ok then
                    ret (false, c_pers, c_org, c_modal, c_log, 0u64)
                end

                // Submit finalized H3DC v1 command buffer directly to live DisplayEdgeActor on silicon!
                let (sub_st, cmds_exec) = hw.DisplaySubmitCommandList(
                    display_cap = display_cap,
                    cmd_buf = cmd_buf,
                    fb_buf = fb_buf,
                    cmd_byte_len = total_bytes,
                    present_flags = hw.DisplayPresentImmediateFlag())
                ret (sub_st == 0u32, c_pers, c_org, c_modal, c_log, cmds_exec)
            end

            func Main yields bool ret true end
            """;

        var linked = NativeUxShellCatalog.CompileAndLinkWithUxShell(
            driver,
            driverNamespace: "gov_h3dc_driver",
            extraRootTemplates: ["Main", "EmitGovernanceDisclosureScene"]);
        var container = linked.Container!;
        Assert.True(IsaValidator.Validate(container, new ValidationOptions(VerifyContentHashes: true, AllowPrivilegedCapConstruction: false)).IsSuccess);

        var cfg = SimulatorConfig.FromProfile(ChipProfileKind.DesktopNative, maxSteps: 10_000_000, enableSpilling: false);
        var sim = new ChipSimulator(container, cfg);
        var bus = new PeripheralBus(sim, enableReplayRecording: false);
        var display = new DisplayEdgeActor(
            bus.Directory.AllocatePeripheralActorId(),
            bus.Buffers,
            sim.ClockActor,
            features: DisplayFeatures.CommandList | DisplayFeatures.DirtyRect | DisplayFeatures.Mailbox | DisplayFeatures.DynamicResize | DisplayFeatures.HotplugConnector);
        var dDesc = bus.AttachPeripheral(display);
        Assert.True(bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, dDesc.DeviceId).Succeeded);
        Assert.True(display.SetDynamicViewportSize(640, 480));

        var fbSize = (ulong)display.ActiveMode.StrideBytes * display.ActiveMode.Height;
        Assert.True(bus.Buffers.TryAllocate(0, 65536, CapPermissions.Read | CapPermissions.Write, 8 * 1024 * 1024, out var cmdBuf, out _));
        Assert.True(bus.Buffers.TryAllocate(0, fbSize, CapPermissions.Read | CapPermissions.Write, 8 * 1024 * 1024, out var fbCap, out _));
        var emitIdx = FindTemplate(container, "EmitGovernanceDisclosureScene");

        (bool FinOk, uint CPers, uint COrg, uint CModal, uint CLog, ulong CmdsExec) RunScene(ulong nowTicks, bool showBanner)
        {
            var t0 = sim.GetTile(0);
            t0.ResetTileGraph();
            var dispCap = sim.CreateBootCapability(0, display.ActorId, CapPermissions.All);
            var bufCap = sim.CreateBufferCapability(0, cmdBuf.BufferId, cmdBuf.Generation, CapPermissions.Read | CapPermissions.Write);
            var fbRawCap = sim.CreateBufferCapability(0, fbCap.BufferId, fbCap.Generation, CapPermissions.Read | CapPermissions.Write);
            var args = PackTuple(t0, [
                dispCap,
                bufCap,
                t0.AllocateImmU32Node(cmdBuf.BufferId),
                t0.AllocateImmU32Node(cmdBuf.Generation),
                fbRawCap,
                t0.AllocateImmU32Node(fbCap.BufferId),
                t0.AllocateImmU32Node(fbCap.Generation),
                t0.AllocateImmU32Node((uint)fbCap.ByteLength),
                t0.AllocateNum64U64Node(nowTicks),
                t0.AllocateImmU32Node(showBanner ? 1u : 0u),
            ]);
            t0.LoadTemplateWithRoots(emitIdx, [PortValue.FromSlot(args, PortSlot.Principal), PortValue.FromRoot(0)]);
            var res = sim.RunParallel(maxSteps: 10_000_000, epochBatchSize: 128);
            Assert.True(res.ReachedNormalForm, "EmitGovernanceDisclosureScene did not reach normal form.");
            var v = sim.ReadRootValue(0);
            return (
                v.Left!.AsBool(),
                v.Right!.Left!.AsU32(),
                v.Right.Right!.Left!.AsU32(),
                v.Right.Right.Right!.Left!.AsU32(),
                v.Right.Right.Right.Right!.Left!.AsU32(),
                v.Right.Right.Right.Right.Right!.AsU64());
        }

        // Run A: Before sealing deadlines (now=5000), banner off -> sealed rows MUST NOT be emitted into H3DC!
        var sealedRun = RunScene(nowTicks: 5_000UL, showBanner: false);
        Assert.True(sealedRun.FinOk);
        Assert.True(sealedRun.CPers > 3u);
        Assert.True(sealedRun.COrg > 3u);
        Assert.True(sealedRun.CModal > 5u);
        Assert.True(sealedRun.CLog > 2u);
        Assert.Equal((ulong)(sealedRun.CPers + sealedRun.COrg + sealedRun.CModal + sealedRun.CLog), sealedRun.CmdsExec);

        // Run B: After both rows unseal (now=60_000) + rotation banner active -> strictly MORE H3DC log commands emitted!
        var unsealedRun = RunScene(nowTicks: 60_000UL, showBanner: true);
        Assert.True(unsealedRun.FinOk);
        Assert.True(unsealedRun.CLog > sealedRun.CLog, $"Expected unsealed+banner log cmds ({unsealedRun.CLog}) > sealed log cmds ({sealedRun.CLog}).");

        // Verify valid "H3DC" v1 header and exact command count executed by hardware DisplayEdgeActor!
        var hdrBytes = new byte[32];
        Assert.True(bus.Buffers.TryReadComputeBytes(cmdBuf, 0, hdrBytes, out _));
        Assert.Equal(0x4344_3348u, BinaryPrimitives.ReadUInt32LittleEndian(hdrBytes.AsSpan(0, 4)));
        var totalCmds = BinaryPrimitives.ReadUInt32LittleEndian(hdrBytes.AsSpan(20, 4));
        Assert.Equal(unsealedRun.CPers + unsealedRun.COrg + unsealedRun.CModal + unsealedRun.CLog, totalCmds);
        Assert.Equal((ulong)totalCmds, unsealedRun.CmdsExec);

        // Confirm real non-background pixels were rasterized onto the hardware framebuffer!
        display.CopyFrontBufferSnapshot(out _, out var fbBytes);
        var nonBgPixels = 0;
        for (var i = 0; i < fbBytes.Length; i += 4)
        {
            if (fbBytes[i] != 12 || fbBytes[i + 1] != 14 || fbBytes[i + 2] != 22)
            {
                nonBgPixels++;
            }
        }

        Assert.True(nonBgPixels > 5000, $"Expected > 5000 rendered UI pixels, got {nonBgPixels}.");
    }

    [Fact]
    public void AuditRegression_SealedEarlierSlot_ProducesBitIdenticalH3dcAndFramebuffer_ZeroExistenceLeak_OnChip()
    {
        // Pass-1 Audit #4: Slot 0 sealed + Slot 1 disclosed MUST render "WARRANT 0" (NOT "WARRANT 1"),
        // producing a BIT-IDENTICAL H3DC command buffer and framebuffer SHA-256 compared to a state
        // containing ONLY a single disclosed row at Slot 0 (zero sealed-warrant existence side-channel!).
        const string driver = """
            import ux/hw_bridge as hw
            import ux/scene_graph as sg
            import ux/h3dc_compositor as comp
            import ux/governance_disclosure as gov

            func EmitLogOnly
                display_cap : u64
                buf_cap : u64
                buf_id : u32
                buf_gen : u32
                fb_cap : u64
                fb_id : u32
                fb_gen : u32
                fb_len : u32
                include_sealed_slot0 : bool
            yields (bool, u32)
                let cmd_buf = hw.MakeUxDmaBuf(
                    cap_handle = buf_cap, buffer_id = buf_id, generation = buf_gen,
                    byte_length = 65536u32, permissions = 24u16, owner_actor_id = 0u32)
                let fb_buf = hw.MakeUxDmaBuf(
                    cap_handle = fb_cap, buffer_id = fb_id, generation = fb_gen,
                    byte_length = fb_len, permissions = 24u16, owner_actor_id = 0u32)

                var w = comp.NewH3dcWriter(
                    buf = cmd_buf, width = 400u32, height = 240u32,
                    clear_rgba = comp.PackRgba(r = 12u32, g = 14u32, b = 22u32, a = 255u32))

                let st = gov.NewGovernanceDisclosureState()
                if include_sealed_slot0 then
                    // Slot 0 is STILL SEALED at now_ticks = 20_000 (sealed_until = 90_000)!
                    let _ = st.RecordTransparencyLogRow(
                        commit_hint = 0x9999u64, target_hint = 0x8888u64,
                        not_after_ticks = 50_000u64, requested_sealed_until_ticks = 90_000u64, rotated = false)
                end
                // Disclosed row (slot 1 when include_sealed_slot0 == true, slot 0 when false)!
                let _ = st.RecordTransparencyLogRow(
                    commit_hint = 0x1001u64, target_hint = 0x2002u64,
                    not_after_ticks = 10_000u64, requested_sealed_until_ticks = 10_000u64, rotated = true)

                let _ = gov.EmitTransparencyLogPanel(
                    w = borrow! w, st = borrow! st, now_ticks = 20_000u64,
                    x = 12, y = 12, width = 360, height = 200, theme_kind = sg.ThemeDarkDrafting())
                let (fin_ok, total_bytes) = w.Finalize()
                if not fin_ok then
                    ret (false, 0u32)
                end
                let (sub_st, _) = hw.DisplaySubmitCommandList(
                    display_cap = display_cap, cmd_buf = cmd_buf, fb_buf = fb_buf,
                    cmd_byte_len = total_bytes, present_flags = hw.DisplayPresentImmediateFlag())
                ret (sub_st == 0u32, total_bytes)
            end

            func Main yields bool ret true end
            """;

        var linked = NativeUxShellCatalog.CompileAndLinkWithUxShell(
            driver,
            driverNamespace: "gov_seal_noleak_driver",
            extraRootTemplates: ["Main", "EmitLogOnly"]);
        var container = linked.Container!;
        Assert.True(IsaValidator.Validate(container, new ValidationOptions(VerifyContentHashes: true, AllowPrivilegedCapConstruction: false)).IsSuccess);

        (byte[] H3dcBytes, ContentHash FbHash) RunVariant(bool includeSealedSlot0)
        {
            var cfg = SimulatorConfig.FromProfile(ChipProfileKind.DesktopNative, maxSteps: 10_000_000, enableSpilling: false);
            var sim = new ChipSimulator(container, cfg);
            var bus = new PeripheralBus(sim, enableReplayRecording: false);
            var display = new DisplayEdgeActor(
                bus.Directory.AllocatePeripheralActorId(),
                bus.Buffers,
                sim.ClockActor,
                features: DisplayFeatures.CommandList | DisplayFeatures.DirtyRect | DisplayFeatures.Mailbox | DisplayFeatures.DynamicResize | DisplayFeatures.HotplugConnector);
            var dDesc = bus.AttachPeripheral(display);
            Assert.True(bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, dDesc.DeviceId).Succeeded);
            Assert.True(display.SetDynamicViewportSize(400, 240));

            var fbSize = (ulong)display.ActiveMode.StrideBytes * display.ActiveMode.Height;
            Assert.True(bus.Buffers.TryAllocate(0, 65536, CapPermissions.Read | CapPermissions.Write, 8 * 1024 * 1024, out var cmdBuf, out _));
            Assert.True(bus.Buffers.TryAllocate(0, fbSize, CapPermissions.Read | CapPermissions.Write, 8 * 1024 * 1024, out var fbCap, out _));

            var t0 = sim.GetTile(0);
            var args = PackTuple(t0, [
                sim.CreateBootCapability(0, display.ActorId, CapPermissions.All),
                sim.CreateBufferCapability(0, cmdBuf.BufferId, cmdBuf.Generation, CapPermissions.Read | CapPermissions.Write),
                t0.AllocateImmU32Node(cmdBuf.BufferId),
                t0.AllocateImmU32Node(cmdBuf.Generation),
                sim.CreateBufferCapability(0, fbCap.BufferId, fbCap.Generation, CapPermissions.Read | CapPermissions.Write),
                t0.AllocateImmU32Node(fbCap.BufferId),
                t0.AllocateImmU32Node(fbCap.Generation),
                t0.AllocateImmU32Node((uint)fbCap.ByteLength),
                t0.AllocateImmU32Node(includeSealedSlot0 ? 1u : 0u),
            ]);
            t0.LoadTemplateWithRoots(FindTemplate(container, "EmitLogOnly"), [PortValue.FromSlot(args, PortSlot.Principal), PortValue.FromRoot(0)]);
            var res = sim.RunParallel(maxSteps: 10_000_000, epochBatchSize: 128);
            Assert.True(res.ReachedNormalForm);
            var v = sim.ReadRootValue(0);
            Assert.True(v.Left!.AsBool());
            var totalBytes = v.Right!.AsU32();
            Assert.True(totalBytes > 32u);

            var h3dc = new byte[totalBytes];
            Assert.True(bus.Buffers.TryReadComputeBytes(cmdBuf, 0, h3dc, out _));
            return (h3dc, display.ComputeFrontBufferSha256());
        }

        var withSealedSlot0 = RunVariant(includeSealedSlot0: true);
        var withoutSealedSlot0 = RunVariant(includeSealedSlot0: false);

        // Exact byte-for-byte H3DC & pixel-for-pixel framebuffer identity proves ZERO sealed-slot existence side-channel!
        Assert.Equal(withoutSealedSlot0.H3dcBytes, withSealedSlot0.H3dcBytes);
        Assert.Equal(withoutSealedSlot0.FbHash, withSealedSlot0.FbHash);
    }
}
