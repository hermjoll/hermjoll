using System.Collections.Immutable;
using System.Globalization;
using Hermjoll.Benchmarks.Harness;
using Hermjoll.Native.Microkernel;
using Hermjoll.Native.Tcb;
using Laeradr.Isa.Codec;
using Laeradr.Isa.Model;
using Laeradr.Isa.Validator;
using Laeradr.Simulator;
using Laeradr.Simulator.Scaled;
using Laeradr.Simulator.Tile;

namespace Hermjoll.Native.Kernel.Benchmarks;

internal static class Program
{
    public static int Main()
    {
        IScalingBenchmark[] benchmarks =
        [
            new HnbiBootVerifyScalingBenchmark(),
            new NativeCapAttenuateRevokeScalingBenchmark(),
            new NativeCompartmentBudgetBspScalingBenchmark(),
        ];

        var results = ScalingBenchmarkRunner.RunAll(benchmarks);
        Console.WriteLine(ScalingBenchmarkRunner.FormatMarkdownTable(results));

        if (!results.All(static r => r.Passed))
        {
            Console.Error.WriteLine("One or more 1x -> 8x native kernel scaling benchmarks exceeded their ceiling.");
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

    /// <summary>
    /// Scales verified <c>"HNBI"</c>/<c>"HBMF"</c> multi-bundle boot image verification
    /// (SHA-256 hashing + Hybrid Ed25519 + ML-DSA-65 verification + <see cref="LbcCodec.Decode"/> +
    /// unprivileged <see cref="IsaValidator"/>) from 1x to 8x embedded Verdandi service bundles.
    /// </summary>
    private sealed class HnbiBootVerifyScalingBenchmark : IScalingBenchmark
    {
        private sealed record VerifyBenchState(byte[] SignedImage, NativeBootTrustAnchor TrustAnchor);

        private static readonly Lazy<NativeBootSigningKeyPair> SigningKey = new(() => NativeBootSigningKeyPair.Generate());
        private static readonly Lazy<CompiledNativeMicrokernel> BaseKernel = new(() =>
            NativeMicrokernelCatalog.BuildBootImage(SigningKey.Value, bootRollbackEpoch: 1));

        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "os-native-tcb-hnbi-verify",
            BaseSize: 6,
            WarmupIterations: 4,
            MeasuredIterations: 9);

        public object Prepare(int size)
        {
            var baseImg = BaseKernel.Value;
            var tcb = NativeTcbCatalog.CoreBundle;
            // Cycle uniformly over the 6 compiled native kernel modules so 1x (size=6) and 8x (size=48)
            // have identical per-bundle byte/template composition rather than skewing across stdlib vs kernel sizes.
            var kernelSeed = NativeMicrokernelCatalog.KernelModules
                .Select(m =>
                {
                    var mod = baseImg.ProjectResult.Modules[m.NamespaceName];
                    return new HnbiBundlePayload(HnbiBundleKind.VerdandiService, mod.LbcBytes, mod.ContainerHash);
                })
                .ToArray();

            var bundles = new List<HnbiBundlePayload>(size + 1)
            {
                new(HnbiBundleKind.TcbLasm, tcb.LbcBytes, tcb.ContentHash),
            };
            var services = ImmutableArray.CreateBuilder<HbmfServiceEntry>(size);
            var svcBudget = new HbmfBudgetSlice(100_000, 4096, 4_194_304, 8, 64, PriorityClass: 1, TilePlacement: 0, TileMask: ulong.MaxValue);

            for (var i = 0; i < size; i++)
            {
                var templateBundle = kernelSeed[i % kernelSeed.Length];
                bundles.Add(templateBundle);
                services.Add(new HbmfServiceEntry(
                    string.Create(CultureInfo.InvariantCulture, $"NativeSvc_{i}"),
                    templateBundle.ContentHash,
                    svcBudget,
                    DeviceGrantsMask: 0,
                    RestartPolicy: 0,
                    PriorityClass: 1));
            }

            var manifest = new HbmfBootManifest(BootRollbackEpoch: 5, Services: services.MoveToImmutable());
            var signedBytes = NativeBootImageCodec.BuildSignedBootImage(manifest, bundles, [], SigningKey.Value);
            return new VerifyBenchState(signedBytes, SigningKey.Value.CreateTrustAnchor(lastSealedEpoch: 5));
        }

        public long Run(int size, object? state)
        {
            var s = (VerifyBenchState)state!;
            var verified = NativeBootImageCodec.VerifyAndParse(s.SignedImage, s.TrustAnchor);
            if (!verified.Succeeded || verified.Image is null)
            {
                throw new InvalidOperationException($"HNBI verify failed: {verified.ErrorReason}");
            }

            long totalTemplates = 0;
            for (var i = 0; i < verified.Image.Bundles.Length; i++)
            {
                var payload = verified.Image.Bundles[i];
                var decoded = LbcCodec.Decode(payload.LbcBytes.Span);
                if (!decoded.IsSuccess || decoded.Value is null)
                {
                    throw new InvalidOperationException($"Decode failed for bundle {i}.");
                }

                var isPriv = i == 0 && payload.Kind == HnbiBundleKind.TcbLasm;
                var val = IsaValidator.Validate(decoded.Value, new ValidationOptions(VerifyContentHashes: true, AllowPrivilegedCapConstruction: isPriv));
                if (!val.IsSuccess)
                {
                    throw new InvalidOperationException($"IsaValidator failed for bundle {i}.");
                }

                totalTemplates += decoded.Value.Templates.Length;
            }

            return totalTemplates;
        }
    }

    /// <summary>
    /// Scales native Verdandi <c>CapTable</c> membrane creation, allocation, monotonic attenuation,
    /// access validation, and transitive revocation executing directly on <see cref="ChipSimulator"/>.
    /// </summary>
    private sealed class NativeCapAttenuateRevokeScalingBenchmark : IScalingBenchmark
    {
        private sealed record CapBenchState(ChipSimulator Sim, uint BenchTemplateIdx);

        private static readonly Lazy<LaeradrContainer> CompiledContainer = new(() =>
        {
            const string driver = """
                import kernel/cap_table as caps

                func BenchCaps
                    rounds : i32
                yields u64
                    let tbl = caps.NewCapTable()
                    var acc : u64 = 0u64
                    var i : i32 = 0
                    while i < rounds do
                        let (_, m) = tbl.CreateMembrane()
                        let (_, root_c) = tbl.AllocateCap(target_id = 10u32, perm_mask = 63u16, membrane_id = m, caveat_mask = 1u16, resource_kind = 1u16)
                        let (_, child_c) = tbl.AttenuateCap(cap = root_c, requested_perms = 9u16, added_caveats = 2u16, attach_membrane_id = 0u32)
                        let ok_st = tbl.ValidateAccess(cap = child_c, required_perm = 9u16)
                        let _ = tbl.RevokeMembrane(membrane_id = m)
                        let rev_st = tbl.ValidateAccess(cap = child_c, required_perm = 1u16)
                        let _ = tbl.RevokeSlot(slot_id = root_c.slot_id)
                        let _ = tbl.RevokeSlot(slot_id = child_c.slot_id)
                        acc = acc.AddWrap(other = ok_st.ToU64().AddWrap(other = rev_st.ToU64()))
                        i = i + 1
                    end
                    ret acc
                end

                func Main yields u64
                    ret BenchCaps(rounds = 1)
                end
                """;
            var linked = NativeMicrokernelCatalog.CompileAndLinkWithKernel(
                driver,
                driverNamespace: "capbench",
                extraRootTemplates: ["Main", "BenchCaps"]);
            return linked.Container!;
        });

        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "os-native-cap-attenuate-revoke",
            BaseSize: 4,
            WarmupIterations: 6,
            MeasuredIterations: 11);

        public object Prepare(int size)
        {
            var container = CompiledContainer.Value;
            var tplIdx = FindTemplate(container, "BenchCaps");
            var cfg = SimulatorConfig.FromProfile(
                ChipProfileKind.CompactTest,
                maxSteps: 10_000_000,
                enableSpilling: false,
                validateContainer: false);
            var sim = new ChipSimulator(container, cfg);
            return new CapBenchState(sim, tplIdx);
        }

        public long Run(int size, object? state)
        {
            var s = (CapBenchState)state!;
            var tile0 = s.Sim.GetTile(0);
            tile0.ResetTileGraph();
            var argSlot = tile0.AllocateImmU32Node((uint)size);
            tile0.LoadTemplateWithRoots(s.BenchTemplateIdx, [PortValue.FromSlot(argSlot, PortSlot.Principal), PortValue.FromRoot(0)]);
            var res = s.Sim.RunParallel(maxSteps: 10_000_000, epochBatchSize: 256);
            if (!res.ReachedNormalForm)
            {
                throw new InvalidOperationException("Native CapTable benchmark did not reach normal form.");
            }

            var accVal = s.Sim.ReadRootValue(0);
            if (accVal.Kind != SimValueKind.U64)
            {
                throw new InvalidOperationException($"Native CapTable benchmark returned unexpected {accVal.Kind}.");
            }

            // Every round must return ok_st == 0 and rev_st == 0x0004 (ErrCapRevoked), so exact checksum == size * 4.
            var expectedChecksum = (ulong)size * 4UL;
            if (accVal.AsU64() != expectedChecksum)
            {
                throw new InvalidOperationException($"Native CapTable benchmark status checksum mismatch: expected {expectedChecksum}, got {accVal.AsU64()}.");
            }

            return (long)accVal.AsU64() + (long)res.TotalInteractions;
        }
    }

