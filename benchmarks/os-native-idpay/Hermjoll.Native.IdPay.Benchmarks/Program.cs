using Hermjoll.Benchmarks.Harness;
using Hermjoll.Native.Identity;
using Hermjoll.Native.Payments;
using Laeradr.Isa.Model;
using Laeradr.Peripherals.Bus;
using Laeradr.Peripherals.Storage;
using Laeradr.Simulator;
using Laeradr.Simulator.Scaled;
using Laeradr.Simulator.Tile;
using Org.BouncyCastle.Crypto.Digests;
using Org.BouncyCastle.Crypto.Prng;
using Org.BouncyCastle.Security;

namespace Hermjoll.Native.IdPay.Benchmarks;

internal static class Program
{
    public static int Main()
    {
        IScalingBenchmark[] benchmarks =
        [
            new NativeIdentityDomainIntroScalingBenchmark(),
            new NativeVaultSealUnsealDmaScalingBenchmark(),
            new NativePaymentsVoucherBspScalingBenchmark(),
            new NativeR904StorageEconBspScalingBenchmark(),
        ];

        var results = ScalingBenchmarkRunner.RunAll(benchmarks);
        Console.WriteLine(ScalingBenchmarkRunner.FormatMarkdownTable(results));

        if (!results.All(static r => r.Passed))
        {
            Console.Error.WriteLine("One or more 1x -> 8x native identity/payments scaling benchmarks exceeded their ceiling.");
            return 1;
        }

        return 0;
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

        throw new InvalidOperationException($"Benchmark template '{name}' not found.");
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

    /// <summary>
    /// 1. <c>os-native-identity-domain-intro</c>:
    /// Scales native Verdandi three-tier <c>Domain</c>/<c>Persona</c> management, dual-signed
    /// <c>OwnershipTransferCert</c>, Petname lookup, and offline introduction verification on <see cref="ChipSimulator"/>.
    /// </summary>
    private sealed class NativeIdentityDomainIntroScalingBenchmark : IScalingBenchmark
    {
        private sealed record BenchState(ChipSimulator Sim, uint TemplateIdx);

        private static readonly Lazy<LaeradrContainer> CompiledContainer = new(() =>
        {
            const string driver = """
                import id/hierarchy as idh
                import id/introductions as intro

                func BenchIdIntro
                    rounds : i32
                yields u64
                    var ok_count : u64 = 0u64
                    var i : i32 = 0
                    while i < rounds do
                        let reg = idh.NewIdentityRegistry()
                        let (_, mdom) = reg.CreateMachineDomain(root_key_hash = 0x1001u64)
                        let (_, d1) = reg.CreateDomain(parent_domain_id = mdom, tier = idh.DomainTierPersonal(), root_key_hash = 0x2002u64, auto_intro = idh.AutoIntroAllowMembers(), peering = idh.PeeringFreeWithinDomain())
                        let (_, d2) = reg.CreateDomain(parent_domain_id = mdom, tier = idh.DomainTierPersonal(), root_key_hash = 0x3003u64, auto_intro = idh.AutoIntroDisabled(), peering = idh.PeeringStandard())
                        let (_, p1) = reg.CreatePersona(owner_domain_id = d1, root_key_hash = 0x4004u64, sig_alg = idh.SigAlgHybridDefault())
                        let (_, p2) = reg.CreatePersona(owner_domain_id = d2, root_key_hash = 0x5005u64, sig_alg = idh.SigAlgHybridDefault())

                        let s_old = reg.SignTransferOffer(persona_id = p1, from_domain_id = d1, to_domain_id = d2, from_key_epoch = 1u32, not_after_ticks = 999u64)
                        let s_new = reg.SignTransferAccept(persona_id = p1, from_domain_id = d1, to_domain_id = d2, from_key_epoch = 1u32, new_root_key_hash = 0x6006u64, not_after_ticks = 999u64)
                        let cert = idh.OwnershipTransferCert with
                            persona_id = p1, from_domain_id = d1, to_domain_id = d2,
                            from_key_epoch = 1u32, new_root_key_hash = 0x6006u64, not_after_ticks = 999u64,
                            old_domain_sig = s_old, new_domain_sig = s_new
                        end
                        let x_st = reg.TransferPersonaOwnership(cert = cert, now_ticks = 100u64)
                        let _ = reg.SetPetname(target_principal = p2, petname_hash = 0xABCDu64)
                        let disp = reg.ResolveDisplayIdentity(target_principal = p2, trusted_domain_id = d1, introducer_id = 0u32, self_claim_hash = 0x1111u64)

                        let led = intro.NewIntroductionLedger()
                        let nonce_v = (i + 1).ToU64()
                        let (c_lo, c_hi) = intro.ComputeOfflineCommitmentPure(issuer_id = p1, nonce_lo = nonce_v, nonce_hi = 77u64, passphrase_hash = 99u64)
                        let (c_st, tok) = led.CreateOfflineIntro(issuer_persona = p1, offered_caps = intro.IntroCapBoth(), nonce_lo = nonce_v, nonce_hi = 77u64, commit_lo = c_lo, commit_hi = c_hi, not_after_ticks = 500u64)
                        let r_st = led.RedeemOfflineIntroPure(token_id = tok, redeemer_persona = p2, passphrase_hash = 99u64, now_ticks = 200u64, grant_duration_ticks = 1000u64)
                        let rep_st = led.RedeemOfflineIntroPure(token_id = tok, redeemer_persona = p2, passphrase_hash = 99u64, now_ticks = 201u64, grant_duration_ticks = 1000u64)

                        if (((x_st == 0u16) and (disp.trust_layer == idh.NameSourceLocalPetname())) and ((c_st == 0u16) and ((r_st == 0u16) and (rep_st == intro.ErrIntroReplay())))) then
                            ok_count = ok_count + 1u64
                        end
                        i = i + 1
                    end
                    ret ok_count
                end

                func Main yields u64
                    ret BenchIdIntro(rounds = 1)
                end
                """;
            var linked = NativeIdentityCatalog.CompileAndLinkWithIdentity(
                driver,
                driverNamespace: "id_bench",
                extraRootTemplates: ["Main", "BenchIdIntro"]);
            return linked.Container!;
        });

        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "os-native-identity-domain-intro",
            BaseSize: 2,
            WarmupIterations: 6,
            MeasuredIterations: 11);

        public object Prepare(int size)
        {
            var container = CompiledContainer.Value;
            var tplIdx = FindTemplate(container, "BenchIdIntro");
            var cfg = SimulatorConfig.FromProfile(
                ChipProfileKind.CompactTest,
                maxSteps: 10_000_000,
                enableSpilling: false,
                validateContainer: false);
            var sim = new ChipSimulator(container, cfg);
            return new BenchState(sim, tplIdx);
        }

        public long Run(int size, object? state)
        {
            var s = (BenchState)state!;
            var tile0 = s.Sim.GetTile(0);
            tile0.ResetTileGraph();
            var argSlot = tile0.AllocateImmU32Node((uint)size);
            tile0.LoadTemplateWithRoots(s.TemplateIdx, [PortValue.FromSlot(argSlot, PortSlot.Principal), PortValue.FromRoot(0)]);
            var res = s.Sim.RunParallel(maxSteps: 10_000_000, epochBatchSize: 256);
            if (!res.ReachedNormalForm)
            {
                throw new InvalidOperationException("os-native-identity-domain-intro did not reach normal form.");
            }

            var val = s.Sim.ReadRootValue(0);
            if (val.Kind != SimValueKind.U64 || val.AsU64() != (ulong)size)
            {
                throw new InvalidOperationException($"os-native-identity-domain-intro checksum mismatch: expected {size}, got {val}.");
            }

            return (long)val.AsU64() + (long)res.TotalInteractions;
        }
    }

