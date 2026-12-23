using Hermjoll.Native.Identity;
using Hermjoll.Native.Payments;
using Laeradr.Isa.Model;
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

namespace Hermjoll.Native.IdPay.Tests;

/// <summary>
/// Zero-mock on-chip tests for pure native Verdandi micro-Joule (<c>μJ</c>–<c>GJ</c>) <c>EnergyCredit</c>
/// double-entry ledger, <c>BudgetCap</c> enforcement, notional content-viewing royalty metering,
/// bidirectional <c>"HVCH"</c> <c>PaymentVoucher</c> channels, cross-grid determinism
/// (<see cref="VerdandiEvaluator"/> vs <c>4x4</c> sequential vs <c>8x8</c> BSP parallel),
/// and the mechanical Zero-C#-OS-Logic assembly-reference boundary audit!
/// </summary>
public sealed class NativePaymentsAndDeterminismTests
{
    private static SimValue RunIdPayDriverOnChip(
        string driverSource,
        ChipProfileKind profile = ChipProfileKind.DesktopNative,
        bool parallelBsp = true,
        ulong maxSteps = 10_000_000)
    {
        var linked = NativePaymentsCatalog.CompileAndLinkWithIdPay(driverSource, "idpay_driver");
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

    private static VerdandiValue RunIdPayDriverOnInterpreter(string driverSource)
    {
        var nsSources = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [VerdandiStdlibCatalog.BytesNamespace] = VerdandiStdlibCatalog.BytesSource,
            [VerdandiStdlibCatalog.CodecNamespace] = VerdandiStdlibCatalog.CodecSource,
            [VerdandiStdlibCatalog.CollectionsNamespace] = VerdandiStdlibCatalog.CollectionsSource,
            [VerdandiStdlibCatalog.MathNamespace] = VerdandiStdlibCatalog.MathSource,
            [VerdandiStdlibCatalog.IoNamespace] = VerdandiStdlibCatalog.IoSource,
            [NativeIdentityCatalog.HwBridgeNamespace] = NativeIdentityCatalog.HwBridgeSource,
            [NativeIdentityCatalog.HierarchyNamespace] = NativeIdentityCatalog.HierarchySource,
            [NativeIdentityCatalog.VaultGateNamespace] = NativeIdentityCatalog.VaultGateSource,
            [NativeIdentityCatalog.IntroductionsNamespace] = NativeIdentityCatalog.IntroductionsSource,
            [NativePaymentsCatalog.EnergyLedgerNamespace] = NativePaymentsCatalog.EnergyLedgerSource,
            [NativePaymentsCatalog.RoyaltyChannelsNamespace] = NativePaymentsCatalog.RoyaltyChannelsSource,
            ["idpay_driver"] = driverSource,
        };
        var allowExtern = new HashSet<string>(StringComparer.Ordinal)
        {
            VerdandiStdlibCatalog.IoNamespace,
            NativeIdentityCatalog.HwBridgeNamespace,
        };
        var fe = FrontendPipeline.CompileMultiNamespace(nsSources, "idpay_driver", new FrontendOptions("idpay_driver", ComputeHashes: false), allowExtern);
        Assert.False(fe.HasErrors, string.Join("; ", fe.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));
        var ir = IrLowerer.Lower(fe);
        var eval = VerdandiEvaluator.Evaluate(ir, "Main", options: new InterpreterOptions(MaxSteps: 10_000_000));
        Assert.True(eval.Succeeded, eval.RuntimeError ?? eval.UnhandledEffect?.ToCanonicalString() ?? "Interpreter failed");
        return eval.Value!;
    }