    /// <summary>
    /// Scales native Verdandi <c>CompartmentManager</c> + hierarchical <c>BudgetSlice</c> scheduling
    /// running concurrently across <c>8x8</c> BSP parallel tiles on <see cref="ChipSimulator"/>.
    /// </summary>
    private sealed class NativeCompartmentBudgetBspScalingBenchmark : IScalingBenchmark
    {
        private sealed record BspBenchState(ChipSimulator Sim, uint BenchTemplateIdx, int ActiveTiles);

        private static readonly Lazy<LaeradrContainer> CompiledContainer = new(() =>
        {
            const string driver = """
                import kernel/scheduler as sched
                import kernel/compartment as comp

                func BenchCompartments
                    rounds : i32
                yields u64
                    let root_b = sched.MakeBudget(
                        steps_per_epoch = 1_000_000u64,
                        max_node_slots = 32_768u32,
                        max_buffer_bytes = 67_108_864u64,
                        max_actors = 64u32,
                        max_mailbox_msgs = 256u32,
                        priority_class = sched.PriorityRealtimeUi(),
                        tile_placement = sched.PlacementAutoSpread(),
                        tile_mask = 0xFFFF_FFFF_FFFF_FFFFu64,
                        tile_mask_hi = 0u64)
                    let mgr = comp.NewCompartmentManager(root_budget = root_b, root_code_hash = 0x1000u64)
                    let sc = sched.NewFairScheduler()
                    let child_b = sched.MakeBudget(
                        steps_per_epoch = 50_000u64,
                        max_node_slots = 1024u32,
                        max_buffer_bytes = 1_048_576u64,
                        max_actors = 4u32,
                        max_mailbox_msgs = 16u32,
                        priority_class = sched.PriorityInteractive(),
                        tile_placement = sched.PlacementTileMask(),
                        tile_mask = 0x0000_0000_0000_00FFu64,
                        tile_mask_hi = 0u64)

                    var acc : u64 = 0u64
                    var i : i32 = 0
                    while i < rounds do
                        let r = mgr.SpawnCompartment(parent_id = 0u32, code_hash = 0x2000u64, budget = child_b, delegated_cap_count = 0u32)
                        let _ = sc.RegisterQuota(comp_id = r.compartment_id, steps_per_epoch = 50_000u64)
                        let _ = sc.Enqueue(comp_id = r.compartment_id, priority_class = sched.PriorityInteractive())
                        let (_, cid, _) = sc.DispatchNext()
                        let ch = sc.ChargeSteps(comp_id = cid, steps = 10_000u64)
                        let term = mgr.TerminateCompartment(comp_id = r.compartment_id, control_cap_handle = r.control_cap_handle)
                        acc = acc.AddWrap(other = r.status.ToU64().AddWrap(other = ch.ToU64().AddWrap(other = term.ToU64())))
                        i = i + 1
                    end
                    if not mgr.CheckBudgetConservation(parent_id = 0u32) then
                        ret 0xFFFFu64
                    end
                    ret acc
                end

                func Main yields u64
                    ret BenchCompartments(rounds = 1)
                end
                """;
            var linked = NativeMicrokernelCatalog.CompileAndLinkWithKernel(
                driver,
                driverNamespace: "compbench",
                extraRootTemplates: ["Main", "BenchCompartments"]);
            return linked.Container!;
        });

        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "os-native-compartment-budget-bsp",
            BaseSize: 1,
            WarmupIterations: 6,
            MeasuredIterations: 11);

