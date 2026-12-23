using Hermjoll.Native.Identity;
using Hermjoll.Native.Payments;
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
/// Zero-mock on-chip &amp; differential tests for <c>R9-04</c> (<c>SPEC-GOV-STORAGE-ECONOMICS</c>):
/// overflow-safe pure-<c>u64</c> <c>MulDivU64</c>, Option A1 unified storage + compute saturating
/// hyperbolic curve (<c>R_cap = B_half = 800 J/day</c>), path-independence (anti-split),
/// Domain-aggregated multi-Persona non-double-dipping, <c>25%</c> per-counterparty diversity cap,
/// zero self-mining, untrusted counterparty rejection, <c>72 kJ</c> reciprocal reserve ceiling
/// (with uncapped <c>PeerTransfer</c> creator royalties), epoch rollover, and exact conservation.
/// </summary>
public sealed class R904StorageEconomicsTests
{
    private static SimValue RunIdPayDriverOnChip(
        string driverSource,
        ChipProfileKind profile = ChipProfileKind.DesktopNative,
        bool parallelBsp = true,
        ulong maxSteps = 20_000_000)
    {
        var linked = NativePaymentsCatalog.CompileAndLinkWithIdPay(driverSource, "r904_driver");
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
            ["r904_driver"] = driverSource,
        };
        var allowExtern = new HashSet<string>(StringComparer.Ordinal)
        {
            VerdandiStdlibCatalog.IoNamespace,
            NativeIdentityCatalog.HwBridgeNamespace,
        };
        var fe = FrontendPipeline.CompileMultiNamespace(nsSources, "r904_driver", new FrontendOptions("r904_driver", ComputeHashes: false), allowExtern);
        Assert.False(fe.HasErrors, string.Join("; ", fe.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));
        var ir = IrLowerer.Lower(fe);
        var eval = VerdandiEvaluator.Evaluate(ir, "Main", options: new InterpreterOptions(MaxSteps: 20_000_000));
        Assert.True(eval.Succeeded, eval.RuntimeError ?? eval.UnhandledEffect?.ToCanonicalString() ?? "Interpreter failed");
        return eval.Value!;
    }

    private static ulong RefMulDiv(ulong a, ulong b, ulong denom)
    {
        if (denom == 0 || a == 0 || b == 0)
        {
            return 0;
        }

        UInt128 q = ((UInt128)a * b) / denom;
        return q > ulong.MaxValue ? ulong.MaxValue : (ulong)q;
    }

    [Fact]
    public void MulDivU64_EdgeCases_KnuthCorrections_And_DifferentialParity_On_8x8_Chip()
    {
        // Exhaustive corner cases verified against exact C# UInt128 ground truth!
        (ulong A, ulong B, ulong Denom)[] cases =
        [
            (0UL, 0UL, 0UL),
            (12345UL, 67890UL, 0UL),
            (0UL, ulong.MaxValue, 1UL),
            (ulong.MaxValue, 0UL, ulong.MaxValue),
            (ulong.MaxValue, 1UL, 1UL),
            (ulong.MaxValue, ulong.MaxValue, ulong.MaxValue),
            (ulong.MaxValue, ulong.MaxValue, 1UL), // saturates to u64.MaxValue
            (100_000_000UL, ulong.MaxValue, 200_000_000UL), // 1-digit denom <= 2^32 - 1 with hi > 0
            (0x1_0000_0001UL, 0x1_0000_0001UL, 0xFFFF_FFFFUL), // 1-digit denom exact boundary
            (800_000_000UL, ulong.MaxValue - 800_000_000UL, ulong.MaxValue), // shift == 0, denom == u64.MaxValue
            (0x8000_0000_FFFF_FFFEUL, 0x1_0000_0000UL, 0x8000_0000_FFFF_FFFFUL), // Knuth qhat == base32 + 1 (2 decrements!)
            (0x7FFF_FFFF_FFFF_FFFFUL, 0xFFFF_FFFF_FFFF_FFFFUL, 0x8000_0000_0000_0001UL), // shift == 0, large vn0
            (0x0000_1234_5678_9ABCUL, 0xFEDC_BA98_7654_3210UL, 0x0000_4000_FFFF_FFFFUL), // shift > 0 with vn0 == 2^32-1
            (800_000_000UL, 1_030_792_151_040UL, 1_031_592_151_040UL), // 10 TiB/day curve evaluation
            (ulong.MaxValue, ulong.MaxValue - 1UL, ulong.MaxValue), // (2^64-1)*(2^64-2)/(2^64-1) = 2^64-2
        ];

        var checks = new List<string>();
        for (var i = 0; i < cases.Length; i++)
        {
            var (a, b, d) = cases[i];
            var expected = RefMulDiv(a, b, d);
            checks.Add($"let ok_{i} = led.MulDivU64(a = {a}u64, b = {b}u64, denom = {d}u64) == {expected}u64");
        }

        var combined = string.Join(" and ", Enumerable.Range(0, cases.Length).Select(static i => $"ok_{i}"));
        var driver = $$"""
            import pay/energy_ledger as led

            func Main yields bool
                {{string.Join("\n                ", checks)}}
                ret {{combined}}
            end
            """;

        var interpVal = RunIdPayDriverOnInterpreter(driver);
        Assert.True(Assert.IsType<BoolValue>(interpVal).Value);

        var chipVal = RunIdPayDriverOnChip(driver, ChipProfileKind.DesktopNative, parallelBsp: true);
        Assert.True(chipVal.AsBool());
    }

    [Fact]
    public void OptionA1_CurvePayouts_AcrossScale_100MiB_To_10TiB_And_U64Max_On_8x8_Chip()
    {
        // Sustained 1-day KiB-hours -> baseline uJ (4 uJ/KiB-h) matching SPEC-GOV-STORAGE-ECONOMICS Section 3.3:
        //   100 MiB/day  = 100 * 1024 * 24 = 2_457_600 KiB-h     -> B = 9_830_400 uJ          -> R = 9_711_070 uJ/day   (~0.291 kJ / 30d)
        //   1 GiB/day    = 1024^2 * 24     = 25_165_824 KiB-h    -> B = 100_663_296 uJ        -> R = 89_412_588 uJ/day  (~2.68 kJ / 30d)
        //   8 GiB/day    = 8 * 1024^2 * 24 = 201_326_592 KiB-h   -> B = 805_306_368 uJ        -> R = 401_322_206 uJ/day (~12.04 kJ / 30d)
        //   32 GiB/day   = 32 * 1024^2*24  = 805_306_368 KiB-h   -> B = 3_221_225_472 uJ      -> R = 640_844_537 uJ/day (~19.23 kJ / 30d)
        //   100 GiB/day  = 100*1024^2*24   = 2_516_582_400 KiB-h -> B = 10_066_329_600 uJ     -> R = 741_102_467 uJ/day (~22.23 kJ / 30d)
        //   1 TiB/day    = 1024*1024^2*24  = 25_769_803_776      -> B = 103_079_215_104 uJ    -> R = 793_838_998 uJ/day (~23.82 kJ / 30d)
        //   10 TiB/day   = 10*1024*1024^2*24                     -> B = 1_030_792_151_040 uJ  -> R = 799_379_599 uJ/day (~23.98 kJ / 30d)
        const string driver = """
            import pay/energy_ledger as led

            func Main yields bool
                let r_cap = led.ReciprocalEpochCapUj()
                let b_half = led.ReciprocalHalfSatUj()
                let ok_params = (((r_cap == 800_000_000u64) and (b_half == 800_000_000u64)) and (led.MaxReciprocalReserveUj() == 72_000_000_000u64)) and (led.MaxSingleCounterpartyCapUj() == 200_000_000u64)

                let r_zero = led.EvaluateReciprocalCurve(base_uj = 0u64)
                let r_half = led.EvaluateReciprocalCurve(base_uj = b_half)
                let r_100m = led.EvaluateReciprocalCurve(base_uj = 9_830_400u64)
                let r_1g = led.EvaluateReciprocalCurve(base_uj = 100_663_296u64)
                let r_8g = led.EvaluateReciprocalCurve(base_uj = 805_306_368u64)
                let r_32g = led.EvaluateReciprocalCurve(base_uj = 3_221_225_472u64)
                let r_100g = led.EvaluateReciprocalCurve(base_uj = 10_066_329_600u64)
                let r_1t = led.EvaluateReciprocalCurve(base_uj = 103_079_215_104u64)
                let r_10t = led.EvaluateReciprocalCurve(base_uj = 1_030_792_151_040u64)
                let r_near_max = led.EvaluateReciprocalCurve(base_uj = 18_446_744_072_909_551_615u64)
                let r_u64_max = led.EvaluateReciprocalCurve(base_uj = 18_446_744_073_709_551_615u64)

                let ok_exact = (((((r_zero == 0u64) and (r_half == 400_000_000u64)) and ((r_100m == 9_711_070u64) and (r_1g == 89_412_588u64))) and (((r_8g == 401_322_206u64) and (r_32g == 640_844_537u64)) and ((r_100g == 741_102_467u64) and (r_1t == 793_838_998u64)))) and ((r_10t == 799_379_599u64) and ((r_near_max == 799_999_999u64) and (r_u64_max == 799_999_999u64))))
                let ok_asymptote = (r_10t < r_cap) and (r_u64_max < r_cap)
                let ok_diminishing = (r_10t - r_32g) < 160_000_000u64
                ret (ok_params and ok_exact) and (ok_asymptote and ok_diminishing)
            end
            """;

        var interpVal = RunIdPayDriverOnInterpreter(driver);
        Assert.True(Assert.IsType<BoolValue>(interpVal).Value);

        var chipVal = RunIdPayDriverOnChip(driver, ChipProfileKind.DesktopNative, parallelBsp: true);
        Assert.True(chipVal.AsBool());
    }

    [Fact]
    public void OptionA1_PathIndependence_SingleReceipt_Equals_100SplitReceipts_ZeroRoundingGain_On_8x8_Chip()
    {
        const string driver = """
            import pay/energy_ledger as led

            func Main yields bool
                // 1. Sub-cap path independence: 1 GiB/day (25_165_824 KiB-h = 100_663_296 uJ base -> 89_412_362 uJ < 200 J cap)
                //    Compare 1 combined receipt vs 100 split receipts (99 * 251_658 + 251_682 = 25_165_824 KiB-h)!
                let book_one = led.NewEnergyLedger()
                let _ = book_one.OpenAccount(persona_id = 1u32, initial_balance_uj = 0i64)
                let (st_one, c_one) = book_one.CreditStorageHostingForDomain(
                    persona_id = 1u32, counterparty_domain_id = 99u32, counterparty_trusted = true,
                    epoch_day = 2461000u64, kib_hours = 25_165_824u64,
                    receipt_seq = 1u64, receipt_hash = 0x1111u64, receipt_verified = true)

                let book_split = led.NewEnergyLedger()
                let _ = book_split.OpenAccount(persona_id = 1u32, initial_balance_uj = 0i64)
                var sum_split : u64 = 0u64
                var all_split_ok : bool = true
                var i : u64 = 1u64
                while i <= 100u64 do
                    var chunk : u64 = 251_658u64
                    if i == 100u64 then
                        chunk = 251_682u64
                    end
                    let (st_i, c_i) = book_split.CreditStorageHostingForDomain(
                        persona_id = 1u32, counterparty_domain_id = 99u32, counterparty_trusted = true,
                        epoch_day = 2461000u64, kib_hours = chunk,
                        receipt_seq = i, receipt_hash = i, receipt_verified = true)
                    if st_i != led.PayOk() then
                        all_split_ok = false
                    end
                    sum_split = sum_split + c_i
                    i = i + 1u64
                end

                // 2. Super-cap path independence: 100 GiB/day from 1 counterparty hits 25% cap (200_000_000 uJ)
                //    equally whether submitted as 1 receipt or 100 split receipts (zero arbitrage gain!).
                let book_big1 = led.NewEnergyLedger()
                let _ = book_big1.OpenAccount(persona_id = 1u32, initial_balance_uj = 0i64)
                let (st_b1, c_b1) = book_big1.CreditStorageHostingForDomain(
                    persona_id = 1u32, counterparty_domain_id = 88u32, counterparty_trusted = true,
                    epoch_day = 2461000u64, kib_hours = 2_516_582_400u64,
                    receipt_seq = 1u64, receipt_hash = 0x2222u64, receipt_verified = true)

                let book_big100 = led.NewEnergyLedger()
                let _ = book_big100.OpenAccount(persona_id = 1u32, initial_balance_uj = 0i64)
                var sum_big100 : u64 = 0u64
                var j : u64 = 1u64
                while j <= 100u64 do
                    let (_, c_j) = book_big100.CreditStorageHostingForDomain(
                        persona_id = 1u32, counterparty_domain_id = 88u32, counterparty_trusted = true,
                        epoch_day = 2461000u64, kib_hours = 25_165_824u64,
                        receipt_seq = j, receipt_hash = j, receipt_verified = true)
                    sum_big100 = sum_big100 + c_j
                    j = j + 1u64
                end

                let ok_sub = (((st_one == led.PayOk()) and all_split_ok) and (c_one == 89_412_588u64)) and (sum_split == c_one)
                let ok_sup = ((st_b1 == led.PayOk()) and (c_b1 == 200_000_000u64)) and (sum_big100 == c_b1)
                let ok_cons = (book_one.CheckConservation() and book_split.CheckConservation()) and (book_big1.CheckConservation() and book_big100.CheckConservation())
                ret (ok_sub and ok_sup) and ok_cons
            end
            """;

        var chipVal = RunIdPayDriverOnChip(driver, ChipProfileKind.DesktopNative, parallelBsp: true);
        Assert.True(chipVal.AsBool());
    }

    [Fact]
    public void UnifiedStorageAndCompute_DomainAggregated_MultiPersona_NoDoubleDip_On_8x8_Chip()
    {
        const string driver = """
            import pay/energy_ledger as led

            func Main yields bool
                let book = led.NewEnergyLedger()
                let _ = book.OpenAccount(persona_id = 1u32, initial_balance_uj = 0i64)
                let _ = book.OpenAccount(persona_id = 2u32, initial_balance_uj = 0i64)

                // Bind BOTH Persona 1 and Persona 2 to the SAME owning Domain (domain_id = 10)!
                let d1_st = book.SetAccountDomain(persona_id = 1u32, domain_id = 10u32)
                let d2_st = book.SetAccountDomain(persona_id = 2u32, domain_id = 10u32)
                let d_bad = book.SetAccountDomain(persona_id = 1u32, domain_id = 0u32)
                let ok_dom = ((d1_st == led.PayOk()) and (d2_st == led.PayOk())) and ((d_bad == led.ErrPayInvalidAmount()) and ((book.GetAccountDomain(persona_id = 1u32) == 10u32) and (book.GetAccountDomain(persona_id = 2u32) == 10u32)))

                // Persona 1 hosts 1 GiB/day storage (B_storage = 100_663_296 uJ) from Counterparty 20.
                let (st_s, c_s) = book.CreditStorageHostingForDomain(
                    persona_id = 1u32, counterparty_domain_id = 20u32, counterparty_trusted = true,
                    epoch_day = 2461001u64, kib_hours = 25_165_824u64,
                    receipt_seq = 1u64, receipt_hash = 0xAA01u64, receipt_verified = true)

                // Persona 2 (SAME Domain 10!) hosts 20_000_000_000 rewrite steps (B_compute = 100_000_000 uJ) from Counterparty 21.
                let (st_c, c_c) = book.CreditComputeWorkForDomain(
                    persona_id = 2u32, counterparty_domain_id = 21u32, counterparty_trusted = true,
                    epoch_day = 2461001u64, rewrite_steps = 20_000_000_000u64,
                    receipt_seq = 1u64, receipt_hash = 0xBB01u64, receipt_verified = true)

                // Combined credit across Persona 1 (storage) + Persona 2 (compute) MUST equal the SINGLE unified curve R(B_s + B_c)!
                let expected_combined = led.EvaluateReciprocalCurve(base_uj = 200_663_296u64)
                let ok_unified = ((st_s == led.PayOk()) and (st_c == led.PayOk())) and ((c_s + c_c) == expected_combined)

                // Anti-double-dip check: flooding huge storage on Persona 1 AND huge compute on Persona 2
                // across 4 distinct counterparties MUST STILL stay strictly below 1x R_cap (800_000_000 uJ)!
                let (_, c3) = book.CreditStorageHostingForDomain(
                    persona_id = 1u32, counterparty_domain_id = 20u32, counterparty_trusted = true,
                    epoch_day = 2461001u64, kib_hours = 257_698_037_760u64,
                    receipt_seq = 2u64, receipt_hash = 0xAA02u64, receipt_verified = true)
                let (_, c4) = book.CreditComputeWorkForDomain(
                    persona_id = 2u32, counterparty_domain_id = 21u32, counterparty_trusted = true,
                    epoch_day = 2461001u64, rewrite_steps = 200_000_000_000_000u64,
                    receipt_seq = 2u64, receipt_hash = 0xBB02u64, receipt_verified = true)
                let (_, c5) = book.CreditStorageHostingForDomain(
                    persona_id = 1u32, counterparty_domain_id = 22u32, counterparty_trusted = true,
                    epoch_day = 2461001u64, kib_hours = 257_698_037_760u64,
                    receipt_seq = 3u64, receipt_hash = 0xAA03u64, receipt_verified = true)
                let (_, c6) = book.CreditComputeWorkForDomain(
                    persona_id = 2u32, counterparty_domain_id = 23u32, counterparty_trusted = true,
                    epoch_day = 2461001u64, rewrite_steps = 200_000_000_000_000u64,
                    receipt_seq = 3u64, receipt_hash = 0xBB03u64, receipt_verified = true)

                let total_dom_minted = book.GetDomainEpochMintedUj(domain_id = 10u32)
                let sum_accounts = (book.GetBalanceUj(persona_id = 1u32) + book.GetBalanceUj(persona_id = 2u32)).ToU64()
                let ok_nodouble = ((total_dom_minted == sum_accounts) and (total_dom_minted < led.ReciprocalEpochCapUj())) and ((total_dom_minted > 799_000_000u64) and ((c3 + c4 + c5 + c6) > 0u64))

                ret (ok_dom and ok_unified) and (ok_nodouble and book.CheckConservation())
            end
            """;

        var chipVal = RunIdPayDriverOnChip(driver, ChipProfileKind.DesktopNative, parallelBsp: true);
        Assert.True(chipVal.AsBool());
    }

    [Fact]
    public void AntiSybil_CounterpartyDiversity25Cap_SelfMiningRejected_UntrustedRejected_And_EpochRollover_On_8x8_Chip()
    {
        const string driver = """
            import pay/energy_ledger as led

            func Main yields bool
                let book = led.NewEnergyLedger()
                let _ = book.OpenAccount(persona_id = 1u32, initial_balance_uj = 0i64)
                let _ = book.SetAccountDomain(persona_id = 1u32, domain_id = 10u32)

                // 1. Untrusted stranger MUST fail closed with ErrStorageUntrustedCounterparty (0x8320) for both storage & compute!
                let (st_untr_s, cu_s) = book.CreditStorageHostingForDomain(
                    persona_id = 1u32, counterparty_domain_id = 99u32, counterparty_trusted = false,
                    epoch_day = 2461002u64, kib_hours = 1000u64,
                    receipt_seq = 1u64, receipt_hash = 0x1u64, receipt_verified = true)
                let (st_untr_c, cu_c) = book.CreditComputeWorkForDomain(
                    persona_id = 1u32, counterparty_domain_id = 99u32, counterparty_trusted = false,
                    epoch_day = 2461002u64, rewrite_steps = 1_000_000u64,
                    receipt_seq = 1u64, receipt_hash = 0x2u64, receipt_verified = true)

                // 2. Same-Domain self-mining & zero counterparty MUST fail closed with ErrStorageSelfReceiptRejected (0x8321)!
                let (st_self_s, cs_s) = book.CreditStorageHostingForDomain(
                    persona_id = 1u32, counterparty_domain_id = 10u32, counterparty_trusted = true,
                    epoch_day = 2461002u64, kib_hours = 1000u64,
                    receipt_seq = 1u64, receipt_hash = 0x3u64, receipt_verified = true)
                let (st_self_c, cs_c) = book.CreditComputeWorkForDomain(
                    persona_id = 1u32, counterparty_domain_id = 10u32, counterparty_trusted = true,
                    epoch_day = 2461002u64, rewrite_steps = 1_000_000u64,
                    receipt_seq = 1u64, receipt_hash = 0x4u64, receipt_verified = true)
                let (st_zero_cp, _) = book.CreditStorageHostingForDomain(
                    persona_id = 1u32, counterparty_domain_id = 0u32, counterparty_trusted = true,
                    epoch_day = 2461002u64, kib_hours = 1000u64,
                    receipt_seq = 1u64, receipt_hash = 0x5u64, receipt_verified = true)

                let ok_guards = ((((st_untr_s == led.ErrStorageUntrustedCounterparty()) and (cu_s == 0u64)) and ((st_untr_c == led.ErrStorageUntrustedCounterparty()) and (cu_c == 0u64))) and (((st_self_s == led.ErrStorageSelfReceiptRejected()) and (cs_s == 0u64)) and ((st_self_c == led.ErrStorageSelfReceiptRejected()) and (cs_c == 0u64)))) and (st_zero_cp == led.ErrStorageSelfReceiptRejected())

                // 3. Single counterparty C1 sends 10 TiB/day -> capped strictly at 25% R_cap (200_000_000 uJ)!
                let (st_c1, m_c1) = book.CreditStorageHostingForDomain(
                    persona_id = 1u32, counterparty_domain_id = 21u32, counterparty_trusted = true,
                    epoch_day = 2461002u64, kib_hours = 257_698_037_760u64,
                    receipt_seq = 1u64, receipt_hash = 0x10u64, receipt_verified = true)
                // Additional receipt from C1 on same day -> ErrStorageEpochCapReached (0x8322) & 0 uJ!
                let (st_c1_cap, m_c1_cap) = book.CreditStorageHostingForDomain(
                    persona_id = 1u32, counterparty_domain_id = 21u32, counterparty_trusted = true,
                    epoch_day = 2461002u64, kib_hours = 10_000_000u64,
                    receipt_seq = 2u64, receipt_hash = 0x11u64, receipt_verified = true)

                // 4. Anti-surplus-unlock check: C2 sending ONLY 1 KiB-h (4 uJ base) after C1's 10 TiB
                //    MUST earn only R(4 uJ) = 3 uJ, NEVER unlocking C1's clamped surplus!
                let (st_c2_tiny, m_c2_tiny) = book.CreditStorageHostingForDomain(
                    persona_id = 1u32, counterparty_domain_id = 22u32, counterparty_trusted = true,
                    epoch_day = 2461002u64, kib_hours = 1u64,
                    receipt_seq = 3u64, receipt_hash = 0x12u64, receipt_verified = true)

                // 5. Remaining 3 distinct counterparties (C2, C3, C4) each host 10 TiB/day -> approach 100% R_cap (< 800 J)!
                let (st_c2_big, m_c2_big) = book.CreditStorageHostingForDomain(
                    persona_id = 1u32, counterparty_domain_id = 22u32, counterparty_trusted = true,
                    epoch_day = 2461002u64, kib_hours = 257_698_037_760u64,
                    receipt_seq = 4u64, receipt_hash = 0x13u64, receipt_verified = true)
                let (st_c3_big, m_c3_big) = book.CreditStorageHostingForDomain(
                    persona_id = 1u32, counterparty_domain_id = 23u32, counterparty_trusted = true,
                    epoch_day = 2461002u64, kib_hours = 257_698_037_760u64,
                    receipt_seq = 5u64, receipt_hash = 0x14u64, receipt_verified = true)
                let (st_c4_big, m_c4_big) = book.CreditStorageHostingForDomain(
                    persona_id = 1u32, counterparty_domain_id = 24u32, counterparty_trusted = true,
                    epoch_day = 2461002u64, kib_hours = 257_698_037_760u64,
                    receipt_seq = 6u64, receipt_hash = 0x15u64, receipt_verified = true)

                let ok_div = ((((st_c1 == led.PayOk()) and (m_c1 == 200_000_000u64)) and ((st_c1_cap == led.ErrStorageEpochCapReached()) and (m_c1_cap == 0u64))) and (((st_c2_tiny == led.PayOk()) and (m_c2_tiny == 3u64)) and ((st_c2_big == led.PayOk()) and ((m_c2_tiny + m_c2_big) == 200_000_000u64)))) and (((st_c3_big == led.PayOk()) and (m_c3_big == 200_000_000u64)) and ((st_c4_big == led.PayOk()) and ((book.GetDomainEpochMintedUj(domain_id = 10u32) > 799_000_000u64) and (book.GetDomainEpochMintedUj(domain_id = 10u32) < led.ReciprocalEpochCapUj()))))

                // 6. Epoch day rollback rejected (cannot toggle day backward to reset cap!).
                let (st_rollback, _) = book.CreditStorageHostingForDomain(
                    persona_id = 1u32, counterparty_domain_id = 21u32, counterparty_trusted = true,
                    epoch_day = 2461001u64, kib_hours = 1000u64,
                    receipt_seq = 7u64, receipt_hash = 0x16u64, receipt_verified = true)

                // 7. Next epoch day (2461003) resets daily domain accumulator AND counterparty tallies!
                let (st_nextday, m_nextday) = book.CreditStorageHostingForDomain(
                    persona_id = 1u32, counterparty_domain_id = 21u32, counterparty_trusted = true,
                    epoch_day = 2461003u64, kib_hours = 257_698_037_760u64,
                    receipt_seq = 8u64, receipt_hash = 0x17u64, receipt_verified = true)

                let ok_epoch = ((st_rollback == led.ErrPayReceiptReplay()) and (st_nextday == led.PayOk())) and ((m_nextday == 200_000_000u64) and ((book.GetDomainEpochDay(domain_id = 10u32) == 2461003u64) and (book.GetCounterpartyEpochMintedUj(domain_id = 10u32, counterparty_domain_id = 22u32) == 0u64)))

                ret (ok_guards and ok_div) and (ok_epoch and book.CheckConservation())
            end
            """;

        var chipVal = RunIdPayDriverOnChip(driver, ChipProfileKind.DesktopNative, parallelBsp: true);
        Assert.True(chipVal.AsBool());
    }

    [Fact]
    public void MaxReciprocalReserve72kJ_ClampsStorageAndCompute_While_PeerTransferRoyaltiesStayUncapped_On_8x8_Chip()
    {
        const string driver = """
            import pay/energy_ledger as led

            func Main yields bool
                let book = led.NewEnergyLedger()
                // Account 1 starts 50 J below the 72 kJ reserve ceiling; Account 3 shares Domain 10 with Account 1!
                let _ = book.OpenAccount(persona_id = 1u32, initial_balance_uj = 71_950_000_000i64)
                let _ = book.OpenAccount(persona_id = 2u32, initial_balance_uj = 10_000_000_000i64) // patron paying creator royalties
                let _ = book.OpenAccount(persona_id = 3u32, initial_balance_uj = 0i64)
                let _ = book.OpenAccount(persona_id = 4u32, initial_balance_uj = -5_000_000i64)     // negative balance (debt)
                let _ = book.SetAccountDomain(persona_id = 1u32, domain_id = 10u32)
                let _ = book.SetAccountDomain(persona_id = 3u32, domain_id = 10u32)

                // 1. Account 1 hosts 1 GiB/day (~89.41 J curve) -> clamped strictly to remaining 50 J -> lands on exact 72 kJ!
                let (st_hit, m_hit) = book.CreditStorageHostingForDomain(
                    persona_id = 1u32, counterparty_domain_id = 50u32, counterparty_trusted = true,
                    epoch_day = 2461005u64, kib_hours = 25_165_824u64,
                    receipt_seq = 1u64, receipt_hash = 0xA1u64, receipt_verified = true)

                // 2. Further storage OR compute hosting on Account 1 OR sibling Persona 3 in Domain 10 -> ErrStorageEpochCapReached (0 uJ)!
                let (st_cap1, m_cap1) = book.CreditStorageHostingForDomain(
                    persona_id = 1u32, counterparty_domain_id = 51u32, counterparty_trusted = true,
                    epoch_day = 2461005u64, kib_hours = 10_000_000u64,
                    receipt_seq = 2u64, receipt_hash = 0xA2u64, receipt_verified = true)
                let (st_cap3, m_cap3) = book.CreditComputeWorkForDomain(
                    persona_id = 3u32, counterparty_domain_id = 52u32, counterparty_trusted = true,
                    epoch_day = 2461005u64, rewrite_steps = 10_000_000_000u64,
                    receipt_seq = 1u64, receipt_hash = 0xA3u64, receipt_verified = true)

                // 3. Creator royalties via PeerTransfer MUST remain 100% uncapped above 72 kJ!
                let tx_royalty = book.PeerTransfer(
                    payer = 2u32, payee = 1u32, relay_persona = 0u32,
                    amount_uj = 5_000_000_000u64, relay_fee_uj = 0u64,
                    shared_peering_domain = true, pcap_id = 0u32,
                    currency_id = led.CurrencyEnergyCredit(), now_ticks = 100u64, user_confirmed = true)
                let bal_above_72k = book.GetBalanceUj(persona_id = 1u32) == 77_000_000_000i64

                // Still capped for system-minted storage while above 72 kJ!
                let (st_still_cap, m_still_cap) = book.CreditStorageHostingForDomain(
                    persona_id = 1u32, counterparty_domain_id = 53u32, counterparty_trusted = true,
                    epoch_day = 2461005u64, kib_hours = 10_000_000u64,
                    receipt_seq = 3u64, receipt_hash = 0xA4u64, receipt_verified = true)

                // 4. Spend 10 kJ down to 67 kJ -> hosting can earn again, WITHOUT retroactively unlocking the earlier forfeited 39.41 J!
                let tx_spend = book.PeerTransfer(
                    payer = 1u32, payee = 2u32, relay_persona = 0u32,
                    amount_uj = 10_000_000_000u64, relay_fee_uj = 0u64,
                    shared_peering_domain = true, pcap_id = 0u32,
                    currency_id = led.CurrencyEnergyCredit(), now_ticks = 101u64, user_confirmed = true)
                let (st_resume, m_resume) = book.CreditStorageHostingForDomain(
                    persona_id = 1u32, counterparty_domain_id = 50u32, counterparty_trusted = true,
                    epoch_day = 2461005u64, kib_hours = 1u64,
                    receipt_seq = 4u64, receipt_hash = 0xA5u64, receipt_verified = true)
                // With only 1 KiB-h (4 uJ base) after spending, m_resume MUST be <= 4 uJ (zero retroactive unlock of forfeited 39.41 J!).
                let no_retro_unlock = (st_resume == led.PayOk()) and ((m_resume > 0u64) and (m_resume <= 4u64))

                // 5. Account 4 in debt (-5 J) earns full Option A1 credit to offset usage!
                let (st_debt, m_debt) = book.CreditStorageHostingForDomain(
                    persona_id = 4u32, counterparty_domain_id = 50u32, counterparty_trusted = true,
                    epoch_day = 2461005u64, kib_hours = 2_457_600u64,
                    receipt_seq = 1u64, receipt_hash = 0xD1u64, receipt_verified = true)
                let ok_debt = (st_debt == led.PayOk()) and ((m_debt == 9_711_070u64) and (book.GetBalanceUj(persona_id = 4u32) == 4_711_070i64))

                let ok_caps = ((((st_hit == led.PayOk()) and (m_hit == 50_000_000u64)) and ((st_cap1 == led.ErrStorageEpochCapReached()) and (m_cap1 == 0u64))) and ((st_cap3 == led.ErrStorageEpochCapReached()) and (m_cap3 == 0u64))) and (((tx_royalty == led.PayOk()) and bal_above_72k) and ((st_still_cap == led.ErrStorageEpochCapReached()) and (m_still_cap == 0u64)))

                ret ((ok_caps and (tx_spend == led.PayOk())) and (no_retro_unlock and ok_debt)) and book.CheckConservation()
            end
            """;

        var chipVal = RunIdPayDriverOnChip(driver, ChipProfileKind.DesktopNative, parallelBsp: true);
        Assert.True(chipVal.AsBool());
    }

    [Fact]
    public void LegacyRouting_EvaluateReciprocalDelta_InputGuards_And_CounterpartyTableFailClosed_On_8x8_Chip()
    {
        const string driver = """
            import pay/energy_ledger as led

            func Main yields bool
                // 1. EvaluateReciprocalDelta direct telescoping & u64.MaxValue saturation safety.
                let d0 = led.EvaluateReciprocalDelta(prev_base_uj = 100u64, delta_base_uj = 0u64)
                let d1 = led.EvaluateReciprocalDelta(prev_base_uj = 0u64, delta_base_uj = 400_000_000u64)
                let d2 = led.EvaluateReciprocalDelta(prev_base_uj = 400_000_000u64, delta_base_uj = 400_000_000u64)
                let d_sat = led.EvaluateReciprocalDelta(prev_base_uj = 18_446_744_073_709_551_600u64, delta_base_uj = 1000u64)
                let ok_delta = ((d0 == 0u64) and ((d1 + d2) == 400_000_000u64)) and (d_sat == 0u64)

                // 2. Legacy CreditStorageHosting & CreditComputeWork route through F*(B) under synthetic counterparty
                //    0xFFFF_FFFF -> strictly capped at <= 200_000_000 uJ (25% R_cap) & 72 kJ reserve ceiling!
                let leg_book = led.NewEnergyLedger()
                let _ = leg_book.OpenAccount(persona_id = 1u32, initial_balance_uj = 0i64)
                let _ = leg_book.OpenAccount(persona_id = 2u32, initial_balance_uj = 72_000_000_000i64)
                let (ls_ok, ls_uj) = leg_book.CreditStorageHosting(persona_id = 1u32, kib_hours = 257_698_037_760u64, receipt_seq = 1u64, receipt_hash = 0x1u64, receipt_verified = true)
                let (lc_cap, lc_uj) = leg_book.CreditComputeWork(persona_id = 1u32, rewrite_steps = 200_000_000_000_000u64, receipt_seq = 1u64, receipt_hash = 0x2u64, receipt_verified = true)
                let (ls_res, ls_res_uj) = leg_book.CreditStorageHosting(persona_id = 2u32, kib_hours = 1000u64, receipt_seq = 1u64, receipt_hash = 0x3u64, receipt_verified = true)
                let (lc_res, lc_res_uj) = leg_book.CreditComputeWork(persona_id = 2u32, rewrite_steps = 1_000_000u64, receipt_seq = 1u64, receipt_hash = 0x4u64, receipt_verified = true)
                let ok_legacy = ((((ls_ok == led.PayOk()) and (ls_uj == 200_000_000u64)) and ((lc_cap == led.ErrStorageEpochCapReached()) and (lc_uj == 0u64))) and (((ls_res == led.ErrStorageEpochCapReached()) and (ls_res_uj == 0u64)) and ((lc_res == led.ErrStorageEpochCapReached()) and (lc_res_uj == 0u64))))

                // 3. Domain-scoped negative input guards (unknown account, zero amount, invalid sig, reserved synth cp).
                let (st_unk, _) = leg_book.CreditStorageHostingForDomain(persona_id = 99u32, counterparty_domain_id = 50u32, counterparty_trusted = true, epoch_day = 1u64, kib_hours = 10u64, receipt_seq = 1u64, receipt_hash = 1u64, receipt_verified = true)
                let (st_zkib, _) = leg_book.CreditStorageHostingForDomain(persona_id = 1u32, counterparty_domain_id = 50u32, counterparty_trusted = true, epoch_day = 1u64, kib_hours = 0u64, receipt_seq = 2u64, receipt_hash = 1u64, receipt_verified = true)
                let (st_small_c, _) = leg_book.CreditComputeWorkForDomain(persona_id = 1u32, counterparty_domain_id = 50u32, counterparty_trusted = true, epoch_day = 1u64, rewrite_steps = 199u64, receipt_seq = 2u64, receipt_hash = 1u64, receipt_verified = true)
                let (st_nosig, _) = leg_book.CreditComputeWorkForDomain(persona_id = 1u32, counterparty_domain_id = 50u32, counterparty_trusted = true, epoch_day = 1u64, rewrite_steps = 1000u64, receipt_seq = 2u64, receipt_hash = 0u64, receipt_verified = true)
                let (st_synth, _) = leg_book.CreditStorageHostingForDomain(persona_id = 1u32, counterparty_domain_id = led.LegacySyntheticCounterpartyDomainId(), counterparty_trusted = true, epoch_day = 1u64, kib_hours = 100u64, receipt_seq = 2u64, receipt_hash = 1u64, receipt_verified = true)
                let ok_neg = (((st_unk == led.ErrPayUnknownAccount()) and (st_zkib == led.ErrPayInvalidAmount())) and ((st_small_c == led.ErrPayInvalidAmount()) and (st_nosig == led.ErrInvalidVoucherSig()))) and (st_synth == led.ErrStorageSelfReceiptRejected())

                // 4. Bounded 32-slot counterparty table fails closed on 33rd distinct counterparty in same day (zero eviction!).
                let cp_book = led.NewEnergyLedger()
                let _ = cp_book.OpenAccount(persona_id = 1u32, initial_balance_uj = 0i64)
                var all32_ok : bool = true
                var c : u32 = 1u32
                while c <= 32u32 do
                    let (st_c, _) = cp_book.CreditStorageHostingForDomain(
                        persona_id = 1u32, counterparty_domain_id = 100u32 + c, counterparty_trusted = true,
                        epoch_day = 500u64, kib_hours = 100u64,
                        receipt_seq = c.ToU64(), receipt_hash = c.ToU64(), receipt_verified = true)
                    if st_c != led.PayOk() then
                        all32_ok = false
                    end
                    c = c + 1u32
                end
                let (st_33rd, _) = cp_book.CreditStorageHostingForDomain(
                    persona_id = 1u32, counterparty_domain_id = 200u32, counterparty_trusted = true,
                    epoch_day = 500u64, kib_hours = 100u64,
                    receipt_seq = 33u64, receipt_hash = 33u64, receipt_verified = true)
                // Advancing epoch_day clears all 32 slots so counterparty 200 succeeds on day 501!
                let (st_day501, m_501) = cp_book.CreditStorageHostingForDomain(
                    persona_id = 1u32, counterparty_domain_id = 200u32, counterparty_trusted = true,
                    epoch_day = 501u64, kib_hours = 100u64,
                    receipt_seq = 34u64, receipt_hash = 34u64, receipt_verified = true)

                let ok_cp32 = ((all32_ok and (st_33rd == led.ErrPayTableFull())) and ((st_day501 == led.PayOk()) and (m_501 > 0u64))) and (leg_book.CheckConservation() and cp_book.CheckConservation())
                ret (ok_delta and ok_legacy) and (ok_neg and ok_cp32)
            end
            """;

        var chipVal = RunIdPayDriverOnChip(driver, ChipProfileKind.DesktopNative, parallelBsp: true);
        Assert.True(chipVal.AsBool());
    }

    [Fact]
    public void AuditPass1_Finding1_ExactOrderIndependentDiversifiedStateFunction_DefeatsExploitA_And_ExploitB_On_8x8_Chip()
    {
        const string driver = """
            import pay/energy_ledger as led

            func Main yields bool
                // ===== EXPLOIT A REGRESSION (order invariance & zero 1 KiB-h surplus arbitrage!) =====
                // Order 1: C21(200M base = 50M KiB-h), C22(200M base = 50M KiB-h), C23(10 TiB = 257_698_037_760 KiB-h), then C22 + 1 KiB-h!
                let b1 = led.NewEnergyLedger()
                let _ = b1.OpenAccount(persona_id = 1u32, initial_balance_uj = 0i64)
                let _ = b1.SetAccountDomain(persona_id = 1u32, domain_id = 10u32)
                let (_, m1_a) = b1.CreditStorageHostingForDomain(persona_id = 1u32, counterparty_domain_id = 21u32, counterparty_trusted = true, epoch_day = 2461010u64, kib_hours = 50_000_000u64, receipt_seq = 1u64, receipt_hash = 1u64, receipt_verified = true)
                let (_, m1_b) = b1.CreditStorageHostingForDomain(persona_id = 1u32, counterparty_domain_id = 22u32, counterparty_trusted = true, epoch_day = 2461010u64, kib_hours = 50_000_000u64, receipt_seq = 2u64, receipt_hash = 2u64, receipt_verified = true)
                let (_, m1_c) = b1.CreditStorageHostingForDomain(persona_id = 1u32, counterparty_domain_id = 23u32, counterparty_trusted = true, epoch_day = 2461010u64, kib_hours = 257_698_037_760u64, receipt_seq = 3u64, receipt_hash = 3u64, receipt_verified = true)
                let tot1_before = b1.GetDomainEpochMintedUj(domain_id = 10u32)

                // Order 2 (permuted): C23(10 TiB), C21(200M), C22(200M) -> MUST produce BIT-IDENTICAL total Domain minting!
                let b2 = led.NewEnergyLedger()
                let _ = b2.OpenAccount(persona_id = 1u32, initial_balance_uj = 0i64)
                let _ = b2.SetAccountDomain(persona_id = 1u32, domain_id = 10u32)
                let (_, _) = b2.CreditStorageHostingForDomain(persona_id = 1u32, counterparty_domain_id = 23u32, counterparty_trusted = true, epoch_day = 2461010u64, kib_hours = 257_698_037_760u64, receipt_seq = 1u64, receipt_hash = 1u64, receipt_verified = true)
                let (_, _) = b2.CreditStorageHostingForDomain(persona_id = 1u32, counterparty_domain_id = 21u32, counterparty_trusted = true, epoch_day = 2461010u64, kib_hours = 50_000_000u64, receipt_seq = 2u64, receipt_hash = 2u64, receipt_verified = true)
                let (_, _) = b2.CreditStorageHostingForDomain(persona_id = 1u32, counterparty_domain_id = 22u32, counterparty_trusted = true, epoch_day = 2461010u64, kib_hours = 50_000_000u64, receipt_seq = 3u64, receipt_hash = 3u64, receipt_verified = true)
                let tot2_before = b2.GetDomainEpochMintedUj(domain_id = 10u32)

                // Now C22 adds 1 KiB-h (4 uJ base): MUST pay <= 4 uJ (exact F* delta = 2 uJ), NEVER +53.33 J!
                let (st_1kib, m_1kib) = b1.CreditStorageHostingForDomain(persona_id = 1u32, counterparty_domain_id = 22u32, counterparty_trusted = true, epoch_day = 2461010u64, kib_hours = 1u64, receipt_seq = 4u64, receipt_hash = 4u64, receipt_verified = true)
                let (st_1kib2, m_1kib2) = b2.CreditStorageHostingForDomain(persona_id = 1u32, counterparty_domain_id = 22u32, counterparty_trusted = true, epoch_day = 2461010u64, kib_hours = 1u64, receipt_seq = 4u64, receipt_hash = 4u64, receipt_verified = true)

                let ok_exp_a = ((((tot1_before == tot2_before) and (tot1_before == 466_666_666u64)) and ((st_1kib == led.PayOk()) and (m_1kib <= 4u64))) and ((st_1kib2 == led.PayOk()) and (m_1kib == m_1kib2))) and ((m1_a + m1_b + m1_c) == tot1_before)

                // ===== EXPLOIT B REGRESSION (single counterparty C1 dumping 10 TiB increases total by <= 200 J!) =====
                // Baseline WITHOUT C1: C2, C3, C4 each submit 66_666_667 KiB-h (266_666_668 uJ base each -> sum = 800_000_004 -> F* = 400_000_000 uJ).
                let b_no_c1 = led.NewEnergyLedger()
                let _ = b_no_c1.OpenAccount(persona_id = 1u32, initial_balance_uj = 0i64)
                let _ = b_no_c1.SetAccountDomain(persona_id = 1u32, domain_id = 10u32)
                let (_, _) = b_no_c1.CreditStorageHostingForDomain(persona_id = 1u32, counterparty_domain_id = 22u32, counterparty_trusted = true, epoch_day = 2461011u64, kib_hours = 66_666_667u64, receipt_seq = 1u64, receipt_hash = 1u64, receipt_verified = true)
                let (_, _) = b_no_c1.CreditStorageHostingForDomain(persona_id = 1u32, counterparty_domain_id = 23u32, counterparty_trusted = true, epoch_day = 2461011u64, kib_hours = 66_666_667u64, receipt_seq = 2u64, receipt_hash = 2u64, receipt_verified = true)
                let (_, _) = b_no_c1.CreditStorageHostingForDomain(persona_id = 1u32, counterparty_domain_id = 24u32, counterparty_trusted = true, epoch_day = 2461011u64, kib_hours = 66_666_667u64, receipt_seq = 3u64, receipt_hash = 3u64, receipt_verified = true)
                let tot_no_c1 = b_no_c1.GetDomainEpochMintedUj(domain_id = 10u32)

                // WITH C1 dumping 10 TiB FIRST, then C2, C3, C4 each submit 66_666_667 KiB-h -> F* MUST be 600_000_000 uJ (gain == 200_000_000 <= 200 J, NEVER 399.38 J!)!
                let b_with_c1 = led.NewEnergyLedger()
                let _ = b_with_c1.OpenAccount(persona_id = 1u32, initial_balance_uj = 0i64)
                let _ = b_with_c1.SetAccountDomain(persona_id = 1u32, domain_id = 10u32)
                let (_, _) = b_with_c1.CreditStorageHostingForDomain(persona_id = 1u32, counterparty_domain_id = 21u32, counterparty_trusted = true, epoch_day = 2461011u64, kib_hours = 257_698_037_760u64, receipt_seq = 1u64, receipt_hash = 1u64, receipt_verified = true)
                let (_, _) = b_with_c1.CreditStorageHostingForDomain(persona_id = 1u32, counterparty_domain_id = 22u32, counterparty_trusted = true, epoch_day = 2461011u64, kib_hours = 66_666_667u64, receipt_seq = 2u64, receipt_hash = 2u64, receipt_verified = true)
                let (_, _) = b_with_c1.CreditStorageHostingForDomain(persona_id = 1u32, counterparty_domain_id = 23u32, counterparty_trusted = true, epoch_day = 2461011u64, kib_hours = 66_666_667u64, receipt_seq = 3u64, receipt_hash = 3u64, receipt_verified = true)
                let (_, _) = b_with_c1.CreditStorageHostingForDomain(persona_id = 1u32, counterparty_domain_id = 24u32, counterparty_trusted = true, epoch_day = 2461011u64, kib_hours = 66_666_667u64, receipt_seq = 4u64, receipt_hash = 4u64, receipt_verified = true)
                let tot_with_c1 = b_with_c1.GetDomainEpochMintedUj(domain_id = 10u32)

                let c1_gain = tot_with_c1 - tot_no_c1
                let ok_exp_b = ((tot_no_c1 == 400_000_000u64) and (tot_with_c1 == 600_000_000u64)) and (c1_gain <= led.MaxSingleCounterpartyCapUj())

                let ok_cons = (b1.CheckConservation() and b2.CheckConservation()) and (b_no_c1.CheckConservation() and b_with_c1.CheckConservation())
                ret (ok_exp_a and ok_exp_b) and ok_cons
            end
            """;

        var interpVal = RunIdPayDriverOnInterpreter(driver);
        Assert.True(Assert.IsType<BoolValue>(interpVal).Value);

        var chipVal = RunIdPayDriverOnChip(driver, ChipProfileKind.DesktopNative, parallelBsp: true);
        Assert.True(chipVal.AsBool());
    }

    [Fact]
    public void AuditPass1_Findings2_3_4_5_DomainHopLock_EscrowReserveCap_LegacyIsolation_And_AtomicConservationOverflow_On_8x8_Chip()
    {
        const string driver = """
            import pay/energy_ledger as led

            func Main yields bool
                // ===== FINDING 2: SetAccountDomain locked against mid-day Domain-hopping =====
                let hop_book = led.NewEnergyLedger()
                let _ = hop_book.OpenAccount(persona_id = 1u32, initial_balance_uj = 0i64)
                let _ = hop_book.OpenAccount(persona_id = 2u32, initial_balance_uj = 0i64)
                // Bind Persona 1 -> Domain 10 (allowed once), idempotent re-bind -> PayOk, re-bind to Domain 11 -> ErrPayRevoked!
                let s1_bind = hop_book.SetAccountDomain(persona_id = 1u32, domain_id = 10u32)
                let s1_idem = hop_book.SetAccountDomain(persona_id = 1u32, domain_id = 10u32)
                let s1_hop = hop_book.SetAccountDomain(persona_id = 1u32, domain_id = 11u32)
                // Persona 2 earns credit on default Domain 2 without calling SetAccountDomain -> later SetAccountDomain(2, 99) MUST fail with ErrPayRevoked!
                let (p2_cr, _) = hop_book.CreditStorageHostingForDomain(persona_id = 2u32, counterparty_domain_id = 50u32, counterparty_trusted = true, epoch_day = 2461020u64, kib_hours = 1000u64, receipt_seq = 1u64, receipt_hash = 1u64, receipt_verified = true)
                let s2_hop = hop_book.SetAccountDomain(persona_id = 2u32, domain_id = 99u32)
                let ok_f2 = (((s1_bind == led.PayOk()) and (s1_idem == led.PayOk())) and ((s1_hop == led.ErrPayRevoked()) and (hop_book.GetAccountDomain(persona_id = 1u32) == 10u32))) and (((p2_cr == led.PayOk()) and (s2_hop == led.ErrPayRevoked())) and (hop_book.GetAccountDomain(persona_id = 2u32) == 2u32))

                // ===== FINDING 3: EscrowLock MUST NOT bypass 72 kJ MaxReciprocalReserveUj =====
                let esc_book = led.NewEnergyLedger()
                let _ = esc_book.OpenAccount(persona_id = 1u32, initial_balance_uj = 72_000_000_000i64)
                let _ = esc_book.OpenAccount(persona_id = 2u32, initial_balance_uj = 0i64)
                let lock_st = esc_book.EscrowLock(payer = 1u32, deposit_uj = 72_000_000_000u64)
                // Even though available balance is now 0, escrowed balance is 72 kJ -> Domain aggregate balance is STILL 72 kJ -> MUST reject!
                let (esc_cap_st, esc_cap_uj) = esc_book.CreditStorageHostingForDomain(persona_id = 1u32, counterparty_domain_id = 50u32, counterparty_trusted = true, epoch_day = 2461021u64, kib_hours = 25_165_824u64, receipt_seq = 1u64, receipt_hash = 1u64, receipt_verified = true)
                // Settling 10 kJ to external payee Account 2 reduces Domain 1 aggregate balance to 62 kJ -> legitimately restores headroom!
                let set_st = esc_book.EscrowSettle(payer = 1u32, payee = 2u32, deposit_uj = 72_000_000_000u64, settled_uj = 10_000_000_000u64)
                let (post_set_st, post_set_uj) = esc_book.CreditStorageHostingForDomain(persona_id = 1u32, counterparty_domain_id = 50u32, counterparty_trusted = true, epoch_day = 2461021u64, kib_hours = 25_165_824u64, receipt_seq = 2u64, receipt_hash = 2u64, receipt_verified = true)
                let ok_f3 = ((((lock_st == led.PayOk()) and (esc_cap_st == led.ErrStorageEpochCapReached())) and (esc_cap_uj == 0u64)) and ((set_st == led.PayOk()) and ((post_set_st == led.PayOk()) and (post_set_uj == 89_412_588u64)))) and esc_book.CheckConservation()

                // ===== FINDING 4: Legacy CreditStorageHosting/CreditComputeWork CANNOT mix with ForDomain epoch_day > 0 =====
                let mix_book = led.NewEnergyLedger()
                let _ = mix_book.OpenAccount(persona_id = 1u32, initial_balance_uj = 0i64)
                let (fd_st, fd_uj) = mix_book.CreditStorageHostingForDomain(persona_id = 1u32, counterparty_domain_id = 50u32, counterparty_trusted = true, epoch_day = 2461022u64, kib_hours = 257_698_037_760u64, receipt_seq = 1u64, receipt_hash = 1u64, receipt_verified = true)
                let (leg_mix_s, leg_mix_s_uj) = mix_book.CreditStorageHosting(persona_id = 1u32, kib_hours = 1u64, receipt_seq = 2u64, receipt_hash = 2u64, receipt_verified = true)
                let (leg_mix_c, leg_mix_c_uj) = mix_book.CreditComputeWork(persona_id = 1u32, rewrite_steps = 200u64, receipt_seq = 1u64, receipt_hash = 3u64, receipt_verified = true)
                let ok_f4 = (((fd_st == led.PayOk()) and (fd_uj == 200_000_000u64)) and ((leg_mix_s == led.ErrPayReceiptReplay()) and (leg_mix_s_uj == 0u64))) and (((leg_mix_c == led.ErrPayReceiptReplay()) and (leg_mix_c_uj == 0u64)) and mix_book.CheckConservation())

                // ===== FINDING 5: Conservation i64 overflow guard + atomic zero-mutation on ErrPayTableFull / ErrPayOverflow =====
                // 5a. Near-i64.MaxValue total_initial_uj across two Domains: Domain 1 has (i64.MaxValue - 10), Domain 2 has 0.
                //     Domain 2 attempts to mint 4095 uJ -> total_initial_uj + new_tot would overflow i64 -> MUST fail atomically with ErrPayOverflow
                //     and leave CheckConservation() == true AND Domain 2's epoch slot unallocated (dom_epoch_base == 0)!
                let ovf_book = led.NewEnergyLedger()
                let _ = ovf_book.OpenAccount(persona_id = 1u32, initial_balance_uj = 9_223_372_036_854_775_797i64)
                let _ = ovf_book.OpenAccount(persona_id = 2u32, initial_balance_uj = 0i64)
                let (st_ovf, uj_ovf) = ovf_book.CreditStorageHostingForDomain(persona_id = 2u32, counterparty_domain_id = 50u32, counterparty_trusted = true, epoch_day = 2461023u64, kib_hours = 1024u64, receipt_seq = 1u64, receipt_hash = 1u64, receipt_verified = true)
                let ok_ovf_atomic = (((st_ovf == led.ErrPayOverflow()) and (uj_ovf == 0u64)) and ((ovf_book.GetDomainEpochBaseUj(domain_id = 2u32) == 0u64) and (ovf_book.GetDomainEpochDay(domain_id = 2u32) == 0u64))) and ovf_book.CheckConservation()

                // 5b. Counterparty table full on a SECOND Domain MUST NOT allocate a dangling dom_active slot!
                let full_book = led.NewEnergyLedger()
                let _ = full_book.OpenAccount(persona_id = 1u32, initial_balance_uj = 0i64)
                let _ = full_book.OpenAccount(persona_id = 2u32, initial_balance_uj = 0i64)
                var c : u32 = 1u32
                while c <= 32u32 do
                    let (_, _) = full_book.CreditStorageHostingForDomain(persona_id = 1u32, counterparty_domain_id = 100u32 + c, counterparty_trusted = true, epoch_day = 500u64, kib_hours = 10u64, receipt_seq = c.ToU64(), receipt_hash = c.ToU64(), receipt_verified = true)
                    c = c + 1u32
                end
                let (st_d2_full, _) = full_book.CreditStorageHostingForDomain(persona_id = 2u32, counterparty_domain_id = 200u32, counterparty_trusted = true, epoch_day = 500u64, kib_hours = 10u64, receipt_seq = 1u64, receipt_hash = 1u64, receipt_verified = true)
                // Because Domain 2 failed atomically, its Domain slot was NOT allocated (SetAccountDomain(2, 88) still succeeds!).
                let d2_still_unbound = full_book.SetAccountDomain(persona_id = 2u32, domain_id = 88u32) == led.PayOk()
                let ok_f5 = (ok_ovf_atomic and ((st_d2_full == led.ErrPayTableFull()) and (full_book.GetDomainEpochDay(domain_id = 2u32) == 0u64))) and (d2_still_unbound and full_book.CheckConservation())

                ret (ok_f2 and ok_f3) and (ok_f4 and ok_f5)
            end
            """;

        var interpVal = RunIdPayDriverOnInterpreter(driver);
        Assert.True(Assert.IsType<BoolValue>(interpVal).Value);

        var chipVal = RunIdPayDriverOnChip(driver, ChipProfileKind.DesktopNative, parallelBsp: true);
        Assert.True(chipVal.AsBool());
    }
}