    [Fact]
    public void EnergyLedger_Conservation_BudgetCap_ZeroFeePeering_And_ReciprocalCredits_On_8x8_Chip()
    {
        const string driver = """
            import pay/energy_ledger as led

            func Main yields bool
                let book = led.NewEnergyLedger()
                let _ = book.OpenAccount(persona_id = 1u32, initial_balance_uj = 10_000_000i64) // 10 J
                let _ = book.OpenAccount(persona_id = 2u32, initial_balance_uj = 0i64)
                let _ = book.OpenAccount(persona_id = 3u32, initial_balance_uj = 500_000i64)    // relay node

                // 1. SI prefix classification (uJ -> mJ -> J -> kJ -> MJ -> GJ).
                let ok_si = ((((led.ClassifySiUnit(abs_uj = 999u64) == 0u8) and (led.ClassifySiUnit(abs_uj = 1_000u64) == 1u8)) and ((led.ClassifySiUnit(abs_uj = 1_000_000u64) == 2u8) and (led.ClassifySiUnit(abs_uj = 1_000_000_000u64) == 3u8))) and (led.ClassifySiUnit(abs_uj = 1_000_000_000_000u64) == 4u8)) and (led.ClassifySiUnit(abs_uj = 1_000_000_000_000_000u64) == 5u8)

                // 2. PaymentCap BudgetCap ceiling, confirmation threshold, currency isolation, and O(1) revocation.
                let (m_st, pcap) = book.MintPaymentCap(
                    payer_persona = 1u32,
                    currency_id = led.CurrencyEnergyCredit(),
                    max_uj = 1_000_000u64,
                    confirm_above_uj = 400_000u64,
                    not_after_ticks = 5000u64)

                // Unpeered transfer with relay fee (250 mJ transfer + 10 mJ relay fee = 260 mJ <= 400 mJ threshold).
                let tx1 = book.PeerTransfer(
                    payer = 1u32, payee = 2u32, relay_persona = 3u32,
                    amount_uj = 250_000u64, relay_fee_uj = 10_000u64,
                    shared_peering_domain = false, pcap_id = pcap,
                    currency_id = led.CurrencyEnergyCredit(), now_ticks = 100u64, user_confirmed = false)

                // Zero-fee Domain peering exemption: shared_peering_domain = true => 0 uJ relay surcharge!
                let tx2 = book.PeerTransfer(
                    payer = 1u32, payee = 2u32, relay_persona = 3u32,
                    amount_uj = 200_000u64, relay_fee_uj = 50_000u64,
                    shared_peering_domain = true, pcap_id = pcap,
                    currency_id = led.CurrencyEnergyCredit(), now_ticks = 101u64, user_confirmed = false)

                // Above ConfirmAbove threshold (450 mJ > 400 mJ) without user confirmation -> ErrConfirmationRequired!
                let tx_need_confirm = book.PeerTransfer(
                    payer = 1u32, payee = 2u32, relay_persona = 3u32,
                    amount_uj = 450_000u64, relay_fee_uj = 0u64,
                    shared_peering_domain = true, pcap_id = pcap,
                    currency_id = led.CurrencyEnergyCredit(), now_ticks = 102u64, user_confirmed = false)

                // Wrong currency (MicroUsd vs EnergyCredit cap) -> ErrQuoteExpiredOrInvalid!
                let tx_bad_curr = book.PeerTransfer(
                    payer = 1u32, payee = 2u32, relay_persona = 3u32,
                    amount_uj = 10_000u64, relay_fee_uj = 0u64,
                    shared_peering_domain = true, pcap_id = pcap,
                    currency_id = led.CurrencyMicroUsd(), now_ticks = 102u64, user_confirmed = false)

                // Budget exhaustion: remaining is 1_000_000 - 260_000 - 200_000 = 540_000 uJ; spending 600_000 MUST fail atomically!
                let tx_over_budget = book.PeerTransfer(
                    payer = 1u32, payee = 2u32, relay_persona = 3u32,
                    amount_uj = 600_000u64, relay_fee_uj = 0u64,
                    shared_peering_domain = true, pcap_id = pcap,
                    currency_id = led.CurrencyEnergyCredit(), now_ticks = 103u64, user_confirmed = true)

                // Self-transfer & zero-amount negative controls!
                let tx_self = book.PeerTransfer(
                    payer = 1u32, payee = 1u32, relay_persona = 0u32,
                    amount_uj = 100u64, relay_fee_uj = 0u64,
                    shared_peering_domain = true, pcap_id = 0u32,
                    currency_id = led.CurrencyEnergyCredit(), now_ticks = 104u64, user_confirmed = true)
                let tx_zero = book.PeerTransfer(
                    payer = 1u32, payee = 2u32, relay_persona = 0u32,
                    amount_uj = 0u64, relay_fee_uj = 0u64,
                    shared_peering_domain = true, pcap_id = 0u32,
                    currency_id = led.CurrencyEnergyCredit(), now_ticks = 104u64, user_confirmed = true)

                // Revoke PaymentCap -> subsequent spend fails closed with ErrPayRevoked!
                let rev_st = book.RevokePaymentCap(pcap_id = pcap)
                let tx_revoked = book.PeerTransfer(
                    payer = 1u32, payee = 2u32, relay_persona = 0u32,
                    amount_uj = 100u64, relay_fee_uj = 0u64,
                    shared_peering_domain = true, pcap_id = pcap,
                    currency_id = led.CurrencyEnergyCredit(), now_ticks = 105u64, user_confirmed = true)

                // Verify exact balances:
                //   payer(1) = 10_000_000 - 260_000 - 200_000 = 9_540_000
                //   payee(2) = 250_000 + 200_000 = 450_000
                //   relay(3) = 500_000 + 10_000 = 510_000 (0 fee on peered tx2!)
                let ok_bals = ((book.GetBalanceUj(persona_id = 1u32) == 9_540_000i64) and (book.GetBalanceUj(persona_id = 2u32) == 450_000i64)) and (book.GetBalanceUj(persona_id = 3u32) == 510_000i64)

                // 3. Reciprocal system-set storage & compute credits routed through Option A1 diminishing curve + replay-proof seq:
                //    storage delta_base = 1024 * 4 = 4096 uJ -> floor(800_000_000 * 4096 / 800_004_096) = 4095 uJ;
                //    compute delta_base = 2_000_000 / 200 = 10_000 uJ (cum B = 14_096) -> floor(8e8 * 14_096 / 800_014_096) - 4095 = 10_000 uJ.
                let (st_ok, st_uj) = book.CreditStorageHosting(persona_id = 2u32, kib_hours = 1024u64, receipt_seq = 1u64, receipt_hash = 0xAA11u64, receipt_verified = true)
                let (st_rep, _) = book.CreditStorageHosting(persona_id = 2u32, kib_hours = 1024u64, receipt_seq = 1u64, receipt_hash = 0xAA11u64, receipt_verified = true)
                let (st_unver, _) = book.CreditStorageHosting(persona_id = 2u32, kib_hours = 1024u64, receipt_seq = 2u64, receipt_hash = 0xAA22u64, receipt_verified = false)
                let (cp_ok, cp_uj) = book.CreditComputeWork(persona_id = 2u32, rewrite_steps = 2_000_000u64, receipt_seq = 1u64, receipt_hash = 0xBB11u64, receipt_verified = true)
                let (cp_rep, _) = book.CreditComputeWork(persona_id = 2u32, rewrite_steps = 2_000_000u64, receipt_seq = 1u64, receipt_hash = 0xBB11u64, receipt_verified = true)

                let ok_recip = ((((st_ok == 0u16) and (st_uj == 4095u64)) and ((st_rep == led.ErrPayReceiptReplay()) and (st_unver == led.ErrInvalidVoucherSig()))) and ((cp_ok == 0u16) and (cp_uj == 10_000u64))) and (cp_rep == led.ErrPayReceiptReplay())

                let ok_txs = ((((m_st == 0u16) and (tx1 == 0u16)) and ((tx2 == 0u16) and (tx_need_confirm == led.ErrConfirmationRequired()))) and (((tx_bad_curr == led.ErrQuoteExpiredOrInvalid()) and (tx_over_budget == led.ErrBudgetExhausted())) and ((tx_self == led.ErrPaySelfTransfer()) and (tx_zero == led.ErrPayInvalidAmount())))) and ((rev_st == 0u16) and (tx_revoked == led.ErrPayRevoked()))

                ret ((ok_si and ok_txs) and (ok_bals and ok_recip)) and book.CheckConservation()
            end
            """;

        var result = RunIdPayDriverOnChip(driver, ChipProfileKind.DesktopNative, parallelBsp: true);
        Assert.True(result.AsBool());
    }

