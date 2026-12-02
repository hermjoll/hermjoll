using System.Collections.Immutable;
using System.Globalization;
using Hermjoll.Benchmarks.Harness;
using Laeradr.Isa.Asm;
using Laeradr.Isa.Codec;
using Laeradr.Isa.Model;
using Laeradr.Isa.Validator;

namespace Laeradr.Isa.Benchmarks;

internal static class Program
{
    public static int Main()
    {
        IScalingBenchmark[] benchmarks =
        [
            new LbcEncodeScalingBenchmark(),
            new LbcDecodeScalingBenchmark(),
            new LasmAssembleScalingBenchmark(),
            new LasmDisassembleScalingBenchmark(),
            new IsaValidatorScalingBenchmark(),
        ];

        var results = ScalingBenchmarkRunner.RunAll(benchmarks);
        Console.WriteLine(ScalingBenchmarkRunner.FormatMarkdownTable(results));

        if (!results.All(static r => r.Passed))
        {
            Console.Error.WriteLine("One or more 1x -> 8x Laeradr ISA scaling benchmarks exceeded their ceiling.");
            return 1;
        }

        return 0;
    }

    internal static LaeradrContainer GenerateMultiTemplateContainer(int templateCount)
    {
        var extHash = ContentHash.ComputeSha256("bench-external-bundle"u8);
        var imports = ImmutableArray.Create(new ImportEntry(extHash, 0, "ext0"));

        var chunkData = new byte[64];
        for (var i = 0; i < chunkData.Length; i++)
        {
            chunkData[i] = (byte)(i + 1);
        }

        var chunks = ImmutableArray.Create(ConstantChunk.Create(chunkData, "c0"));
        var templates = ImmutableArray.CreateBuilder<NetTemplate>(templateCount);

        for (var t = 0; t < templateCount; t++)
        {
            var nextIdx = (uint)((t + 1) % templateCount);
            var nodes = ImmutableArray.Create(
                NodeDescriptor.OpInt(IntOp.AddChecked),
                NodeDescriptor.ImmI32(t + 1),
                NodeDescriptor.Con(),
                NodeDescriptor.Dup((ushort)((t % 1024) + 1)),
                NodeDescriptor.Ref(RefTarget.LocalTemplate(nextIdx), auxCount: 2),
                NodeDescriptor.ChunkConst(0),
                NodeDescriptor.Era(),
                NodeDescriptor.Tag((uint)t));

            var wires = ImmutableArray.Create(
                new Wire(PortRef.Root(0), PortRef.Node(0, PortSlot.Principal)),
                new Wire(PortRef.Node(0, PortSlot.Aux0), PortRef.Node(1, PortSlot.Principal)),
                new Wire(PortRef.Node(0, PortSlot.Aux1), PortRef.Node(2, PortSlot.Principal)),
                new Wire(PortRef.Node(2, PortSlot.Aux0), PortRef.Node(3, PortSlot.Principal)),
                new Wire(PortRef.Node(2, PortSlot.Aux1), PortRef.Node(4, PortSlot.Principal)),
                new Wire(PortRef.Node(3, PortSlot.Aux0), PortRef.Node(5, PortSlot.Principal)),
                new Wire(PortRef.Node(3, PortSlot.Aux1), PortRef.Node(6, PortSlot.Principal)),
                new Wire(PortRef.Node(4, PortSlot.Aux0), PortRef.Node(7, PortSlot.Principal)),
                new Wire(PortRef.Node(4, PortSlot.Aux1), PortRef.Node(7, PortSlot.Aux0)),
                new Wire(PortRef.Root(1), PortRef.Root(2)));

            var tpl = new NetTemplate(
                Name: string.Create(CultureInfo.InvariantCulture, $"fn_{t}"),
                ContentHash: ContentHash.Zero,
                RootPortCount: 3,
                Seam: new SeamMetadata(3, 16, 8, PlacementHint.Together),
                Nodes: nodes,
                Wires: wires,
                ActivePairs: []);

            templates.Add(tpl with { ContentHash = LbcCodec.ComputeTemplateHash(tpl) });
        }

        return new LaeradrContainer(
            LbcFormat.CurrentVersion,
            FeatureFlags: 0,
            imports,
            templates.MoveToImmutable(),
            chunks,
            EntryTemplateIndex: 0);
    }

    private sealed class LbcEncodeScalingBenchmark : IScalingBenchmark
    {
        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "laeradr-lbc-encode",
            BaseSize: 128,
            WarmupIterations: 6,
            MeasuredIterations: 11);

        public object Prepare(int size) => GenerateMultiTemplateContainer(size);

        public long Run(int size, object? state)
        {
            var container = (LaeradrContainer)state!;
            var res = LbcCodec.Encode(container);
            return res.Value!.Length;
        }
    }

    private sealed class LbcDecodeScalingBenchmark : IScalingBenchmark
    {
        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "laeradr-lbc-decode",
            BaseSize: 128,
            WarmupIterations: 6,
            MeasuredIterations: 11);

        public object Prepare(int size) => LbcCodec.Encode(GenerateMultiTemplateContainer(size)).Value!;

        public long Run(int size, object? state)
        {
            var bytes = (byte[])state!;
            var res = LbcCodec.Decode(bytes);
            return res.Value!.Templates.Length;
        }
    }

    private sealed class LasmAssembleScalingBenchmark : IScalingBenchmark
    {
        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "laeradr-lasm-assemble",
            BaseSize: 32,
            WarmupIterations: 6,
            MeasuredIterations: 11);

        public object Prepare(int size) => LasmDisassembler.Disassemble(GenerateMultiTemplateContainer(size));

        public long Run(int size, object? state)
        {
            var source = (string)state!;
            var res = LasmAssembler.Assemble(source);
            return res.Value!.Templates.Length;
        }
    }

    private sealed class LasmDisassembleScalingBenchmark : IScalingBenchmark
    {
        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "laeradr-lasm-disassemble",
            BaseSize: 128,
            WarmupIterations: 6,
            MeasuredIterations: 11);

        public object Prepare(int size) => GenerateMultiTemplateContainer(size);

        public long Run(int size, object? state)
        {
            var container = (LaeradrContainer)state!;
            var text = LasmDisassembler.Disassemble(container);
            return text.Length;
        }
    }

    private sealed class IsaValidatorScalingBenchmark : IScalingBenchmark
    {
        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "laeradr-isa-validate",
            BaseSize: 128,
            WarmupIterations: 6,
            MeasuredIterations: 11);

        public object Prepare(int size) => GenerateMultiTemplateContainer(size);

        public long Run(int size, object? state)
        {
            var container = (LaeradrContainer)state!;
            var res = IsaValidator.Validate(container);
            return res.IsSuccess ? container.Templates.Length : -1;
        }
    }
}