        public object Prepare(int size)
        {
            var container = CompiledContainer.Value;
            var tplIdx = FindTemplate(container, "BenchCompartments");
            var cfg = SimulatorConfig.FromProfile(
                ChipProfileKind.DesktopNative,
                maxSteps: 10_000_000,
                enableSpilling: false,
                validateContainer: false);
            var sim = new ChipSimulator(container, cfg);
            // Microkernel zone (0,0)..(3,0) = 4 active tiles running concurrently on the 8x8 DesktopNative BSP mesh.
            return new BspBenchState(sim, tplIdx, ActiveTiles: 4);
        }

        public long Run(int size, object? state)
        {
            var s = (BspBenchState)state!;
            for (ushort t = 0; t < s.ActiveTiles; t++)
            {
                var tile = s.Sim.GetTile(t);
                tile.ResetTileGraph();
                var argSlot = tile.AllocateImmU32Node((uint)size);
                tile.LoadTemplateWithRoots(s.BenchTemplateIdx, [PortValue.FromSlot(argSlot, PortSlot.Principal), PortValue.FromRoot(0)]);
            }

            var res = s.Sim.RunParallel(maxSteps: 10_000_000, epochBatchSize: 256);
            if (!res.ReachedNormalForm)
            {
                throw new InvalidOperationException("Native 8x8 BSP Compartment benchmark did not reach normal form.");
            }

            long checksum = (long)res.TotalInteractions;
            for (ushort t = 0; t < s.ActiveTiles; t++)
            {
                var tileVal = s.Sim.ReadRootValue(0, tileId: t);
                if (tileVal.Kind != SimValueKind.U64 || tileVal.AsU64() != 0UL)
                {
                    throw new InvalidOperationException($"Native 8x8 BSP Compartment benchmark tile {t} returned non-zero status {tileVal}.");
                }

                checksum += (long)tileVal.AsU64();
            }

            return checksum;
        }
    }
}