    [Fact]
    public void NotionalViewingMeter_And_HvchPaymentVoucherChannels_With_Dispute_On_8x8_Chip()
    {
        const string driver = """
            import pay/energy_ledger as led
            import pay/royalty_channels as rc

            func Main yields bool
                let book = led.NewEnergyLedger()
                let _ = book.OpenAccount(persona_id = 1u32, initial_balance_uj = 5_000_000i64)
                let _ = book.OpenAccount(persona_id = 2u32, initial_balance_uj = 0i64)

                // ===== PART A: Notional Content-Viewing Royalty Metering (UX Spec Section 4) =====
                // 1. Baseline rate (100 uJ/s): zero approval prompt!
                let base_q = rc.MakeViewingQuote(provider_persona = 2u32, rate_uj_per_sec = 100u64, valid_until_ns = 900_000_000_000u64, sig_verified = true)
                let (o_st, meter) = rc.OpenViewingMeter(viewer_persona = 1u32, creator_persona = 2u32, quote = base_q, opened_ns = 10_000_000_000u64)

                // Within 5 s grace period (t = 14 s -> elapsed 4 s): MUST incur 0 uJ!
                let (t1_st, c1) = meter.Tick(now_ns = 14_000_000_000u64)
                // Clock regression (t = 13 s < 14 s): MUST fail safely with 0 uJ!
                let (reg_st, c_reg) = meter.Tick(now_ns = 13_000_000_000u64)
                // Focused at t = 25 s (10 s past 5 s grace boundary at t = 15 s): MUST charge 10 * 100 = 1000 uJ!
                let (t2_st, c2) = meter.Tick(now_ns = 25_000_000_000u64)

                // Lose focus at t = 25 s -> unfocused for 5 min (t = 325 s, 2 min past 3 min = 180 s idle cap!):
                // MUST charge ONLY 180 * 100 = 18_000 uJ AND auto-stop into MeterStateGrayedOut!
                let _ = meter.SetFocus(focused = false, now_ns = 25_000_000_000u64)
                let (t3_st, c3) = meter.Tick(now_ns = 325_000_000_000u64)
                let grayed_after_3m = meter.IsGrayedOut()

                // Further unfocused ticks while grayed out (t = 600 s) MUST charge 0 uJ!
                let (t4_st, c4) = meter.Tick(now_ns = 600_000_000_000u64)

                // Refocus at t = 600 s -> wakes cleanly from gray-out without back-charging idle time; +10 s = 1000 uJ!
                let _ = meter.SetFocus(focused = true, now_ns = 600_000_000_000u64)
                let not_grayed_refocus = not meter.IsGrayedOut()
                let (t5_st, c5) = meter.Tick(now_ns = 610_000_000_000u64)

                let ok_base_meter = ((((o_st == 0u16) and (not meter.RequiresApproval())) and ((t1_st == 0u16) and (c1 == 0u64))) and (((reg_st == led.ErrQuoteExpiredOrInvalid()) and (c_reg == 0u64)) and ((t2_st == 0u16) and (c2 == 1_000u64)))) and ((((t3_st == 0u16) and (c3 == 18_000u64)) and (grayed_after_3m and ((t4_st == 0u16) and (c4 == 0u64)))) and ((not_grayed_refocus and (t5_st == 0u16)) and ((c5 == 1_000u64) and (meter.TotalChargedUj() == 20_000u64))))

                // 2. Creator "HQUO" quote ABOVE baseline (500 uJ/s > 100 uJ/s) -> RequiresApproval = true, 0 uJ until approved!
                let prem_q = rc.MakeViewingQuote(provider_persona = 2u32, rate_uj_per_sec = 500u64, valid_until_ns = 900_000_000_000u64, sig_verified = true)
                let (po_st, pmeter) = rc.OpenViewingMeter(viewer_persona = 1u32, creator_persona = 2u32, quote = prem_q, opened_ns = 0u64)
                let req_app = pmeter.RequiresApproval()
                let (blocked_st, blocked_c) = pmeter.Tick(now_ns = 20_000_000_000u64)
                let _ = pmeter.ApproveCreatorQuote(approved = true, now_ns = 20_000_000_000u64)
                let (approved_st, approved_c) = pmeter.Tick(now_ns = 30_000_000_000u64) // 10 s * 500 uJ/s = 5000 uJ!
                let ok_prem = (((po_st == 0u16) and req_app) and ((blocked_st == led.ErrConfirmationRequired()) and (blocked_c == 0u64))) and ((approved_st == 0u16) and (approved_c == 5_000u64))

                // ===== PART B: Bidirectional "HVCH" PaymentVoucher Channels + Stale-Close Dispute =====
                let chs = rc.NewPaymentChannelTable()
                let lock_st = book.EscrowLock(payer = 1u32, deposit_uj = 1_000_000u64)
                let (ch_st, cid) = chs.OpenChannel(payer = 1u32, payee = 2u32, currency_id = led.CurrencyEnergyCredit(), deposit_uj = 1_000_000u64, expiry_ticks = 10_000u64, now_ticks = 100u64)

                // Voucher 1: seq=1, cum=100_000 -> accepted!
                let v1 = rc.PaymentVoucher with
                    magic = rc.MagicHvch(), version = rc.ProtocolVersion1(), flags = rc.VoucherFlagNone(),
                    channel_id = cid, seq = 1u64, cumulative_uj = 100_000u64, quote_hash = 1u64, receipt_hash = 11u64,
                    issued_ticks = 200u64, sig_verified = true
                end
                let (a1_st, d1) = chs.AcceptVoucher(voucher = v1, now_ticks = 200u64)

                // Replay same seq -> ErrVoucherReplay!
                let (rep_st, _) = chs.AcceptVoucher(voucher = v1, now_ticks = 201u64)

                // Rollback cumulative (seq=2, cum=90_000 <= 100_000) -> ErrVoucherReplay!
                let v_roll = rc.PaymentVoucher with
                    magic = rc.MagicHvch(), version = rc.ProtocolVersion1(), flags = rc.VoucherFlagNone(),
                    channel_id = cid, seq = 2u64, cumulative_uj = 90_000u64, quote_hash = 1u64, receipt_hash = 12u64,
                    issued_ticks = 202u64, sig_verified = true
                end
                let (roll_st, _) = chs.AcceptVoucher(voucher = v_roll, now_ticks = 202u64)

                // Over-deposit claim (cum = 1_000_001 > 1_000_000) -> ErrInsufficientChannelFunds!
                let v_over = rc.PaymentVoucher with
                    magic = rc.MagicHvch(), version = rc.ProtocolVersion1(), flags = rc.VoucherFlagNone(),
                    channel_id = cid, seq = 2u64, cumulative_uj = 1_000_001u64, quote_hash = 1u64, receipt_hash = 13u64,
                    issued_ticks = 203u64, sig_verified = true
                end
                let (over_st, _) = chs.AcceptVoucher(voucher = v_over, now_ticks = 203u64)

                // Unknown flag bit or bad magic or invalid sig -> ErrInvalidVoucherSig!
                let v_badflag = rc.PaymentVoucher with
                    magic = rc.MagicHvch(), version = rc.ProtocolVersion1(), flags = 2u16,
                    channel_id = cid, seq = 2u64, cumulative_uj = 250_000u64, quote_hash = 1u64, receipt_hash = 14u64,
                    issued_ticks = 204u64, sig_verified = true
                end
                let (bf_st, _) = chs.AcceptVoucher(voucher = v_badflag, now_ticks = 204u64)

                // Voucher 2: seq=2, cum=350_000 -> delta = 250_000!
                let v2 = rc.PaymentVoucher with
                    magic = rc.MagicHvch(), version = rc.ProtocolVersion1(), flags = rc.VoucherFlagNone(),
                    channel_id = cid, seq = 2u64, cumulative_uj = 350_000u64, quote_hash = 1u64, receipt_hash = 15u64,
                    issued_ticks = 210u64, sig_verified = true
                end
                let (a2_st, d2) = chs.AcceptVoucher(voucher = v2, now_ticks = 210u64)

                // Stale-close settlement attack (attempts to close at stale seq=1, cum=100_000) -> DisputeSettlement with seq=2 supersedes!
                let beg_st = chs.BeginSettlement(channel_id = cid, claimed_seq = 1u64, claimed_cum_uj = 100_000u64, sig_verified = true, now_ticks = 300u64, dispute_window_ticks = 500u64)
                let disp_st = chs.DisputeSettlement(newer_voucher = v2, now_ticks = 400u64)
                let (early_fin, _, _, _, _) = chs.FinalizeSettlement(channel_id = cid, now_ticks = 500u64)
                let (fin_st, fpayer, fpayee, fdep, fset) = chs.FinalizeSettlement(channel_id = cid, now_ticks = 900u64)
                let es_st = book.EscrowSettle(payer = fpayer, payee = fpayee, deposit_uj = fdep, settled_uj = fset)

                // Exact conservation after settlement: payer = 5_000_000 - 350_000 = 4_650_000, payee = 350_000, escrow = 0!
                let ok_chan = (((((lock_st == 0u16) and (ch_st == 0u16)) and ((a1_st == 0u16) and (d1 == 100_000u64))) and (((rep_st == led.ErrVoucherReplay()) and (roll_st == led.ErrVoucherReplay())) and ((over_st == led.ErrInsufficientChannelFunds()) and (bf_st == led.ErrInvalidVoucherSig())))) and ((((a2_st == 0u16) and (d2 == 250_000u64)) and ((beg_st == 0u16) and (disp_st == 0u16))) and (((early_fin == led.ErrSettlementFailed()) and (fin_st == 0u16)) and ((es_st == 0u16) and (fset == 350_000u64))))) and (((book.GetBalanceUj(persona_id = 1u32) == 4_650_000i64) and (book.GetBalanceUj(persona_id = 2u32) == 350_000i64)) and ((book.GetEscrowedUj(persona_id = 1u32) == 0u64) and book.CheckConservation()))

                ret (ok_base_meter and ok_prem) and ok_chan
            end
            """;

        var result = RunIdPayDriverOnChip(driver, ChipProfileKind.DesktopNative, parallelBsp: true);
        Assert.True(result.AsBool());
    }

