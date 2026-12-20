using System.Collections.Immutable;
using Hermjoll.Benchmarks.Harness;
using Hermjoll.Network.CacheEngine.Store;
using Hermjoll.Network.CacheEngine.Transport;
using Hermjoll.OS.Microkernel.Capabilities;
using Hermjoll.OS.Microkernel.Isolation;
using Laeradr.Isa.Codec;
using Laeradr.Isa.Model;
using Laeradr.Peripherals.Bus;
using Laeradr.Simulator.Interconnect;
using Laeradr.Simulator.Tile;

namespace Hermjoll.OS.Microkernel.Benchmarks;

internal static class Program
{
    public static int Main()
    {
        IScalingBenchmark[] benchmarks =
        [
            new CapTableAuthBenchmark(),
            new TokenChainVerifyBenchmark(),
            new CompartmentLifecycleBenchmark(),
            new SchedulerDispatchBenchmark(),
        ];

        var results = ScalingBenchmarkRunner.RunAll(benchmarks);
        Console.WriteLine(ScalingBenchmarkRunner.FormatMarkdownTable(results));

        if (!results.All(static r => r.Passed))
        {
            Console.Error.WriteLine("One or more 1x -> 8x microkernel scaling benchmarks exceeded their ceiling.");
            return 1;
        }

        return 0;
    }

    /// <summary>
    /// 1. O(1) capability lookup, caveat evaluation, CAP_ATTENUATE narrowing, and transitive Membrane O(1) revocation.
    /// </summary>
    private sealed class CapTableAuthBenchmark : IScalingBenchmark
    {
        private sealed record BenchState(
            ActorDirectory Actors,
            OsCap[] BaseCaps,
            ImmutableArray<Caveat> Caveats);

        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "os-microkernel-cap-table-auth",
            BaseSize: 512,
            WarmupIterations: 4,
            MeasuredIterations: 9);

        public object Prepare(int size)
        {
            var actors = new ActorDirectory();
            var caps = new OsCap[size];
            for (var i = 0; i < size; i++)
            {
                var actorId = (uint)(1000 + i);
                actors.RegisterActor(actorId, (ushort)(i & 15), initialGeneration: 1);
                caps[i] = OsCap.FromHardware(
                    new CapabilityToken(actorId, 1, CapPermissions.All),
                    OsResourceKind.Actor,
                    $"Actor-{i}");
            }

            var caveats = ImmutableArray.Create(
                Caveat.CreateNotAfter(100_000),
                Caveat.CreateNamespacePrefix("/workspace/"),
                Caveat.CreateDisplayRegion(0, 0, 1920, 1080));

            return new BenchState(actors, caps, caveats);
        }

