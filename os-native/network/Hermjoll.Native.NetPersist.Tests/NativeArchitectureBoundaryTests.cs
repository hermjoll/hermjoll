using System.Reflection;
using Hermjoll.Native.Network;
using Hermjoll.Native.Persistence;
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

namespace Hermjoll.Native.NetPersist.Tests;

/// <summary>
/// Mechanical verification of the ADR-002 Zero-C#-OS-Logic boundary, unprivileged <c>IsaValidator</c> compliance,
/// and differential parity (<c>Verdandi.Interpreter</c> vs compiled <c>.lbc</c> on <c>8x8</c> BSP <see cref="ChipSimulator"/>).
/// </summary>
public sealed class NativeArchitectureBoundaryTests
{
    private static readonly string[] ForbiddenAssemblyPrefixes =
    [
        "Hermjoll.OS.",
        "Hermjoll.Network.",
    ];

    private static void AssertZeroLegacyOsOrNetworkReferences(Assembly rootAssembly)
    {
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<Assembly>();
        queue.Enqueue(rootAssembly);
        visited.Add(rootAssembly.GetName().Name!);

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            foreach (var referenced in current.GetReferencedAssemblies())
            {
                var name = referenced.Name ?? string.Empty;
                foreach (var forbidden in ForbiddenAssemblyPrefixes)
                {
                    Assert.False(
                        name.StartsWith(forbidden, StringComparison.OrdinalIgnoreCase),
                        $"Forbidden reference '{name}' reachable from '{rootAssembly.GetName().Name}' via '{current.GetName().Name}'.");
                }

                if (name.StartsWith("Hermjoll.", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith("Laeradr.", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith("Verdandi.", StringComparison.OrdinalIgnoreCase))
                {
                    if (visited.Add(name))
                    {
                        queue.Enqueue(Assembly.Load(referenced));
                    }
                }
            }
        }
    }

    [Fact]
    public void NativePersistence_And_NativeNetwork_Have_Zero_Legacy_OS_Or_Network_References()
    {
        AssertZeroLegacyOsOrNetworkReferences(typeof(NativePersistenceCatalog).Assembly);
        AssertZeroLegacyOsOrNetworkReferences(typeof(NativeNetworkCatalog).Assembly);
    }

    [Fact]
    public void All_Five_Native_Verdandi_Modules_Compile_Unprivileged_And_Validate_Cleanly()
    {
        const string driver = """
            import persist/hjob_store as hjob
            import persist/s3fifo_cache as cache
            import persist/checkpoint as chk
            import net/flip_codec as codec
            import net/flip_router as router

            func Main yields u64
                let st = hjob.NewHjobBlockStore()
                let c = cache.NewS3FifoCache(max_total_bytes = 16384u32, max_small_bytes = 4096u32, ghost_cap = 8)
                let tl = chk.NewSignedRootTimeline()
                let pt = router.NewFlipPeerTable()
                let m = hjob.HjobMagic().ToU64().AddWrap(other = codec.Hdp2Magic().ToU64())
                ret m.AddWrap(other = st.BlockCount().ToU64()).AddWrap(other = c.TotalBytes().ToU64()).AddWrap(other = tl.CurrentHeadSeq()).AddWrap(other = pt.PeerCount().ToU64())
            end
            """;

        var linked = NativeNetworkCatalog.CompileAndLinkWithNetwork(
            driver,
            driverNamespace: "allmod_check",
            extraRootTemplates: ["Main"]);

        Assert.NotNull(linked.Container);
        var val = IsaValidator.Validate(
            linked.Container!,
            new ValidationOptions(VerifyContentHashes: true, AllowPrivilegedCapConstruction: false));
        Assert.True(val.IsSuccess, string.Join("; ", val.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));

        // Execute on 8x8 BSP ChipSimulator AND compare bit-identically with Verdandi.Interpreter!
        var cfg = SimulatorConfig.FromProfile(ChipProfileKind.DesktopNative, maxSteps: 2_000_000, enableSpilling: false);
        var sim = new ChipSimulator(linked.Container!, cfg);
        sim.LoadEntry();
        var simRes = sim.RunParallel(maxSteps: 2_000_000, epochBatchSize: 128);
        Assert.True(simRes.ReachedNormalForm);
        var entryTpl = linked.Container!.Templates[(int)linked.Container.EntryTemplateIndex!.Value];
        var chipOut = entryTpl.RootPortCount >= 2 ? sim.ReadRootValue(1) : simRes.NormalForm;
        Assert.Equal(SimValueKind.U64, chipOut.Kind);

        var expected = (ulong)0x424F_4A48u + 0x3250_4448u;
        Assert.Equal(expected, chipOut.AsU64());

        // Differential parity against Verdandi.Interpreter.
        var nsSources = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [VerdandiStdlibCatalog.BytesNamespace] = VerdandiStdlibCatalog.BytesSource,
            [VerdandiStdlibCatalog.CodecNamespace] = VerdandiStdlibCatalog.CodecSource,
            [VerdandiStdlibCatalog.CollectionsNamespace] = VerdandiStdlibCatalog.CollectionsSource,
            [VerdandiStdlibCatalog.MathNamespace] = VerdandiStdlibCatalog.MathSource,
            [VerdandiStdlibCatalog.IoNamespace] = VerdandiStdlibCatalog.IoSource,
            [NativePersistenceCatalog.HjobStoreNamespace] = NativePersistenceCatalog.HjobStoreSource,
            [NativePersistenceCatalog.S3FifoCacheNamespace] = NativePersistenceCatalog.S3FifoCacheSource,
            [NativePersistenceCatalog.CheckpointNamespace] = NativePersistenceCatalog.CheckpointSource,
            [NativeNetworkCatalog.FlipCodecNamespace] = NativeNetworkCatalog.FlipCodecSource,
            [NativeNetworkCatalog.FlipRouterNamespace] = NativeNetworkCatalog.FlipRouterSource,
            ["allmod_check"] = driver,
        };
        var allowExtern = new HashSet<string>(StringComparer.Ordinal) { VerdandiStdlibCatalog.IoNamespace };
        var fe = FrontendPipeline.CompileMultiNamespace(nsSources, "allmod_check", new FrontendOptions("allmod_check", ComputeHashes: false), allowExtern);
        Assert.False(fe.HasErrors, string.Join("; ", fe.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));
        var ir = IrLowerer.Lower(fe);
        var eval = VerdandiEvaluator.Evaluate(ir, "Main", options: new InterpreterOptions(MaxSteps: 5_000_000));
        Assert.True(eval.Succeeded, eval.RuntimeError ?? eval.UnhandledEffect?.ToCanonicalString() ?? "Interpreter failed");
        Assert.Equal(expected, ((UIntValue)eval.Value!).Value);
    }
}