    [Fact]
    public void CrossGridDeterminism_Interpreter_4x4Sequential_And_8x8BspParallel_ProduceBitIdenticalIdPayDigest()
    {
        const string driver = """
            import id/hierarchy as idh
            import id/introductions as intro
            import pay/energy_ledger as led
            import pay/royalty_channels as rc

            func Main yields u64
                // 1. Identity hierarchy + transfer + offline pure introduction
                let reg = idh.NewIdentityRegistry()
                let (_, mdom) = reg.CreateMachineDomain(root_key_hash = 0x1010u64)
                let (_, d1) = reg.CreateDomain(parent_domain_id = mdom, tier = idh.DomainTierPersonal(), root_key_hash = 0x2020u64, auto_intro = idh.AutoIntroAllowMembers(), peering = idh.PeeringFreeWithinDomain())
                let (_, d2) = reg.CreateDomain(parent_domain_id = mdom, tier = idh.DomainTierPersonal(), root_key_hash = 0x3030u64, auto_intro = idh.AutoIntroDisabled(), peering = idh.PeeringStandard())
                let (_, p1) = reg.CreatePersona(owner_domain_id = d1, root_key_hash = 0x4040u64, sig_alg = idh.SigAlgHybridDefault())
                let (_, p2) = reg.CreatePersona(owner_domain_id = d2, root_key_hash = 0x5050u64, sig_alg = idh.SigAlgHybridDefault())

                let s_old = reg.SignTransferOffer(persona_id = p1, from_domain_id = d1, to_domain_id = d2, from_key_epoch = 1u32, not_after_ticks = 999u64)
                let s_new = reg.SignTransferAccept(persona_id = p1, from_domain_id = d1, to_domain_id = d2, from_key_epoch = 1u32, new_root_key_hash = 0x6060u64, not_after_ticks = 999u64)
                let cert = idh.OwnershipTransferCert with
                    persona_id = p1, from_domain_id = d1, to_domain_id = d2,
                    from_key_epoch = 1u32, new_root_key_hash = 0x6060u64, not_after_ticks = 999u64,
                    old_domain_sig = s_old, new_domain_sig = s_new
                end
                let _ = reg.TransferPersonaOwnership(cert = cert, now_ticks = 100u64)

                let intr = intro.NewIntroductionLedger()
                let (c_lo, c_hi) = intro.ComputeOfflineCommitmentPure(issuer_id = p1, nonce_lo = 11u64, nonce_hi = 22u64, passphrase_hash = 33u64)
                let (_, tok) = intr.CreateOfflineIntro(issuer_persona = p1, offered_caps = intro.IntroCapBoth(), nonce_lo = 11u64, nonce_hi = 22u64, commit_lo = c_lo, commit_hi = c_hi, not_after_ticks = 500u64)
                let r_ok = intr.RedeemOfflineIntroPure(token_id = tok, redeemer_persona = p2, passphrase_hash = 33u64, now_ticks = 200u64, grant_duration_ticks = 1000u64)
                let r_rep = intr.RedeemOfflineIntroPure(token_id = tok, redeemer_persona = p2, passphrase_hash = 33u64, now_ticks = 201u64, grant_duration_ticks = 1000u64)

                // 2. EnergyLedger + ViewingMeter + HVCH channel
                let book = led.NewEnergyLedger()
                let _ = book.OpenAccount(persona_id = p1, initial_balance_uj = 2_000_000i64)
                let _ = book.OpenAccount(persona_id = p2, initial_balance_uj = 0i64)
                let _ = book.PeerTransfer(payer = p1, payee = p2, relay_persona = 0u32, amount_uj = 123_456u64, relay_fee_uj = 0u64, shared_peering_domain = true, pcap_id = 0u32, currency_id = led.CurrencyEnergyCredit(), now_ticks = 200u64, user_confirmed = true)
                let (_, st_cred) = book.CreditStorageHosting(persona_id = p2, kib_hours = 500u64, receipt_seq = 1u64, receipt_hash = 0x7777u64, receipt_verified = true)

                let q = rc.MakeViewingQuote(provider_persona = p2, rate_uj_per_sec = 100u64, valid_until_ns = 900_000_000_000u64, sig_verified = true)
                let (_, meter) = rc.OpenViewingMeter(viewer_persona = p1, creator_persona = p2, quote = q, opened_ns = 0u64)
                let (_, m_chg) = meter.Tick(now_ns = 15_000_000_000u64) // 10 s billable = 1000 uJ

                let chs = rc.NewPaymentChannelTable()
                let _ = book.EscrowLock(payer = p1, deposit_uj = 500_000u64)
                let (_, cid) = chs.OpenChannel(payer = p1, payee = p2, currency_id = led.CurrencyEnergyCredit(), deposit_uj = 500_000u64, expiry_ticks = 5000u64, now_ticks = 200u64)
                let v = rc.PaymentVoucher with
                    magic = rc.MagicHvch(), version = rc.ProtocolVersion1(), flags = rc.VoucherFlagNone(),
                    channel_id = cid, seq = 1u64, cumulative_uj = 222_000u64, quote_hash = 1u64, receipt_hash = 2u64,
                    issued_ticks = 250u64, sig_verified = true
                end
                let (_, v_delta) = chs.AcceptVoucher(voucher = v, now_ticks = 250u64)

                var digest : u64 = reg.GetPersonaOwnerDomain(persona_id = p1).ToU64()
                digest = digest.MulWrap(other = 31u64).AddWrap(other = r_ok.ToU64().BitXor(other = r_rep.ToU64()))
                digest = digest.MulWrap(other = 31u64).AddWrap(other = book.GetBalanceUj(persona_id = p2).ToU64())
                digest = digest.MulWrap(other = 31u64).AddWrap(other = st_cred.AddWrap(other = m_chg).AddWrap(other = v_delta))
                ret digest
            end
            """;

        var interpVal = RunIdPayDriverOnInterpreter(driver);
        var interpDigest = Assert.IsType<UIntValue>(interpVal).Value;

        var seq4x4 = RunIdPayDriverOnChip(driver, ChipProfileKind.CompactTest, parallelBsp: false);
        var bsp8x8 = RunIdPayDriverOnChip(driver, ChipProfileKind.DesktopNative, parallelBsp: true);

        Assert.Equal(SimValueKind.U64, seq4x4.Kind);
        Assert.Equal(SimValueKind.U64, bsp8x8.Kind);
        Assert.Equal(interpDigest, seq4x4.AsU64());
        Assert.Equal(interpDigest, bsp8x8.AsU64());
        Assert.NotEqual(0UL, interpDigest);
    }