    /// <summary>
    /// 2. <c>os-native-vault-seal-unseal</c>:
    /// Scales native Verdandi <see cref="CryptoEdgeActor"/> <c>SHA-256</c> key-derivation +
    /// <c>ChaCha20-Poly1305</c> AEAD Seal/Open + <c>@tcb_extmem_fill_zero</c> DMA rounds directly on
    /// <see cref="ChipSimulator"/> (full RFC 9106 <c>Argon2id</c> + <c>DiskEdgeActor</c> cold-boot
    /// <c>VaultGate</c> seal/unseal is verified end-to-end in <c>Hermjoll.Native.IdPay.Tests</c>).
    /// </summary>
    private sealed class NativeVaultSealUnsealDmaScalingBenchmark : IScalingBenchmark
    {
        private sealed record VaultBenchState(
            ChipSimulator Sim,
            PeripheralBus Bus,
            CryptoEdgeActor Crypto,
            BufferCap DmaBuf,
            uint TemplateIdx);

        private static readonly Lazy<LaeradrContainer> CompiledContainer = new(() =>
        {
            const string driver = """
                import id/hw_bridge as hw

                // Exercises native Verdandi SHA-256 key derivation + ChaCha20-Poly1305 Seal + Open + @tcb_extmem_fill_zero
                // directly over live CryptoEdgeActor BufferCap DMA for `rounds` iterations!
                func BenchVaultDma
                    crypto_cap : u64
                    buf_cap : u64
                    buf_id : u32
                    buf_gen : u32
                    rounds : i32
                yields u64
                    let dma = hw.MakeDmaBuf(
                        cap_handle = buf_cap,
                        buffer_id = buf_id,
                        generation = buf_gen,
                        byte_length = 4096u32,
                        permissions = 24u16,
                        owner_actor_id = 0u32)

                    var ok_count : u64 = 0u64
                    var i : i32 = 0
                    while i < rounds do
                        let idx_u64 = i.ToU64()
                        // 1. Write 32B passphrase seed at offset 0 and derive 32B key via live CryptoEdgeActor.Sha256 -> offset 64.
                        let st_seed = dma.StoreU64(offset = 0u32, value = 0x5641_554C_5453_4545u64.AddWrap(other = idx_u64))
                        if st_seed != 0u64 then
                            ret 0u64
                        end
                        let (h_st, _) = hw.CryptoSha256Dma(crypto_cap = crypto_cap, buf = dma, in_offset = 0u32, in_length = 32u32, out_offset = 64u32)
                        if h_st != 0u32 then
                            ret 0u64
                        end

                        // 2. Stage ChaCha20-Poly1305 Seal request at offset 128 (strict completion-token barrier before Seal!).
                        let s0 = dma.CopyRange(dst_offset = 128u32, src_offset = 64u32, length = 32u32)
                        let s1 = dma.StoreU64(offset = 160u32, value = idx_u64.AddWrap(other = 1u64))
                        let s2 = dma.StoreU32(offset = 168u32, value = 0x1234_5678u32)
                        let s3 = dma.StoreU32(offset = 172u32, value = 16u32)
                        let s4 = dma.StoreU32(offset = 176u32, value = 64u32)
                        let s5 = dma.StoreU64(offset = 180u32, value = 0x544C_5648_0000_0001u64)
                        let s6 = dma.StoreU64(offset = 196u32, value = 0xCAFE_BABE_DEAD_BEEFu64.AddWrap(other = idx_u64))
                        if ((((s0 + s1) + (s2 + s3)) + ((s4 + s5) + s6)) != 0u64) then
                            ret 0u64
                        end
                        let (s_st, _) = hw.CryptoChaChaSealDma(crypto_cap = crypto_cap, buf = dma, in_offset = 128u32, in_length = 132u32, out_offset = 512u32, out_capacity = 80u32)
                        if s_st != 0u32 then
                            ret 0u64
                        end

                        // 3. Stage ChaCha20-Poly1305 Open request at offset 1024 -> plaintext at offset 1536!
                        let o0 = dma.CopyRange(dst_offset = 1024u32, src_offset = 128u32, length = 68u32)
                        let o1 = dma.CopyRange(dst_offset = 1092u32, src_offset = 512u32, length = 80u32)
                        if (o0 + o1) != 0u64 then
                            ret 0u64
                        end
                        let (o_st, _) = hw.CryptoChaChaOpenDma(crypto_cap = crypto_cap, buf = dma, in_offset = 1024u32, in_length = 148u32, out_offset = 1536u32, out_capacity = 64u32)
                        if o_st != 0u32 then
                            ret 0u64
                        end

                        let pt0 = dma.LoadU64(offset = 1536u32)
                        if pt0 == 0xCAFE_BABE_DEAD_BEEFu64.AddWrap(other = idx_u64) then
                            let z0 = dma.FillZero(offset = 64u32, length = 32u32)
                            let z1 = dma.FillZero(offset = 1536u32, length = 64u32)
                            if (z0 + z1) == 0u64 then
                                ok_count = ok_count + 1u64
                            end
                        end
                        i = i + 1
                    end
                    ret ok_count
                end

                func Main yields u64
                    ret 0u64
                end
                """;
            var linked = NativeIdentityCatalog.CompileAndLinkWithIdentity(
                driver,
                driverNamespace: "vault_bench",
                extraRootTemplates: ["Main", "BenchVaultDma"]);
            return linked.Container!;
        });

        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "os-native-vault-seal-unseal",
            BaseSize: 3,
            WarmupIterations: 6,
            MeasuredIterations: 11);

