using Hermjoll.Benchmarks.Harness;
using Hermjoll.Network.CacheEngine.Cache;
using Hermjoll.Network.CacheEngine.Store;
using Hermjoll.Network.CacheEngine.Transport;
using Laeradr.Isa.Model;

namespace Hermjoll.Network.CacheEngine.Benchmarks;

internal static class Program
{
    public static int Main()
    {
        IScalingBenchmark[] benchmarks =
        [
            new FixedChunkMerkleBenchmark(),
            new FastCdcChunkBenchmark(),
            new FlipAeadSackBenchmark(),
            new S3FifoAndGcBenchmark(),
        ];

        var results = ScalingBenchmarkRunner.RunAll(benchmarks);
        Console.WriteLine(ScalingBenchmarkRunner.FormatMarkdownTable(results));

        if (!results.All(static r => r.Passed))
        {
            Console.Error.WriteLine("One or more 1x -> 8x network/cache scaling benchmarks exceeded their ceiling.");
            return 1;
        }

        return 0;
    }

    private sealed class FixedChunkMerkleBenchmark : IScalingBenchmark
    {
        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "network-cache-chunk-merkle-fixed",
            BaseSize: 128,
            WarmupIterations: 6,
            MeasuredIterations: 11);

        public object Prepare(int size)
        {
            var data = new byte[size * ContentChunker.FixedChunkSize];
            new DeterministicNetworkRng((ulong)size + 101).Fill(data);
            return data;
        }