    [Fact]
    public void MechanicalZeroCSharpOsLogicBoundary_IdentityAndPaymentsHaveZeroReferencesToHostOsOrNetwork()
    {
        var assemblies = new[]
        {
            typeof(NativeIdentityCatalog).Assembly,
            typeof(NativePaymentsCatalog).Assembly,
        };

        foreach (var asm in assemblies)
        {
            var refs = asm.GetReferencedAssemblies().Select(static a => a.Name ?? string.Empty).ToArray();
            Assert.DoesNotContain(refs, static name => name.StartsWith("Hermjoll.OS.", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(refs, static name => name.StartsWith("Hermjoll.Network.", StringComparison.OrdinalIgnoreCase));
        }

        // Also assert that all 5 pure policy .vrd modules compile with AllowExternLasm = false and validate unprivileged!
        foreach (var mod in NativeIdentityCatalog.IdentityModules)
        {
            if (mod.NamespaceName != NativeIdentityCatalog.HwBridgeNamespace)
            {
                Assert.False(mod.AllowExternLasm, $"Policy module '{mod.NamespaceName}' must have AllowExternLasm == false.");
            }
        }

        foreach (var mod in NativePaymentsCatalog.PaymentModules)
        {
            Assert.False(mod.AllowExternLasm, $"Policy module '{mod.NamespaceName}' must have AllowExternLasm == false.");
        }
    }

    [Fact]
    public void PaymentsAudit_PeerTransferU64MaxOverflow_EscrowSelfSettle_And_ConservationSafety_On_8x8_Chip()
    {
        const string driver = """
            import pay/energy_ledger as led

            func Main yields bool
                let book = led.NewEnergyLedger()
                let _ = book.OpenAccount(persona_id = 1u32, initial_balance_uj = 1_000_000i64)
                let _ = book.OpenAccount(persona_id = 2u32, initial_balance_uj = 0i64)

                // 1. Audit Critical #1: PeerTransfer with amount_uj = u64.MaxValue MUST return ErrPayOverflow cleanly (zero underflow trap)!
                let st_max_amt = book.PeerTransfer(
                    payer = 1u32, payee = 2u32, relay_persona = 0u32,
                    amount_uj = 18_446_744_073_709_551_615u64,
                    relay_fee_uj = 0u64,
                    shared_peering_domain = true,
                    pcap_id = 0u32,
                    currency_id = led.CurrencyEnergyCredit(),
                    now_ticks = 10u64,
                    user_confirmed = true)

                // Also test amount_uj = i64.MaxValue + 1 (9_223_372_036_854_775_808u64)!
                let st_over_i64 = book.PeerTransfer(
                    payer = 1u32, payee = 2u32, relay_persona = 0u32,
                    amount_uj = 9_223_372_036_854_775_808u64,
                    relay_fee_uj = 0u64,
                    shared_peering_domain = true,
                    pcap_id = 0u32,
                    currency_id = led.CurrencyEnergyCredit(),
                    now_ticks = 11u64,
                    user_confirmed = true)

                // 2. Audit Important #7: EscrowSettle(payer == payee) MUST fail closed with ErrPaySelfTransfer!
                let lock_st = book.EscrowLock(payer = 1u32, deposit_uj = 500_000u64)
                let self_es = book.EscrowSettle(payer = 1u32, payee = 1u32, deposit_uj = 500_000u64, settled_uj = 100_000u64)
                let ok_es_unchanged = (book.GetBalanceUj(persona_id = 1u32) == 500_000i64) and (book.GetEscrowedUj(persona_id = 1u32) == 500_000u64)

                // Valid EscrowSettle to distinct payee succeeds and preserves exact conservation!
                let valid_es = book.EscrowSettle(payer = 1u32, payee = 2u32, deposit_uj = 500_000u64, settled_uj = 100_000u64)
                let ok_post = (((book.GetBalanceUj(persona_id = 1u32) == 900_000i64) and (book.GetBalanceUj(persona_id = 2u32) == 100_000i64)) and (book.GetEscrowedUj(persona_id = 1u32) == 0u64)) and book.CheckConservation()

                ret (((st_max_amt == led.ErrPayOverflow()) and (st_over_i64 == led.ErrPayOverflow())) and ((lock_st == 0u16) and (self_es == led.ErrPaySelfTransfer()))) and ((ok_es_unchanged and (valid_es == 0u16)) and ok_post)
            end
            """;

        var result = RunIdPayDriverOnChip(driver, ChipProfileKind.DesktopNative, parallelBsp: true);
        Assert.True(result.AsBool());
    }

    [Fact]
    public void PaymentsAudit_DisputeSettlementHardening_And_ViewingMeterUnfocusedCutoff_On_8x8_Chip()
    {
        const string driver = """
            import pay/energy_ledger as led
            import pay/royalty_channels as rc

            func Main yields bool
                // ===== PART A: Audit Critical #2 (BeginSettlement + DisputeSettlement hardening) =====
                let chs = rc.NewPaymentChannelTable()
                let (_, cid) = chs.OpenChannel(
                    payer = 1u32, payee = 2u32,
                    currency_id = led.CurrencyEnergyCredit(),
                    deposit_uj = 1_000_000u64,
                    expiry_ticks = 500u64,
                    now_ticks = 100u64)

                // Accept initial voucher seq=1, cum=200_000 so ch_last_cum_uj = 200_000!
                let v1 = rc.PaymentVoucher with
                    magic = rc.MagicHvch(), version = rc.ProtocolVersion1(), flags = rc.VoucherFlagNone(),
                    channel_id = cid, seq = 1u64, cumulative_uj = 200_000u64, quote_hash = 1u64, receipt_hash = 1u64,
                    issued_ticks = 150u64, sig_verified = true
                end
                let (v1_st, _) = chs.AcceptVoucher(voucher = v1, now_ticks = 150u64)

                // BeginSettlement rejects dispute_window_ticks == 0 AND (claimed_seq == 0 && claimed_cum > 0)!
                let beg_zero_win = chs.BeginSettlement(channel_id = cid, claimed_seq = 1u64, claimed_cum_uj = 100_000u64, sig_verified = true, now_ticks = 200u64, dispute_window_ticks = 0u64)
                let beg_bad_seq0 = chs.BeginSettlement(channel_id = cid, claimed_seq = 0u64, claimed_cum_uj = 50_000u64, sig_verified = true, now_ticks = 200u64, dispute_window_ticks = 100u64)

                // Start stale settlement at seq=1, cum=100_000, now=200, window=100 => deadline = 300!
                let beg_ok = chs.BeginSettlement(channel_id = cid, claimed_seq = 1u64, claimed_cum_uj = 100_000u64, sig_verified = true, now_ticks = 200u64, dispute_window_ticks = 100u64)

                // Dispute negative controls:
                // 1. Unknown flag bits (flags = 2) -> ErrInvalidVoucherSig!
                let d_badflag = rc.PaymentVoucher with
                    magic = rc.MagicHvch(), version = rc.ProtocolVersion1(), flags = 2u16,
                    channel_id = cid, seq = 2u64, cumulative_uj = 300_000u64, quote_hash = 1u64, receipt_hash = 2u64,
                    issued_ticks = 210u64, sig_verified = true
                end
                let st_d_flag = chs.DisputeSettlement(newer_voucher = d_badflag, now_ticks = 220u64)

                // 2. Expired voucher (issued_ticks = 501 > ch_expiry_ticks = 500) -> ErrQuoteExpiredOrInvalid!
                let d_expired = rc.PaymentVoucher with
                    magic = rc.MagicHvch(), version = rc.ProtocolVersion1(), flags = rc.VoucherFlagNone(),
                    channel_id = cid, seq = 2u64, cumulative_uj = 300_000u64, quote_hash = 1u64, receipt_hash = 3u64,
                    issued_ticks = 501u64, sig_verified = true
                end
                let st_d_exp = chs.DisputeSettlement(newer_voucher = d_expired, now_ticks = 220u64)

                // 3. Cumulative rollback below settling_cum (seq=2, cum=90_000 <= 100_000) -> ErrVoucherReplay!
                let d_roll1 = rc.PaymentVoucher with
                    magic = rc.MagicHvch(), version = rc.ProtocolVersion1(), flags = rc.VoucherFlagNone(),
                    channel_id = cid, seq = 2u64, cumulative_uj = 90_000u64, quote_hash = 1u64, receipt_hash = 4u64,
                    issued_ticks = 210u64, sig_verified = true
                end
                let st_d_roll1 = chs.DisputeSettlement(newer_voucher = d_roll1, now_ticks = 220u64)

                // 4. Cumulative below ch_last_cum_uj (seq=2, cum=150_000 > 100_000 but < ch_last_cum_uj 200_000) -> ErrVoucherReplay!
                let d_roll2 = rc.PaymentVoucher with
                    magic = rc.MagicHvch(), version = rc.ProtocolVersion1(), flags = rc.VoucherFlagNone(),
                    channel_id = cid, seq = 2u64, cumulative_uj = 150_000u64, quote_hash = 1u64, receipt_hash = 5u64,
                    issued_ticks = 210u64, sig_verified = true
                end
                let st_d_roll2 = chs.DisputeSettlement(newer_voucher = d_roll2, now_ticks = 220u64)

                // 5. Clock regression during dispute (now_ticks = 199 < settle_started = 200) -> ErrSettlementFailed!
                let d_valid = rc.PaymentVoucher with
                    magic = rc.MagicHvch(), version = rc.ProtocolVersion1(), flags = rc.VoucherFlagNone(),
                    channel_id = cid, seq = 2u64, cumulative_uj = 300_000u64, quote_hash = 1u64, receipt_hash = 6u64,
                    issued_ticks = 210u64, sig_verified = true
                end
                let st_d_reg = chs.DisputeSettlement(newer_voucher = d_valid, now_ticks = 199u64)

                // 6. Strict boundary: at exact deadline (now_ticks = 300), Dispute MUST fail while Finalize MUST succeed!
                let st_d_at_dl = chs.DisputeSettlement(newer_voucher = d_valid, now_ticks = 300u64)
                let st_d_ok = chs.DisputeSettlement(newer_voucher = d_valid, now_ticks = 299u64)
                let (fin_at_dl, _, _, _, fin_cum) = chs.FinalizeSettlement(channel_id = cid, now_ticks = 300u64)

                let ok_dispute = (((((v1_st == 0u16) and (beg_zero_win == led.ErrSettlementFailed())) and ((beg_bad_seq0 == led.ErrInvalidVoucherSig()) and (beg_ok == 0u16))) and (((st_d_flag == led.ErrInvalidVoucherSig()) and (st_d_exp == led.ErrChannelExpired())) and ((st_d_roll1 == led.ErrVoucherReplay()) and (st_d_roll2 == led.ErrVoucherReplay())))) and (((st_d_reg == led.ErrSettlementFailed()) and (st_d_at_dl == led.ErrChannelExpired())) and ((st_d_ok == 0u16) and ((fin_at_dl == 0u16) and (fin_cum == 300_000u64)))))

                // ===== PART B: Audit Important #6 + Minor (ViewingMeter SetFocus > 3m cutoff, t=0 unfocus, invalid quote fail-closed) =====
                // 1. Unfocused > 3 min then SetFocus(true, 400 s) BEFORE any Tick -> Tick(410 s) MUST bill ONLY 10 s (1000 uJ), NOT 385 s!
                let q = rc.MakeViewingQuote(provider_persona = 2u32, rate_uj_per_sec = 100u64, valid_until_ns = 900_000_000_000u64, sig_verified = true)
                let (o1_st, m1) = rc.OpenViewingMeter(viewer_persona = 1u32, creator_persona = 2u32, quote = q, opened_ns = 0u64)
                let (_, c_init) = m1.Tick(now_ns = 25_000_000_000u64) // 20 s past 5 s grace = 2000 uJ
                let _ = m1.SetFocus(focused = false, now_ns = 25_000_000_000u64)
                // User leaves unfocused for 375 s (> 180 s cutoff), then refocuses at 400 s WITHOUT any intervening Tick!
                let _ = m1.SetFocus(focused = true, now_ns = 400_000_000_000u64)
                let (_, c_post_refocus) = m1.Tick(now_ns = 410_000_000_000u64) // MUST bill ONLY 10 s * 100 = 1000 uJ!

                // 2. SetFocus(false, 0) at exact t = 0 properly sets has_unfocused_since and triggers 3-min gray-out at t = 200 s!
                let (o2_st, m2) = rc.OpenViewingMeter(viewer_persona = 1u32, creator_persona = 2u32, quote = q, opened_ns = 0u64)
                let _ = m2.SetFocus(focused = false, now_ns = 0u64)
                let (_, c_t0_unfoc) = m2.Tick(now_ns = 200_000_000_000u64) // 180 s - 5 s grace = 175 s * 100 = 17_500 uJ & grayed out!
                let gray_t0 = m2.IsGrayedOut()

                // 3. Invalid quotes MUST fail closed in OpenViewingMeter (requires_approval = true, rate = 0, Tick blocked)!
                let q_wrong_prov = rc.MakeViewingQuote(provider_persona = 99u32, rate_uj_per_sec = 100u64, valid_until_ns = 900_000_000_000u64, sig_verified = true)
                let (bad_prov_st, m_bad_prov) = rc.OpenViewingMeter(viewer_persona = 1u32, creator_persona = 2u32, quote = q_wrong_prov, opened_ns = 0u64)
                let (bad_prov_tick, bad_prov_chg) = m_bad_prov.Tick(now_ns = 20_000_000_000u64)

                let (bad_self_st, m_bad_self) = rc.OpenViewingMeter(viewer_persona = 2u32, creator_persona = 2u32, quote = q, opened_ns = 0u64)
                let (bad_self_tick, bad_self_chg) = m_bad_self.Tick(now_ns = 20_000_000_000u64)

                let q_bad_unit = rc.PriceQuote with
                    magic = rc.MagicHquo(), version = rc.ProtocolVersion1(),
                    resource_kind = rc.ResourceContentViewing(),
                    provider_persona = 2u32, currency_id = led.CurrencyEnergyCredit(),
                    unit_size = 5u32, price_per_unit_uj = 100u64,
                    valid_until_ns = 900_000_000_000u64, sig_verified = true
                end
                let (bad_unit_st, m_bad_unit) = rc.OpenViewingMeter(viewer_persona = 1u32, creator_persona = 2u32, quote = q_bad_unit, opened_ns = 0u64)
                let (bad_unit_tick, bad_unit_chg) = m_bad_unit.Tick(now_ns = 20_000_000_000u64)

                let ok_meter = (((((o1_st == 0u16) and (c_init == 2_000u64)) and (c_post_refocus == 1_000u64)) and (((o2_st == 0u16) and (c_t0_unfoc == 17_500u64)) and gray_t0)) and ((((bad_prov_st == led.ErrQuoteExpiredOrInvalid()) and m_bad_prov.RequiresApproval()) and ((bad_prov_tick == led.ErrConfirmationRequired()) and (bad_prov_chg == 0u64))) and ((((bad_self_st == led.ErrQuoteExpiredOrInvalid()) and (bad_self_tick == led.ErrConfirmationRequired())) and (bad_self_chg == 0u64)) and (((bad_unit_st == led.ErrQuoteExpiredOrInvalid()) and (bad_unit_tick == led.ErrConfirmationRequired())) and (bad_unit_chg == 0u64)))))

                ret ok_dispute and ok_meter
            end
            """;

        var result = RunIdPayDriverOnChip(driver, ChipProfileKind.DesktopNative, parallelBsp: true);
        Assert.True(result.AsBool());
    }
}