        public object Prepare(int size)
        {
            var container = CompiledContainer.Value;
            var tplIdx = FindTemplate(container, "BenchVaultDma");
            var cfg = SimulatorConfig.FromProfile(
                ChipProfileKind.CompactTest,
                maxSteps: 10_000_000,
                enableSpilling: false,
                validateContainer: false);
            var sim = new ChipSimulator(container, cfg);
            var bus = new PeripheralBus(sim, enableReplayRecording: false);
            var gen = new DigestRandomGenerator(new Sha256Digest());
            gen.AddSeedMaterial(0x1234_5678L);
            var crypto = new CryptoEdgeActor(bus.Directory.AllocatePeripheralActorId(), bus.Buffers, secureRandom: new SecureRandom(gen));
            var desc = bus.AttachPeripheral(crypto);
            _ = bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, desc.DeviceId);
            if (!bus.Buffers.TryAllocate(0, 4096, CapPermissions.Read | CapPermissions.Write, 65536, out var dmaBuf, out _))
            {
                throw new InvalidOperationException("Failed to allocate DMA buffer for vault benchmark.");
            }

            return new VaultBenchState(sim, bus, crypto, dmaBuf, tplIdx);
        }

        public long Run(int size, object? state)
        {
            var s = (VaultBenchState)state!;
            var tile0 = s.Sim.GetTile(0);
            tile0.ResetTileGraph();
            var args = PackTuple(tile0, [
                s.Sim.CreateBootCapability(0, s.Crypto.ActorId, CapPermissions.All),
                s.Sim.CreateBufferCapability(0, s.DmaBuf.BufferId, s.DmaBuf.Generation, CapPermissions.Read | CapPermissions.Write),
                tile0.AllocateImmU32Node(s.DmaBuf.BufferId),
                tile0.AllocateImmU32Node(s.DmaBuf.Generation),
                tile0.AllocateImmU32Node((uint)size),
            ]);
            tile0.LoadTemplateWithRoots(s.TemplateIdx, [PortValue.FromSlot(args, PortSlot.Principal), PortValue.FromRoot(0)]);

            var res = s.Sim.RunParallel(maxSteps: 10_000_000, epochBatchSize: 256);
            if (!res.ReachedNormalForm)
            {
                throw new InvalidOperationException("os-native-vault-seal-unseal did not reach normal form.");
            }

            var val = s.Sim.ReadRootValue(0);
            if (val.Kind != SimValueKind.U64 || val.AsU64() != (ulong)size)
            {
                throw new InvalidOperationException($"os-native-vault-seal-unseal checksum mismatch: expected {size}, got {val}.");
            }

            return (long)val.AsU64() + (long)res.TotalInteractions;
        }
    }

    /// <summary>
    /// 3. <c>os-native-payments-voucher-bsp</c>:
    /// Scales native Verdandi <c>EnergyLedger</c> double-entry transfers, <c>"HVCH"</c> <c>PaymentVoucher</c>
    /// channel progression, and notional <c>ViewingMeter</c> royalty metering concurrently across 4 tiles
    /// in the <c>8x8</c> <c>DesktopNative</c> Identity &amp; Payments zone (<c>(4,1)..(7,1)</c> = tiles 12..15)!
    /// </summary>
    private sealed class NativePaymentsVoucherBspScalingBenchmark : IScalingBenchmark
    {
        private sealed record BspBenchState(ChipSimulator Sim, uint TemplateIdx, ushort StartTile, ushort TileCount);

        private static readonly Lazy<LaeradrContainer> CompiledContainer = new(() =>
        {
            const string driver = """
                import pay/energy_ledger as led
                import pay/royalty_channels as rc

                func BenchPayments
                    rounds : i32
                yields u64
                    let book = led.NewEnergyLedger()
                    let _ = book.OpenAccount(persona_id = 1u32, initial_balance_uj = 100_000_000i64)
                    let _ = book.OpenAccount(persona_id = 2u32, initial_balance_uj = 0i64)
                    let (_, pcap) = book.MintPaymentCap(
                        payer_persona = 1u32,
                        currency_id = led.CurrencyEnergyCredit(),
                        max_uj = 50_000_000u64,
                        confirm_above_uj = 0u64,
                        not_after_ticks = 1_000_000u64)

                    let _ = book.EscrowLock(payer = 1u32, deposit_uj = 10_000_000u64)
                    let chs = rc.NewPaymentChannelTable()
                    let (_, cid) = chs.OpenChannel(
                        payer = 1u32, payee = 2u32,
                        currency_id = led.CurrencyEnergyCredit(),
                        deposit_uj = 10_000_000u64,
                        expiry_ticks = 1_000_000u64,
                        now_ticks = 10u64)

                    let q = rc.MakeViewingQuote(provider_persona = 2u32, rate_uj_per_sec = 100u64, valid_until_ns = 1_000_000_000_000u64, sig_verified = true)
                    let (_, meter) = rc.OpenViewingMeter(viewer_persona = 1u32, creator_persona = 2u32, quote = q, opened_ns = 0u64)

                    var ok_count : u64 = 0u64
                    var i : i32 = 0
                    while i < rounds do
                        let seq = (i + 1).ToU64()
                        let tx_st = book.PeerTransfer(
                            payer = 1u32, payee = 2u32, relay_persona = 0u32,
                            amount_uj = 1_000u64, relay_fee_uj = 0u64,
                            shared_peering_domain = true, pcap_id = pcap,
                            currency_id = led.CurrencyEnergyCredit(),
                            now_ticks = 100u64 + seq, user_confirmed = true)

                        let v = rc.PaymentVoucher with
                            magic = rc.MagicHvch(), version = rc.ProtocolVersion1(), flags = rc.VoucherFlagNone(),
                            channel_id = cid, seq = seq, cumulative_uj = seq * 500u64,
                            quote_hash = 1u64, receipt_hash = seq, issued_ticks = 100u64 + seq, sig_verified = true
                        end
                        let (v_st, v_delta) = chs.AcceptVoucher(voucher = v, now_ticks = 100u64 + seq)

                        let now_ns = (6u64 + seq) * rc.NsPerSecond()
                        let (m_st, m_chg) = meter.Tick(now_ns = now_ns)

                        if (((tx_st == 0u16) and (v_st == 0u16)) and (v_delta == 500u64)) and ((m_st == 0u16) and (m_chg >= 100u64)) then
                            ok_count = ok_count + 1u64
                        end
                        i = i + 1
                    end

                    if not book.CheckConservation() then
                        ret 0u64
                    end
                    ret ok_count
                end

                func Main yields u64
                    ret BenchPayments(rounds = 1)
                end
                """;
            var linked = NativePaymentsCatalog.CompileAndLinkWithIdPay(
                driver,
                driverNamespace: "pay_bench",
                extraRootTemplates: ["Main", "BenchPayments"]);
            return linked.Container!;
        });

        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "os-native-payments-voucher-bsp",
            BaseSize: 3,
            WarmupIterations: 6,
            MeasuredIterations: 11);

        public object Prepare(int size)
        {
            var container = CompiledContainer.Value;
            var tplIdx = FindTemplate(container, "BenchPayments");
            var cfg = SimulatorConfig.FromProfile(
                ChipProfileKind.DesktopNative,
                maxSteps: 10_000_000,
                enableSpilling: false,
                validateContainer: false);
            var sim = new ChipSimulator(container, cfg);
            // Identity & Payments zone on 8x8 mesh: tiles (4,1)..(7,1) = tile IDs 12, 13, 14, 15.
            return new BspBenchState(sim, tplIdx, StartTile: 12, TileCount: 4);
        }

        public long Run(int size, object? state)
        {
            var s = (BspBenchState)state!;
            for (ushort offset = 0; offset < s.TileCount; offset++)
            {
                var tileId = (ushort)(s.StartTile + offset);
                var tile = s.Sim.GetTile(tileId);
                tile.ResetTileGraph();
                var argSlot = tile.AllocateImmU32Node((uint)size);
                tile.LoadTemplateWithRoots(s.TemplateIdx, [PortValue.FromSlot(argSlot, PortSlot.Principal), PortValue.FromRoot(0)]);
            }

            var res = s.Sim.RunParallel(maxSteps: 10_000_000, epochBatchSize: 256);
            if (!res.ReachedNormalForm)
            {
                throw new InvalidOperationException("os-native-payments-voucher-bsp did not reach normal form.");
            }

            long checksum = (long)res.TotalInteractions;
            for (ushort offset = 0; offset < s.TileCount; offset++)
            {
                var tileId = (ushort)(s.StartTile + offset);
                var tileVal = s.Sim.ReadRootValue(0, tileId: tileId);
                if (tileVal.Kind != SimValueKind.U64 || tileVal.AsU64() != (ulong)size)
                {
                    throw new InvalidOperationException($"os-native-payments-voucher-bsp tile {tileId} mismatch: expected {size}, got {tileVal}.");
                }

                checksum += (long)tileVal.AsU64();
            }

            return checksum;
        }
    }

    /// <summary>
    /// 4. <c>os-native-r904-storage-econ-bsp</c>:
    /// Scales native Verdandi <c>R9-04</c> Option A1 unified diminishing storage + compute hosting
    /// (<c>MulDivU64</c>, <c>EvaluateReciprocalCurve</c>, Domain-aggregated daily epoch accounting,
    /// rotating 4-counterparty <c>25%</c> diversity caps, periodic epoch-day rollovers, and exact
    /// conservation) concurrently across 4 tiles in the <c>8x8</c> <c>DesktopNative</c> Identity &amp; Payments zone!
    /// </summary>
    private sealed class NativeR904StorageEconBspScalingBenchmark : IScalingBenchmark
    {
        private sealed record R904BenchState(ChipSimulator Sim, uint TemplateIdx, ushort StartTile, ushort TileCount);

        private static readonly Lazy<LaeradrContainer> CompiledContainer = new(() =>
        {
            const string driver = """
                import pay/energy_ledger as led

                func BenchR904StorageEcon
                    rounds : i32
                yields u64
                    let book = led.NewEnergyLedger()
                    let _ = book.OpenAccount(persona_id = 1u32, initial_balance_uj = 0i64)
                    let _ = book.OpenAccount(persona_id = 2u32, initial_balance_uj = 0i64)
                    let _ = book.SetAccountDomain(persona_id = 1u32, domain_id = 10u32)
                    let _ = book.SetAccountDomain(persona_id = 2u32, domain_id = 10u32)

                    var ok_count : u64 = 0u64
                    var i : i32 = 0
                    while i < rounds do
                        let seq = (i + 1).ToU64()
                        // Roll epoch_day every 8 rounds across 4 rotating distinct trusted counterparties (21..24).
                        let epoch_day = 2461000u64 + (i / 8).ToU64()
                        let cp_dom = 21u32 + (i % 4).ToU32()

                        let (st_s, c_s) = book.CreditStorageHostingForDomain(
                            persona_id = 1u32,
                            counterparty_domain_id = cp_dom,
                            counterparty_trusted = true,
                            epoch_day = epoch_day,
                            kib_hours = 2_457_600u64,
                            receipt_seq = seq,
                            receipt_hash = seq,
                            receipt_verified = true)

                        let (st_c, c_c) = book.CreditComputeWorkForDomain(
                            persona_id = 2u32,
                            counterparty_domain_id = cp_dom,
                            counterparty_trusted = true,
                            epoch_day = epoch_day,
                            rewrite_steps = 2_000_000_000u64,
                            receipt_seq = seq,
                            receipt_hash = seq.AddWrap(other = 10_000u64),
                            receipt_verified = true)

                        if (((st_s == led.PayOk()) and (c_s > 0u64)) and ((st_c == led.PayOk()) and (c_c > 0u64))) then
                            ok_count = ok_count + 1u64
                        end
                        i = i + 1
                    end

                    if not book.CheckConservation() then
                        ret 0u64
                    end
                    ret ok_count
                end

                func Main yields u64
                    ret BenchR904StorageEcon(rounds = 1)
                end
                """;
            var linked = NativePaymentsCatalog.CompileAndLinkWithIdPay(
                driver,
                driverNamespace: "r904_bench",
                extraRootTemplates: ["Main", "BenchR904StorageEcon"]);
            return linked.Container!;
        });

        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "os-native-r904-storage-econ-bsp",
            BaseSize: 4,
            WarmupIterations: 6,
            MeasuredIterations: 11);

        public object Prepare(int size)
        {
            var container = CompiledContainer.Value;
            var tplIdx = FindTemplate(container, "BenchR904StorageEcon");
            var cfg = SimulatorConfig.FromProfile(
                ChipProfileKind.DesktopNative,
                maxSteps: 50_000_000,
                enableSpilling: false,
                validateContainer: false);
            var sim = new ChipSimulator(container, cfg);
            return new R904BenchState(sim, tplIdx, StartTile: 12, TileCount: 4);
        }

        public long Run(int size, object? state)
        {
            var s = (R904BenchState)state!;
            for (ushort offset = 0; offset < s.TileCount; offset++)
            {
                var tileId = (ushort)(s.StartTile + offset);
                var tile = s.Sim.GetTile(tileId);
                tile.ResetTileGraph();
                var argSlot = tile.AllocateImmU32Node((uint)size);
                tile.LoadTemplateWithRoots(s.TemplateIdx, [PortValue.FromSlot(argSlot, PortSlot.Principal), PortValue.FromRoot(0)]);
            }

            var res = s.Sim.RunParallel(maxSteps: 50_000_000, epochBatchSize: 256);
            if (!res.ReachedNormalForm)
            {
                throw new InvalidOperationException("os-native-r904-storage-econ-bsp did not reach normal form.");
            }

            long checksum = (long)res.TotalInteractions;
            for (ushort offset = 0; offset < s.TileCount; offset++)
            {
                var tileId = (ushort)(s.StartTile + offset);
                var tileVal = s.Sim.ReadRootValue(0, tileId: tileId);
                if (tileVal.Kind != SimValueKind.U64 || tileVal.AsU64() != (ulong)size)
                {
                    throw new InvalidOperationException($"os-native-r904-storage-econ-bsp tile {tileId} mismatch: expected {size}, got {tileVal}.");
                }

                checksum += (long)tileVal.AsU64();
            }

            return checksum;
        }
    }
}