        public long Run(int size, object? state)
        {
            var data = (byte[])state!;
            var store = new InMemoryContentStore();
            var root = ContentChunker.ChunkFixed(data, store);
            var depth = HermjollObjectCodec.ValidateMerkleDag(root, store);

            Span<byte> sample = stackalloc byte[256];
            var read = ContentChunker.ReadRange(root, store, (ulong)(data.Length / 2), sample);
            return (long)root.Word0 + depth + read + store.Count;
        }
    }

    private sealed class FastCdcChunkBenchmark : IScalingBenchmark
    {
        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "network-cache-chunk-fastcdc",
            BaseSize: 64,
            WarmupIterations: 6,
            MeasuredIterations: 11);

        public object Prepare(int size)
        {
            var data = new byte[size * ContentChunker.FastCdcAvgSize];
            new DeterministicNetworkRng((ulong)size + 202).Fill(data);
            return data;
        }

        public long Run(int size, object? state)
        {
            var data = (byte[])state!;
            var store = new InMemoryContentStore();
            var root = ContentChunker.ChunkFastCdc(data, store);
            var depth = HermjollObjectCodec.ValidateMerkleDag(root, store);

            Span<byte> sample = stackalloc byte[256];
            var read = ContentChunker.ReadRange(root, store, (ulong)(data.Length / 3), sample);
            return (long)root.Word1 + depth + read + store.Count;
        }
    }

    private sealed class FlipAeadSackBenchmark : IScalingBenchmark
    {
        private sealed record BenchState(HermjollObject[] Blocks, byte[] Key, NodeId SrcNodeId);

        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "network-cache-flip-aead-sack",
            BaseSize: 16,
            WarmupIterations: 6,
            MeasuredIterations: 11);

        public object Prepare(int size)
        {
            var rng = new DeterministicNetworkRng((ulong)size + 303);
            var blocks = new HermjollObject[size];
            var buf = new byte[16 * 1024];
            for (var i = 0; i < size; i++)
            {
                rng.Fill(buf);
                blocks[i] = HermjollObject.CreateRawLeaf(buf);
            }

            var key = new byte[32];
            rng.Fill(key);
            var srcNodeId = new NodeId(blocks[0].Hash);
            return new BenchState(blocks, key, srcNodeId);
        }

        public long Run(int size, object? state)
        {
            var bench = (BenchState)state!;
            var replay = new ReplayWindow();
            ulong seq = 0;
            long sink = 0;

            for (var b = 0; b < bench.Blocks.Length; b++)
            {
                var block = bench.Blocks[b];
                var frags = BlockFragmenter.Fragment((ulong)(b + 1), block.RawEnvelope, BlockFragmenter.DefaultWanFragmentPayload);
                var reassembler = new BlockReassembler((ulong)(b + 1), block.Hash, BlockFragmenter.DefaultWanFragmentPayload);

                for (var f = 0; f < frags.Length; f++)
                {
                    var frag = frags[f];
                    var wire = FlipWireCodec.EncodeEncryptedPacket(
                        PacketKind.SessionData,
                        FlipPacketFlags.None,
                        hopLimit: 8,
                        sessionId: 1,
                        packetSeq: ++seq,
                        bench.SrcNodeId,
                        SuiteId.HybridX25519MlKem768ChaCha20,
                        bench.Key,
                        frag.Data.Span);

                    FlipWireCodec.TryDecodeHeader(wire, out var header);
                    FlipWireCodec.TryDecryptPacket(wire, header, SuiteId.HybridX25519MlKem768ChaCha20, bench.Key, replay, out var pt);
                    var status = reassembler.AddFragment(frag with { Data = pt });
                    sink += (long)status;
                }

                if (reassembler.VerifiedObject is { } verified)
                {
                    sink ^= (long)verified.Hash.Word0;
                }
            }

            return sink;
        }
    }

    private sealed class S3FifoAndGcBenchmark : IScalingBenchmark
    {
        private sealed record BenchState(
            HermjollObject[] WorkingSet,
            HermjollObject[] ScanLeaves,
            ContentHash[] DagRoots,
            InMemoryContentStore BaseStore);

        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "network-cache-s3fifo-and-gc",
            BaseSize: 160,
            WarmupIterations: 6,
            MeasuredIterations: 11);

        public object Prepare(int size)
        {
            var rng = new DeterministicNetworkRng((ulong)size + 404);
            var workingCount = Math.Max(16, size / 8);
            var working = new HermjollObject[workingCount];
            var scan = new HermjollObject[size];
            var baseStore = new InMemoryContentStore();

            var codeBuf = new byte[512];
            for (var i = 0; i < workingCount; i++)
            {
                rng.Fill(codeBuf);
                working[i] = HermjollObject.CreateCodeBundle([], codeBuf);
                baseStore.Put(working[i]);
            }

            var leafBuf = new byte[512];
            for (var i = 0; i < size; i++)
            {
                rng.Fill(leafBuf);
                scan[i] = HermjollObject.CreateRawLeaf(leafBuf);
                baseStore.Put(scan[i]);
            }

            var roots = new List<ContentHash>();
            for (var i = 0; i < size; i += 8)
            {
                var count = Math.Min(8, size - i);
                var links = new ContentHash[count];
                for (var j = 0; j < count; j++)
                {
                    links[j] = scan[i + j].Hash;
                }

                var node = HermjollObject.CreateStructNode(links, BitConverter.GetBytes(i));
                baseStore.Put(node);
                roots.Add(node.Hash);
            }

            return new BenchState(working, scan, [.. roots], baseStore);
        }

        public long Run(int size, object? state)
        {
            var bench = (BenchState)state!;
            var cache = new S3FifoCache(maxBytes: (long)size * 256L);
            long sink = 0;

            for (var i = 0; i < bench.WorkingSet.Length; i++)
            {
                cache.Put(bench.WorkingSet[i]);
                if (cache.TryGet(bench.WorkingSet[i].Hash, out _))
                {
                    sink++;
                }
            }

            for (var i = 0; i < bench.ScanLeaves.Length; i++)
            {
                cache.Put(bench.ScanLeaves[i]);
                if (cache.TryGet(bench.WorkingSet[i % bench.WorkingSet.Length].Hash, out _))
                {
                    sink++;
                }
            }

            var pinSet = new PinSet();
            for (var i = 0; i < bench.DagRoots.Length; i++)
            {
                pinSet.Pin(new PinRecord(bench.DagRoots[i], PinKind.RecursiveDag), bench.BaseStore);
            }

            var report = pinSet.RunMarkAndSweepGc(bench.BaseStore, nowTicks: 100);
            return sink + report.MarkedReachable.Count + cache.HitCount + cache.EvictionCount;
        }
    }
}