        public long Run(int size, object? state)
        {
            var s = (BenchState)state!;
            var table = new CapabilityTable(s.Actors);
            var ctx = new CaveatEvaluationContext(
                ClockTicks: 5_000,
                CommandOpcode: 1,
                NamespacePath: "/workspace/doc",
                TargetDisplayRegion: new DisplayRect(10, 10, 100, 100));

            long checksum = 0;
            Span<uint> wrapInput = stackalloc uint[1];

            for (var i = 0; i < size; i++)
            {
                var handle = table.Insert(s.BaseCaps[i]);
                var atten = table.Attenuate(handle, CapPermissions.Send | CapPermissions.Read | CapPermissions.Attenuate, s.Caveats);
                wrapInput[0] = atten.Value.AttenuatedHandle;
                var wrapped = table.WrapInMembrane(wrapInput);
                var wrappedHandle = wrapped.Value.WrappedHandles[0];

                checksum += table.Authorize(wrappedHandle, CapPermissions.Send | CapPermissions.Read, ctx);
                wrapped.Value.RevokeHandle.Revoke();
                checksum += table.Authorize(wrappedHandle, CapPermissions.Send, ctx);
            }

            return checksum + table.LiveCount;
        }
    }

    /// <summary>
    /// 2. Canonical "HCAP" CapToken encode/decode and PQ-agile Ed25519 2-link chain verification scaling.
    /// </summary>
    private sealed class TokenChainVerifyBenchmark : IScalingBenchmark
    {
        private sealed record BenchState(
            byte[][] EncodedTokens,
            FlipAddr TargetAddr,
            HashSet<ContentHash> AuthorizedIssuers);

        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "os-microkernel-token-chain-verify",
            BaseSize: 16,
            WarmupIterations: 4,
            MeasuredIterations: 9);

        public object Prepare(int size)
        {
            var issuer = SigningKeyPair.Generate(SigAlg.Ed25519);
            var delegate1 = SigningKeyPair.Generate(SigAlg.Ed25519);
            var delegate2 = SigningKeyPair.Generate(SigAlg.Ed25519);
            var targetAddr = FlipAddr.Derive(SigAlg.Ed25519, issuer.PublicKey.Span);
            var d1Hash = CapToken.ComputeKeyHash(delegate1);
            var d2Hash = CapToken.ComputeKeyHash(delegate2);
            var encodedTokens = new byte[size][];

            for (var i = 0; i < size; i++)
            {
                var root = CapToken.IssueRoot(
                    issuer,
                    targetAddr,
                    CapPermissions.Send | CapPermissions.Read | CapPermissions.Attenuate,
                    revocationEpoch: 1,
                    notAfterTicks: 50_000,
                    tokenNonce: (uint)(i + 1),
                    OsResourceKind.StorageScope,
                    CapTokenFlags.Delegatable,
                    d1Hash,
                    [Caveat.CreateNamespacePrefix("/tenant/")]).Value!;

                var delegated = root.Delegate(
                    delegate1,
                    CapPermissions.Send | CapPermissions.Read,
                    delegatedNotAfterTicks: 25_000,
                    d2Hash,
                    [Caveat.CreateNamespacePrefix("/tenant/app/")]).Value!;

                encodedTokens[i] = delegated.Encode();
            }

            return new BenchState(
                encodedTokens,
                targetAddr,
                new HashSet<ContentHash> { CapToken.ComputeKeyHash(issuer) });
        }

        public long Run(int size, object? state)
        {
            var s = (BenchState)state!;
            var ctx = new CaveatEvaluationContext(ClockTicks: 10_000, NamespacePath: "/tenant/app/data");
            long checksum = 0;

            for (var i = 0; i < size; i++)
            {
                if (CapToken.TryDecode(s.EncodedTokens[i], out var token, out _))
                {
                    var verify = token.Verify(
                        ctx,
                        CapPermissions.Send | CapPermissions.Read,
                        expectedTargetFlipAddr: s.TargetAddr,
                        authorizedIssuerIds: s.AuthorizedIssuers,
                        currentServiceRevocationEpoch: 1);
                    checksum += verify.Succeeded ? (long)verify.Value!.EffectiveNotAfterTicks : -1;
                }
            }

            return checksum;
        }
    }

    /// <summary>
    /// 3. SpawnCompartment -> hierarchical BudgetSlice carve-out -> TerminateCompartment O(subtree_size) reclamation.
    /// </summary>
    private sealed class CompartmentLifecycleBenchmark : IScalingBenchmark
    {
        private sealed record BenchState(
            InMemoryContentStore Store,
            ContentHash CodeHash,
            BudgetSlice RootBudget,
            BudgetSlice ChildBudget);

        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "os-microkernel-compartment-lifecycle",
            BaseSize: 64,
            WarmupIterations: 4,
            MeasuredIterations: 9);

        public object Prepare(int size)
        {
            var store = new InMemoryContentStore();
            var tpl = new NetTemplate(
                "BenchEntry",
                ContentHash.Zero,
                RootPortCount: 1,
                SeamMetadata.Default,
                [NodeDescriptor.ImmI32(42)],
                [new Wire(PortRef.Root(0), PortRef.Node(0, PortSlot.Principal))],
                []);
            var container = new LaeradrContainer(1, 0, [], [tpl], [], 0);
            var lbcBytes = LbcCodec.Encode(container).Value!;
            var bundle = HermjollObject.CreateCodeBundle([], lbcBytes);
            store.Put(bundle);

            var rootBudget = new BudgetSlice(
                StepsPerEpoch: (ulong)size * 2048UL,
                MaxNodeSlots: (uint)(size * 128),
                MaxBufferBytes: (ulong)size * 4096UL,
                MaxActors: (uint)(size * 4),
                MaxMailboxMsgs: 64,
                PriorityClass: PriorityClass.RealtimeUi,
                TilePlacement: TilePlacement.AutoSpread);

            var childBudget = new BudgetSlice(
                StepsPerEpoch: 1024,
                MaxNodeSlots: 64,
                MaxBufferBytes: 2048,
                MaxActors: 2,
                MaxMailboxMsgs: 16,
                PriorityClass: PriorityClass.Interactive,
                TilePlacement: TilePlacement.AutoSpread);

            return new BenchState(store, bundle.Hash, rootBudget, childBudget);
        }

        public long Run(int size, object? state)
        {
            var s = (BenchState)state!;
            var mgr = new CompartmentManager(s.RootBudget, s.Store, chipTileCount: 8);
            var spawned = new SpawnResult[size];
            long checksum = 0;

            for (var i = 0; i < size; i++)
            {
                var res = mgr.SpawnCompartment(new SpawnRequest(
                    0,
                    s.CodeHash,
                    0,
                    s.ChildBudget,
                    RestartPolicy.TerminateSilent,
                    [],
                    "Child",
                    LoadIntoSimulator: false));
                spawned[i] = res.Value!;
                checksum += (long)spawned[i].CompartmentId;
            }

            for (var i = 0; i < size; i++)
            {
                mgr.TerminateCompartment(spawned[i].ControlCap, spawned[i].CompartmentId);
            }

            return checksum + (long)mgr.RootCompartment.Budget.Available.StepsPerEpoch;
        }
    }

    /// <summary>
    /// 4. Multi-priority RealtimeUi/Interactive/Background O(1) multi-quantum epoch scheduling
    ///    (3 quanta per compartment across 2 epochs) + credit-gated LogStream delivery.
    ///    Sized at 128 -> 1024 compartments so both 1x and 8x stay within the same 512 KiB L2
    ///    cache tier on CI runners while executing 6x more scheduled steps (49,152 -> 393,216).
    /// </summary>
    private sealed class SchedulerDispatchBenchmark : IScalingBenchmark
    {
        private const int EpochsPerRun = 2;
        private const ulong StepsPerCompartmentPerEpoch = 192; // 3 x DispatchQuantum(64): exercises rotation + completion

        private sealed record BenchState(
            CompartmentManager Manager,
            Compartment[] Compartments,
            LogStream LogStream,
            ulong SubscriptionId);

        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "os-microkernel-scheduler-dispatch",
            BaseSize: 128,
            WarmupIterations: 4,
            MeasuredIterations: 9);

        public object Prepare(int size)
        {
            var store = new InMemoryContentStore();
            var tpl = new NetTemplate(
                "SchedEntry",
                ContentHash.Zero,
                RootPortCount: 1,
                SeamMetadata.Default,
                [NodeDescriptor.ImmI32(1)],
                [new Wire(PortRef.Root(0), PortRef.Node(0, PortSlot.Principal))],
                []);
            var container = new LaeradrContainer(1, 0, [], [tpl], [], 0);
            var bundle = HermjollObject.CreateCodeBundle([], LbcCodec.Encode(container).Value!);
            store.Put(bundle);

            var rootBudget = new BudgetSlice(
                StepsPerEpoch: (ulong)size * 2048UL,
                MaxNodeSlots: (uint)(size * 128),
                MaxBufferBytes: (ulong)size * 4096UL,
                MaxActors: (uint)(size * 4),
                MaxMailboxMsgs: 64,
                PriorityClass: PriorityClass.RealtimeUi,
                TilePlacement: TilePlacement.AutoSpread);

            var mgr = new CompartmentManager(
                rootBudget,
                store,
                chipTileCount: 8,
                epochStepLimit: (ulong)size * 1024UL);

            var comps = new Compartment[size];
            for (var i = 0; i < size; i++)
            {
                var prio = (PriorityClass)(i % 3);
                var b = new BudgetSlice(1024, 64, 1024, 2, 16, prio, TilePlacement.AutoSpread);
                var sp = mgr.SpawnCompartment(new SpawnRequest(
                    0,
                    bundle.Hash,
                    0,
                    b,
                    RestartPolicy.TerminateSilent,
                    [],
                    "SchedComp",
                    LoadIntoSimulator: false)).Value!;
                mgr.TryGetCompartment(sp.CompartmentId, out var c);
                comps[i] = c!;
            }

            var log = new LogStream(65536);
            var subId = log.Subscribe(0, static _ => { });
            return new BenchState(mgr, comps, log, subId);
        }

        public long Run(int size, object? state)
        {
            var s = (BenchState)state!;
            s.LogStream.GrantCredits(s.SubscriptionId, (uint)(size * EpochsPerRun));

            ulong totalSteps = 0;
            for (var epoch = 0; epoch < EpochsPerRun; epoch++)
            {
                for (var i = 0; i < size; i++)
                {
                    var c = s.Compartments[i];
                    c.Budget.EpochStepsRemaining = 1024;
                    c.SyntheticPendingSteps = StepsPerCompartmentPerEpoch;
                    s.Manager.Scheduler.EnqueueReady(c);
                    s.LogStream.Append((ulong)((epoch * size) + i), LogSeverity.Info, (ushort)(i & 7), "tick");
                }

                var summary = s.Manager.RunSchedulingEpoch();
                totalSteps += summary.TotalStepsExecuted;
            }

            return (long)(totalSteps + s.LogStream.TotalDeliveredCount);
        }
    }
}
