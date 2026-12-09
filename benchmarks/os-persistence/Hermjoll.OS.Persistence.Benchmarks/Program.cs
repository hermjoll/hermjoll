using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Hermjoll.Benchmarks.Harness;
using Hermjoll.Network.CacheEngine.Cache;
using Hermjoll.Network.CacheEngine.Store;
using Hermjoll.OS.Persistence.Checkpoints;
using Hermjoll.OS.Persistence.ChipMem;
using Hermjoll.OS.Persistence.DiskNet;
using Laeradr.Isa.Model;
using Laeradr.Simulator.Memory;
using Laeradr.Simulator.Observability;
using Laeradr.Simulator.Tile;

namespace Hermjoll.OS.Persistence.Benchmarks;

internal static class Program
{
    public static int Main()
    {
        IScalingBenchmark[] benchmarks =
        [
            new T0T1PagingBenchmark(),
            new IncrementalCheckpointBenchmark(),
            new DeltaJournalRecoveryBenchmark(),
            new PinSetGcAndUndoBenchmark(),
        ];

        var results = ScalingBenchmarkRunner.RunAll(benchmarks);
        Console.WriteLine(ScalingBenchmarkRunner.FormatMarkdownTable(results));

        if (!results.All(static r => r.Passed))
        {
            Console.Error.WriteLine("One or more 1x -> 8x persistence scaling benchmarks exceeded their ceiling.");
            return 1;
        }

        return 0;
    }

    private static RegionImage CreateBenchRegionImage(byte regionId, int seed, int slotCount = 8)
    {
        var slots = new NodeSlot[slotCount];
        var raw = MemoryMarshal.AsBytes(slots.AsSpan());
        for (var i = 0; i < slotCount; i++)
        {
            var off = i * NodeSlot.ByteSize;
            raw[off] = (byte)NodeKind.ImmI32;
            raw[off + 1] = (byte)(regionId << 2);
            BinaryPrimitives.WriteUInt16LittleEndian(raw.Slice(off + 2, 2), (ushort)(i + 1));
            BinaryPrimitives.WriteUInt32LittleEndian(raw.Slice(off + 4, 4), PortValue.UnwiredRaw);
            BinaryPrimitives.WriteUInt64LittleEndian(raw.Slice(off + 8, 8), (ulong)(seed * 31 + i));
        }

        return new RegionImage(
            regionId,
            sourceTileId: 0,
            MemoryTier.TileSram,
            PlacementHint.None,
            baseSlotOffset: 0,
            slots,
            [],
            [],
            interactions: (ulong)seed,
            residencySteps: 10,
            spillCount: 0);
    }

    /// <summary>
    /// 1. T0 &lt;-&gt; T1 region spill/restore &amp; O(1) dirty-bit tracking scaling (1x -> 8x).
    /// </summary>
    private sealed class T0T1PagingBenchmark : IScalingBenchmark
    {
        private sealed record BenchState(
            RegionImage[] Images,
            ContentHash[] Hashes);

        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "os-persist-t0-t1-paging",
            BaseSize: 128,
            WarmupIterations: 4,
            MeasuredIterations: 9);

        public object Prepare(int size)
        {
            var images = new RegionImage[size];
            var hashes = new ContentHash[size];
            for (var i = 0; i < size; i++)
            {
                var rid = (byte)(i & 15);
                var img = CreateBenchRegionImage(rid, seed: i + 1, slotCount: 8);
                images[i] = img;
                hashes[i] = RegionImageCodec.EncodeObject(img).Hash;
            }

            return new BenchState(images, hashes);
        }

        public long Run(int size, object? state)
        {
            var s = (BenchState)state!;
            var pager = new ChipMemPager(t1RamMaxBytes: 512 * 1024);
            var compCount = (size + 15) / 16;

            for (var c = 0; c < compCount; c++)
            {
                // Budget holds 8 regions (64 slots) so every compartment exercises real T0 LRU spills & T1 restores.
                pager.RegisterCompartment((ulong)(c + 1), simulator: null, maxNodeSlots: 64);
            }

            long checksum = 0;
            for (var i = 0; i < size; i++)
            {
                var compId = (ulong)((i / 16) + 1);
                var rid = (byte)(i & 15);
                pager.RegisterRegion(compId, rid, 0, 8, PinClass.WarmRam, s.Hashes[i], isResidentT0: true, isDirty: false, liveImage: s.Images[i]);
                pager.MarkDirty(compId, rid);
                pager.TouchRegion(compId, rid);

                var spilled = pager.SpillRegionFromT0(compId, rid);
                if (spilled.Succeeded)
                {
                    checksum += spilled.Value!.SlotCount;
                }

                var restored = pager.HandleRegionFaultAsync(
                    compId,
                    rid,
                    s.Hashes[i],
                    readCap: null,
                    lowerTierResolver: (_, _, _, _, _) => Task.FromResult(PersistenceResult.Ok(s.Images[i]))).GetAwaiter().GetResult();
                if (restored.Succeeded)
                {
                    checksum += restored.Value!.SlotCount;
                }
            }

            return checksum + pager.QueryStats().T0RestoreCount;
        }
    }

    /// <summary>
    /// 2. O(dirty_regions) incremental "HCHK" checkpoint + ReadCap ChaCha20-Poly1305 encryption scaling (1x -> 8x).
    /// Scales across (size / 16) compartments with 16 regions each (RegionId 0..15) so every component of work
    /// (dirty RegionImage serialization, AEAD encryption, HCHK encoding, Ed25519 SignedRoot commit) scales strictly O(size).
    /// </summary>
    private sealed class IncrementalCheckpointBenchmark : IScalingBenchmark
    {
        private const int RegionsPerCompartment = 16;

        private sealed record BenchState(
            SigningKeyPair Signer,
            byte[] StorageKey,
            RegionImage[] InitialImages,
            RegionImage[] UpdatedImages);

        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "os-persist-incremental-checkpoint",
            BaseSize: 128,
            WarmupIterations: 4,
            MeasuredIterations: 9);

        public object Prepare(int size)
        {
            var signer = SigningKeyPair.Generate(SigAlg.Ed25519);
            var key = new byte[ReadCap.KeyByteLength];
            key[0] = 0x7A;
            var initial = new RegionImage[size];
            var updated = new RegionImage[size];
            for (var i = 0; i < size; i++)
            {
                var rid = (byte)(i % RegionsPerCompartment);
                initial[i] = CreateBenchRegionImage(rid, seed: i + 1, slotCount: 8);
                updated[i] = CreateBenchRegionImage(rid, seed: i + 100_001, slotCount: 8);
            }

            return new BenchState(signer, key, initial, updated);
        }

        public long Run(int size, object? state)
        {
            var s = (BenchState)state!;
            var compCount = size / RegionsPerCompartment;
            var memStore = new InMemoryContentStore();
            var regionStore = new TieredRegionStore(
                memStore,
                cacheConfig: new TieredCacheConfig(T1RamMaxBytes: 64 * 1024, T2DiskUnpinnedMaxBytes: 128 * 1024));
            var pager = new ChipMemPager(t1RamMaxBytes: 64 * 1024);
            var delta = new DeltaJournal();
            var mgr = new PersistenceManager(pager, regionStore, delta, s.Signer);

            long checksum = 0;
            for (var c = 0; c < compCount; c++)
            {
                var compId = (ulong)(c + 1);
                mgr.RegisterCompartment(new PersistentCompartmentConfig(
                    CompartmentId: compId,
                    CodeBundleHash: ContentHash.Zero,
                    MaxNodeSlots: 256,
                    StorageKey: s.StorageKey,
                    Signer: s.Signer,
                    NamespaceTag: (uint)compId,
                    EncryptRegions: true));

                var baseIdx = c * RegionsPerCompartment;
                for (byte r = 0; r < RegionsPerCompartment; r++)
                {
                    pager.RegisterRegion(compId, r, 0, 8, PinClass.WarmRam, isResidentT0: true, isDirty: true, liveImage: s.InitialImages[baseIdx + r]);
                }

                // Initial checkpoint encrypting all 16 dirty regions.
                var c1 = mgr.TriggerCheckpoint(compId);

                // Incremental O(dirty) checkpoint mutating 4 of 16 regions (reusing 12 clean hashes identically!).
                for (byte r = 0; r < 4; r++)
                {
                    pager.MarkDirty(compId, r, s.UpdatedImages[baseIdx + r]);
                }

                var c2 = mgr.TriggerCheckpoint(compId);
                checksum += c1.Value!.DirtyRegionCount + c2.Value!.DirtyRegionCount;
            }

            return checksum + memStore.Count;
        }
    }

    /// <summary>
    /// 3. "HDLT" delta journal append + Castagnoli CRC-32C verification + power-loss ReplayPlayer recovery scaling (1x -> 8x).
    /// </summary>
    private sealed class DeltaJournalRecoveryBenchmark : IScalingBenchmark
    {
        private sealed record BenchState(
            MergeChoice[] Merges,
            IoReply[] Replies);

        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "os-persist-delta-journal-recovery",
            BaseSize: 256,
            WarmupIterations: 4,
            MeasuredIterations: 9);

        public object Prepare(int size)
        {
            var merges = new MergeChoice[size];
            var replies = new IoReply[size];
            Span<byte> hashSeed = stackalloc byte[8];

            for (var i = 0; i < size; i++)
            {
                BinaryPrimitives.WriteInt64LittleEndian(hashSeed, i + 1);
                var msgHash = ContentHash.ComputeSha256(hashSeed);
                merges[i] = new MergeChoice((uint)(i + 1), (ulong)(i + 1), 1u, msgHash);
                var payload = new byte[16];
                BinaryPrimitives.WriteInt64LittleEndian(payload, i + 100);
                replies[i] = new IoReply(0, (ulong)(i + 1), payload, Succeeded: true, ErrorCode: 0);
            }

            return new BenchState(merges, replies);
        }

        public long Run(int size, object? state)
        {
            var s = (BenchState)state!;
            var journal = new DeltaJournal(maxBytes: (long)size * 512L + 4096L);

            for (var i = 0; i < size; i++)
            {
                journal.AppendMergeChoice(1, s.Merges[i]);
                journal.AppendIoReply(1, s.Replies[i]);
            }

            var recovered = journal.ReadAndRecover(compartmentIdFilter: 1, afterSeq: 0, truncateTornTail: true);
            var player = recovered.Value!.ReplayPlayer;
            long checksum = recovered.Value.Records.Length;

            for (var i = 0; i < size; i++)
            {
                if (player.TryGetMergeChoice((uint)(i + 1), (ulong)(i + 1), out var mc))
                {
                    checksum += (long)mc.Sequence;
                }

                if (player.TryGetIoReply(0, (ulong)(i + 1), out var io))
                {
                    checksum += io.PayloadBytes.Length;
                }
            }

            var truncated = journal.TruncateUpTo(1, recovered.Value.HighestLogSeq);
            return checksum + truncated.Value;
        }
    }

    /// <summary>
    /// 4. PinSet iterative O(V + E) mark-and-sweep GC + immutable checkpoint history traversal scaling (1x -> 8x).
    /// </summary>
    private sealed class PinSetGcAndUndoBenchmark : IScalingBenchmark
    {
        private sealed record BenchState(
            SigningKeyPair Signer,
            byte[] StorageKey,
            RegionImage[] Versions,
            HermjollObject[] Orphans);

        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "os-persist-pinset-gc-and-undo",
            BaseSize: 16,
            WarmupIterations: 4,
            MeasuredIterations: 9);

        public object Prepare(int size)
        {
            var signer = SigningKeyPair.Generate(SigAlg.Ed25519);
            var key = new byte[ReadCap.KeyByteLength];
            key[0] = 0x55;
            var versions = new RegionImage[size];
            var orphans = new HermjollObject[size];
            Span<byte> buf = stackalloc byte[32];

            for (var i = 0; i < size; i++)
            {
                versions[i] = CreateBenchRegionImage(0, seed: i + 1, slotCount: 4);
                BinaryPrimitives.WriteInt32LittleEndian(buf, i + 777);
                orphans[i] = HermjollObject.CreateRawLeaf(buf);
            }

            return new BenchState(signer, key, versions, orphans);
        }

        public long Run(int size, object? state)
        {
            var s = (BenchState)state!;
            var memStore = new InMemoryContentStore();
            var regionStore = new TieredRegionStore(
                memStore,
                cacheConfig: new TieredCacheConfig(T1RamMaxBytes: 128 * 1024, T2DiskUnpinnedMaxBytes: 256 * 1024));
            var pager = new ChipMemPager(t1RamMaxBytes: 64 * 1024);
            var mgr = new PersistenceManager(pager, regionStore, new DeltaJournal(), s.Signer, retainLatestCheckpoints: size);

            mgr.RegisterCompartment(new PersistentCompartmentConfig(
                CompartmentId: 1,
                CodeBundleHash: ContentHash.Zero,
                MaxNodeSlots: 128,
                StorageKey: s.StorageKey,
                Signer: s.Signer,
                EncryptRegions: false));

            pager.RegisterRegion(1, 0, 0, 4, PinClass.HotChip, isResidentT0: true, isDirty: true, liveImage: s.Versions[0]);
            var first = mgr.TriggerCheckpoint(1);

            for (var i = 1; i < size; i++)
            {
                pager.MarkDirty(1, 0, s.Versions[i]);
                mgr.TriggerCheckpoint(1);
            }

            // Add `size` unpinned orphan blocks to be swept by iterative mark-and-sweep GC.
            for (var i = 0; i < size; i++)
            {
                memStore.Put(s.Orphans[i]);
            }

            var history = mgr.ListCheckpointHistory(1, limit: size);
            var gc = mgr.RunGarbageCollect(removeUnmarkedImmediately: true);
            return (long)(history.Value!.Count + gc.Value!.MarkedReachableCount + gc.Value.ReclaimedObjectCount + (int)first.Value!.CheckpointSeq);
        }
    }
}
